using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace ImageVisionApp.Services;

internal enum BanknoteCheckpoint { Head, Finetuned }

internal sealed record BanknoteCheckpointInfo(
    BanknoteCheckpoint Id, string ModelName, string Stage, int Epoch, DateTimeOffset ExportedAt, string Sha256,
    double PilotValidationBalancedAccuracy) {
    public string FileName {
        get {
            string timestamp = ExportedAt.ToString("yyyy-MM-dd_HH-mm", CultureInfo.InvariantCulture);
            return $"{timestamp}_{Stage}_epoch-{Epoch}.onnx";
        }
    }
}

internal readonly record struct BanknoteClassScore(string Label, float Logit, double Probability);

internal sealed class BanknoteRecognitionService : IDisposable {
    private const string ModelName = "ResNet-18";
    private readonly object gate = new();
    private readonly Net network;
    private bool disposed;

    public BanknoteCheckpointInfo Checkpoint { get; }

    // возвращаем сведения об эталонном чекпоинте без чтения локальных весов
    public static BanknoteCheckpointInfo DescribeCheckpoint(BanknoteCheckpoint checkpoint) => GetSpecification(checkpoint).Info;

    // открываем одно выбранное состояние ResNet-18 из переданного каталога
    public BanknoteRecognitionService(string modelDirectory, BanknoteCheckpoint checkpoint) {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        var (info, length) = GetSpecification(checkpoint);
        string fileName = info.FileName;
        byte[] model = ReadModel(Path.Combine(modelDirectory, fileName), length);
        string hash = Convert.ToHexStringLower(SHA256.HashData(model));
        if (!string.Equals(hash, info.Sha256, StringComparison.Ordinal)) {
            throw new InvalidDataException($"SHA-256 файла {fileName} не совпадает с проверенным чекпоинтом.");
        }

        Net? loaded = null;
        try {
            // передаем те же байты, по которым рассчитали хеш
            loaded = Net.ReadNetFromONNX(model.AsSpan());
            if (loaded is null || loaded.Empty()) {
                throw new InvalidDataException("OpenCV вернул пустую модель.");
            }
            loaded.SetPreferableBackend(Backend.OPENCV);
            loaded.SetPreferableTarget(Target.CPU);
            network = loaded;
        }
        catch (Exception error) {
            loaded?.Dispose();
            throw new InvalidOperationException($"Не удалось загрузить чекпоинт {fileName} на CPU.", error);
        }

        Checkpoint = info with { Sha256 = hash };
    }

    // готовим вход модели из исходных байтов снимка тем же способом, что и для отдельной проверки
    public BanknoteClassScore[] RecognizePhoto(byte[] encodedPhoto, CancellationToken cancellationToken = default) =>
        RecognizeTensor(BanknotePhotoPreparation.Prepare(encodedPhoto, cancellationToken), cancellationToken);

    // передаем float32 NCHW в DNN и возвращаем оценки в порядке выходов пилота
    public BanknoteClassScore[] RecognizeTensor(ReadOnlySpan<float> input, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        if (input.Length != BanknotePhotoPreparation.TensorLength) {
            throw new ArgumentException("Тензор купюр должен иметь форму [1,3,224,224].", nameof(input));
        }
        foreach (float value in input) {
            if (!float.IsFinite(value)) {
                throw new ArgumentException("Тензор купюр содержит неконечные значения.", nameof(input));
            }
        }

        lock (gate) {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            const int size = BanknotePhotoPreparation.ImageSize;
            using Mat blob = Mat.FromPixelData([1, 3, size, size], MatType.CV_32FC1, input.ToArray());
            network.SetInput(blob, "image");
            using Mat output = network.Forward("logits");
            cancellationToken.ThrowIfCancellationRequested();
            return ReadScores(output);
        }
    }

    // освобождаем сеть после окончания текущего обращения к DNN
    public void Dispose() {
        lock (gate) {
            if (disposed) {
                return;
            }
            disposed = true;
            network.Dispose();
        }
    }

    // берем параметры файлов и валидации из двух проверенных состояний пилота
    private static (BanknoteCheckpointInfo Info, int Length) GetSpecification(BanknoteCheckpoint checkpoint) =>
        checkpoint switch {
            BanknoteCheckpoint.Head => (new BanknoteCheckpointInfo(checkpoint, ModelName, "head", 15,
                new DateTimeOffset(2026, 12, 5, 20, 21, 51, TimeSpan.FromHours(4)),
                "1ecdf0d23e40635b2b375c0e91cf49872ab5ba7f274f46192e99a448615ffbab", 0.9375), 44_700_750),
            BanknoteCheckpoint.Finetuned => (new BanknoteCheckpointInfo(checkpoint, ModelName, "finetuned", 7,
                new DateTimeOffset(2026, 12, 5, 20, 21, 52, TimeSpan.FromHours(4)),
                "fe2afc2faf8b724cfb3ede14fca1575246ed3ec3987ea7ac868f410fe14343a9", 1.0), 44_700_755),
            _ => throw new ArgumentOutOfRangeException(nameof(checkpoint))
        };

    // считываем один снимок файла проверенного размера перед вычислением его хеша
    private static byte[] ReadModel(string path, int length) {
        using FileStream stream = File.OpenRead(path);
        if (stream.Length != length) {
            throw new InvalidDataException($"Размер файла {Path.GetFileName(path)} не совпадает с проверенным чекпоинтом.");
        }
        byte[] model = new byte[length];
        stream.ReadExactly(model);
        if (stream.ReadByte() != -1) {
            throw new InvalidDataException($"Размер файла {Path.GetFileName(path)} изменился при чтении.");
        }
        return model;
    }

    // проверяем выход и один раз вычисляем softmax со сдвигом на максимальный логит
    private static BanknoteClassScore[] ReadScores(Mat output) {
        if (output.Empty() || output.Dims != 2 || output.Rows != 1 || output.Cols != 2 ||
            output.Type() != MatType.CV_32FC1) {
            throw new InvalidDataException("Модель купюр должна вернуть тензор float32 формы [1,2].");
        }
        float fifty = output.At<float>(0, 0);
        float hundred = output.At<float>(0, 1);
        if (!float.IsFinite(fifty) || !float.IsFinite(hundred)) {
            throw new InvalidDataException("Модель купюр вернула неконечные логиты.");
        }

        double max = Math.Max((double)fifty, hundred);
        double fiftyWeight = Math.Exp(fifty - max);
        double hundredWeight = Math.Exp(hundred - max);
        double total = fiftyWeight + hundredWeight;
        return [
            new BanknoteClassScore("RUB_0050", fifty, fiftyWeight / total),
            new BanknoteClassScore("RUB_0100", hundred, hundredWeight / total)
        ];
    }
}
