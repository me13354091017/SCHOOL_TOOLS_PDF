using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace SchoolPdf.Models;

public sealed class UInkInkPoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public UInkColor? Color { get; set; }
    public double? Opacity { get; set; }

    public UInkInkPoint Clone() => new()
    {
        X = X, Y = Y, Width = Width,
        Color = Color?.Clone(), Opacity = Opacity
    };
}

public sealed class UInkNib
{
    public int Shape { get; set; }      // 0 Circle, 1 Rectangle
    public double Aspect { get; set; } = 1.0; // 矩形宽÷高
    public int Orientation { get; set; } // 0 Fixed, 1 FollowDirection
    public bool IsRectangle => Shape == 1;

    public UInkNib Clone() => new() { Shape = Shape, Aspect = Aspect, Orientation = Orientation };
}

/// <summary>标准 Ink 块的完整模型（基础级/完整级外观：nib、cap、opacity、逐点锚点、HDR 颜色、texture）。</summary>
public sealed class UInkInk
{
    public int ContentId { get; set; }
    public int UndoId { get; set; }
    public int InkType { get; set; } = 1;
    public UInkColor Color { get; set; } = UInkColor.FromColor(Colors.Black);
    public double Opacity { get; set; } = 1.0;
    public int Texture { get; set; }
    public UInkNib Nib { get; set; } = new();
    public int Cap { get; set; } // 0 Round, 1 Square, 2 Butt
    public bool RenderOnlyWhenLatest { get; set; }
    public List<UInkInkPoint> Points { get; } = new();
    public Rect? ClipRect { get; set; }

    public bool IsHighlighter => InkType == 2 || InkType == 3;
    public bool IsAdvanced => InkType == 3;

    public UInkInk Clone()
    {
        var copy = new UInkInk
        {
            ContentId = ContentId,
            UndoId = UndoId,
            InkType = InkType,
            Color = Color.Clone(),
            Opacity = Opacity,
            Texture = Texture,
            Nib = Nib.Clone(),
            Cap = Cap,
            RenderOnlyWhenLatest = RenderOnlyWhenLatest,
            ClipRect = ClipRect
        };
        foreach (var p in Points)
            copy.Points.Add(p.Clone());
        return copy;
    }

    public void Scale(double sx, double sy)
    {
        foreach (var p in Points)
        {
            p.X *= sx;
            p.Y *= sy;
            p.Width = Math.Max(0.05, p.Width * (sx + sy) / 2.0);
        }
        if (ClipRect is Rect r)
            ClipRect = new Rect(r.X * sx, r.Y * sy, r.Width * sx, r.Height * sy);
    }

    public void Translate(double dx, double dy)
    {
        foreach (var p in Points)
        {
            p.X += dx;
            p.Y += dy;
        }
        if (ClipRect is Rect r)
            ClipRect = new Rect(r.X + dx, r.Y + dy, r.Width, r.Height);
    }
}

/// <summary>UInk Ink 的 WPF Stroke 子类：保留 InkCanvas 的笔画编辑/收集/绑定，同时用完整模型绘制。
/// DrawCore 由 WPF 在屏幕、缩略图和导出（Stroke.Draw）统一调用，因此各渲染路径一致。</summary>
public sealed class UInkStroke : Stroke
{
    public UInkInk Ink { get; }

    public UInkStroke(UInkInk ink)
        : base(BuildPoints(ink), BuildAttributes(ink))
    {
        Ink = ink;
    }

