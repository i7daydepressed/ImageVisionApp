using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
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
            string directory = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.part");
            try {
                progress?.Report(new BanknoteDownloadProgress(checkpoint.DisplayName, 0, checkpoint.ByteLength));
                await DownloadAsync(url, temporary, checkpoint, progress, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, target, overwrite: true);
            }
            finally {
                TryDeleteTemporary(temporary);
            }
        }
    }

    // проверяем размер и SHA-256 при потоковой записи, прежде чем файл попадет в список
    private async Task DownloadAsync(Uri url, string temporary, BanknoteCheckpointInfo checkpoint,
        IProgress<BanknoteDownloadProgress>? progress, CancellationToken token) {
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != checkpoint.ByteLength) {
            throw WrongSize(checkpoint);
        }

        await using Stream source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        int downloaded = 0;
        int lastReported = 0;
        int count;
        while ((count = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0) {
            if (count > checkpoint.ByteLength - downloaded) {
                throw WrongSize(checkpoint);
            }
            sha.AppendData(buffer.AsSpan(0, count));
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            downloaded += count;

            if (downloaded - lastReported >= 512 * 1024 || downloaded == checkpoint.ByteLength) {
                progress?.Report(new BanknoteDownloadProgress(checkpoint.DisplayName, downloaded, checkpoint.ByteLength));
                lastReported = downloaded;
            }
        }

        if (downloaded != checkpoint.ByteLength) {
            throw WrongSize(checkpoint);
        }
        if (!string.Equals(Convert.ToHexStringLower(sha.GetHashAndReset()), checkpoint.Sha256, StringComparison.Ordinal)) {
            throw new InvalidDataException($"SHA-256 загруженного файла «{checkpoint.DisplayName}» не совпадает с каталогом.");
        }
    }

    private static InvalidDataException WrongSize(BanknoteCheckpointInfo checkpoint) =>
        new($"Размер загруженного файла «{checkpoint.DisplayName}» не совпадает с каталогом.");

    private static void TryDeleteTemporary(string path) {
        try {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            // временный файл не используется для распознавания и не перекрывает причину ошибки
        }
    }
}
