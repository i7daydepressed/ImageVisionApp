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

    // декодируем весь снимок, учитываем EXIF и готовим нормализованные плоскости RGB для модели
    public static float[] Prepare(byte[] encodedPhoto, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(encodedPhoto);
        cancellationToken.ThrowIfCancellationRequested();
        if (encodedPhoto.Length == 0) {
            throw new InvalidDataException("Фото купюры пустое.");
        }

        using MagickImage image = new(encodedPhoto);
        image.AutoOrient();
        image.ColorSpace = ColorSpace.sRGB;
        image.Depth = 8;
        // удаляем влияние прозрачности до ресайза, сохраняя скрытые значения RGB как в Pillow
        if (image.HasAlpha) {
            image.Alpha(AlphaOption.Off);
        }
        cancellationToken.ThrowIfCancellationRequested();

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
