using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace SchoolPdf.Models;

/// <summary>UInk 1.1 核心级七种基础图形：Line/Polyline/Rectangle/Square/Ellipse/Circle/Polygon。
/// 几何、描边颜色/宽度、单色填充都按规范保存；核心级忽略虚线/箭头/对象层，统一用圆头圆角绘制。</summary>
public sealed class UInkShape
{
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
    public Color StrokeColor { get; set; } = Colors.Black;
    public double StrokeWidth { get; set; } = 1.0;
    public double StrokeOpacity { get; set; } = 1.0;
    public bool HasFill { get; set; }
    public Color FillColor { get; set; } = Colors.White;
    public double FillOpacity { get; set; } = 1.0;

    /// <summary>Inkeys 附加级 Erase Ink 在该图形上留下的擦除区域（页面坐标，只读叠加层用于裁剪绘制；
    /// 保存/导出时烘焙进几何，不写出私有字段）。</summary>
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
        catch
        {
            EraseMasks.Add(geometry);
        }
    }

    /// <summary>把多个擦除区域合并为一个几何，供裁剪/烘焙使用。</summary>
    public Geometry? BuildEraseMaskUnion()
    {
        if (EraseMasks.Count == 0)
            return null;
        Geometry mask = EraseMasks[0];
        for (int i = 1; i < EraseMasks.Count; i++)
        {
            try
            {
                var combined = Geometry.Combine(mask, EraseMasks[i], GeometryCombineMode.Union,
                    null, 0.001, ToleranceType.Absolute);
                if (!combined.IsEmpty()) mask = combined;
            }
            catch { /* 保留已有遮罩 */ }
        }
        return mask;
    }

    public bool IsPointBased => ShapeType is 0 or 1 or 6;
    public bool IsClosed => ShapeType is 2 or 3 or 4 or 5 or 6;

    /// <summary>构建 WPF 几何（未含描边宽度；描边/填充在 Draw 中绘制）。曲线与自由图形仅按点连线，不做平滑。</summary>
    public Geometry BuildGeometry()
    {
        switch (ShapeType)
        {
            case 0:
            case 1:
            case 6:
            {
                if (Points.Count < 2)
                    return Geometry.Empty;
                var figure = new PathFigure
                {
                    StartPoint = Points[0],
                    IsClosed = ShapeType == 6,
                    IsFilled = ShapeType == 6
                };
                var segment = new PolyLineSegment();
                for (int i = 1; i < Points.Count; i++)
                    segment.Points.Add(Points[i]);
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
                if (w <= 0 || h <= 0)
                    return Geometry.Empty;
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
                if (rx <= 0 || ry <= 0)
                    return Geometry.Empty;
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

        Brush? fill = null;
        if (HasFill)
            fill = MakeBrush(FillColor, FillOpacity);

        Pen? pen = null;
        Brush? strokeBrush = null;
        if (HasStroke && StrokeWidth > 0)
        {
            strokeBrush = MakeBrush(StrokeColor, StrokeOpacity);
            pen = new Pen(strokeBrush, StrokeWidth)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                DashCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            pen.Freeze();
        }

        if (fill is null && pen is null)
            return;

        if (!HasEraseMasks)
        {
            dc.DrawGeometry(fill, pen, geometry);
            return;
        }

        // Inkeys 附加级：Erase Ink 裁掉图形局部。先分别从填充与描边轮廓几何里扣除擦除区域，
        // 不绘制额外边界线，再按原有颜色/透明度绘制。
        var mask = BuildEraseMaskUnion();
        if (mask is null)
        {
            dc.DrawGeometry(fill, pen, geometry);
            return;
        }
        try
        {
            if (fill is not null)
            {
                var fillGeo = Geometry.Combine(geometry, mask, GeometryCombineMode.Exclude,
                    null, 0.001, ToleranceType.Absolute);
                if (!fillGeo.IsEmpty())
                    dc.DrawGeometry(fill, null, fillGeo);
            }
            if (pen is not null && strokeBrush is not null)
            {
                var widened = geometry.GetWidenedPathGeometry(pen, 0.001, ToleranceType.Absolute);
                var strokeGeo = Geometry.Combine(widened, mask, GeometryCombineMode.Exclude,
                    null, 0.001, ToleranceType.Absolute);
                if (!strokeGeo.IsEmpty())
                    dc.DrawGeometry(strokeBrush, null, strokeGeo);
            }
        }
        catch
        {
            dc.DrawGeometry(fill, pen, geometry);
        }
    }

    private static Brush MakeBrush(Color color, double opacity)
    {
        byte alpha = (byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255);
        var brush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    public void Scale(double sx, double sy)
    {
        if (sx <= 0 || sy <= 0)
            return;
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
    }

    public UInkShape Clone()
    {
        var clone = new UInkShape
        {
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
            StrokeColor = StrokeColor,
            StrokeWidth = StrokeWidth,
            StrokeOpacity = StrokeOpacity,
            HasFill = HasFill,
            FillColor = FillColor,
            FillOpacity = FillOpacity
        };
        foreach (var p in Points)
            clone.Points.Add(p);
        foreach (var mask in EraseMasks)
            clone.EraseMasks.Add(mask);
        return clone;
    }
}
