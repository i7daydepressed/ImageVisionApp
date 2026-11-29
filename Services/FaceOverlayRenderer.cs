using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;

namespace ImageVisionApp.Services;

internal enum FaceFrameColorMode { Common, KnownAndUnknown }

internal sealed record FaceAppearanceSnapshot(bool RecognitionEnabled, bool RecognitionWithProfiles, bool HighlightEnabled,
    bool HighlightUsesProfileColors, Color HighlightColor, ImmutableDictionary<Guid, Color> HighlightedProfiles,
    bool ShowProfileNames, bool ShowUnknownLabels, FaceFrameColorMode ColorMode, Color CommonColor, Color KnownColor,
    Color UnknownColor) {
    public bool KeepsDetectionOnProfileError => RecognitionEnabled && !RecognitionWithProfiles;

    // у выбранной рамки приоритет подсветки, остальные видны только при обычной обработке
    public Color? FrameColor(RecognizedFace face, FaceVideoResult result) {
        if (HighlightEnabled && face.Match.Profile is { } match && HighlightedProfiles.TryGetValue(match.Id, out Color highlight)) {
            return HighlightUsesProfileColors ? highlight : HighlightColor;
        }
        if (!RecognitionEnabled || RecognitionWithProfiles && !result.ShowLabels) {
            return null;
        }
        if (!RecognitionWithProfiles || ColorMode == FaceFrameColorMode.Common) {
            return CommonColor;
        }
        return face.Match.Profile is null ? UnknownColor : KnownColor;
    }

    // скрытая подпись не попадает ни на кадр, ни в его доступное имя
    public string? Label(RecognizedFace face, FaceVideoResult result) {
        if (!RecognitionEnabled || !RecognitionWithProfiles || !result.ShowLabels || result.EmptyCatalogue) {
            return null;
        }
        if (face.Match.Profile is { } profile) {
            return ShowProfileNames ? profile.Name : null;
        }
        return ShowUnknownLabels ? "Неизвестное лицо" : null;
    }
}

internal static class FaceOverlayRenderer {
    // исходные координаты и размер текста масштабируем вместе с подложкой
    public static void Draw(DrawingContext context, Rect destination, PixelSize detectedSize,
        FaceVideoResult result, FaceAppearanceSnapshot appearance, CancellationToken token = default) {
        if (result.Faces.Count == 0 || destination.Width <= 0 || destination.Height <= 0) {
            return;
        }
        Rect image = new(0, 0, detectedSize.Width, detectedSize.Height);
        double unit = Math.Max(0.25, Math.Min(image.Width, image.Height) / 480);
        Matrix transform = Matrix.CreateScale(destination.Width / image.Width, destination.Height / image.Height) *
            Matrix.CreateTranslation(destination.X, destination.Y);
        using (context.PushClip(destination))
        using (context.PushTransform(transform)) {
            Dictionary<Color, ImmutablePen> pens = [];
            foreach (RecognizedFace face in result.Faces) {
                token.ThrowIfCancellationRequested();
                if (appearance.FrameColor(face, result) is { } color) {
                    context.DrawRectangle(null, Pen(color), ToRect(face));
                }
            }
            if (!appearance.RecognitionEnabled || !appearance.RecognitionWithProfiles || !result.ShowLabels ||
                result.EmptyCatalogue || !appearance.ShowProfileNames && !appearance.ShowUnknownLabels) {
                return;
            }
            List<Rect> plaques = new(result.Faces.Count);
            foreach (RecognizedFace face in result.Faces) {
                token.ThrowIfCancellationRequested();
                if (appearance.Label(face, result) is not { } name || appearance.FrameColor(face, result) is not { } color) {
                    continue;
                }
                FormattedText label = new(name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    Typeface.Default, 14 * unit, PlaqueText(color));
                Rect plaque = PlaceLabel(image, ToRect(face), new Size(label.Width + 8 * unit, label.Height + 4 * unit),
                    plaques, 2 * unit);
                plaques.Add(plaque);
                context.FillRectangle(Pen(color).Brush!, plaque);
                context.DrawText(label, new Point(plaque.X + 4 * unit, plaque.Y + 2 * unit));
            }

            // обе фигуры кадра используют одну неизменяемую кисть цвета
            ImmutablePen Pen(Color color) {
                if (!pens.TryGetValue(color, out ImmutablePen? pen)) {
                    pens.Add(color, pen = new ImmutablePen(new ImmutableSolidColorBrush(color), 2 * unit));
                }
                return pen;
            }
        }
    }

