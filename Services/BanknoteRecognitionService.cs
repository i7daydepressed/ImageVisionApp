using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace ImageVisionApp.Services;

internal readonly record struct BanknoteClassScore(BanknoteClass Class, float Logit, double Probability) {
    public string Label => Class.Label;
}

internal readonly record struct BanknoteDesignScore(string Label, float Logit, double Probability);

internal sealed record BanknoteRecognitionResult(BanknoteClassScore[] ClassScores, BanknoteClass TopClass,
    BanknoteDesignScore[] DesignScores);

internal sealed class BanknoteRecognitionService : IDisposable {
    private readonly object gate = new();
    private readonly Net network;
    private bool disposed;

    public BanknoteCheckpointInfo Checkpoint { get; }

    // используем запись, выбранную в момент запуска, чтобы метки соответствовали проверенным весам
    public BanknoteRecognitionService(string modelDirectory, BanknoteCheckpointInfo info) {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        string fileName = info.RelativePath;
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

    // возвращаем только оценки пар для прежних вызовов из исходного фото
    public BanknoteClassScore[] RecognizePhoto(byte[] encodedPhoto, CancellationToken cancellationToken = default) =>
        RecognizePhotoWithDesign(encodedPhoto, cancellationToken).ClassScores;

    // возвращаем только оценки пар для прежних вызовов с готовым тензором
    public BanknoteClassScore[] RecognizeTensor(ReadOnlySpan<float> input, CancellationToken cancellationToken = default) =>
        RecognizeTensorWithDesign(input, cancellationToken).ClassScores;

    // готовим один вход из фото для распознавания пары и доступных ей вариантов дизайна
    public BanknoteRecognitionResult RecognizePhotoWithDesign(byte[] encodedPhoto,
        CancellationToken cancellationToken = default) =>
        RecognizeTensorWithDesign(BanknotePhotoPreparation.Prepare(encodedPhoto, cancellationToken), cancellationToken);

    // выполняем один проход DNN, запрашивая выход дизайна только у модели с таким выходом
    public BanknoteRecognitionResult RecognizeTensorWithDesign(ReadOnlySpan<float> input,
        CancellationToken cancellationToken = default) {
        lock (gate) {
            var (logits, designLogits) = Forward(input, includeDesign: true, cancellationToken);
            return BuildResult(logits, Softmax(logits), designLogits);
        }
    }

    // усредняем вероятности пар по четырем поворотам, дизайн берем у итоговой пары с исходного поворота
    public BanknoteRecognitionResult RecognizeRotationsWithDesign(IReadOnlyList<float[]> inputs,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count is not (1 or 4)) {
            throw new ArgumentException("Ожидается исходный тензор или четыре тензора с разными ориентациями.", nameof(inputs));
        }
        if (inputs.Count == 1 || !Checkpoint.RotationEnsemble) {
            return RecognizeTensorWithDesign(inputs[0], cancellationToken);
        }

        lock (gate) {
            var (originalLogits, designLogits) = Forward(inputs[0], includeDesign: true, cancellationToken);
            double[] averages = Softmax(originalLogits);
            for (int i = 1; i < inputs.Count; i++) {
                var (logits, _) = Forward(inputs[i], includeDesign: false, cancellationToken);
                double[] probabilities = Softmax(logits);
                for (int j = 0; j < averages.Length; j++) {
                    averages[j] += probabilities[j];
                }
            }
            for (int j = 0; j < averages.Length; j++) {
                averages[j] /= inputs.Count;
            }
            // в оценках остаются исходные логиты, а итоговая пара определяется по средним вероятностям
            return BuildResult(originalLogits, averages, designLogits);
        }
    }

