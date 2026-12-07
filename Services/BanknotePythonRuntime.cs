using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal static class BanknotePythonRuntime {
    private const string RuntimeFolder = "python-3.12.16-20261201";
    private const string ReleaseUrl = "https://github.com/astral-sh/python-build-standalone/releases/download/20261201/";
    private static readonly HttpClient Client = new();

    public static string? GetInstalledExecutable(string directory) {
        return GetDistribution() is { } distribution
            ? FindExecutable(Path.Combine(directory, RuntimeFolder), distribution)
            : null;
    }

    // восстанавливаем локальный Python для .venv, созданного на этом интерпретаторе
    public static bool IsEnvironmentBasedOnManagedPython(string directory) {
        if (GetDistribution() is not { } distribution) {
            return false;
        }
        string configuration = Path.Combine(directory, ".venv", "pyvenv.cfg");
        if (!File.Exists(configuration)) {
            return false;
        }

        string executable = Path.Combine(directory, RuntimeFolder, distribution.Executable);
        string home = Path.GetDirectoryName(executable)!;
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string line in File.ReadLines(configuration)) {
            int separator = line.IndexOf('=');
            if (separator >= 0 && line[..separator].Trim() == "home") {
                return string.Equals(Path.TrimEndingDirectorySeparator(line[(separator + 1)..].Trim()), home, comparison);
            }
        }
        return false;
    }

    // публикуем только распакованный проверенный архив, чтобы отмену можно было безопасно повторить
    public static async Task<string> InstallAsync(string directory, IProgress<string>? progress, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        Distribution distribution = GetDistribution() ??
            throw new PlatformNotSupportedException("Автоматическая установка Python доступна на macOS arm64 и Windows x64.");
        string target = Path.Combine(directory, RuntimeFolder);
        if (File.Exists(target) || new DirectoryInfo(target).LinkTarget is not null) {
            throw new IOException("Путь локального Python занят файлом или ссылкой.");
        }

        string staging = Directory.CreateDirectory(Path.Combine(directory, $".python-install-{Guid.NewGuid():N}")).FullName;
        try {
            string archive = Path.Combine(staging, "python.tar.gz");
            var expected = new VerifiedModelFile("Python 3.12.16", distribution.ByteLength, distribution.Sha256);
            var url = new Uri(ReleaseUrl + Uri.EscapeDataString(distribution.ArchiveName));
            await VerifiedModelDownload.InstallAsync(Client, url, archive, expected,
                bytes => progress?.Report($"Загружаем Python для DINO: {100L * bytes / distribution.ByteLength}%…"), token)
                .ConfigureAwait(false);

            progress?.Report("Распаковываем локальный Python для DINO…");
            await ExtractAsync(archive, staging, token).ConfigureAwait(false);
            string unpacked = Path.Combine(staging, "python");
            if (FindExecutable(unpacked, distribution) is null) {
                throw new InvalidDataException("В распакованном архиве Python отсутствует интерпретатор.");
            }
            token.ThrowIfCancellationRequested();
            PublishRuntime(unpacked, target);
            return Path.Combine(target, distribution.Executable);
        }
        finally {
            DeleteTemporaryDirectory(staging);
        }
    }

    // переносим прежний интерпретатор только после успешной распаковки нового
    private static void PublishRuntime(string unpacked, string target) {
        if (!Directory.Exists(target)) {
            Directory.Move(unpacked, target);
            return;
        }

        string previous = $"{target}.previous-{Guid.NewGuid():N}";
        Directory.Move(target, previous);
        try {
            Directory.Move(unpacked, target);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            try {
                Directory.Move(previous, target);
            }
            catch (Exception restoreError) when (restoreError is IOException or UnauthorizedAccessException) {
                throw new IOException($"Не удалось восстановить прежнюю папку Python. Она сохранена в {previous}.",
                    new AggregateException(error, restoreError));
            }
            throw;
        }
        DeleteTemporaryDirectory(previous);
    }

    private static void DeleteTemporaryDirectory(string directory) {
        try {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            // остаток временной установки не используется для распознавания
        }
    }

    private static async Task ExtractAsync(string archive, string directory, CancellationToken token) {
        await using FileStream file = File.OpenRead(archive);
        using var compressed = new GZipStream(file, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(compressed, directory, overwriteFiles: false, token).ConfigureAwait(false);
    }

    private static string? FindExecutable(string root, Distribution distribution) {
        string executable = Path.Combine(root, distribution.Executable);
        var file = new FileInfo(executable);
        return IsLocal(new DirectoryInfo(root)) && IsLocal(file.Directory!) && IsLocal(file) ? executable : null;
    }

    private static bool IsLocal(FileSystemInfo info) =>
        info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0;

    private static Distribution? GetDistribution() {
        if (OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64) {
            return new("cpython-3.12.16+20261201-aarch64-apple-darwin-install_only_stripped.tar.gz",
                Path.Combine("bin", "python3.12"), 25_272_624,
                "36a3944fac60849b70a557f7b3ae6bbe71ffd8776a903b836e9517067de83f65");
        }
        if (OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64) {
            return new("cpython-3.12.16+20261201-x86_64-pc-windows-msvc-install_only_stripped.tar.gz",
                "python.exe", 22_379_892, "952f83b16f7e8023bac5e1c48dba9e4c1b9a14d63341eb5433c05869093acb97");
        }
        return null;
    }

    private readonly record struct Distribution(string ArchiveName, string Executable, int ByteLength, string Sha256);
}
