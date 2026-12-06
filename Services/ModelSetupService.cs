using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal sealed record ModelSetupStatus(
    IReadOnlyList<BanknoteCheckpointInfo> MissingBanknotes, IReadOnlyList<string> MissingFaceModels,
    bool DinoAvailable, string? CatalogError) {
    public string? FaceError { get; init; }
    public bool RequiredModelsReady => CatalogError is null && FaceError is null &&
        MissingBanknotes.Count == 0 && MissingFaceModels.Count == 0;
}

internal static class ModelSetupService {
    private static readonly HttpClient Client = new();
    private static readonly FaceModelArtifact[] FaceModels = [FaceModelInstaller.YuNet, FaceModelInstaller.SFace];

    // при запуске проверяем ONNX выпуска, а у необязательного DINO только наличие комплекта
    public static ModelSetupStatus Check() {
        BanknoteWorkspacePaths? banknotes = Resolve(BanknoteWorkspacePaths.Resolve, out string? catalogError);
        BanknoteCheckpointInfo[] missingBanknotes = [];
        if (banknotes is not null) {
            try {
                missingBanknotes = ReadBanknotes(banknotes).Where(checkpoint =>
                    banknotes.FindCheckpointDirectory(checkpoint, verify: true) is null).ToArray();
            }
            catch (InvalidOperationException error) {
                catalogError = error.Message;
            }
        }

        FaceWorkspacePaths? faces = Resolve(FaceWorkspacePaths.Resolve, out string? faceError);
        string[] missingFaces = FaceModels.Where(model => faces?.FindModelPath(model.FileName, recheck: true) is null)
            .Select(model => model.Name).ToArray();
        return new ModelSetupStatus(missingBanknotes, missingFaces, banknotes?.FindDino() is not null, catalogError) {
            FaceError = faceError
        };
    }

    public static Task<IReadOnlyList<string>> InstallAsync(bool includeDino, IProgress<string>? progress,
        CancellationToken token) => InstallSelectedAsync(null, null, includeDino, progress, token);