    // под блокировкой запускаем сеть и копируем проверенные выходы до освобождения Mat
    private (float[] Logits, float[]? DesignLogits) Forward(ReadOnlySpan<float> input, bool includeDesign,
        CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        if (input.Length != BanknotePhotoPreparation.TensorLength) {
            throw new ArgumentException("Тензор купюр должен иметь форму [1,3,224,224].", nameof(input));
        }
        foreach (float value in input) {
            if (!float.IsFinite(value)) {
                throw new ArgumentException("Тензор купюр содержит неконечные значения.", nameof(input));
            }
        }

        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        const int size = BanknotePhotoPreparation.ImageSize;
        int classCount = Checkpoint.Model.Classes.Count;
        using Mat blob = Mat.FromPixelData([1, 3, size, size], MatType.CV_32FC1, input.ToArray());
        network.SetInput(blob, "image");
        if (includeDesign && Checkpoint.Model.DesignGroups is { Count: > 0 } groups) {
            using Mat classes = new();
            using Mat designs = new();
            network.Forward(new[] { classes, designs }, new[] { "logits", "design_logits" });
            cancellationToken.ThrowIfCancellationRequested();
            return (ReadLogits(classes, classCount, "logits"), ReadLogits(designs, groups.Count * 2, "design_logits"));
        }
        using Mat output = network.Forward("logits");
        cancellationToken.ThrowIfCancellationRequested();
        return (ReadLogits(output, classCount, "logits"), null);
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

    // выбираем пару по готовым вероятностям и читаем только соответствующую группу дизайна
    private BanknoteRecognitionResult BuildResult(float[] logits, double[] probabilities, float[]? designLogits) {
        var classes = Checkpoint.Model.Classes;
        BanknoteClassScore[] scores = new BanknoteClassScore[classes.Count];
        for (int i = 0; i < scores.Length; i++) {
            scores[i] = new BanknoteClassScore(classes[i], logits[i], probabilities[i]);
        }
        BanknoteClass top = scores.MaxBy(score => score.Probability).Class;
        BanknoteDesignScore[] designs = designLogits is not null && Checkpoint.Model.DesignGroups is { } groups
            ? ReadDesignScores(designLogits, groups, top.Label)
            : [];
        return new BanknoteRecognitionResult(scores, top, designs);
    }

    // нормируем только два логита группы выбранной пары, не смешивая ее с другими группами
    private static BanknoteDesignScore[] ReadDesignScores(float[] logits, IReadOnlyList<BanknoteDesignGroup> groups,
        string pairLabel) {
        for (int i = 0; i < groups.Count; i++) {
            BanknoteDesignGroup group = groups[i];
            if (group.PairLabel == pairLabel) {
                ReadOnlySpan<float> pair = logits.AsSpan(i * 2, 2);
                double[] probabilities = Softmax(pair);
                return [
                    new BanknoteDesignScore(group.First, pair[0], probabilities[0]),
                    new BanknoteDesignScore(group.Second, pair[1], probabilities[1])
                ];
            }
        }
        return [];
    }

    // сверяем форму и конечность значений перед привязкой к меткам
    private static float[] ReadLogits(Mat output, int count, string name) {
        if (output.Empty() || output.Dims != 2 || output.Rows != 1 || output.Cols != count ||
            output.Type() != MatType.CV_32FC1) {
            throw new InvalidDataException($"Выход {name} должен быть тензором float32 формы [1,{count}].");
        }

        float[] logits = new float[count];
        for (int i = 0; i < count; i++) {
            float logit = output.At<float>(0, i);
            if (!float.IsFinite(logit)) {
                throw new InvalidDataException($"Выход {name} содержит неконечные логиты.");
            }
            logits[i] = logit;
        }
        return logits;
    }

    // вычитаем максимум, чтобы относительные веса не переполнялись при вычислении экспоненты
    private static double[] Softmax(ReadOnlySpan<float> logits) {
        double max = double.NegativeInfinity;
        foreach (float logit in logits) {
            max = Math.Max(max, logit);
        }

        double[] probabilities = new double[logits.Length];
        double total = 0;
        for (int i = 0; i < logits.Length; i++) {
            probabilities[i] = Math.Exp(logits[i] - max);
            total += probabilities[i];
        }
        for (int i = 0; i < probabilities.Length; i++) {
            probabilities[i] /= total;
        }
        return probabilities;
    }
}
