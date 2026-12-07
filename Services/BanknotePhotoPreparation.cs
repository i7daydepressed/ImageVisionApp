using System;
using System.IO;
using System.Threading;
using ImageMagick;

namespace ImageVisionApp.Services;

internal static class BanknotePhotoPreparation {
    public const int ImageSize = 224;
    public const int TensorLength = 3 * ImageSize * ImageSize;

    private static ReadOnlySpan<byte> PadColor => [124, 116, 104];
    private static ReadOnlySpan<float> Mean => [0.485f, 0.456f, 0.406f];
    private static ReadOnlySpan<float> StandardDeviation => [0.229f, 0.224f, 0.225f];

    public static float[] Prepare(byte[] encodedPhoto, CancellationToken cancellationToken = default) {
        using MagickImage image = DecodePhoto(encodedPhoto, cancellationToken);
        return PrepareTensor(image, cancellationToken);
    }

    // распознаем рамку до уменьшения и используем тот же снимок для обрезки или полного кадра
    public static (float[] Tensor, BanknoteBox? Box) PrepareWithSearch(byte[] encodedPhoto, BanknoteDinoPaths paths,
        CancellationToken cancellationToken) {
        using MagickImage image = DecodePhoto(encodedPhoto, cancellationToken);
        BanknoteBox? box = FindAndCrop(image, paths, cancellationToken);
        return (PrepareTensor(image, cancellationToken), box);
    }

    // ищем рамку один раз и готовим четыре входа только при успешной вырезке
    public static (float[][] Tensors, BanknoteBox? Box) PrepareRotationsWithSearch(byte[] encodedPhoto,
        BanknoteDinoPaths paths, CancellationToken cancellationToken) {
        using MagickImage image = DecodePhoto(encodedPhoto, cancellationToken);
        BanknoteBox? box = FindAndCrop(image, paths, cancellationToken);
        return (box.HasValue ? PrepareQuarterTurns(image, cancellationToken) : [PrepareTensor(image, cancellationToken)], box);
    }

    // обрезаем исходный ориентированный снимок с запасом и сохраняем рамку для предпросмотра
    private static BanknoteBox? FindAndCrop(MagickImage image, BanknoteDinoPaths paths,
        CancellationToken cancellationToken) {
        int width = checked((int)image.Width);
        int height = checked((int)image.Height);
        BanknoteBox? found = BanknoteDetector.Detect(image.ToByteArray(MagickFormat.Png24), width, height,
            paths, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (found is { } box) {
            const double margin = 0.07;
            int padX = (int)Math.Round((box.Right - box.Left) * margin);
            int padY = (int)Math.Round((box.Bottom - box.Top) * margin);
            int left = Math.Max(0, box.Left - padX);
            int top = Math.Max(0, box.Top - padY);
            int right = (int)Math.Min(width, (long)box.Right + padX);
            int bottom = (int)Math.Min(height, (long)box.Bottom + padY);
            image.ResetPage();
            image.Crop(new MagickGeometry(left, top, (uint)(right - left), (uint)(bottom - top)));
            image.ResetPage();
        }
        return found;
    }

    // каждый поворот берет копию вырезки до уменьшения и заполнения полей
    private static float[][] PrepareQuarterTurns(MagickImage image, CancellationToken cancellationToken) {
        float[][] tensors = new float[4][];
        for (int turn = 0; turn < tensors.Length; turn++) {
            cancellationToken.ThrowIfCancellationRequested();
            using MagickImage rotated = new(image);
            if (turn != 0) {
                rotated.Rotate(turn * 90);
                rotated.ResetPage();
            }
            tensors[turn] = PrepareTensor(rotated, cancellationToken);
        }
        return tensors;
    }

    private static MagickImage DecodePhoto(byte[] encodedPhoto, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(encodedPhoto);
        cancellationToken.ThrowIfCancellationRequested();
        if (encodedPhoto.Length == 0) {
            throw new InvalidDataException("Фото купюры пустое.");
        }

        MagickImage image = new(encodedPhoto);
        try {
            image.AutoOrient();
            image.ColorSpace = ColorSpace.sRGB;
            image.Depth = 8;
            // удаляем влияние прозрачности до ресайза, сохраняя скрытые значения RGB как в Pillow
            if (image.HasAlpha) {
                image.Alpha(AlphaOption.Off);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return image;
        }
        catch {
            image.Dispose();
            throw;
        }
    }

    private static float[] PrepareTensor(MagickImage image, CancellationToken cancellationToken) {
        double scale = (double)ImageSize / Math.Max(image.Width, image.Height);
        int width = Math.Max(1, (int)Math.Floor(image.Width * scale + 0.5));
        int height = Math.Max(1, (int)Math.Floor(image.Height * scale + 0.5));
        // Triangle расширяет область фильтрации при уменьшении снимка
        image.Resize(new MagickGeometry((uint)width, (uint)height) { IgnoreAspectRatio = true }, FilterType.Triangle);
        cancellationToken.ThrowIfCancellationRequested();

        using IPixelCollection<byte> pixels = image.GetPixels();
        byte[]? rgb = pixels.ToByteArray(PixelMapping.RGB);
        if (rgb is null || rgb.Length != width * height * 3) {
            throw new InvalidDataException("Не удалось получить полный RGB-растр купюры.");
        }

        const int planeSize = ImageSize * ImageSize;
        int padLeft = (ImageSize - width) / 2;
        int padTop = (ImageSize - height) / 2;
        float[] tensor = new float[TensorLength];
        // заполняем поля холста и кладем строки снимка в отдельную плоскость каждого канала
        for (int channel = 0; channel < 3; channel++) {
            float mean = Mean[channel];
            float deviation = StandardDeviation[channel];
            Span<float> plane = tensor.AsSpan(channel * planeSize, planeSize);
            plane.Fill((PadColor[channel] / 255f - mean) / deviation);
            for (int y = 0; y < height; y++) {
                cancellationToken.ThrowIfCancellationRequested();
                int source = y * width * 3 + channel;
                int destination = (y + padTop) * ImageSize + padLeft;
                for (int x = 0; x < width; x++) {
                    plane[destination + x] = (rgb[source + x * 3] / 255f - mean) / deviation;
                }
            }
        }
        return tensor;
    }
}
