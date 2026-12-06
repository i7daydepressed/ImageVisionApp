using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ImageVisionApp.Services;

namespace ImageVisionApp.Views;

internal sealed class BanknotePhotoOutline : Control {
    private static readonly IPen BoxPen = new Pen(Brushes.DeepSkyBlue, 2);
    private BanknoteBox? box;
    private Size sourceSize;
    private PixelSize sourcePixels;

    public void ShowBox(BanknoteBox? next, Bitmap? photo = null) {
        box = next;
        sourceSize = photo?.Size ?? default;
        sourcePixels = photo?.PixelSize ?? default;
        InvalidateVisual();
    }

    // рамка использует тот же вписанный прямоугольник, что изображение под ней
    public override void Render(DrawingContext context) {
        base.Render(context);
        if (box is not { } detected || sourceSize.Width <= 0 || sourceSize.Height <= 0 ||
            Bounds.Width <= 0 || Bounds.Height <= 0) {
            return;
        }

        double scale = Math.Min(Bounds.Width / sourceSize.Width, Bounds.Height / sourceSize.Height);
        Size fitted = sourceSize * scale;
        Rect image = new((Bounds.Width - fitted.Width) / 2, (Bounds.Height - fitted.Height) / 2,
            fitted.Width, fitted.Height);
        double scaleX = image.Width / sourcePixels.Width;
        double scaleY = image.Height / sourcePixels.Height;
        Rect frame = new(image.X + detected.Left * scaleX, image.Y + detected.Top * scaleY,
            (detected.Right - detected.Left) * scaleX, (detected.Bottom - detected.Top) * scaleY);
        using (context.PushClip(image)) {
            context.DrawRectangle(null, BoxPen, frame);
        }
    }
}
