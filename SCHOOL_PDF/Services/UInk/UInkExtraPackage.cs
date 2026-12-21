using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using SchoolPdf.Models;

namespace SchoolPdf.Services.UInk;

/// <summary>同名 .uink.extra 资源包的安全读取器（EXTRA 规范）：
/// 不直接解压到工作目录，限制条目数/单条大小/解压总量/压缩比，拒绝 ..、绝对路径、反斜杠与重复规范化路径。</summary>
public sealed class UInkExtraPackage
{
    private const int MaxEntries = 4096;
    private const long MaxEntryBytes = 64L << 20;
    private const long MaxTotalBytes = 256L << 20;
    private const double MaxCompressionRatio = 100.0;

    private sealed class EntryInfo
    {
        public ZipArchiveEntry Entry { get; init; } = null!;
        public long Length { get; init; }
    }

    private readonly string _zipPath;
    private readonly Dictionary<string, EntryInfo?> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]?> _cache = new(StringComparer.Ordinal);
    private long _totalRead;

    private UInkExtraPackage(string zipPath)
    {
        _zipPath = zipPath;
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            int count = 0;
            foreach (var entry in archive.Entries)
            {
                if (++count > MaxEntries)
                    break;
                string? normalized = NormalizeResourcePath(entry.FullName, allowDirectory: entry.FullName.EndsWith("/"));
                if (normalized is null)
                    continue;
                if (_entries.ContainsKey(normalized))
                {
                    // 规范化后重名：全部视为不可用（EXTRA-4）
                    _entries[normalized] = null;
                    continue;
                }
                if (entry.Length > MaxEntryBytes)
                {
                    _entries[normalized] = null;
                    continue;
                }
                _entries[normalized] = new EntryInfo { Entry = entry, Length = entry.Length };
            }
        }
        catch
        {
            // 资源包损坏时按无资源处理，Media 保留位置并提示缺失
        }
    }

    public static UInkExtraPackage? TryOpen(string? sourceFilePath)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
            return null;
        string extra = sourceFilePath + ".extra";
        if (!File.Exists(extra))
            return null;
        try
        {
            var info = new FileInfo(extra);
            if (info.Length > MaxTotalBytes)
                return null;
            return new UInkExtraPackage(extra);
        }
        catch { return null; }
    }

    /// <summary>规范化资源路径；不合法返回 null。允许普通相对路径（含子目录）。</summary>
    public static string? NormalizeResourcePath(string? path, bool allowDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        string s = path.Replace("\0", "");
        if (s.Contains('\\'))
            return null;
        if (s.StartsWith("/") || s.StartsWith("~") || s.Contains(':'))
            return null;
        if (s.Length >= 2 && char.IsLetter(s[0]) && s[1] == ':')
            return null;
        if (allowDirectory) s = s.TrimEnd('/');
        if (s.Length == 0) return null;
        var segments = s.Split('/');
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg == "." || seg == "..")
                return null;
        }
        try
        {
            s = s.Normalize(NormalizationForm.FormC);
        }
        catch { }
        return s;
    }

    public byte[]? ReadBytes(string? path)
    {
        string? normalized = NormalizeResourcePath(path);
        if (normalized is null)
            return null;
        if (_cache.TryGetValue(normalized, out var cached))
            return cached;
        if (!_entries.TryGetValue(normalized, out var info) || info is null)
        {
            _cache[normalized] = null;
            return null;
        }
        if (_totalRead + info.Length > MaxTotalBytes)
        {
            _cache[normalized] = null;
            return null;
        }
        try
        {
            using var archive = ZipFile.OpenRead(_zipPath);
            var entry = archive.Entries.FirstOrDefault(e =>
                NormalizeResourcePath(e.FullName) == normalized);
            if (entry is null) return null;
            using var stream = entry.Open();
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > MaxEntryBytes || total > MaxTotalBytes - _totalRead)
                    throw new InvalidDataException("资源超出预算");
                if (info.Length > 0 && total > Math.Max(1 << 20, info.Length * MaxCompressionRatio))
                    throw new InvalidDataException("压缩比异常");
                ms.Write(buffer, 0, read);
            }
            var bytes = ms.ToArray();
            _totalRead += bytes.Length;
            _cache[normalized] = bytes;
            return bytes;
        }
        catch
        {
            _cache[normalized] = null;
            return null;
        }
    }

    /// <summary>解析 Media 的视觉/音频资源，更新 Model 的状态字段。</summary>
    public void Resolve(UInkMedia media)
    {
        media.IsMissing = false;
        media.Status = "";
        var bytes = ReadBytes(media.Path);
        if (bytes is null || bytes.Length == 0)
        {
            media.IsMissing = true;
            media.Status = media.IsPdf ? "PDF 资源缺失"
                : media.IsAudio ? "音频资源缺失"
                : media.IsVideo ? "视频资源缺失" : "资源缺失";
            return;
        }
        media.ResourceBytes = bytes;
        if (media.IsPdf)
        {
            if (TryRenderPdf(bytes, media, out var image, out int pageCount, out int actualPage,
                    out double naturalW, out double naturalH, out string status))
            {
                media.Image = image;
                media.NaturalWidth = naturalW;
                media.NaturalHeight = naturalH;
                media.ActualPageCount = pageCount;
                media.ActualPageIndex = actualPage;
                media.Status = string.IsNullOrEmpty(status) ? "PDF" : status;
                media.IsMissing = image is null;
            }
            else
            {
                media.IsMissing = true;
                media.Status = status;
            }
            return;
        }
        if (media.IsImage)
        {
            if (UInkSvgRenderer.LooksLikeSvg(bytes, media.Path, media.MimeType))
            {
                if (UInkSvgRenderer.TryRender(bytes, out var svgImage, out double w, out double h, out string svgStatus))
                {
                    media.Image = svgImage;
                    media.NaturalWidth = w;
                    media.NaturalHeight = h;
                    media.Status = "SVG";
                    return;
                }
                media.IsMissing = true;
                media.Status = svgStatus;
                return;
            }
            try
            {
                using var ms = new MemoryStream(bytes);
                var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0)
                {
                    media.IsMissing = true;
                    media.Status = "图片无可用帧";
                    return;
                }
                var frame = decoder.Frames[0];
                if (frame.CanFreeze) frame.Freeze();
                media.Image = frame;
                media.NaturalWidth = frame.PixelWidth;
                media.NaturalHeight = frame.PixelHeight;
                media.Status = "Image";
            }
            catch (Exception ex)
            {
                media.IsMissing = true;
                media.Status = "图片无法解码：" + ex.GetType().Name;
            }
            return;
        }
        if (media.IsAudio)
        {
            media.Status = "Audio";
            return;
        }
        if (media.IsVideo)
        {
            media.Status = "Video";
            return;
        }
        media.Status = "未知媒体类型";
    }

    private static bool TryRenderPdf(byte[] pdfBytes, UInkMedia media, out ImageSource? image,
        out int pageCount, out int actualPage, out double naturalW, out double naturalH, out string status)
    {
        image = null;
        pageCount = media.PageCount ?? 0;
        actualPage = 0;
        naturalW = 320;
        naturalH = 180;
        status = "PDF 渲染失败";
        string tempPath = Path.Combine(Path.GetTempPath(), "stp-uink-" + Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            File.WriteAllBytes(tempPath, pdfBytes);
            using var service = new PdfRenderService();
            service.OpenDocument(tempPath, null);
            pageCount = service.PageCount;
            if (pageCount <= 0)
            {
                status = "PDF 无页面";
                return false;
            }
            actualPage = Math.Clamp(media.PageIndex ?? 0, 0, pageCount - 1);
            var (wPts, hPts) = service.GetPageSizePoints(actualPage);
            if (wPts > 0 && hPts > 0)
            {
                naturalW = wPts;
                naturalH = hPts;
            }
            int renderWidth = (int)Math.Round(Math.Clamp(Math.Max(media.Width * 2, 320), 256, 1280));
            int renderHeight = Math.Max(1, (int)Math.Round(renderWidth * naturalH / Math.Max(1e-6, naturalW)));
            var rendered = service.RenderPage(actualPage, renderWidth, renderWidth, renderHeight, 0);
            if (rendered is BitmapSource bmp)
            {
                if (bmp.CanFreeze) bmp.Freeze();
                image = bmp;
                status = "PDF";
                return true;
            }
            status = "PDF 位图为空";
            return false;
        }
        catch (Exception ex)
        {
            status = "PDF 渲染失败：" + ex.Message;
            return false;
        }
        finally
        {
            try { File.Delete(tempPath); } catch { }
        }
    }
}

