using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal static class BanknoteDinoSetupService {
    private static readonly TimeSpan PythonProbeTimeout = TimeSpan.FromSeconds(4);

    // устанавливаем окружение и веса только в папку пользователя и только после вызова из настроек
    public static async Task InstallAsync(BanknoteWorkspacePaths paths, IProgress<string>? progress, CancellationToken token) {
        ArgumentNullException.ThrowIfNull(paths);
        token.ThrowIfCancellationRequested();
        BanknoteDinoPaths user = paths.UserDinoPaths;
        if (!File.Exists(user.ScriptPath)) {
            throw new FileNotFoundException("В ресурсах ImageVisionApp отсутствует скрипт Grounding DINO.");
        }

        progress?.Report("Проверяем окружение Python 3.12…");
        Directory.CreateDirectory(user.RuntimeDirectory);
        using FileStream installLock = OpenInstallLock(user.RuntimeDirectory);
        token.ThrowIfCancellationRequested();

        if (File.Exists(user.PythonPath)) {
            if (!await IsPython312Async(user.PythonPath, user.RuntimeDirectory, requireVenv: true, token).ConfigureAwait(false)) {
                await RestoreManagedPythonAsync(user, progress, token).ConfigureAwait(false);
            }
        }
        else {
            string environment = Path.Combine(user.RuntimeDirectory, ".venv");
            if (new DirectoryInfo(environment).LinkTarget is not null) {
                throw new InvalidOperationException("Подключенное окружение .venv для DINO недоступно.");
            }
            string python = await FindPython312Async(user.RuntimeDirectory, token).ConfigureAwait(false)
                ?? await BanknotePythonRuntime.InstallAsync(user.RuntimeDirectory, progress, token).ConfigureAwait(false);
            progress?.Report("Создаем окружение Python 3.12 для DINO…");
            BanknoteDinoProcess.Result creation = await BanknoteDinoProcess.RunAsync(python, user.RuntimeDirectory,
                ["-I", "-B", "-X", "utf8", "-m", "venv", environment], token).ConfigureAwait(false);
            creation.EnsureSuccess("Не удалось создать окружение Python 3.12");
            if (!await IsPython312Async(user.PythonPath, user.RuntimeDirectory, requireVenv: true, token).ConfigureAwait(false)) {
                throw new InvalidOperationException("В созданном окружении DINO не удалось запустить Python 3.12.");
            }
        }

        progress?.Report("Проверяем пакеты и веса DINO…");
        BanknoteDinoProcess.Result result = await BanknoteDetector.RunScriptAsync(user, ["--setup"], token, progress: progress)
            .ConfigureAwait(false);
        result.EnsureSuccess("Не удалось подготовить пакеты или веса DINO");
        progress?.Report("Проверяем Grounding DINO без сети…");
        await BanknoteDetector.CheckAsync(user, token).ConfigureAwait(false);
    }

    private static async Task RestoreManagedPythonAsync(BanknoteDinoPaths user, IProgress<string>? progress,
        CancellationToken token) {
        string directory = user.RuntimeDirectory;
        string? installed = BanknotePythonRuntime.GetInstalledExecutable(directory);
        if (!BanknotePythonRuntime.IsEnvironmentBasedOnManagedPython(directory) ||
            (installed is not null && await IsPython312Async(installed, directory, requireVenv: false, token)
                .ConfigureAwait(false))) {
            throw new InvalidOperationException("Существующее окружение .venv для DINO должно использовать рабочий Python 3.12.");
        }

        progress?.Report("Восстанавливаем локальный Python для DINO…");
        await BanknotePythonRuntime.InstallAsync(directory, progress, token).ConfigureAwait(false);
        if (!await IsPython312Async(user.PythonPath, directory, requireVenv: true, token).ConfigureAwait(false)) {
            throw new InvalidOperationException("Окружение .venv не запускается с восстановленным Python 3.12.");
        }
    }

    // используем тот же скрипт и выбранное локальное окружение, что и поиск по фото
    public static async Task CheckAsync(BanknoteWorkspacePaths paths, CancellationToken token) {
        ArgumentNullException.ThrowIfNull(paths);
        token.ThrowIfCancellationRequested();
        BanknoteDinoPaths installed = paths.FindDino() ?? paths.UserDinoPaths;
        if (!File.Exists(installed.ScriptPath)) {
            throw new FileNotFoundException("В ресурсах ImageVisionApp отсутствует скрипт Grounding DINO.");
        }
        if (!installed.HasEnvironment) {
            throw new InvalidOperationException("Не найдено локальное окружение Python. Выберите «Установить DINO».");
        }
        if (!installed.HasWeights) {
            throw new InvalidOperationException("В папке weights отсутствует model.safetensors. Выберите «Установить DINO».");
        }
        await BanknoteDetector.CheckAsync(installed, token).ConfigureAwait(false);
    }

    // блокировка привязана к каталогу, чтобы две копии приложения не меняли один комплект
    private static FileStream OpenInstallLock(string directory) {
        try {
            return new FileStream(Path.Combine(directory, ".install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None);
        }
        catch (IOException error) {
            throw new IOException($"Каталог установки DINO занят или недоступен. {error.Message}", error);
        }
    }

    // проверяем версию запуском интерпретатора, т.к. имя файла не гарантирует Python 3.12
    private static async Task<string?> FindPython312Async(string directory, CancellationToken token) {
        string? installed = BanknotePythonRuntime.GetInstalledExecutable(directory);
        if (installed is not null && await IsPython312Async(installed, directory, requireVenv: false, token)
            .ConfigureAwait(false)) {
            return installed;
        }

        HashSet<string> checkedPaths = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (string candidate in PythonCandidates()) {
            token.ThrowIfCancellationRequested();
            if (checkedPaths.Add(candidate) && await IsPython312Async(candidate, directory, requireVenv: false, token)
                .ConfigureAwait(false)) {
                return candidate;
            }
        }
        return null;
    }

    // Finder может запускать приложение без путей Homebrew и установщика Python.org
    private static IEnumerable<string> PythonCandidates() {
        bool windows = OperatingSystem.IsWindows();
        string[] names = windows ? ["python3.12.exe", "python.exe"] : ["python3.12", "python3", "python"];
        string? storeAliases = null;
        if (windows) {
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (Path.IsPathFullyQualified(localData)) {
                yield return Path.Combine(localData, "Programs", "Python", "Python312", "python.exe");
                storeAliases = Path.Combine(localData, "Microsoft", "WindowsApps");
            }
        }

        string searchPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string directory in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)) {
            if (!Path.IsPathFullyQualified(directory)) {
                continue;
            }
            // псевдоним python.exe на чистой Windows может открыть Microsoft Store
            if (storeAliases is not null && string.Equals(Path.TrimEndingDirectorySeparator(directory), storeAliases,
                StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            foreach (string name in names) {
                string candidate = Path.Combine(directory, name);
                // системный python3 в macOS может предложить установку инструментов разработчика
                if (!OperatingSystem.IsMacOS() || candidate != "/usr/bin/python3") {
                    yield return candidate;
                }
            }
        }
        if (OperatingSystem.IsMacOS()) {
            yield return "/Library/Frameworks/Python.framework/Versions/3.12/bin/python3.12";
            yield return "/opt/homebrew/bin/python3.12";
            yield return "/opt/homebrew/opt/python@3.12/bin/python3.12";
            yield return "/usr/local/bin/python3.12";
            yield return "/usr/local/opt/python@3.12/bin/python3.12";
        }
    }

    // ограничиваем проверку кандидата, чтобы посторонний запуск в PATH не задержал поиск
    private static async Task<bool> IsPython312Async(string candidate, string directory, bool requireVenv,
        CancellationToken token) {
        if (!File.Exists(candidate)) {
            return false;
        }

        using var probe = CancellationTokenSource.CreateLinkedTokenSource(token);
        probe.CancelAfter(PythonProbeTimeout);
        string condition = requireVenv ? " and sys.prefix != sys.base_prefix" : "";
        // старый системный Python другой архитектуры может запуститься, но для него нет закреплённых библиотек
        if (!requireVenv && OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64) {
            condition = " and platform.machine() == 'arm64'";
        }
        else if (!requireVenv && OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64) {
            condition = " and sys.maxsize > 2**32";
        }
        string query = $"import platform, sys; raise SystemExit(0 if sys.version_info[:2] == (3, 12){condition} else 1)";
        try {
            BanknoteDinoProcess.Result result = await BanknoteDinoProcess.RunAsync(candidate, directory,
                ["-I", "-B", "-c", query], probe.Token).ConfigureAwait(false);
            return result.ExitCode == 0;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) {
            return false;
        }
        catch (InvalidOperationException) {
            return false;
        }
    }
}
