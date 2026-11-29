using System;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ImageVisionApp.Models;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed class FaceRecognitionPreview : Control {
    private Bitmap? bitmap;
    private bool ownsBitmap;
    private FaceVideoResult? result;
    public FaceRecognitionAppearance Appearance { get; } = new();
    public FaceVideoResult? CurrentResult => result;
    public Bitmap? CurrentBitmap => bitmap;

    // заменяем пиксели и подписи вместе, сохраняя bitmap только текущего фото или кадра
    public void ShowImage(FaceImage image, FaceVideoResult? recognized = null) => Show(CreateBitmap(image), recognized, owns: true);

    // фото или подготовленный кадр уже принадлежат источнику, который держит их до смены результата
    public void ShowBitmap(Bitmap? original, FaceVideoResult? recognized = null) => Show(original, recognized, owns: false);

    // публикуем изображение, подписи и доступное имя в одном вызове
    private void Show(Bitmap? next, FaceVideoResult? recognized, bool owns) {
        Bitmap? previous = ownsBitmap ? bitmap : null;
        bitmap = next;
        ownsBitmap = owns;
        result = recognized;
        RefreshAppearance();
        previous?.Dispose();
    }

    // перерисовываем готовые рамки и обновляем доступное имя с учетом видимых подписей
    public void RefreshAppearance() {
        string name = "Кадр распознавания";
        if (result is { Faces.Count: > 0 } recognized) {
            FaceAppearanceSnapshot appearance = Appearance.Capture();
            string labels = string.Join(", ", recognized.Faces.Select(face => appearance.Label(face, recognized)).OfType<string>());
            int visible = recognized.Faces.Count(face => appearance.FrameColor(face, recognized) is not null);
            if (visible > 0) {
                name += labels.Length > 0 ? $". {labels}" : $". Найдено лиц: {visible}";
            }
        }
        AutomationProperties.SetName(this, name);
        InvalidateVisual();
    }

    // рисуем рамки поверх того же вписанного прямоугольника, в котором видны пиксели
    public override void Render(DrawingContext context) {
        base.Render(context);
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (bitmap is null || Bounds.Width <= 0 || Bounds.Height <= 0) {
            return;
        }

        PixelSize size = bitmap.PixelSize;
        Rect content = FaceImportPreview.Fit(Bounds.Size, size.Width, size.Height);
        context.DrawImage(bitmap, new Rect(bitmap.Size), content);
        if (result is not null) {
            FaceOverlayRenderer.Draw(context, content, size, result, Appearance.Capture());
        }
    }

    // передаем исходный BGR8 в непрозрачный bitmap без промежуточного кодирования
    internal static WriteableBitmap CreateBitmap(FaceImage frame) {
        WriteableBitmap result = new(new PixelSize(frame.Width, frame.Height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Opaque);
        try {
            using ILockedFramebuffer target = result.Lock();
            ReadOnlySpan<byte> pixels = frame.Bgr8;
            byte[] row = new byte[checked(frame.Width * 4)];
            int input = 0;
            for (int y = 0; y < frame.Height; y++) {
                for (int x = 0; x < row.Length; x += 4, input += 3) {
                    row[x] = pixels[input];
                    row[x + 1] = pixels[input + 1];
                    row[x + 2] = pixels[input + 2];
                    row[x + 3] = 255;
                }
                Marshal.Copy(row, 0, target.Address + y * target.RowBytes, row.Length);
            }
            return result;
        }
        catch {
            result.Dispose();
            throw;
        }
    }
}
