using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace SchoolPdf.Models;

/// <summary>UInk 1.1 七种基础图形（Line/Polyline/Rectangle/Square/Ellipse/Circle/Polygon）。
/// 支持基础级描边/填充外观（opacity、线帽、连接、虚线、箭头、圆角）与标准/完整级对象层、
/// HDR 颜色、renderOnlyWhenLatest 等属性；渲染与保存保持模型保真。</summary>
public sealed class UInkShape
{
    public int ContentId { get; set; }
    public int UndoId { get; set; }
    public int ShapeType { get; set; }
    public List<Point> Points { get; } = new();

    public double CenterX { get; set; }
    public double CenterY { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double Size { get; set; }
    public double Radius { get; set; }
    /// <summary>弧度，顺时针为正（规范 SHAPE-6）。</summary>
    public double Rotation { get; set; }
    public double CornerRadiusX { get; set; }
    public double CornerRadiusY { get; set; }

    public bool HasStroke { get; set; }
    public UInkColor StrokeColorValue { get; set; } = UInkColor.FromColor(Colors.Black);
    public Color StrokeColor
    {
        get => StrokeColorValue.DisplayColor;
        set => StrokeColorValue = UInkColor.FromColor(value);
    }
    public double StrokeWidth { get; set; } = 1.0;
    public double StrokeOpacity { get; set; } = 1.0;
    public bool HasFill { get; set; }
    public UInkColor FillColorValue { get; set; } = UInkColor.FromColor(Colors.White);
    public Color FillColor
    {
        get => FillColorValue.DisplayColor;
        set => FillColorValue = UInkColor.FromColor(value);
    }
    public double FillOpacity { get; set; } = 1.0;

    // 基础级外观扩展
    public int LineCap { get; set; }      // 0 Round, 1 Square, 2 Butt
    public int LineJoin { get; set; }     // 0 Round, 1 Miter, 2 Bevel
    public List<double> DashArray { get; } = new();
    public double DashOffset { get; set; }
    public int StartMarker { get; set; }  // 1 OpenArrow
    public int EndMarker { get; set; }
    public bool HasDash => DashArray.Count >= 2 && DashArray.Count % 2 == 0
        && DashArray.All(d => !double.IsNaN(d) && !double.IsInfinity(d) && d >= 0)
        && DashArray.Sum() > 1e-9;
    public bool IsClosed => ShapeType is 2 or 3 or 4 or 5 or 6;
    public bool IsPointBased => ShapeType is 0 or 1 or 6;

    // 完整级
    public bool RenderOnlyWhenLatest { get; set; }
    public Rect? ClipRect { get; set; }

    // 标准级对象层
    public string? ObjectId { get; set; }
    public long? ObjectRevision { get; set; }
    public string? ObjectPreset { get; set; }
    public int? ObjectPartCount { get; set; }
    public double[]? ObjectTransform { get; set; }
    public Dictionary<string, object?>? ObjectConstruction { get; set; }
    public Dictionary<string, object?>? ObjectStyle { get; set; }
    public int ObjectAux { get; set; }
    public bool ObjectPartRef { get; set; }
    public int? ObjectPartIndex { get; set; }
    public string? ObjectRefId { get; set; }
    public bool ObjectMalformed { get; set; }
    public string? ObjectGroupId { get; set; } // 校验通过后的有效对象分组键；无效回退为独立 Shape 时为 null

    /// <summary>Inkeys 附加级 Erase Ink 在该图形上留下的擦除区域。</summary>
    public List<Geometry> EraseMasks { get; } = new();
    public bool HasEraseMasks => EraseMasks.Count > 0;

    public void AddEraseMask(Geometry geometry)
    {
        if (geometry is null || geometry == Geometry.Empty || geometry.Bounds.IsEmpty)
            return;
        try
        {
            var frozen = geometry.Clone();
            if (frozen.CanFreeze) frozen.Freeze();
            EraseMasks.Add(frozen);
        }
        catch { EraseMasks.Add(geometry); }
    }

    public Geometry? BuildEraseMaskUnion()
    {
        if (EraseMasks.Count == 0) return null;
        Geometry mask = EraseMasks[0];
        for (int i = 1; i < EraseMasks.Count; i++)
        {
            try
            {
                var combined = Geometry.Combine(mask, EraseMasks[i], GeometryCombineMode.Union,
                    null, 0.001, ToleranceType.Absolute);
                if (!combined.IsEmpty()) mask = combined;
            }
            catch { }
        }
        return mask;
    }

    public Geometry BuildGeometry()
    {
        switch (ShapeType)
        {
            case 0:
            case 1:
            case 6:
            {
                if (Points.Count < 2) return Geometry.Empty;
                var figure = new PathFigure
                {
                    StartPoint = Points[0],
                    IsClosed = ShapeType == 6,
                    IsFilled = ShapeType == 6
                };
                var segment = new PolyLineSegment();
                for (int i = 1; i < Points.Count; i++) segment.Points.Add(Points[i]);
                figure.Segments.Add(segment);
                var path = new PathGeometry { FillRule = FillRule.Nonzero };
                path.Figures.Add(figure);
                return path;
            }
            case 2:
            case 3:
            {
                double w = ShapeType == 3 ? Size : Width;
                double h = ShapeType == 3 ? Size : Height;
                if (w <= 0 || h <= 0) return Geometry.Empty;
                double rx = Math.Clamp(CornerRadiusX, 0, w / 2);
                double ry = Math.Clamp(CornerRadiusY, 0, h / 2);
                var geo = new RectangleGeometry(new Rect(CenterX - w / 2, CenterY - h / 2, w, h), rx, ry);
                if (Math.Abs(Rotation) > 1e-9)
                    geo.Transform = new RotateTransform(Rotation * 180.0 / Math.PI, CenterX, CenterY);
                return geo;
            }
            case 4:
            case 5:
            {
                double rx = ShapeType == 5 ? Radius : Width / 2;
                double ry = ShapeType == 5 ? Radius : Height / 2;
                if (rx <= 0 || ry <= 0) return Geometry.Empty;
                var geo = new EllipseGeometry(new Point(CenterX, CenterY), rx, ry);
                if (Math.Abs(Rotation) > 1e-9)
                    geo.Transform = new RotateTransform(Rotation * 180.0 / Math.PI, CenterX, CenterY);
                return geo;
            }
            default:
                return Geometry.Empty;
        }
    }

    public void Draw(DrawingContext dc)
    {
        var geometry = BuildGeometry();
        if (geometry == null || geometry == Geometry.Empty)
            return;

        bool clipped = false;
        if (ClipRect is Rect clip && clip.Width > 0 && clip.Height > 0)
        {
            dc.PushClip(new RectangleGeometry(clip));
            clipped = true;
        }
        try
        {
            Brush? fill = HasFill ? MakeBrush(FillColorValue, FillOpacity) : null;
            UInkShape? originalForMarker = null;
            if (HasStroke && StrokeWidth > 0)
            {
                Brush strokeBrush = MakeBrush(StrokeColorValue, StrokeOpacity);
                if (HasDash && !HasEraseMasks)
                {
                    if (fill is not null)
                        dc.DrawGeometry(fill, null, geometry);
                    DrawDashedStroke(dc, geometry, strokeBrush, StrokeWidth, LineCap, LineJoin, DashArray, DashOffset);
                    DrawMarkers(dc, strokeBrush);
                    return;
                }
                Pen pen = CreatePen(strokeBrush, StrokeWidth, LineCap, LineJoin, null);
                if (!HasEraseMasks)
                {
                    // 虚线无效（或空）时按实线绘制；HasDash=false 即实线。
                    dc.DrawGeometry(fill, pen, geometry);
                    DrawMarkers(dc, strokeBrush);
                    return;
                }
                var mask = BuildEraseMaskUnion();
                if (mask is null)
                {
                    dc.DrawGeometry(fill, pen, geometry);
                    DrawMarkers(dc, strokeBrush);
                    return;
                }
                try
                {
                    if (fill is not null)
                    {
                        var fillGeo = Geometry.Combine(geometry, mask, GeometryCombineMode.Exclude,
                            null, 0.001, ToleranceType.Absolute);
                        if (!fillGeo.IsEmpty()) dc.DrawGeometry(fill, null, fillGeo);
                    }
                    var widened = geometry.GetWidenedPathGeometry(new Pen(strokeBrush, StrokeWidth), 0.001, ToleranceType.Absolute);
                    var strokeGeo = Geometry.Combine(widened, mask, GeometryCombineMode.Exclude,
                        null, 0.001, ToleranceType.Absolute);
                    if (!strokeGeo.IsEmpty()) dc.DrawGeometry(strokeBrush, null, strokeGeo);
                }
                catch { dc.DrawGeometry(fill, pen, geometry); }
                return;
            }
            if (fill is not null)
                dc.DrawGeometry(fill, null, geometry);
        }
        finally
        {
            if (clipped) dc.Pop();
        }
    }

    private static Pen CreatePen(Brush brush, double width, int cap, int join, double[]? dashes)
    {
        var lineCap = ToPenLineCap(cap);
        var pen = new Pen(brush, width)
        {
            StartLineCap = lineCap,
            EndLineCap = lineCap,
            DashCap = lineCap,
            LineJoin = join switch
            {
                1 => PenLineJoin.Miter,
                2 => PenLineJoin.Bevel,
                _ => PenLineJoin.Round
            }
        };
        if (dashes is { Length: >= 2 } && width > 0)
        {
            var styles = dashes.Select(d => d / width).ToArray();
            pen.DashStyle = new DashStyle(styles, 0);
        }
        pen.Freeze();
        return pen;
    }

    private static PenLineCap ToPenLineCap(int cap) => cap switch
    {
        1 => PenLineCap.Square,
        2 => PenLineCap.Flat,
        _ => PenLineCap.Round
    };

    private void DrawMarkers(DrawingContext dc, Brush brush)
    {
        if (ShapeType is not (0 or 1))
            return; // 箭头只支持 Line/Polyline；闭合图形忽略
        if (StartMarker == 1)
            DrawOpenArrow(dc, brush, true);
        if (EndMarker == 1)
            DrawOpenArrow(dc, brush, false);
    }

    private void DrawOpenArrow(DrawingContext dc, Brush brush, bool atStart)
    {
        Point tip, prev;
        if (atStart)
        {
            tip = Points[0];
            prev = FindNextDifferent(0);
        }
        else
        {
            tip = Points[^1];
            prev = FindPrevDifferent(Points.Count - 1);
        }
        double dx = tip.X - prev.X, dy = tip.Y - prev.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-6) return;
        double ux = dx / len, uy = dy / len;
        double arrowLen = Math.Max(8.0, StrokeWidth * 3.0);
        const double angle = Math.PI / 6.0;
        double cos = Math.Cos(angle), sin = Math.Sin(angle);
        // 两翼从 tip 向后展开 ±30°
        double bx = -ux * arrowLen, by = -uy * arrowLen;
        var w1 = new Point(tip.X + bx * cos - by * sin, tip.Y + bx * sin + by * cos);
        var w2 = new Point(tip.X + bx * cos + by * sin, tip.Y + bx * sin - by * cos);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(w1, false, false);
            ctx.LineTo(tip, true, true);
            ctx.LineTo(w2, true, true);
        }
        geo.Freeze();
        var pen = CreatePen(brush, StrokeWidth, 0, 0, null);
        dc.DrawGeometry(null, pen, geo);
    }

    private Point FindNextDifferent(int index)
    {
        for (int i = index + 1; i < Points.Count; i++)
            if ((Points[i] - Points[index]).LengthSquared > 1e-12) return Points[i];
        return Points[index];
    }

    private Point FindPrevDifferent(int index)
    {
        for (int i = index - 1; i >= 0; i--)
            if ((Points[i] - Points[index]).LengthSquared > 1e-12) return Points[i];
        return Points[index];
    }

    public static void DrawDashedStroke(DrawingContext dc, Geometry geometry, Brush brush, double width,
        int lineCap, int lineJoin, IReadOnlyList<double> dashArray, double dashOffset)
    {
        if (dashArray.Count < 2 || dashArray.Count % 2 != 0 || width <= 0)
            return;
        double totalPattern = dashArray.Sum();
        if (totalPattern <= 1e-9)
            return;
        var flat = geometry.GetFlattenedPathGeometry(0.05, ToleranceType.Absolute);
        foreach (var figure in flat.Figures.Cast<PathFigure>())
        {
            var points = new List<Point> { figure.StartPoint };
            foreach (var seg in figure.Segments)
            {
                IEnumerable<Point> segPoints = seg switch
                {
                    PolyLineSegment poly => poly.Points,
                    LineSegment line => new[] { line.Point },
                    _ => Array.Empty<Point>()
                };
                foreach (var pt in segPoints)
                {
                    if ((pt - points[^1]).LengthSquared > 1e-12)
                        points.Add(pt);
                }
            }
            if (figure.IsClosed && points.Count > 1 && (points[0] - points[^1]).LengthSquared > 1e-12)
                points.Add(points[0]);
            if (points.Count < 2)
                continue;
            var lengths = new List<double>(points.Count) { 0 };
            for (int i = 1; i < points.Count; i++)
                lengths.Add(lengths[^1] + (points[i] - points[i - 1]).Length);
            double total = lengths[^1];
            if (total <= 1e-9)
                continue;

            // 相位：参数 s 处图案坐标 = (s + dashOffset) mod totalPattern。
            double phase = dashOffset % totalPattern;
            if (phase < 0) phase += totalPattern;
            int patternIndex = 0;
            double remaining;
            while (true)
            {
                double segLen = dashArray[patternIndex];
                if (phase < segLen - 1e-12)
                {
                    remaining = segLen - phase;
                    break;
                }
                phase -= segLen;
                patternIndex = (patternIndex + 1) % dashArray.Count;
                if (phase <= 1e-12) { remaining = dashArray[patternIndex]; break; }
            }

            var pen = CreatePen(brush, width, lineCap, lineJoin, null);
            double s = 0;
            double carry = 0;
            while (s < total - 1e-9)
            {
                double segLen = dashArray[patternIndex];
                double take;
                if (remaining <= 1e-9)
                {
                    // 零长度 dash：画点（Round 圆点 / Square 方点 / Butt 不可见）
                    if (patternIndex % 2 == 0)
                        DrawDashDot(dc, brush, width, lineCap, PointAt(points, lengths, s),
                            TangentAt(points, lengths, s));
                    patternIndex = (patternIndex + 1) % dashArray.Count;
                    remaining = dashArray[patternIndex];
                    continue;
                }
                take = Math.Min(remaining, total - s);
                if (patternIndex % 2 == 0 && take > 1e-9)
                    DrawDashInterval(dc, pen, points, lengths, s, s + take);
                s += take;
                remaining -= take;
                if (remaining <= 1e-9)
                {
                    patternIndex = (patternIndex + 1) % dashArray.Count;
                    remaining = dashArray[patternIndex];
                    if (remaining <= 1e-9 && patternIndex % 2 == 0 && s >= total - 1e-9)
                        break;
                }
            }
        }
    }

    private static Point PointAt(List<Point> points, List<double> lengths, double s)
    {
        if (s <= 0) return points[0];
        if (s >= lengths[^1]) return points[^1];
        int idx = lengths.BinarySearch(s);
        if (idx >= 0) return points[idx];
        idx = ~idx - 1;
        idx = Math.Clamp(idx, 0, points.Count - 2);
        double segLen = lengths[idx + 1] - lengths[idx];
        if (segLen < 1e-12) return points[idx];
        double t = (s - lengths[idx]) / segLen;
        return new Point(points[idx].X + (points[idx + 1].X - points[idx].X) * t,
            points[idx].Y + (points[idx + 1].Y - points[idx].Y) * t);
    }

    private static Vector TangentAt(List<Point> points, List<double> lengths, double s)
    {
        int idx;
        if (s <= 0) idx = 0;
        else
        {
            int found = lengths.BinarySearch(s);
            idx = found >= 0 ? Math.Min(found, points.Count - 2) : Math.Clamp(~found - 1, 0, points.Count - 2);
        }
        for (int guard = 0; guard < points.Count - 1; guard++)
        {
            int i = Math.Clamp(idx, 0, points.Count - 2);
            Vector v = points[i + 1] - points[i];
            if (v.LengthSquared > 1e-12)
            {
                v.Normalize();
                return v;
            }
            idx = i + 1;
        }
        return new Vector(1, 0);
    }

    private static void DrawDashDot(DrawingContext dc, Brush brush, double width, int cap, Point p, Vector tangent)
    {
        if (cap == 2) return; // Butt 零段不可见
        double r = width / 2.0;
        if (cap == 1)
        {
            Vector normal = new(-tangent.Y, tangent.X);
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                Point a = p - tangent * r + normal * r, b = p - tangent * r - normal * r;
                Point c = p + tangent * r - normal * r, d = p + tangent * r + normal * r;
                ctx.BeginFigure(a, true, true);
                ctx.LineTo(d, true, true);
                ctx.LineTo(c, true, true);
                ctx.LineTo(b, true, true);
            }
            geo.Freeze();
            dc.DrawGeometry(brush, null, geo);
        }
        else
        {
            dc.DrawEllipse(brush, null, p, r, r);
        }
    }

    private static void DrawDashInterval(DrawingContext dc, Pen pen, List<Point> points, List<double> lengths,
        double start, double end)
    {
        if (end - start <= 1e-9) return;
        var sub = new List<Point> { PointAt(points, lengths, start) };
        for (int i = 0; i < points.Count; i++)
        {
            if (lengths[i] > start + 1e-9 && lengths[i] < end - 1e-9)
                sub.Add(points[i]);
        }
        sub.Add(PointAt(points, lengths, end));
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(sub[0], false, false);
            for (int i = 1; i < sub.Count; i++)
                ctx.LineTo(sub[i], true, true);
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    private static Brush MakeBrush(UInkColor color, double opacity)
    {
        byte alpha = (byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255);
        var c = color.DisplayColor;
        var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    public void Translate(double dx, double dy)
    {
        for (int i = 0; i < Points.Count; i++)
            Points[i] = new Point(Points[i].X + dx, Points[i].Y + dy);
        CenterX += dx;
        CenterY += dy;
        for (int i = 0; i < EraseMasks.Count; i++)
        {
            try
            {
                var copy = EraseMasks[i].Clone();
                copy.Transform = new TranslateTransform(dx, dy);
                if (copy.CanFreeze) copy.Freeze();
                EraseMasks[i] = copy;
            }
            catch { }
        }
        if (ClipRect is Rect r)
            ClipRect = new Rect(r.X + dx, r.Y + dy, r.Width, r.Height);
    }

    public void Scale(double sx, double sy)
    {
        if (sx <= 0 || sy <= 0) return;
        for (int i = 0; i < Points.Count; i++)
            Points[i] = new Point(Points[i].X * sx, Points[i].Y * sy);
        CenterX *= sx;
        CenterY *= sy;
        Width *= sx;
        Height *= sy;
        Size *= (sx + sy) / 2.0;
        Radius *= (sx + sy) / 2.0;
        CornerRadiusX *= sx;
        CornerRadiusY *= sy;
        double sw = (sx + sy) / 2.0;
        StrokeWidth = Math.Max(0.05, StrokeWidth * sw);
        for (int i = 0; i < DashArray.Count; i++)
            DashArray[i] *= sw;
        DashOffset *= sw;
        if (ObjectTransform is { Length: 6 } t)
        {
            // 对象变换：在缩放后的画布中保持几何等价 T' = S*T*S^-1
            double a = t[0], b = t[1], c = t[2], d = t[3], e = t[4], f = t[5];
            t[0] = a; t[1] = b * sy / sx; t[2] = c * sx / sy; t[3] = d;
            t[4] = e * sx; t[5] = f * sy;
        }
        for (int i = 0; i < EraseMasks.Count; i++)
        {
            try
            {
                var copy = EraseMasks[i].Clone();
                copy.Transform = new ScaleTransform(sx, sy, 0, 0);
                if (copy.CanFreeze) copy.Freeze();
                EraseMasks[i] = copy;
            }
            catch { }
        }
        if (ClipRect is Rect r)
            ClipRect = new Rect(r.X * sx, r.Y * sy, r.Width * sx, r.Height * sy);
    }

    public UInkShape Clone()
    {
        var clone = new UInkShape
        {
            ContentId = ContentId,
            UndoId = UndoId,
            ShapeType = ShapeType,
            CenterX = CenterX,
            CenterY = CenterY,
            Width = Width,
            Height = Height,
            Size = Size,
            Radius = Radius,
            Rotation = Rotation,
            CornerRadiusX = CornerRadiusX,
            CornerRadiusY = CornerRadiusY,
            HasStroke = HasStroke,
            StrokeColorValue = StrokeColorValue.Clone(),
            StrokeWidth = StrokeWidth,
            StrokeOpacity = StrokeOpacity,
            HasFill = HasFill,
            FillColorValue = FillColorValue.Clone(),
            FillOpacity = FillOpacity,
            LineCap = LineCap,
            LineJoin = LineJoin,
            DashOffset = DashOffset,
            StartMarker = StartMarker,
            EndMarker = EndMarker,
            RenderOnlyWhenLatest = RenderOnlyWhenLatest,
            ClipRect = ClipRect,
            ObjectId = ObjectId,
            ObjectRevision = ObjectRevision,
            ObjectPreset = ObjectPreset,
            ObjectPartCount = ObjectPartCount,
            ObjectTransform = ObjectTransform is null ? null : (double[])ObjectTransform.Clone(),
            ObjectConstruction = ObjectConstruction is null ? null : new Dictionary<string, object?>(ObjectConstruction),
            ObjectStyle = ObjectStyle is null ? null : new Dictionary<string, object?>(ObjectStyle),
            ObjectAux = ObjectAux,
            ObjectPartRef = ObjectPartRef,
            ObjectPartIndex = ObjectPartIndex,
            ObjectRefId = ObjectRefId,
            ObjectMalformed = ObjectMalformed,
            ObjectGroupId = ObjectGroupId
        };
        foreach (var p in Points) clone.Points.Add(p);
        foreach (var d in DashArray) clone.DashArray.Add(d);
        foreach (var mask in EraseMasks) clone.EraseMasks.Add(mask);
        return clone;
    }
}