    private static StylusPointCollection BuildPoints(UInkInk ink)
    {
        var points = new StylusPointCollection(Math.Max(1, ink.Points.Count));
        if (ink.Points.Count == 0)
        {
            points.Add(new StylusPoint(0, 0, 0.5f));
            return points;
        }
        double sum = 0, min = double.MaxValue, max = 0;
        foreach (var p in ink.Points)
        {
            double w = Math.Max(0.05, p.Width);
            sum += w;
            if (w < min) min = w;
            if (w > max) max = w;
        }
        bool uniform = max - min < 1e-4;
        if (!uniform)
        {
            double baseWidth = Math.Max(0.05, max / 1.75);
            foreach (var p in ink.Points)
            {
                double ratio = Math.Max(0.05, p.Width) / baseWidth;
                float pressure = (float)Math.Clamp((ratio - 0.25) / 1.5, 0.0, 1.0);
                points.Add(new StylusPoint(p.X, p.Y, pressure));
            }
        }
        else
        {
            foreach (var p in ink.Points)
                points.Add(new StylusPoint(p.X, p.Y, 0.5f));
        }
        return points;
    }

    private static DrawingAttributes BuildAttributes(UInkInk ink)
    {
        double sum = 0, min = double.MaxValue, max = 0;
        foreach (var p in ink.Points)
        {
            double w = Math.Max(0.05, p.Width);
            sum += w;
            if (w < min) min = w;
            if (w > max) max = w;
        }
        double mean = ink.Points.Count > 0 ? sum / ink.Points.Count : 1;
        bool uniform = ink.Points.Count == 0 || max - min < 1e-4;
        double baseWidth = uniform ? Math.Max(0.05, mean) : Math.Max(0.05, max / 1.75);
        var c = ink.Color.DisplayColor;
        byte alpha = (byte)Math.Round(Math.Clamp(ink.Opacity, 0, 1) * 255);
        return new DrawingAttributes
        {
            Color = Color.FromArgb(alpha, c.R, c.G, c.B),
            FitToCurve = false,
            IgnorePressure = uniform,
            Width = Math.Max(0.5, baseWidth),
            Height = Math.Max(0.5, baseWidth),
            StylusTip = ink.Nib.IsRectangle ? StylusTip.Rectangle : StylusTip.Ellipse,
            IsHighlighter = ink.IsHighlighter
        };
    }

    protected override void DrawCore(DrawingContext drawingContext, DrawingAttributes drawingAttributes)
    {
        UInkInkRenderer.Draw(drawingContext, Ink);
    }

    public UInkStroke CloneRich()
    {
        var copy = new UInkStroke(Ink.Clone());
        return copy;
    }
}

/// <summary>Ink 渲染：圆形/矩形笔尖扫掠几何、端帽、半透明整体合成、Advanced Highlighter 点级锚点渐变。</summary>
public static class UInkInkRenderer
{
    public static void Draw(DrawingContext dc, UInkInk ink)
    {
        if (ink.Points.Count == 0)
            return;
        var geometry = BuildGeometry(ink);
        if (geometry is null || geometry == Geometry.Empty)
            return;
        bool clipped = false;
        if (ink.ClipRect is Rect clip && clip.Width > 0 && clip.Height > 0)
        {
            dc.PushClip(new RectangleGeometry(clip));
            clipped = true;
        }
        try
        {
            Brush brush = BuildBrush(ink);
            dc.DrawGeometry(brush, null, geometry);
        }
        finally
        {
            if (clipped) dc.Pop();
        }
    }