    // кодируем готовый слой на оригинале без области окна или подложки вокруг изображения
    public static byte[] CapturePng(Bitmap original, FaceVideoResult? result, FaceAppearanceSnapshot appearance) {
        using MemoryStream stream = new();
        if (result is { Faces.Count: > 0 }) {
            using RenderTargetBitmap raster = Compose(original, original.PixelSize, result, appearance, default);
            raster.Save(stream, new PngBitmapEncoderOptions());
        }
        else {
            original.Save(stream, new PngBitmapEncoderOptions());
        }
        return stream.ToArray();
    }

    // записываем полный оригинал с перенесенными из модельного размера рамками, по одному кадру
    public static VideoEditorFrame ComposeVideo(VideoEditorFrame original, PixelSize detectedSize, FaceVideoResult result,
        FaceAppearanceSnapshot appearance, CancellationToken token) {
        if (result.Faces.Count == 0) {
            return original.Copy();
        }
        using WriteableBitmap bitmap = new(original.Size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (ILockedFramebuffer target = bitmap.Lock()) {
            original.CopyTo(target);
        }
        using RenderTargetBitmap raster = Compose(bitmap, detectedSize, result, appearance, token);
        token.ThrowIfCancellationRequested();
        return VideoEditorFrame.Capture(raster);
    }

    // рендерим на CPU bitmap, которому не нужны контролы и очередь диспетчера
    private static RenderTargetBitmap Compose(Bitmap original, PixelSize detectedSize, FaceVideoResult result,
        FaceAppearanceSnapshot appearance, CancellationToken token) {
        PixelSize size = original.PixelSize;
        RenderTargetBitmap raster = new(size, new Vector(96, 96));
        try {
            using DrawingContext context = raster.CreateDrawingContext();
            Rect destination = new(0, 0, size.Width, size.Height);
            context.DrawImage(original, new Rect(original.Size), destination);
            Draw(context, destination, detectedSize, result, appearance, token);
            return raster;
        }
        catch {
            raster.Dispose();
            throw;
        }
    }

    // преобразуем границы лица без округления до масштабирования всего изображения
    private static Rect ToRect(RecognizedFace face) =>
        new(face.Bounds.Left, face.Bounds.Top, face.Bounds.Right - face.Bounds.Left, face.Bounds.Bottom - face.Bounds.Top);

    // ставим подпись над лицом, при пересечении ищем свободное место по вертикали
    private static Rect PlaceLabel(Rect content, Rect face, Size size, IReadOnlyList<Rect> plaques, double gap) {
        double width = Math.Min(size.Width, content.Width);
        double height = Math.Min(size.Height, content.Height);
        double left = Math.Clamp(face.Left, content.Left, Math.Max(content.Left, content.Right - width));
        double top = Math.Clamp(face.Top - height, content.Top, Math.Max(content.Top, content.Bottom - height));
        Rect preferred = new(left, top, width, height);
        Rect? placed = ShiftLabel(content, preferred, plaques, gap, upward: true) ??
            ShiftLabel(content, preferred, plaques, gap, upward: false);
        if (placed is { } free) {
            return free;
        }
        double rightmost = Math.Max(content.Left, content.Right - width);
        double opposite = left - content.Left < rightmost - left ? rightmost : content.Left;
        Rect fallback = new(opposite, top, width, height);
        return ShiftLabel(content, fallback, plaques, gap, upward: true) ??
            ShiftLabel(content, fallback, plaques, gap, upward: false) ?? preferred;
    }

    // перескакиваем за каждый мешающий прямоугольник до границы кадра
    private static Rect? ShiftLabel(Rect content, Rect candidate, IReadOnlyList<Rect> plaques, double gap, bool upward) {
        double lastTop = Math.Max(content.Top, content.Bottom - candidate.Height);
        while (candidate.Top >= content.Top && candidate.Top <= lastTop) {
            bool shifted = false;
            foreach (Rect used in plaques) {
                if (candidate.Intersects(used)) {
                    double top = upward ? used.Top - candidate.Height - gap : used.Bottom + gap;
                    candidate = new Rect(candidate.X, top, candidate.Width, candidate.Height);
                    shifted = true;
                    break;
                }
            }
            if (!shifted) {
                return candidate;
            }
        }
        return null;
    }

    // выбираем более контрастный текст по относительной яркости фона плашки
    private static IBrush PlaqueText(Color color) {
        double luminance = 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        return luminance >= 0.179 ? Brushes.Black : Brushes.White;

        // переводим восьмибитный канал sRGB в линейную яркость
        static double Linear(byte channel) {
            double value = channel / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
    }
}
