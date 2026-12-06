using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal readonly record struct VerifiedModelFile(string Name, int ByteLength, string Sha256);

internal static class VerifiedModelDownload {
    // публикуем проверенный файл атомарно, не оставляя незавершенный файл на месте модели
    public static async Task InstallAsync(HttpClient client, Uri url, string target, VerifiedModelFile model,
        Action<int>? progress, CancellationToken token) {
        token.ThrowIfCancellationRequested();
        string directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.part");
        try {
            progress?.Invoke(0);
            await DownloadAsync(client, url, temporary, model, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
        }
        finally {
            TryDeleteTemporary(temporary);
        }
    }

    // сверяем размер и SHA-256 при потоковой записи до публикации файла
    private static async Task DownloadAsync(HttpClient client, Uri url, string temporary, VerifiedModelFile model,
        Action<int>? progress, CancellationToken token) {
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != model.ByteLength) {
            throw WrongSize(model);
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
            if (count > model.ByteLength - downloaded) {
                throw WrongSize(model);
            }
            sha.AppendData(buffer.AsSpan(0, count));
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            downloaded += count;

            if (downloaded - lastReported >= 512 * 1024 || downloaded == model.ByteLength) {
                progress?.Invoke(downloaded);
                lastReported = downloaded;
            }
        }

        if (downloaded != model.ByteLength) {
            throw WrongSize(model);
        }
        if (!string.Equals(Convert.ToHexStringLower(sha.GetHashAndReset()), model.Sha256, StringComparison.Ordinal)) {
            throw new InvalidDataException($"SHA-256 загруженного файла «{model.Name}» не совпадает с каталогом.");
        }
    }

    private static InvalidDataException WrongSize(VerifiedModelFile model) =>
        new($"Размер загруженного файла «{model.Name}» не совпадает с каталогом.");

    private static void TryDeleteTemporary(string path) {
        try {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            // временный файл не используется для распознавания и не перекрывает причину ошибки
        }
    }
}
