using System;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SchoolPdf.Services;

/// <summary>打印时一页在纸张可打印区里的落点与缩放。</summary>
internal static class PrintPagePlacement
{
    public const int FitToPage = 0;
    public const int ActualSize = 1;

    public readonly record struct Placement(double Width, double Height, bool Rotated = false);

    public static Placement Place(double pageWidth, double pageHeight, double areaWidth, double areaHeight,
        int scaleMode, bool autoRotate)
    {
        if (!Valid(pageWidth, pageHeight))
            return new Placement(Math.Max(1, areaWidth), Math.Max(1, areaHeight));

        bool rotated = autoRotate && pageWidth != pageHeight
            && areaWidth != areaHeight
            && (pageWidth > pageHeight) != (areaWidth > areaHeight);
        if (rotated)
            (pageWidth, pageHeight) = (pageHeight, pageWidth);

        double fit = Math.Min(Math.Max(1, areaWidth) / pageWidth,
                              Math.Max(1, areaHeight) / pageHeight);
        double scale = scaleMode == ActualSize ? 1 : fit;
        return new Placement(pageWidth * scale, pageHeight * scale, rotated);
    }

    /// <summary>把位图逆时针转 270°（打印横向页时用），与 WPF 打印机的横向输出方向一致。</summary>
    public static BitmapSource Turn(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        BitmapSource page = source;
        if (!page.CheckAccess())
            source = page.Dispatcher.Invoke(() => Frozen(page));
        else if (!page.IsFrozen)
            source = Frozen(page);

        var turned = new TransformedBitmap(source, new RotateTransform(270));
        turned.Freeze();
        return turned;
    }

    private static BitmapSource Frozen(BitmapSource page)
    {
        if (page.CanFreeze)
        {
            BitmapSource copy = page.Clone();
            copy.Freeze();
            return copy;
        }
        var pixels = new WriteableBitmap(page);
        pixels.Freeze();
        return pixels;
    }

    private static bool Valid(double width, double height) =>
        double.IsFinite(width) && double.IsFinite(height) && width > 0 && height > 0;
}
