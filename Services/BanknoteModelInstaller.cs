using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal readonly record struct BanknoteDownloadProgress(string Checkpoint, int DownloadedBytes, int TotalBytes);

internal sealed class BanknoteModelInstaller(HttpClient client) {
    // публикуем только проверенный файл и оставляем уже установленные чекпоинты при повторе
    public async Task InstallAsync(BanknoteWorkspacePaths paths, IReadOnlyList<BanknoteCheckpointInfo> checkpoints,
        IProgress<BanknoteDownloadProgress>? progress, CancellationToken token) {
        foreach (BanknoteCheckpointInfo checkpoint in checkpoints) {
            token.ThrowIfCancellationRequested();
            if (paths.FindCheckpointDirectory(checkpoint) is not null) {
                continue;
            }

            Uri url = checkpoint.DownloadUri ??
                throw new InvalidOperationException($"Для чекпоинта «{checkpoint.DisplayName}» не указан адрес загрузки.");
            string target = Path.Combine(paths.UserModelsDirectory, checkpoint.RelativePath);
            VerifiedModelFile file = new(checkpoint.DisplayName, checkpoint.ByteLength, checkpoint.Sha256);
            await VerifiedModelDownload.InstallAsync(client, url, target, file,
                bytes => progress?.Report(new BanknoteDownloadProgress(file.Name, bytes, file.ByteLength)), token)
                .ConfigureAwait(false);
        }
    }
}
