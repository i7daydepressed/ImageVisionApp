using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace ImageVisionApp.Services;

internal readonly record struct BanknoteClassScore(BanknoteClass Class, float Logit, double Probability) {
    public string Label => Class.Label;
}

internal sealed class BanknoteRecognitionService : IDisposable {
    private readonly object gate = new();
    private readonly Net network;
    private bool disposed;

    public BanknoteCheckpointInfo Checkpoint { get; }

    // возвращаем сведения об эталонном чекпоинте без чтения локальных весов
    public static BanknoteCheckpointInfo DescribeCheckpoint(BanknoteCheckpoint checkpoint) => BanknoteModelCatalog.GetCheckpoint(checkpoint);

    // открываем одно выбранное состояние ResNet-18 из переданного каталога
    public BanknoteRecognitionService(string modelDirectory, BanknoteCheckpoint checkpoint) {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        BanknoteCheckpointInfo info = DescribeCheckpoint(checkpoint);
        string fileName = info.FileName;
        byte[] model = ReadModel(Path.Combine(modelDirectory, fileName), info.ByteLength);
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

    // сверяем форму с порядком меток и выполняем один softmax со сдвигом на максимальный логит
    private BanknoteClassScore[] ReadScores(Mat output) {
        var classes = Checkpoint.Model.Classes;
        int count = classes.Count;
        if (output.Empty() || output.Dims != 2 || output.Rows != 1 || output.Cols != count ||
            output.Type() != MatType.CV_32FC1) {
            throw new InvalidDataException($"Модель купюр должна вернуть тензор float32 формы [1,{count}].");
        }

        float[] logits = new float[count];
        double max = double.NegativeInfinity;
        for (int i = 0; i < count; i++) {
            float logit = output.At<float>(0, i);
            if (!float.IsFinite(logit)) {
                throw new InvalidDataException("Модель купюр вернула неконечные логиты.");
            }
            logits[i] = logit;
            max = Math.Max(max, logit);
        }

        double[] weights = new double[count];
        double total = 0;
        for (int i = 0; i < count; i++) {
            weights[i] = Math.Exp(logits[i] - max);
            total += weights[i];
        }

        BanknoteClassScore[] scores = new BanknoteClassScore[count];
        for (int i = 0; i < count; i++) {
            scores[i] = new BanknoteClassScore(classes[i], logits[i], weights[i] / total);
        }
        return scores;
    }
}
