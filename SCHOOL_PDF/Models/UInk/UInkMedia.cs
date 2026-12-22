using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Models;

public sealed class UInkCrop
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public UInkCrop Clone() => new() { X = X, Y = Y, Width = Width, Height = Height };
}

/// <summary>UInk Media 块：图片/SVG/PDF 页/音频/视频。内容与播放参数按规范保留，资源从同名 .uink.extra 安全读取。</summary>
public sealed class UInkMedia
{
    public int ContentId { get; set; }
    public int UndoId { get; set; }
    public string Path { get; set; } = "";
    public string MimeType { get; set; } = "";
    public double Width { get; set; }
    public double Height { get; set; }
    public double[] Transform { get; set; } = { 1, 0, 0, 1, 0, 0 };
    public double Opacity { get; set; } = 1.0;
    public int Fit { get; set; } // 0 Fill, 1 Contain, 2 Cover, 3 None
    public UInkCrop? Crop { get; set; }
    public int? PageCount { get; set; }
    public int? PageIndex { get; set; }
    public bool Autoplay { get; set; }
    public bool Loop { get; set; }
    public double Volume { get; set; } = 1.0;
    public double StartTime { get; set; }
    public double PlaybackRate { get; set; } = 1.0;
    public bool RenderOnlyWhenLatest { get; set; }
    public Rect? ClipRect { get; set; }

    public bool IsVisual => IsImage || IsPdf || IsVideo;
    public bool IsVideoPlayable => IsVideo && !IsMissing && ResourceBytes is { Length: > 0 };
    public bool IsImage => MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    public bool IsPdf => string.Equals(MimeType, "application/pdf", StringComparison.OrdinalIgnoreCase);
    public bool IsAudio => MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
    public bool IsVideo => MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

    // 资源解析结果
    public ImageSource? Image { get; set; }
    public double NaturalWidth { get; set; }
    public double NaturalHeight { get; set; }
    public bool IsMissing { get; set; }
    public string Status { get; set; } = "";
    public byte[]? ResourceBytes { get; set; }
    public int ActualPageCount { get; set; }
    public int ActualPageIndex { get; set; }

    public UInkMedia Clone()
    {
        var copy = new UInkMedia
        {
            ContentId = ContentId, UndoId = UndoId, Path = Path, MimeType = MimeType,
            Width = Width, Height = Height, Transform = (double[])Transform.Clone(),
            Opacity = Opacity, Fit = Fit, Crop = Crop?.Clone(),
            PageCount = PageCount, PageIndex = PageIndex, Autoplay = Autoplay, Loop = Loop,
            Volume = Volume, StartTime = StartTime, PlaybackRate = PlaybackRate,
            RenderOnlyWhenLatest = RenderOnlyWhenLatest, ClipRect = ClipRect,
            Image = Image, NaturalWidth = NaturalWidth, NaturalHeight = NaturalHeight,
            IsMissing = IsMissing, Status = Status, ResourceBytes = ResourceBytes,
            ActualPageCount = ActualPageCount, ActualPageIndex = ActualPageIndex
        };
        return copy;
    }