    public static Task<IReadOnlyList<string>> InstallAsync(IReadOnlyList<string> banknoteIds,
        IReadOnlyList<string> faceModels, bool includeDino, IProgress<string>? progress, CancellationToken token) =>
        InstallSelectedAsync(new HashSet<string>(banknoteIds, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(faceModels, StringComparer.OrdinalIgnoreCase), includeDino, progress, token);

    // ошибка одного файла не мешает установке других моделей, отмена завершает весь запрос
    private static async Task<IReadOnlyList<string>> InstallSelectedAsync(HashSet<string>? banknoteIds,
        HashSet<string>? faceModels, bool includeDino, IProgress<string>? progress, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        List<string> failures = [];
        bool wantsBanknotes = banknoteIds is null or { Count: > 0 };
        string? banknoteError = null;
        BanknoteWorkspacePaths? banknotes = wantsBanknotes || includeDino
            ? Resolve(BanknoteWorkspacePaths.Resolve, out banknoteError) : null;
        if (banknotes is not null && wantsBanknotes) {
            IReadOnlyList<BanknoteCheckpointInfo> checkpoints = [];
            try {
                checkpoints = SelectRequested(ReadBanknotes(banknotes), banknoteIds, checkpoint => checkpoint.Id,
                    "Чекпоинт больше недоступен в каталоге", failures);
            }
            catch (InvalidOperationException error) {
                banknoteError = error.Message;
            }

            foreach (BanknoteCheckpointInfo checkpoint in checkpoints) {
                await TryInstallAsync(checkpoint.DisplayName, async () => {
                    if (banknotes.FindCheckpointDirectory(checkpoint, verify: true) is not null) {
                        return;
                    }

                    Uri url = checkpoint.DownloadUri ??
                        throw new InvalidOperationException("В каталоге нет адреса загрузки. См. инструкцию по установке.");
                    VerifiedModelFile file = new(checkpoint.DisplayName, checkpoint.ByteLength, checkpoint.Sha256);
                    await DownloadAsync(banknotes.UserModelsDirectory, checkpoint.RelativePath, file, url, progress, token)
                        .ConfigureAwait(false);
                }, failures, token).ConfigureAwait(false);
            }
        }
        if (banknoteError is not null) {
            failures.Add($"{(wantsBanknotes ? "Модели купюр" : "Grounding DINO")}: {banknoteError}");
        }

        string? faceError = null;
        FaceWorkspacePaths? faces = faceModels is null or { Count: > 0 }
            ? Resolve(FaceWorkspacePaths.Resolve, out faceError) : null;
        if (faces is not null) {
            foreach (FaceModelArtifact model in SelectRequested(FaceModels, faceModels, model => model.Name,
                "Неизвестная модель лиц", failures)) {
                await TryInstallAsync(model.Name, async () => {
                    if (faces.FindModelPath(model.FileName, recheck: true) is not null) {
                        return;
                    }

                    VerifiedModelFile file = new(model.Name, model.ByteLength, model.Sha256);
                    await DownloadAsync(faces.UserModelsDirectory, model.FileName, file, model.DownloadUri, progress, token)
                        .ConfigureAwait(false);
                }, failures, token).ConfigureAwait(false);
            }
        }
        if (faceError is not null) {
            failures.Add($"Модели лиц: {faceError}");
        }

        if (includeDino && banknotes is not null) {
            await TryInstallAsync("Grounding DINO", () => InstallDinoAsync(banknotes, progress, token), failures, token)
                .ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        return failures;
    }

    public static Task InstallDinoAsync(IProgress<string>? progress, CancellationToken token) =>
        InstallDinoAsync(BanknoteWorkspacePaths.Resolve(), progress, token);

    // готовый DINO оставляем на месте, при сбое пытаемся восстановить комплект и проверяем его офлайн
    private static async Task InstallDinoAsync(BanknoteWorkspacePaths paths, IProgress<string>? progress,
        CancellationToken token) {
        token.ThrowIfCancellationRequested();
        if (paths.FindDino() is not null) {
            progress?.Report("Проверяем установленный Grounding DINO…");
            try {
                await BanknoteDinoSetupService.CheckAsync(paths, token).ConfigureAwait(false);
                return;
            }
            catch (Exception) when (!token.IsCancellationRequested) {
                progress?.Report("Установленный Grounding DINO не прошёл проверку. Восстанавливаем комплект…");
            }
        }

        await BanknoteDinoSetupService.InstallAsync(paths, progress, token).ConfigureAwait(false);
        progress?.Report("Проверяем Grounding DINO без сети…");
        await BanknoteDinoSetupService.CheckAsync(paths, token).ConfigureAwait(false);
    }

    private static IReadOnlyList<BanknoteCheckpointInfo> ReadBanknotes(BanknoteWorkspacePaths paths) {
        IReadOnlyList<BanknoteCheckpointInfo> checkpoints = BanknoteModelCatalog.ReadRelease(paths.ModelsDirectory,
            checkpoint => paths.FindCheckpointDirectory(checkpoint) is not null);
        if (checkpoints.Count == 0) {
            throw new InvalidOperationException("В каталоге нет чекпоинтов выпуска, доступных для загрузки или уже установленных.");
        }
        return checkpoints;
    }

    // выбранный пункт мог исчезнуть из каталога, пока окно выбора оставалось открытым
    private static IReadOnlyList<T> SelectRequested<T>(IReadOnlyList<T> models, HashSet<string>? requested,
        Func<T, string> getId, string missing, List<string> failures) {
        if (requested is null) {
            return models;
        }

        T[] selection = models.Where(model => requested.Remove(getId(model))).ToArray();
        foreach (string id in requested) {
            failures.Add($"{missing}: {id}.");
        }
        return selection;
    }

    private static T? Resolve<T>(Func<T> resolve, out string? message) where T : class {
        try {
            message = null;
            return resolve();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or
            IOException or UnauthorizedAccessException) {
            message = error.Message;
            return null;
        }
    }

    private static async Task TryInstallAsync(string name, Func<Task> install, List<string> failures, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        try {
            await install().ConfigureAwait(false);
        }
        catch (Exception error) {
            token.ThrowIfCancellationRequested();
            failures.Add($"{name}: {error.Message}");
        }
    }

    private static Task DownloadAsync(string directory, string relativePath, VerifiedModelFile file, Uri url,
        IProgress<string>? progress, CancellationToken token) {
        int lastPercent = -10;
        return VerifiedModelDownload.InstallAsync(Client, url, Path.Combine(directory, relativePath), file, bytes => {
            int percent = (int)(100L * bytes / file.ByteLength);
            if (percent - lastPercent >= 10 || percent == 100) {
                lastPercent = percent;
                progress?.Report($"Скачиваем {file.Name}: {percent}%");
            }
        }, token);
    }
}