/// <summary>安全静态 SVG 渲染：禁止脚本/外部引用，支持基本静态图形元素并栅格化为冻结位图。</summary>
public static class UInkSvgRenderer
{
    private static readonly Regex SizePattern = new(@"^\s*([0-9]*\.?[0-9]+)\s*(px)?\s*$", RegexOptions.Compiled);

    public static bool LooksLikeSvg(byte[] bytes, string path, string mime)
    {
        if (mime.Contains("svg", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return true;
        string head = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 128));
        return head.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryRender(byte[] bytes, out ImageSource? image, out double width, out double height,
        out string status)
    {
        image = null;
        width = 0;
        height = 0;
        status = "SVG 无法渲染";
        try
        {
            string text = Encoding.UTF8.GetString(bytes);
            if (text.Length > 4 * 1024 * 1024 || !IsSafeStaticSvg(text))
            {
                status = "SVG 含不安全内容或外部引用";
                return false;
            }
            var doc = XDocument.Parse(text, LoadOptions.None);
            var root = doc.Root;
            if (root is null || !string.Equals(root.Name.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
                return false;
            width = ParseLength(root.Attribute("width")?.Value, 0);
            height = ParseLength(root.Attribute("height")?.Value, 0);
            double[]? viewBox = ParseViewBox(root.Attribute("viewBox")?.Value);
            if (width <= 0) width = viewBox is not null ? viewBox[2] : 300;
            if (height <= 0) height = viewBox is not null ? viewBox[3] : 150;
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
                return false;

            var drawing = new DrawingGroup();
            using (var ctx = drawing.Open())
            {
                double sx = width, sy = height;
                bool hasViewBox = viewBox is not null && viewBox[2] > 0 && viewBox[3] > 0;
                if (hasViewBox)
                {
                    // 简单等比/非等比映射 viewBox 到 width×height
                    sx = width / viewBox![2];
                    sy = height / viewBox[3];
                    ctx.PushTransform(new TranslateTransform(-viewBox[0] * sx, -viewBox[1] * sy));
                    ctx.PushTransform(new ScaleTransform(sx, sy));
                }
                foreach (var child in root.Elements())
                    DrawElement(ctx, child, 1.0);
                if (hasViewBox)
                {
                    ctx.Pop();
                    ctx.Pop();
                }
            }
            drawing.Freeze();

            int pw = Math.Max(1, (int)Math.Ceiling(width * Math.Min(2.0, 1440.0 / Math.Max(1, width))));
            int ph = Math.Max(1, (int)Math.Ceiling(height * (pw / Math.Max(1e-9, width))));
            if (pw > 4096 || ph > 4096)
            {
                double scale = Math.Min(4096.0 / pw, 4096.0 / ph);
                pw = Math.Max(1, (int)(pw * scale));
                ph = Math.Max(1, (int)(ph * scale));
            }
            var visual = new DrawingVisual();
            using (var dv = visual.RenderOpen())
            {
                dv.PushTransform(new ScaleTransform(pw / width, ph / height));
                dv.DrawDrawing(drawing);
                dv.Pop();
            }
            var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            image = rtb;
            status = "SVG";
            return true;
        }
        catch (Exception ex)
        {
            status = "SVG 解析失败：" + ex.Message;
            return false;
        }
    }

    private static bool IsSafeStaticSvg(string text)
    {
        if (text.IndexOf("<script", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (text.IndexOf("javascript:", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (text.IndexOf("<!entity", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (text.IndexOf("<!doctype", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (text.IndexOf("<foreignObject", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (text.IndexOf("<image", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        // 禁止外部引用与 CSS 外部资源（xmlns 命名空间声明是固定属性，不算引用）
        if (Regex.IsMatch(text, @"\bhref\s*=|\burl\s*\(|@import", RegexOptions.IgnoreCase))
            return false;
        return true;
    }

    private static void DrawElement(DrawingContext ctx, XElement el, double inheritedOpacity)
    {
        string name = el.Name.LocalName.ToLowerInvariant();
        if (name is "defs" or "title" or "desc" or "metadata" or "style" or "script")
            return;
        double opacity = inheritedOpacity;
        if (double.TryParse(Attr(el, "opacity"), NumberStyles.Float, CultureInfo.InvariantCulture, out double op))
            opacity *= Math.Clamp(op, 0, 1);
        bool pushedTransform = false;
        string? transform = Attr(el, "transform");
        if (!string.IsNullOrWhiteSpace(transform) && TryParseTransform(transform!, out var matrix))
        {
            ctx.PushTransform(new MatrixTransform(matrix));
            pushedTransform = true;
        }
        bool pushedOpacity = false;
        if (opacity < 0.999)
        {
            ctx.PushOpacity(Math.Clamp(opacity, 0, 1));
            pushedOpacity = true;
        }
        try
        {
            if (name == "g")
            {
                foreach (var child in el.Elements())
                    DrawElement(ctx, child, 1.0);
                return;
            }
            Geometry? geometry = name switch
            {
                "rect" => BuildRect(el),
                "circle" => BuildCircle(el),
                "ellipse" => BuildEllipse(el),
                "line" => BuildLine(el),
                "polyline" => BuildPolyline(el, false),
                "polygon" => BuildPolyline(el, true),
                "path" => BuildPath(el),
                _ => null
            };
            if (geometry is null) return;
            Brush? fill = ResolvePaint(el, "fill", true);
            Brush? stroke = ResolvePaint(el, "stroke", false);
            double strokeWidth = 1;
            if (double.TryParse(Attr(el, "stroke-width"), NumberStyles.Float, CultureInfo.InvariantCulture,
                    out double sw))
                strokeWidth = Math.Max(0.01, sw);
            Pen? pen = stroke is null ? null : new Pen(stroke, strokeWidth)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            if (pen is not null) pen.Freeze();
            ctx.DrawGeometry(fill, pen, geometry);
        }
        finally
        {
            if (pushedOpacity) ctx.Pop();
            if (pushedTransform) ctx.Pop();
        }
    }

    private static string? Attr(XElement el, string localName)
        => el.Attributes().FirstOrDefault(a =>
            string.Equals(a.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))?.Value;

    private static double AttrDouble(XElement el, string name, double fallback = 0)
        => double.TryParse(Attr(el, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;

    private static Geometry? BuildRect(XElement el)
    {
        double x = AttrDouble(el, "x"), y = AttrDouble(el, "y");
        double w = AttrDouble(el, "width"), h = AttrDouble(el, "height");
        if (w <= 0 || h <= 0) return null;
        double rx = AttrDouble(el, "rx", AttrDouble(el, "ry", 0));
        double ry = AttrDouble(el, "ry", rx);
        return new RectangleGeometry(new Rect(x, y, w, h), rx, ry);
    }

    private static Geometry? BuildCircle(XElement el)
    {
        double r = AttrDouble(el, "r");
        if (r <= 0) return null;
        return new EllipseGeometry(new Point(AttrDouble(el, "cx"), AttrDouble(el, "cy")), r, r);
    }

    private static Geometry? BuildEllipse(XElement el)
    {
        double rx = AttrDouble(el, "rx"), ry = AttrDouble(el, "ry");
        if (rx <= 0 || ry <= 0) return null;
        return new EllipseGeometry(new Point(AttrDouble(el, "cx"), AttrDouble(el, "cy")), rx, ry);
    }

    private static Geometry? BuildLine(XElement el)
    {
        var geo = new LineGeometry(new Point(AttrDouble(el, "x1"), AttrDouble(el, "y1")),
            new Point(AttrDouble(el, "x2"), AttrDouble(el, "y2")));
        return geo;
    }

    private static Geometry? BuildPolyline(XElement el, bool closed)
    {
        var nums = ParseNumbers(Attr(el, "points"));
        if (nums.Count < 4) return null;
        var figure = new PathFigure
        {
            StartPoint = new Point(nums[0], nums[1]),
            IsClosed = closed,
            IsFilled = closed
        };
        var seg = new PolyLineSegment();
        for (int i = 2; i + 1 < nums.Count; i += 2)
            seg.Points.Add(new Point(nums[i], nums[i + 1]));
        figure.Segments.Add(seg);
        var path = new PathGeometry();
        path.Figures.Add(figure);
        return path;
    }

    private static Geometry? BuildPath(XElement el)
    {
        string? d = Attr(el, "d");
        if (string.IsNullOrWhiteSpace(d)) return null;
        try { return Geometry.Parse(d); }
        catch { return null; }
    }

    private static Brush? ResolvePaint(XElement el, string attr, bool isFill)
    {
        string? paint = Attr(el, attr);
        if (isFill && string.IsNullOrEmpty(paint)) paint = "#000000"; // SVG 默认黑色填充
        if (string.IsNullOrWhiteSpace(paint) || string.Equals(paint, "none", StringComparison.OrdinalIgnoreCase))
            return null;
        double alpha = 1.0;
        string? opacityAttr = Attr(el, isFill ? "fill-opacity" : "stroke-opacity");
        if (double.TryParse(opacityAttr, NumberStyles.Float, CultureInfo.InvariantCulture, out double o))
            alpha = Math.Clamp(o, 0, 1);
        Color color;
        try
        {
            if (paint.StartsWith("#"))
            {
                string hex = paint.Substring(1);
                if (hex.Length == 3) hex = string.Concat(hex.Select(ch => new string(ch, 2)));
                if (hex.Length == 6)
                    color = Color.FromRgb(Convert.ToByte(hex.Substring(0, 2), 16),
                        Convert.ToByte(hex.Substring(2, 2), 16), Convert.ToByte(hex.Substring(4, 2), 16));
                else if (hex.Length == 8)
                    color = Color.FromArgb(Convert.ToByte(hex.Substring(6, 2), 16),
                        Convert.ToByte(hex.Substring(0, 2), 16), Convert.ToByte(hex.Substring(2, 2), 16),
                        Convert.ToByte(hex.Substring(4, 2), 16)); // SVG #RRGGBBAA
                else return null;
            }
            else
            {
                var named = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
                {
                    ["white"] = Colors.White, ["black"] = Colors.Black, ["red"] = Colors.Red,
                    ["blue"] = Colors.Blue, ["green"] = Colors.Green, ["gray"] = Colors.Gray,
                    ["grey"] = Colors.Gray, ["orange"] = Colors.Orange
                };
                if (!named.TryGetValue(paint.Trim(), out color)) return null;
            }
            if (alpha < 0.999)
                color = Color.FromArgb((byte)Math.Round(alpha * 255), color.R, color.G, color.B);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch { return null; }
    }

    private static bool TryParseTransform(string text, out Matrix matrix)
    {
        matrix = Matrix.Identity;
        var match = Regex.Match(text, @"(translate|scale|rotate|matrix)\s*\(([^)]*)\)", RegexOptions.IgnoreCase);
        if (!match.Success) return false;
        var nums = ParseNumbers(match.Groups[2].Value);
        switch (match.Groups[1].Value.ToLowerInvariant())
        {
            case "translate":
                if (nums.Count >= 1) matrix = new Matrix(1, 0, 0, 1, nums[0], nums.Count > 1 ? nums[1] : 0);
                return true;
            case "scale":
                if (nums.Count >= 1)
                {
                    double sy = nums.Count > 1 ? nums[1] : nums[0];
                    matrix = new Matrix(nums[0], 0, 0, sy, 0, 0);
                }
                return true;
            case "rotate":
                if (nums.Count >= 1)
                {
                    double angle = nums[0] * Math.PI / 180.0;
                    double cx = nums.Count > 2 ? nums[1] : 0, cy = nums.Count > 2 ? nums[2] : 0;
                    matrix = new RotateTransform(nums[0], cx, cy).Value;
                }
                return true;
            case "matrix":
                if (nums.Count >= 6)
                    matrix = new Matrix(nums[0], nums[1], nums[2], nums[3], nums[4], nums[5]);
                return true;
        }
        return false;
    }

    private static List<double> ParseNumbers(string? text)
    {
        var list = new List<double>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (Match m in Regex.Matches(text!, @"[-+]?(?:[0-9]*\.?[0-9]+)(?:[eE][-+]?[0-9]+)?"))
        {
            if (double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                list.Add(v);
        }
        return list;
    }

    private static double ParseLength(string? text, double fallback)
    {
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        var m = SizePattern.Match(text);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            return v;
        return fallback;
    }

    private static double[]? ParseViewBox(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var nums = ParseNumbers(text);
        return nums.Count >= 4 ? new[] { nums[0], nums[1], nums[2], nums[3] } : null;
    }
}