using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal static class ModelSetupCommand {
    public static bool TryRun(string[] args, out int exitCode) {
        exitCode = 0;
        if (args.Length == 0 || args[0] is not ("--prepare-models" or "--install-dino")) {
            return false;
        }

        using CancellationTokenSource cancellation = new();
        ConsoleCancelEventHandler cancel = (_, e) => {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try {
            exitCode = RunAsync(args, cancellation.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) {
            Console.Error.WriteLine("Подготовка моделей отменена.");
            exitCode = 130;
        }
        catch (Exception error) {
            Console.Error.WriteLine($"Не удалось подготовить модели. {error.Message}");
            exitCode = 1;
        }
        finally {
            Console.CancelKeyPress -= cancel;
        }
        return true;
    }

    private static async Task<int> RunAsync(string[] args, CancellationToken token) {
        var progress = new ConsoleModelProgress();
        if (args is ["--install-dino"]) {
            await ModelSetupService.InstallDinoAsync(progress, token).ConfigureAwait(false);
            Console.WriteLine("Grounding DINO прошёл офлайн-проверку.");
            return 0;
        }
        if (args.Length is < 2 or > 3 || args[0] != "--prepare-models" || args[1] is not ("basic" or "with-dino")) {
            throw new ArgumentException("Используйте make build, make install-models или make install-dino.");
        }

        bool includeDino = args[1] == "with-dino";
        var failures = await ModelSetupService.InstallAsync(includeDino, progress, token).ConfigureAwait(false);
        foreach (string failure in failures) {
            Console.Error.WriteLine(failure);
        }
        token.ThrowIfCancellationRequested();
        ModelSetupStatus status = ModelSetupService.Check();
        PrintStatus(status);

        if (args.Length == 3) {
            StageModels(Path.GetFullPath(args[2]), token);
            if (!status.RequiredModelsReady || failures.Count > 0) {
                Console.WriteLine("Собираем приложение с доступными моделями. Остальные можно установить из настроек.");
            }
            return 0;
        }

        return status.RequiredModelsReady && failures.Count == 0 ? 0 : 1;
    }

    private static void PrintStatus(ModelSetupStatus status) {
        if (status.CatalogError is { } catalogError) {
            Console.Error.WriteLine($"Каталог ResNet: {catalogError}");
        }
        else {
            Console.WriteLine(status.MissingBanknotes.Count == 0 ? "ResNet-18: готов." :
                $"ResNet-18: отсутствуют {string.Join(", ", status.MissingBanknotes.Select(model => model.DisplayName))}.");
        }
        Console.WriteLine(status.MissingFaceModels.Count == 0 ? "YuNet и SFace: готовы." :
            $"Модели лиц: отсутствуют {string.Join(", ", status.MissingFaceModels)}.");
        Console.WriteLine(status.DinoAvailable ? "Файлы Grounding DINO найдены." :
            "Файлы Grounding DINO отсутствуют. Для предварительного поиска используйте make install-dino.");
    }

    // временный комплект содержит только выбранные для выпуска чекпоинты
    private static void StageModels(string directory, CancellationToken token) {
        var banknotes = BanknoteWorkspacePaths.Resolve();
        var faces = FaceWorkspacePaths.Resolve();
        string banknoteStage = Directory.CreateDirectory(Path.Combine(directory, "banknote-models")).FullName;
        string faceStage = Directory.CreateDirectory(Path.Combine(directory, "face-models")).FullName;
        string sourceCatalog = Path.Combine(banknotes.ModelsDirectory, BanknoteModelCatalog.CatalogFile);
        var catalogue = JsonNode.Parse(File.ReadAllText(sourceCatalog))!.AsObject();
        var entries = catalogue["checkpoints"]!.AsArray().ToDictionary(
            entry => entry!["id"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        var release = BanknoteModelCatalog.ReadRelease(banknotes.ModelsDirectory,
            checkpoint => banknotes.FindCheckpointDirectory(checkpoint, verify: true) is not null);
        var stagedEntries = new JsonArray();
        foreach (BanknoteCheckpointInfo checkpoint in release) {
            token.ThrowIfCancellationRequested();
            stagedEntries.Add(entries[checkpoint.Id]!.DeepClone());
            if (banknotes.FindCheckpointDirectory(checkpoint, verify: true) is { } source) {
                string destination = Path.Combine(banknoteStage, checkpoint.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                CopyVerifiedModel(Path.Combine(source, checkpoint.RelativePath), destination, checkpoint.ByteLength, checkpoint.Sha256);
            }
        }
        catalogue["checkpoints"] = stagedEntries;
        File.WriteAllText(Path.Combine(banknoteStage, BanknoteModelCatalog.CatalogFile),
            catalogue.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);

        foreach (FaceModelArtifact model in new[] { FaceModelInstaller.YuNet, FaceModelInstaller.SFace }) {
            token.ThrowIfCancellationRequested();
            if (faces.FindModelPath(model.FileName) is { } source) {
                CopyVerifiedModel(source, Path.Combine(faceStage, model.FileName), model.ByteLength, model.Sha256);
            }
        }
    }

    private static void CopyVerifiedModel(string source, string destination, int expectedLength, string expectedHash) {
        File.Copy(source, destination);
        using FileStream stream = File.OpenRead(destination);
        if (stream.Length != expectedLength ||
            !Convert.ToHexStringLower(SHA256.HashData(stream)).Equals(expectedHash, StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidDataException($"Модель {Path.GetFileName(source)} изменилась при подготовке сборки.");
        }
    }

    private sealed class ConsoleModelProgress : IProgress<string> {
        public void Report(string value) => Console.WriteLine(value);
    }
}