    public void Scale(double sx, double sy)
    {
        Width *= sx;
        Height *= sy;
        var m = Transform;
        // 页面坐标缩放后：T' = S * T * S^-1
        double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5];
        double ratioX = sx / Math.Max(1e-9, sy), ratioY = sy / Math.Max(1e-9, sx);
        m[0] = a;
        m[1] = b * ratioY;
        m[2] = c * ratioX;
        m[3] = d;
        m[4] = e * sx;
        m[5] = f * sy;
        if (ClipRect is Rect r)
            ClipRect = new Rect(r.X * sx, r.Y * sy, r.Width * sx, r.Height * sy);
    }

    public void Translate(double dx, double dy)
    {
        Transform[4] += dx;
        Transform[5] += dy;
        if (ClipRect is Rect r)
            ClipRect = new Rect(r.X + dx, r.Y + dy, r.Width, r.Height);
    }

    public void Draw(DrawingContext dc)
    {
        if (IsAudio)
            return; // 音频无视觉框；由播放层/模型承载播放参数
        if (IsVideoPlayable)
            return; // 视频帧由 UInkMediaPlaybackLayer 的 MediaElement 播放
        if (!IsVisual)
            return;
        if (Width <= 0 || Height <= 0)
            return;
        var m = Transform;
        var matrix = new Matrix(m[0], m[1], m[2], m[3], m[4], m[5]);
        bool clipped = false;
        dc.PushTransform(new MatrixTransform(matrix));
        if (Opacity < 0.999)
            dc.PushOpacity(Math.Clamp(Opacity, 0, 1));
        // 框的裁剪在应用 transform 之前（即随框一起变换）
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, Width, Height)));
        clipped = true;
        try
        {
            if (Image is BitmapSource bitmap && !IsMissing)
                DrawBitmap(dc, bitmap);
            else
                DrawPlaceholder(dc);
        }
        finally
        {
            if (clipped) dc.Pop();
            if (Opacity < 0.999) dc.Pop();
            dc.Pop();
        }
    }

    private void DrawBitmap(DrawingContext dc, BitmapSource bitmap)
    {
        double naturalW = NaturalWidth > 0 ? NaturalWidth : bitmap.PixelWidth;
        double naturalH = NaturalHeight > 0 ? NaturalHeight : bitmap.PixelHeight;
        double cx = 0, cy = 0, cw = naturalW, ch = naturalH;
        if (Crop is { Width: > 0, Height: > 0 } crop)
        {
            double x0 = Math.Max(0, crop.X);
            double y0 = Math.Max(0, crop.Y);
            double x1 = Math.Min(naturalW, crop.X + crop.Width);
            double y1 = Math.Min(naturalH, crop.Y + crop.Height);
            if (x1 > x0 + 1e-6 && y1 > y0 + 1e-6)
            {
                cx = x0; cy = y0; cw = x1 - x0; ch = y1 - y0;
            }
        }
        ImageSource source = bitmap;
        if (Math.Abs(cx) > 1e-6 || Math.Abs(cy) > 1e-6
            || Math.Abs(cw - naturalW) > 1e-6 || Math.Abs(ch - naturalH) > 1e-6)
        {
            try
            {
                double px = bitmap.PixelWidth / Math.Max(1e-9, naturalW);
                double py = bitmap.PixelHeight / Math.Max(1e-9, naturalH);
                int x = (int)Math.Floor(cx * px);
                int y = (int)Math.Floor(cy * py);
                int w = (int)Math.Ceiling(cw * px);
                int h = (int)Math.Ceiling(ch * py);
                x = Math.Clamp(x, 0, bitmap.PixelWidth - 1);
                y = Math.Clamp(y, 0, bitmap.PixelHeight - 1);
                w = Math.Clamp(w, 1, bitmap.PixelWidth - x);
                h = Math.Clamp(h, 1, bitmap.PixelHeight - y);
                source = new CroppedBitmap(bitmap, new Int32Rect(x, y, w, h));
            }
            catch { source = bitmap; }
        }

        Rect dest;
        double cwCanvas = cw, chCanvas = ch;
        int fit = Fit is >= 0 and <= 3 ? Fit : 0;
        switch (fit)
        {
            case 1: // Contain
            {
                double scale = Math.Min(Width / cwCanvas, Height / chCanvas);
                double dw = cwCanvas * scale, dh = chCanvas * scale;
                dest = new Rect((Width - dw) / 2, (Height - dh) / 2, dw, dh);
                break;
            }
            case 2: // Cover
            {
                double scale = Math.Max(Width / cwCanvas, Height / chCanvas);
                double dw = cwCanvas * scale, dh = chCanvas * scale;
                dest = new Rect((Width - dw) / 2, (Height - dh) / 2, dw, dh);
                break;
            }
            case 3: // None: 1 resource unit = 1 Canvas unit，左上角
                dest = new Rect(0, 0, cwCanvas, chCanvas);
                break;
            default: // Fill
                dest = new Rect(0, 0, Width, Height);
                break;
        }
        dc.DrawImage(source, dest);
    }

    private void DrawPlaceholder(DrawingContext dc)
    {
        var box = new Rect(0, 0, Width, Height);
        var fill = new SolidColorBrush(Color.FromArgb(36, 120, 120, 120));
        var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(170, 100, 100, 100)), 1.5)
        {
            DashStyle = new DashStyle(new double[] { 4, 3 }, 0)
        };
        fill.Freeze(); borderPen.Freeze();
        dc.DrawRoundedRectangle(fill, borderPen, box, 4, 4);
        string text = Status;
        if (string.IsNullOrWhiteSpace(text))
            text = IsPdf ? "PDF 资源缺失" : IsVideo ? "视频资源缺失" : "资源缺失";
        if (IsPdf)
        {
            int pc = ActualPageCount > 0 ? ActualPageCount : (PageCount ?? 0);
            int pi = ActualPageCount > 0 ? ActualPageIndex : (PageIndex ?? 0);
            if (pc > 0)
                text = $"PDF 第 {pi + 1}/{pc} 页（{text}）";
        }
        try
        {
            var typeface = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal,
                FontWeights.Normal, FontStretches.Normal);
            double fontSize = Math.Clamp(Math.Min(Width, Height) / 8.0, 10, 22);
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, fontSize, Brushes.DimGray, 1.0)
            {
                MaxTextWidth = Math.Max(1, Width - 12),
                MaxTextHeight = Math.Max(1, Height - 8),
                TextAlignment = TextAlignment.Center,
                Trimming = TextTrimming.CharacterEllipsis
            };
            dc.DrawText(ft, new Point(6, Math.Max(4, (Height - ft.Height) / 2)));
        }
        catch { /* 文本绘制失败不影响占位框 */ }
    }
}

