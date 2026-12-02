using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SchoolPdf.Models;

namespace SchoolPdf.Services;

/// <summary>打印/预览用的页面栅格：原始 PDF 位图 + 矢量化墨迹叠层。
/// 墨迹按页面内容坐标系缩放后矢量绘制，不经过屏幕截图，打印出来不会糊。</summary>
internal static class PrintPageRenderer
{
    public const double PreviewDpi = 110;
    public const double StandardPrintDpi = 200;
    public const double HighPrintDpi = 300;

    private const long MaxPixels = 40_000_000;   // 单页最多约 40MP，防止 A0 图纸把内存打爆
    private const int MaxDimension = 6_000;

    /// <summary>按指定 DPI 渲染一页；applyPageRotation 为 true 时套用页面显示旋转角。</summary>
    public static BitmapSource Render(PdfRenderService pdf, PageModel page, double dpi, bool applyPageRotation,
        bool grayscale = false)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        ArgumentNullException.ThrowIfNull(page);

        var (wPt, hPt) = pdf.GetPageSizePoints(page.PageIndex);
        var (pxW, pxH) = PixelBox(wPt, hPt, dpi);
        byte[]? raw = pdf.RenderPagePixels(page.PageIndex, pxW, pxH)
            ?? throw new InvalidOperationException($"第 {page.PageIndex + 1} 页渲染失败，无法打印。");

        var baseBitmap = BitmapSource.Create(pxW, pxH, dpi, dpi,
            PixelFormats.Bgra32, null, raw, pxW * 4);
        baseBitmap.Freeze();

        BitmapSource pageBitmap = baseBitmap;
        if (page.Strokes.Count > 0 && page.ContentWidth > 0 && page.ContentHeight > 0)
        {
            double sx = pxW / (double)page.ContentWidth;
            double sy = pxH / (double)page.ContentHeight;
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawImage(baseBitmap, new Rect(0, 0, pxW, pxH));
                dc.PushTransform(new ScaleTransform(sx, sy));
                foreach (System.Windows.Ink.Stroke stroke in page.Strokes)
                    stroke.Draw(dc);
                dc.Pop();
            }

            var composed = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
            composed.Render(visual);
            composed.Freeze();
            pageBitmap = composed;
        }

        if (applyPageRotation && page.Rotation is 90 or 180 or 270)
        {
            var rotated = new TransformedBitmap(pageBitmap, new RotateTransform(page.Rotation));
            rotated.Freeze();
            pageBitmap = rotated;
        }
        if (grayscale && pageBitmap.Format != PixelFormats.Gray8)
        {
            var gray = new FormatConvertedBitmap(pageBitmap, PixelFormats.Gray8, null, 0);
            gray.Freeze();
            pageBitmap = gray;
        }
        return pageBitmap;
    }

    /// <summary>按 PDF 原生 pt 尺寸和 DPI 算像素框，带单页像素/边长上限。</summary>
    public static (int Width, int Height) PixelBox(double widthPoints, double heightPoints, double dpi)
    {
        double pxPerPt = Math.Max(1, dpi) / 72.0;
        double w = Math.Max(1, widthPoints * pxPerPt);
        double h = Math.Max(1, heightPoints * pxPerPt);
        double shrink = Math.Min(1, Math.Min(MaxDimension / w, MaxDimension / h));
        shrink = Math.Min(shrink, Math.Sqrt(MaxPixels / (w * h)));
        return (Math.Max(1, (int)Math.Round(w * shrink)),
                Math.Max(1, (int)Math.Round(h * shrink)));
    }
}
