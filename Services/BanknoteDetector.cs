using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ImageVisionApp.Services;

internal readonly record struct BanknoteBox(int Left, int Top, int Right, int Bottom);

internal static class BanknoteDetector {
    // передаем уже ориентированный снимок без промежуточного файла и возвращаем границы в его пикселях
    public static BanknoteBox? Detect(byte[] orientedPng, int width, int height, BanknoteDinoPaths paths,
        CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(orientedPng);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(paths);
        cancellationToken.ThrowIfCancellationRequested();
        if (orientedPng.Length == 0) {
            throw new ArgumentException("Снимок для поиска купюры пуст.", nameof(orientedPng));
        }

        return DetectAsync(orientedPng, width, height, paths, cancellationToken).GetAwaiter().GetResult();
    }

    // передаем размеры отдельно, чтобы скрипт мог проверить вход и вернуть рамку в тех же координатах
    private static async Task<BanknoteBox?> DetectAsync(byte[] orientedPng, int width, int height, BanknoteDinoPaths paths,
        CancellationToken token) {
        if (!paths.HasLocalFiles) {
            throw new InvalidOperationException("Grounding DINO недоступен. Установите DINO в настройках.");
        }

        BanknoteDinoProcess.Result result = await RunScriptAsync(paths,
            ["--width", width.ToString(CultureInfo.InvariantCulture), "--height", height.ToString(CultureInfo.InvariantCulture)],
            token, orientedPng).ConfigureAwait(false);
        result.EnsureSuccess("Grounding DINO не завершил поиск купюры");
        return ReadBox(result.Output, width, height);
    }

    // проверочный режим делает проход модели без снимка пользователя и возвращает подтверждение
    internal static async Task CheckAsync(BanknoteDinoPaths paths, CancellationToken token) {
        BanknoteDinoProcess.Result result = await RunScriptAsync(paths, ["--check"], token).ConfigureAwait(false);
        result.EnsureSuccess("Проверка Grounding DINO не прошла");
        using JsonDocument response = JsonDocument.Parse(result.Output);
        if (response.RootElement.ValueKind != JsonValueKind.Object ||
            !response.RootElement.TryGetProperty("ok", out JsonElement ok) || ok.ValueKind != JsonValueKind.True) {
            throw new InvalidDataException("Grounding DINO не подтвердил проверку модели.");
        }
    }

    // для поиска, установки и проверки используем один скрипт и одну папку окружения
    internal static Task<BanknoteDinoProcess.Result> RunScriptAsync(BanknoteDinoPaths paths, string[] arguments,
        CancellationToken token, byte[]? input = null, IProgress<string>? progress = null) =>
        BanknoteDinoProcess.RunAsync(paths.PythonPath, paths.RuntimeDirectory,
            ["-I", "-B", "-X", "utf8", paths.ScriptPath, "--weights", paths.WeightsDirectory, .. arguments],
            token, input, progress);

    // считаем отсутствие рамки только по null, остальные ответы обязаны лежать внутри снимка
    private static BanknoteBox? ReadBox(string output, int width, int height) {
        try {
            using JsonDocument response = JsonDocument.Parse(output);
            JsonElement root = response.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("box", out JsonElement box)) {
                if (box.ValueKind == JsonValueKind.Null) {
                    return null;
                }
                if (box.ValueKind == JsonValueKind.Array && box.GetArrayLength() == 4 &&
                    box[0].TryGetInt32(out int left) && box[1].TryGetInt32(out int top) &&
                    box[2].TryGetInt32(out int right) && box[3].TryGetInt32(out int bottom) &&
                    0 <= left && left < right && right <= width && 0 <= top && top < bottom && bottom <= height) {
                    return new BanknoteBox(left, top, right, bottom);
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) {
            throw new InvalidDataException("Grounding DINO вернул некорректный ответ.", error);
        }

        throw new InvalidDataException("Grounding DINO вернул рамку вне размеров снимка или неполный ответ.");
    }
}