/// <summary>页面背景（基础级）：颜色 + 图案 0 Blank / 1 Dots / 2 Grid。</summary>
public sealed class UInkBackground
{
    public bool HasBackground { get; set; }
    public UInkColor Color { get; set; } = UInkColor.FromColor(Colors.White);
    public int Pattern { get; set; }

    public UInkBackground Clone() => new()
    {
        HasBackground = HasBackground,
        Color = Color.Clone(),
        Pattern = Pattern
    };

    public void Draw(DrawingContext dc, double width, double height)
    {
        if (!HasBackground || width <= 0 || height <= 0)
            return;
        var page = new Rect(0, 0, width, height);
        var fill = new SolidColorBrush(Color.DisplayColor);
        fill.Freeze();
        dc.DrawRectangle(fill, null, page);
        if (Pattern == 1)
        {
            var brush = new SolidColorBrush(ContrastColor(Color.DisplayColor, 90));
            brush.Freeze();
            double spacing = 24;
            double r = 1.6;
            for (double y = spacing / 2; y < height; y += spacing)
                for (double x = spacing / 2; x < width; x += spacing)
                    dc.DrawEllipse(brush, null, new Point(x, y), r, r);
        }
        else if (Pattern == 2)
        {
            var pen = new Pen(new SolidColorBrush(ContrastColor(Color.DisplayColor, 42)), 1.0);
            pen.Freeze();
            double spacing = 32;
            for (double x = spacing; x < width; x += spacing)
                dc.DrawLine(pen, new Point(x, 0), new Point(x, height));
            for (double y = spacing; y < height; y += spacing)
                dc.DrawLine(pen, new Point(0, y), new Point(width, y));
        }
    }

    private static Color ContrastColor(Color c, byte alpha)
    {
        double lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        return lum > 0.55
            ? System.Windows.Media.Color.FromArgb(alpha, 0, 0, 0)
            : System.Windows.Media.Color.FromArgb(alpha, 255, 255, 255);
    }
}