    private static Brush BuildBrush(UInkInk ink)
    {
        if (ink.InkType == 3 && TryBuildAnchorStops(ink, out var stops, out Point start, out Point end)
            && start != end)
        {
            var gradient = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                StartPoint = start,
                EndPoint = end
            };
            foreach (var (offset, color) in stops)
                gradient.GradientStops.Add(new GradientStop(color, offset));
            gradient.Freeze();
            return gradient;
        }
        Color? anchorColor = null;
        double anchorOpacity = ink.Opacity;
        if (ink.InkType == 3)
        {
            var anchors = GetStyleAnchors(ink);
            if (anchors.Count > 0)
            {
                anchorColor = anchors[0].Color.DisplayColor;
                anchorOpacity = anchors[0].Opacity;
            }
        }
        var baseColor = anchorColor ?? ink.Color.DisplayColor;
        byte alpha = (byte)Math.Round(Math.Clamp(anchorOpacity, 0, 1) * 255.0);
        var brush = new SolidColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
        brush.Freeze();
        return brush;
    }

    private static List<(int Index, UInkColor Color, double Opacity)> GetStyleAnchors(UInkInk ink)
    {
        var list = new List<(int, UInkColor, double)>();
        for (int i = 0; i < ink.Points.Count; i++)
        {
            var p = ink.Points[i];
            if (p.Color is not null && p.Opacity is double op)
                list.Add((i, p.Color, Math.Clamp(op, 0, 1)));
        }
        return list;
    }

    private static bool TryBuildAnchorStops(UInkInk ink, out List<(double Offset, Color Color)> stops,
        out Point start, out Point end)
    {
        stops = new List<(double, Color)>();
        start = default;
        end = default;
        var anchors = GetStyleAnchors(ink);
        if (anchors.Count == 0)
            return false;
        start = new Point(ink.Points[0].X, ink.Points[0].Y);
        end = new Point(ink.Points[^1].X, ink.Points[^1].Y);
        if (start == end)
        {
            // 竖直/重合路径用包围盒跨度作为渐变轴
            double minX = ink.Points.Min(p => p.X), maxX = ink.Points.Max(p => p.X);
            double minY = ink.Points.Min(p => p.Y), maxY = ink.Points.Max(p => p.Y);
            if (maxX - minX >= maxY - minY)
            {
                start = new Point(minX, minY);
                end = new Point(maxX, minY);
            }
            else
            {
                start = new Point(minX, minY);
                end = new Point(minX, maxY);
            }
        }
        if (start == end)
            return false;

        // 按沿路径的累计长度取锚点相位，与线性渐变轴一致（fixture 为水平直线）。
        var lengths = new double[ink.Points.Count];
        double total = 0;
        for (int i = 1; i < ink.Points.Count; i++)
        {
            double dx = ink.Points[i].X - ink.Points[i - 1].X;
            double dy = ink.Points[i].Y - ink.Points[i - 1].Y;
            total += Math.Sqrt(dx * dx + dy * dy);
            lengths[i] = total;
        }
        double Frac(int idx)
        {
            if (total > 1e-9) return Math.Clamp(lengths[idx] / total, 0, 1);
            return ink.Points.Count > 1 ? Math.Clamp(idx / (double)(ink.Points.Count - 1), 0, 1) : 0;
        }
        Color StyleColor(UInkColor color, double opacity)
        {
            var c = color.DisplayColor;
            return Color.FromArgb((byte)Math.Round(Math.Clamp(opacity, 0, 1) * 255), c.R, c.G, c.B);
        }

        var first = anchors[0];
        var last = anchors[^1];
        var firstColor = StyleColor(first.Color, first.Opacity);
        var lastColor = StyleColor(last.Color, last.Opacity);
        stops.Add((0, firstColor));
        double prev = 0;
        foreach (var a in anchors)
        {
            double frac = Frac(a.Index);
            if (frac < prev) frac = prev;
            stops.Add((frac, StyleColor(a.Color, a.Opacity)));
            prev = frac;
        }
        if (prev < 1)
            stops.Add((1, lastColor));
        // 保证升序且去掉重复偏移（保留后写入的值）
        stops = stops.GroupBy(s => Math.Round(s.Offset, 6)).Select(g => g.Last())
            .OrderBy(s => s.Offset).ToList();
        return stops.Count > 0;
    }

    public static Geometry? BuildGeometry(UInkInk ink)
    {
        var polygons = new List<List<Point>>();
        var pts = ink.Points;
        if (pts.Count == 0)
            return null;
        if (pts.Count == 1)
        {
            AddCircle(polygons, pts[0].X, pts[0].Y, Math.Max(0.05, pts[0].Width) / 2.0);
            return BuildUnion(polygons);
        }
        if (ink.Nib.IsRectangle)
        {
            double aspect = ink.Nib.Aspect > 0 && !double.IsNaN(ink.Nib.Aspect) && !double.IsInfinity(ink.Nib.Aspect)
                ? ink.Nib.Aspect : 1.0;
            double[]? angles = ink.Nib.Orientation == 1 ? ComputeDirections(pts) : null;
            var rects = new List<List<Point>>(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                double w = Math.Max(0.05, pts[i].Width);
                double width = aspect * w;
                double height = w; // width 是笔尖高度
                double angle = angles is null ? 0 : angles[i];
                var rect = RectCorners(pts[i].X, pts[i].Y, angle, width, height);
                rects.Add(rect);
                polygons.Add(rect);
                if (i > 0)
                {
                    var corners = new List<Point>(8);
                    corners.AddRange(rects[i - 1]);
                    corners.AddRange(rect);
                    var hull = ConvexHull(corners);
                    if (hull.Count >= 3)
                        polygons.Add(hull);
                }
            }
            return BuildUnion(polygons);
        }

        // 圆形笔尖：按段生成梯形主体 + 内部圆连接 + 端点端帽（Round/Square/Butt）。
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9)
                continue;
            double nx = -dy / len, ny = dx / len;
            double ra = Math.Max(0.05, a.Width) / 2.0;
            double rb = Math.Max(0.05, b.Width) / 2.0;
            polygons.Add(new List<Point>(4)
            {
                new(a.X + nx * ra, a.Y + ny * ra),
                new(b.X + nx * rb, b.Y + ny * rb),
                new(b.X - nx * rb, b.Y - ny * rb),
                new(a.X - nx * ra, a.Y - ny * ra)
            });
        }
        for (int i = 1; i < pts.Count - 1; i++)
            AddCircle(polygons, pts[i].X, pts[i].Y, Math.Max(0.05, pts[i].Width) / 2.0);

        int cap = ink.Cap is 0 or 1 or 2 ? ink.Cap : 0;
        if (cap == 0)
        {
            AddCircle(polygons, pts[0].X, pts[0].Y, Math.Max(0.05, pts[0].Width) / 2.0);
            AddCircle(polygons, pts[^1].X, pts[^1].Y, Math.Max(0.05, pts[^1].Width) / 2.0);
        }
        else if (cap == 1)
        {
            AddSquareCapIfPossible(polygons, pts, true);
            AddSquareCapIfPossible(polygons, pts, false);
        }
        return BuildUnion(polygons);
    }

    private static void AddSquareCapIfPossible(List<List<Point>> polygons, List<UInkInkPoint> pts, bool start)
    {
        if (start)
        {
            for (int i = 0; i < pts.Count - 1; i++)
            {
                double dx = pts[i + 1].X - pts[i].X, dy = pts[i + 1].Y - pts[i].Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-9) continue;
                double ux = -dx / len, uy = -dy / len;
                AddCapRect(polygons, pts[i], ux, uy);
                return;
            }
        }
        else
        {
            for (int i = pts.Count - 1; i > 0; i--)
            {
                var p = pts[i];
                double dx = p.X - pts[i - 1].X, dy = p.Y - pts[i - 1].Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-9) continue;
                AddCapRect(polygons, p, dx / len, dy / len);
                return;
            }
        }
    }

    private static void AddCapRect(List<List<Point>> polygons, UInkInkPoint p, double dx, double dy)
    {
        double r = Math.Max(0.05, p.Width) / 2.0;
        double px = -dy, py = dx;
        double ex = p.X + dx * r, ey = p.Y + dy * r;
        polygons.Add(new List<Point>(4)
        {
            new(p.X - px * r, p.Y - py * r),
            new(p.X + px * r, p.Y + py * r),
            new(ex + px * r, ey + py * r),
            new(ex - px * r, ey - py * r)
        });
    }

    private static Geometry? BuildUnion(List<List<Point>> polygons)
    {
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var poly in polygons)
        {
            if (poly.Count < 3)
                continue;
            var normalized = EnsureOrientation(poly);
            var geometry = BuildPolygon(normalized);
            if (geometry is not null)
                group.Children.Add(geometry);
        }
        if (group.Children.Count == 0)
            return null;
        group.Freeze();
        return group;
    }

    private static Geometry? BuildPolygon(IReadOnlyList<Point> poly)
    {
        if (poly.Count < 3) return null;
        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(poly[0], true, true);
            var rest = new List<Point>(poly.Count - 1);
            for (int i = 1; i < poly.Count; i++) rest.Add(poly[i]);
            ctx.PolyLineTo(rest, true, false);
        }
        geo.Freeze();
        return geo;
    }

    private static List<Point> EnsureOrientation(List<Point> poly)
    {
        double area = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        if (area >= 0)
            return poly;
        var reversed = new List<Point>(poly);
        reversed.Reverse();
        return reversed;
    }

    private static void AddCircle(List<List<Point>> polygons, double x, double y, double r)
    {
        r = Math.Max(0.025, r);
        const int sides = 20;
        var pts = new List<Point>(sides);
        for (int i = 0; i < sides; i++)
        {
            double a = i * Math.PI * 2.0 / sides;
            pts.Add(new Point(x + Math.Cos(a) * r, y + Math.Sin(a) * r));
        }
        polygons.Add(pts);
    }

    private static List<Point> RectCorners(double cx, double cy, double angle, double width, double height)
    {
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        double hw = width / 2.0, hh = height / 2.0;
        // 宽沿 angle 方向，高沿垂直方向。
        return new List<Point>(4)
        {
            new(cx - cos * hw + sin * hh, cy - sin * hw - cos * hh),
            new(cx + cos * hw + sin * hh, cy + sin * hw - cos * hh),
            new(cx + cos * hw - sin * hh, cy + sin * hw + cos * hh),
            new(cx - cos * hw - sin * hh, cy - sin * hw + cos * hh)
        };
    }

    private static double[] ComputeDirections(List<UInkInkPoint> raw)
    {
        var angles = new double[raw.Count];
        if (raw.Count <= 1)
            return angles;
        for (int i = 0; i < raw.Count; i++)
        {
            double inX = 0, inY = 0, outX = 0, outY = 0;
            if (i > 0)
            {
                double dx = raw[i].X - raw[i - 1].X, dy = raw[i].Y - raw[i - 1].Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 1e-9) { inX = dx / len; inY = dy / len; }
            }
            if (i < raw.Count - 1)
            {
                double dx = raw[i + 1].X - raw[i].X, dy = raw[i + 1].Y - raw[i].Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 1e-9) { outX = dx / len; outY = dy / len; }
            }
            double dirX = 0, dirY = 0;
            bool hasIn = Math.Abs(inX) > 1e-9 || Math.Abs(inY) > 1e-9;
            bool hasOut = Math.Abs(outX) > 1e-9 || Math.Abs(outY) > 1e-9;
            if (hasIn && hasOut)
            {
                dirX = inX + outX; dirY = inY + outY;
                double norm = Math.Sqrt(dirX * dirX + dirY * dirY);
                if (norm < 1e-6) { dirX = outX; dirY = outY; }
                else { dirX /= norm; dirY /= norm; }
            }
            else if (hasOut) { dirX = outX; dirY = outY; }
            else if (hasIn) { dirX = inX; dirY = inY; }
            angles[i] = Math.Atan2(dirY, dirX);
        }
        return angles;
    }

    private static List<Point> ConvexHull(List<Point> input)
    {
        var pts = input.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (pts.Count <= 3)
            return pts;
        double Cross(Point o, Point a, Point b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<Point>();
        foreach (var p in pts)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        int lower = hull.Count + 1;
        for (int i = pts.Count - 2; i >= 0; i--)
        {
            var p = pts[i];
            while (hull.Count >= lower && Cross(hull[^2], hull[^1], p) <= 0)
                hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        if (hull.Count > 1)
            hull.RemoveAt(hull.Count - 1);
        return hull;
    }
}