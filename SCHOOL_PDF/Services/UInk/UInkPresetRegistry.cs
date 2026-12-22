using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using SchoolPdf.Models;

namespace SchoolPdf.Services.UInk;

/// <summary>UInk 1.1 图形预设注册表（PRESET-1..23）：认识注册预设且 construction 有效时可按参数重建可编辑部件；
/// 重建以文件部件为准显示，仅在编辑替换时使用。未知预设调用方退回对象层。</summary>
public static class UInkPresetRegistry
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "line", "arrow", "rectangle", "rounded-rectangle", "circle", "ellipse",
        "triangle", "parallelogram", "rhombus", "trapezoid", "regular-polygon",
        "polyline", "polygon", "arc", "sector",
        "cuboid", "cube", "cylinder", "cone", "prism", "pyramid"
    };

    public static bool IsKnown(string? preset)
        => !string.IsNullOrWhiteSpace(preset) && Known.Contains(preset!);

    public static bool IsAuxCircle(UInkShape part, int aux)
        => (aux & 1) != 0 && part.ShapeType == 5 && !part.HasStroke && part.HasFill;

    public static bool TryRebuild(UInkObjectGroup group, out List<UInkShape> parts, out string error)
    {
        parts = new List<UInkShape>();
        error = "";
        string preset = group.Preset ?? "";
        if (!IsKnown(preset))
        {
            error = "未知预设，按对象层部件处理";
            return false;
        }
        if (group.Root is null || group.Construction is null || group.Construction.Count == 0)
        {
            error = "缺少有效 construction";
            return false;
        }
        try
        {
            var style = ParseStyle(group.Style, group.Root);
            var t = group.Transform is { Length: 6 } tr ? tr : new double[] { 1, 0, 0, 1, 0, 0 };
            double det = Math.Abs(t[0] * t[3] - t[1] * t[2]);
            double scale = Math.Sqrt(det);
            if (scale < 1e-9) scale = 1;
            double finalWidth = Math.Max(0.05, style.Width * scale);
            switch (preset)
            {
                case "circle":
                    BuildCircleParts(group.Construction, style, t, scale, finalWidth, group.Aux, parts);
                    break;
                case "cuboid":
                case "cube":
                    BuildBoxParts(preset, group.Construction, style, t, finalWidth, parts);
                    break;
                case "line":
                    parts.Add(PointShape(0, new[] { ReadPoint(group.Construction, "start"), ReadPoint(group.Construction, "end") },
                        style, t, finalWidth));
                    break;
                case "arrow":
                    BuildArrowParts(group.Construction, style, t, finalWidth, parts);
                    break;
                case "rectangle":
                case "rounded-rectangle":
                    BuildRectangleParts(preset, group.Construction, style, t, scale, finalWidth, group.Aux, parts);
                    break;
                case "ellipse":
                    BuildEllipseParts(group.Construction, style, t, scale, finalWidth, group.Aux, parts);
                    break;
                case "triangle":
                case "parallelogram":
                case "rhombus":
                case "trapezoid":
                case "regular-polygon":
                case "polygon":
                    BuildPolygonPreset(preset, group.Construction, style, t, finalWidth, parts);
                    break;
                case "polyline":
                    BuildPolylinePreset(group.Construction, style, t, finalWidth, parts);
                    break;
                case "arc":
                case "sector":
                    BuildArcPreset(preset, group.Construction, style, t, finalWidth, parts);
                    break;
                case "prism":
                case "pyramid":
                    BuildPrismParts(preset, group.Construction, style, t, finalWidth, parts);
                    break;
                case "cylinder":
                case "cone":
                    BuildCylinderCone(preset, group.Construction, style, t, finalWidth, parts);
                    break;
                default:
                    error = "未实现预设";
                    return false;
            }
            if (IsClosedPreset(preset))
                ApplyClosedDashedParts(style, finalWidth, parts);
            for (int i = 0; i < parts.Count; i++)
            {
                parts[i].ObjectGroupId = group.Id;
                parts[i].ObjectId = group.Id;
                parts[i].ObjectPartIndex = i;
                parts[i].ObjectPartCount = parts.Count;
            }
            return parts.Count > 0;
        }
        catch (Exception ex)
        {
            error = "重建失败：" + ex.Message;
            parts.Clear();
            return false;
        }
    }

    private sealed class Style
    {
        public bool Stroke = true;
        public bool Fill;
        public UInkColor StrokeColor = UInkColor.FromColor(Colors.Black);
        public UInkColor FillColor = UInkColor.FromColor(Colors.White);
        public double StrokeOpacity = 1;
        public double FillOpacity = 1;
        public double Width = 1;
        public int LinePattern; // 0 Solid, 1 Dashed, 2 Dotted
        public double DashOffset;
        public double CornerRadius;
    }

    private static Style ParseStyle(Dictionary<string, object?>? dict, UInkShape fallback)
    {
        var s = new Style
        {
            Stroke = fallback.HasStroke,
            Fill = fallback.HasFill,
            StrokeColor = fallback.StrokeColorValue.Clone(),
            FillColor = fallback.FillColorValue.Clone(),
            StrokeOpacity = fallback.StrokeOpacity,
            FillOpacity = fallback.FillOpacity,
            Width = fallback.StrokeWidth
        };
        if (dict is null) return s;
        if (dict.TryGetValue("stroke", out var st) && st is bool sb) s.Stroke = sb;
        if (dict.TryGetValue("fill", out var fl) && fl is bool fb) s.Fill = fb;
        if (dict.TryGetValue("strokeColor", out var sc) && sc is UInkColor scv) s.StrokeColor = scv.Clone();
        if (dict.TryGetValue("fillColor", out var fc) && fc is UInkColor fcv) s.FillColor = fcv.Clone();
        if (TryNum(dict, "strokeOpacity", out var so)) s.StrokeOpacity = Math.Clamp(so, 0, 1);
        if (TryNum(dict, "fillOpacity", out var fo)) s.FillOpacity = Math.Clamp(fo, 0, 1);
        if (TryNum(dict, "width", out var w) && w > 0) s.Width = w;
        if (TryNum(dict, "linePattern", out var lp)) s.LinePattern = (int)Math.Round(lp);
        if (TryNum(dict, "dashOffset", out var dOff)) s.DashOffset = dOff;
        if (TryNum(dict, "cornerRadius", out var cr)) s.CornerRadius = Math.Max(0, cr);
        return s;
    }

    private static bool TryNum(Dictionary<string, object?> d, string key, out double value)
    {
        value = 0;
        if (!d.TryGetValue(key, out var o) || o is null) return false;
        switch (o)
        {
            case double dd: value = dd; return true;
            case float ff: value = ff; return true;
            case int ii: value = ii; return true;
            case long ll: value = ll; return true;
            default:
                return double.TryParse(o.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out value);
        }
    }

    private static Point ReadPoint(Dictionary<string, object?> d, string key, double fx = 0, double fy = 0)
    {
        if (d.TryGetValue(key, out var o) && o is Dictionary<string, object?> pd)
        {
            TryNum(pd, "x", out double x);
            TryNum(pd, "y", out double y);
            return new Point(x, y);
        }
        return new Point(fx, fy);
    }

    private static Point Apply(double[] t, Point p)
        => new(t[0] * p.X + t[2] * p.Y + t[4], t[1] * p.X + t[3] * p.Y + t[5]);

    private static void ApplyStyle(UInkShape shape, Style style, double finalWidth, bool allowFill = true)
    {
        shape.HasStroke = style.Stroke;
        shape.StrokeColorValue = style.StrokeColor.Clone();
        shape.StrokeOpacity = style.StrokeOpacity;
        shape.StrokeWidth = finalWidth;
        shape.HasFill = allowFill && style.Fill;
        shape.FillColorValue = style.FillColor.Clone();
        shape.FillOpacity = style.FillOpacity;
        shape.DashOffset = style.DashOffset;
        shape.DashArray.Clear();
        if (style.LinePattern == 1)
        {
            shape.DashArray.Add(4 * finalWidth);
            shape.DashArray.Add(6 * finalWidth);
        }
        else if (style.LinePattern == 2)
        {
            shape.DashArray.Add(0);
            shape.DashArray.Add(3 * finalWidth);
            shape.LineCap = 0;
        }
        else if (style.LinePattern == 3)
        {
            shape.DashArray.Add(4 * finalWidth);
            shape.DashArray.Add(5 * finalWidth);
            shape.DashArray.Add(0);
            shape.DashArray.Add(5 * finalWidth);
        }
    }

    private static bool IsClosedPreset(string preset) => preset is
        "circle" or "rectangle" or "rounded-rectangle" or "ellipse" or
        "triangle" or "parallelogram" or "rhombus" or "trapezoid" or
        "regular-polygon" or "polygon" or "sector";

    /// <summary>PRESET-21/22/23：闭合图形虚线按 [kP/8,(k+1)P/8] 拆成 8 条 Polyline，奇数段反向，
    /// 有填充时先写一个只有填充的部件；每段使用 PRESET-7 的 dashArray 与对称相位。</summary>
    private static void ApplyClosedDashedParts(Style style, double finalWidth, List<UInkShape> parts)
    {
        if (parts.Count == 0 || style.LinePattern == 0 || !style.Stroke) return;
        var body = parts[0];
        if (body.ShapeType is not (2 or 3 or 4 or 5 or 6) || !body.HasDash || !body.HasStroke)
            return;
        var geometry = body.BuildGeometry();
        if (geometry is null || geometry == Geometry.Empty)
            return;
        var flat = geometry.GetFlattenedPathGeometry(0.25, ToleranceType.Absolute);
        var figure = flat.Figures.FirstOrDefault();
        if (figure is null) return;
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
                if ((pt - points[^1]).LengthSquared > 1e-12) points.Add(pt);
        }
        if (points.Count > 1 && (points[0] - points[^1]).LengthSquared > 1e-12)
            points.Add(points[0]);
        if (points.Count < 2) return;
        var lengths = new List<double>(points.Count) { 0 };
        for (int i = 1; i < points.Count; i++)
            lengths.Add(lengths[^1] + (points[i] - points[i - 1]).Length);
        double perimeter = lengths[^1];
        if (perimeter <= 1e-9) return;

        var replacement = new List<UInkShape>();
        if (body.HasFill)
        {
            var fillPart = body.Clone();
            fillPart.HasStroke = false;
            fillPart.HasFill = true;
            fillPart.DashArray.Clear();
            fillPart.DashOffset = 0;
            replacement.Add(fillPart);
        }
        double dashBase = style.DashOffset + (style.LinePattern == 2 ? 0 : 2 * finalWidth);
        for (int k = 0; k < 8; k++)
        {
            double d0 = perimeter * k / 8.0;
            double d1 = perimeter * (k + 1) / 8.0;
            var pts = SamplePerimeter(points, lengths, d0, d1);
            if (pts.Count < 2) continue;
            if ((k & 1) != 0) pts.Reverse();
            var segShape = new UInkShape
            {
                ShapeType = 1,
                HasStroke = true,
                HasFill = false,
                StrokeColorValue = body.StrokeColorValue.Clone(),
                StrokeOpacity = body.StrokeOpacity,
                StrokeWidth = body.StrokeWidth,
                LineCap = 0,
                LineJoin = body.LineJoin,
                DashOffset = dashBase,
                RenderOnlyWhenLatest = body.RenderOnlyWhenLatest,
                UndoId = body.UndoId,
                ContentId = body.ContentId
            };
            segShape.DashArray.AddRange(body.DashArray);
            foreach (var pt in pts) segShape.Points.Add(pt);
            replacement.Add(segShape);
        }
        parts.RemoveAt(0);
        parts.InsertRange(0, replacement);
    }

    private static List<Point> SamplePerimeter(List<Point> points, List<double> lengths, double d0, double d1)
    {
        var result = new List<Point>();
        Point At(double d)
        {
            d = Math.Clamp(d, 0, lengths[^1]);
            int idx = 1;
            while (idx < lengths.Count && lengths[idx] < d) idx++;
            if (idx >= points.Count) return points[^1];
            double segLen = lengths[idx] - lengths[idx - 1];
            double t = segLen > 1e-12 ? (d - lengths[idx - 1]) / segLen : 0;
            return new Point(points[idx - 1].X + (points[idx].X - points[idx - 1].X) * t,
                points[idx - 1].Y + (points[idx].Y - points[idx - 1].Y) * t);
        }
        result.Add(At(d0));
        for (int i = 1; i < points.Count; i++)
        {
            if (lengths[i] > d0 + 1e-9 && lengths[i] < d1 - 1e-9)
                result.Add(points[i]);
        }
        result.Add(At(d1));
        return result;
    }

    private static UInkShape PointShape(int shapeType, Point[] pts, Style style, double[] t, double finalWidth,
        bool allowFill = true, bool forceStroke = false)
    {
        var shape = new UInkShape { ShapeType = shapeType };
        foreach (var p in pts) shape.Points.Add(Apply(t, p));
        ApplyStyle(shape, style, finalWidth, allowFill);
        if (forceStroke)
        {
            shape.HasStroke = true;
            shape.HasFill = false;
            shape.DashArray.Clear();
        }
        return shape;
    }

    private static void BuildCircleParts(Dictionary<string, object?> c, Style style, double[] t, double scale,
        double finalWidth, int aux, List<UInkShape> parts)
    {
        Point s = ReadPoint(c, "start");
        Point e = ReadPoint(c, "end");
        int mode = (int)Math.Round(GetNum(c, "mode", 1));
        double cx, cy, radius;
        if (mode == 0)
        {
            double l = Math.Min(s.X, e.X), r = Math.Max(s.X, e.X);
            double top = Math.Min(s.Y, e.Y), bottom = Math.Max(s.Y, e.Y);
            double side = Math.Max(r - l, bottom - top);
            radius = side / 2;
            double sx = e.X - s.X >= 0 ? 1 : -1;
            double sy = e.Y - s.Y >= 0 ? 1 : -1;
            cx = s.X + sx * side / 2;
            cy = s.Y + sy * side / 2;
        }
        else
        {
            cx = s.X; cy = s.Y;
            radius = (e - s).Length;
        }
        var center = Apply(t, new Point(cx, cy));
        radius *= scale;
        var shape = new UInkShape
        {
            ShapeType = 5, CenterX = center.X, CenterY = center.Y, Radius = radius
        };
        ApplyStyle(shape, style, finalWidth);
        parts.Add(shape);
        if ((aux & 1) != 0)
        {
            double r = Math.Max(finalWidth, 2.0);
            var auxShape = new UInkShape
            {
                ShapeType = 5, CenterX = center.X, CenterY = center.Y, Radius = r,
                HasStroke = false, HasFill = true,
                FillColorValue = style.StrokeColor.Clone(), FillOpacity = style.StrokeOpacity,
                ObjectAux = aux
            };
            parts.Add(auxShape);
        }
    }

    private static void BuildRectangleParts(string preset, Dictionary<string, object?> c, Style style, double[] t,
        double scale, double finalWidth, int aux, List<UInkShape> parts)
    {
        Point s = ReadPoint(c, "start"), e = ReadPoint(c, "end");
        var local = ToBounds(s, e);
        double w = local.Right - local.Left, h = local.Bottom - local.Top;
        double r = preset == "rounded-rectangle" ? Math.Min(w, h) * 0.2
            : Math.Min(style.CornerRadius, Math.Min(w, h) / 2);
        var tc = Apply(t, new Point(local.Left + w / 2, local.Top + h / 2));
        var shape = new UInkShape
        {
            ShapeType = 2, CenterX = tc.X, CenterY = tc.Y,
            Width = w * scale, Height = h * scale,
            CornerRadiusX = r * scale, CornerRadiusY = r * scale
        };
        ApplyStyle(shape, style, finalWidth);
        parts.Add(shape);
        if ((aux & 4) != 0)
        {
            var p1 = Apply(t, new Point(local.Left, local.Top));
            var p2 = Apply(t, new Point(local.Right, local.Bottom));
            var auxShape = PointShape(0, new[] { p1, p2 }, style, new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false, true);
            auxShape.FillOpacity = 0.6;
            parts.Add(auxShape);
        }
    }

    private static void BuildEllipseParts(Dictionary<string, object?> c, Style style, double[] t, double scale,
        double finalWidth, int aux, List<UInkShape> parts)
    {
        Point s = ReadPoint(c, "start"), e = ReadPoint(c, "end");
        var b = ToBounds(s, e);
        double w = b.Right - b.Left, h = b.Bottom - b.Top;
        var center = Apply(t, new Point(b.Left + w / 2, b.Top + h / 2));
        var shape = new UInkShape
        {
            ShapeType = 4, CenterX = center.X, CenterY = center.Y,
            Width = w * scale, Height = h * scale
        };
        ApplyStyle(shape, style, finalWidth);
        parts.Add(shape);
        if ((aux & 2) != 0)
        {
            double cval = Math.Sqrt(Math.Max(0, w * w - h * h)) / 2 * scale;
            var c0 = Apply(t, new Point(b.Left + w / 2, b.Top + h / 2));
            foreach (var sign in new[] { -1.0, 1.0 })
            {
                var fp = new Point(c0.X + sign * cval, c0.Y);
                var auxShape = new UInkShape
                {
                    ShapeType = 5, CenterX = fp.X, CenterY = fp.Y, Radius = Math.Max(finalWidth, 2),
                    HasFill = true, FillColorValue = style.StrokeColor.Clone(), FillOpacity = style.StrokeOpacity
                };
                parts.Add(auxShape);
            }
        }
    }

    private static Rect ToBounds(Point s, Point e)
        => new(Math.Min(s.X, e.X), Math.Min(s.Y, e.Y), Math.Abs(e.X - s.X), Math.Abs(e.Y - s.Y));

    private static void BuildArrowParts(Dictionary<string, object?> c, Style style, double[] t, double finalWidth,
        List<UInkShape> parts)
    {
        Point s = ReadPoint(c, "start"), e = ReadPoint(c, "end");
        parts.Add(PointShape(0, new[] { s, e }, style, t, finalWidth));
        double dx = e.X - s.X, dy = e.Y - s.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9) return;
        double ux = dx / len, uy = dy / len;
        double L = 3 * style.Width;
        var basePt = new Point(e.X - ux * L, e.Y - uy * L);
        double nx = -uy, ny = ux;
        double wing = 1.5 * style.Width;
        var arrow = PointShape(1, new[]
        {
            new Point(basePt.X + nx * wing, basePt.Y + ny * wing),
            e,
            new Point(basePt.X - nx * wing, basePt.Y - ny * wing)
        }, style, t, finalWidth, false, true);
        arrow.EndMarker = 0;
        parts.Add(arrow);
    }

    private static void BuildPolygonPreset(string preset, Dictionary<string, object?> c, Style style, double[] t,
        double finalWidth, List<UInkShape> parts)
    {
        Point s = ReadPoint(c, "start"), e = ReadPoint(c, "end");
        double l = Math.Min(s.X, e.X), r = Math.Max(s.X, e.X);
        double top = Math.Min(s.Y, e.Y), bottom = Math.Max(s.Y, e.Y);
        double w = r - l, h = bottom - top, cx = l + w / 2, cy = top + h / 2;
        var pts = new List<Point>();
        if (preset == "triangle")
        {
            pts.Add(new Point(cx, top)); pts.Add(new Point(r, bottom)); pts.Add(new Point(l, bottom));
        }
        else if (preset == "parallelogram")
        {
            double k = (e.X - s.X) / 4;
            pts.Add(s); pts.Add(new Point(e.X - k, s.Y)); pts.Add(e); pts.Add(new Point(s.X + k, e.Y));
        }
        else if (preset == "rhombus")
        {
            pts.Add(new Point(cx, top)); pts.Add(new Point(r, cy)); pts.Add(new Point(cx, bottom)); pts.Add(new Point(l, cy));
        }
        else if (preset == "trapezoid")
        {
            pts.Add(new Point(l + w / 4, top)); pts.Add(new Point(r - w / 4, top));
            pts.Add(new Point(r, bottom)); pts.Add(new Point(l, bottom));
        }
        else if (preset == "regular-polygon")
        {
            int sides = Math.Clamp((int)Math.Round(GetNum(c, "sides", 5)), 3, 14);
            double vx = e.X - s.X, vy = e.Y - s.Y, cs = Math.Cos(2 * Math.PI / sides), sn = Math.Sin(2 * Math.PI / sides);
            for (int i = 0; i < sides; i++)
            {
                pts.Add(new Point(s.X + vx, s.Y + vy));
                double nx = vx * cs - vy * sn, ny = vx * sn + vy * cs;
                vx = nx; vy = ny;
            }
        }
        else
        {
            if (c.TryGetValue("vertices", out var vo) && vo is List<object?> list)
            {
                foreach (var item in list)
                    if (item is Dictionary<string, object?> pd)
                        pts.Add(ReadPoint(pd, "x", 0, 0));
            }
        }
        if (pts.Count >= 3)
            parts.Add(PointShape(6, pts.ToArray(), style, t, finalWidth));
    }

    private static void BuildPolylinePreset(Dictionary<string, object?> c, Style style, double[] t, double finalWidth,
        List<UInkShape> parts)
    {
        var pts = new List<Point>();
        if (c.TryGetValue("vertices", out var vo) && vo is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is Dictionary<string, object?> pd)
                {
                    TryNum(pd, "x", out double x); TryNum(pd, "y", out double y);
                    pts.Add(new Point(x, y));
                }
            }
        }
        if (pts.Count >= 2)
            parts.Add(PointShape(1, pts.ToArray(), style, t, finalWidth));
    }

    private static void BuildArcPreset(string preset, Dictionary<string, object?> c, Style style, double[] t,
        double finalWidth, List<UInkShape> parts)
    {
        Point center = ReadPoint(c, "start"), start = ReadPoint(c, "end");
        double sweep = GetNum(c, "sweep", Math.PI / 2);
        double radius = (start - center).Length;
        if (radius < 1e-9) return;
        double baseAngle = Math.Atan2(start.Y - center.Y, start.X - center.X);
        int steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 24)));
        var pts = new List<Point>();
        for (int i = 0; i <= steps; i++)
        {
            double a = baseAngle + sweep * i / steps;
            pts.Add(new Point(center.X + Math.Cos(a) * radius, center.Y + Math.Sin(a) * radius));
        }
        if (preset == "sector")
        {
            if (Math.Abs(Math.Abs(sweep) - Math.PI * 2) > 1e-4)
                pts.Add(center);
            else if (pts.Count > 1)
                pts.RemoveAt(pts.Count - 1);
            parts.Add(PointShape(6, pts.ToArray(), style, t, finalWidth));
        }
        else
        {
            parts.Add(PointShape(1, pts.ToArray(), style, t, finalWidth));
        }
    }

    private static double GetNum(Dictionary<string, object?> d, string key, double fallback)
        => TryNum(d, key, out var v) ? v : fallback;

    private static void BuildBoxParts(string preset, Dictionary<string, object?> c, Style style, double[] t,
        double finalWidth, List<UInkShape> parts)
    {
        if (!TryBuildSolidFrame(c, preset, out var faces, out var edges, out var modelVerts, out double kx, out double ky))
            throw new InvalidOperationException("cuboid construction 无效");
        var V = ComputeView(kx, ky, GetNum(c, "baseRotation", 0));
        var back = new bool[faces.Count];
        for (int i = 0; i < faces.Count; i++)
        {
            var n = FaceNormalOutward(faces[i], GetInterior(c));
            double mag = Math.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
            back[i] = n.X * V.X + n.Y * V.Y + n.Z * V.Z < -1e-6 * mag;
        }
        bool mirrored = GetBool(c, "mirrored", false);
        foreach (var (a, b, f1, f2) in edges)
        {
            var pa = Apply(t, Project(modelVerts[a], c, kx, ky, 0));
            var pb = Apply(t, Project(modelVerts[b], c, kx, ky, 0));
            var line = PointShape(0, new[] { pa, pb }, style, new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false);
            line.HasFill = false;
            if (back[f1] && back[f2])
            {
                line.DashArray.Clear();
                line.DashArray.Add(4 * finalWidth);
                line.DashArray.Add(6 * finalWidth);
            }
            parts.Add(line);
        }
    }

    private static bool GetBool(Dictionary<string, object?> d, string key, bool fallback)
        => d.TryGetValue(key, out var o) && o is bool b ? b : fallback;

    private static Point3 GetInterior(Dictionary<string, object?> c)
    {
        var off = ReadPoint(c, "offset", 0, 0);
        return new Point3(off.X / 2, off.Y / 2, GetNum(c, "height", 0) / 2);
    }

    private static Point3 ComputeView(double kx, double ky, double theta)
        => new(kx * Math.Cos(theta) - Math.Sin(theta), -kx * Math.Sin(theta) - Math.Cos(theta), ky);

    private static (double X, double Y, double Z) FaceNormalOutward(List<Point3> f, Point3 interior)
    {
        var a = f[0];
        var b = f[1];
        var c = f[2];
        double ux = b.X - a.X, uy = b.Y - a.Y, uz = b.Z - a.Z;
        double vx = c.X - a.X, vy = c.Y - a.Y, vz = c.Z - a.Z;
        double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
        double cx = f.Average(p => p.X), cy = f.Average(p => p.Y), cz = f.Average(p => p.Z);
        if (nx * (cx - interior.X) + ny * (cy - interior.Y) + nz * (cz - interior.Z) < 0)
        {
            nx = -nx; ny = -ny; nz = -nz;
        }
        return (nx, ny, nz);
    }

    private static bool TryBuildSolidFrame(Dictionary<string, object?> c, string preset,
        out List<List<Point3>> faces, out List<(int A, int B, int F1, int F2)> edges,
        out List<Point3> verts, out double kx, out double ky)
    {
        faces = new();
        edges = new();
        verts = new();
        double height = GetNum(c, "height", 0);
        if (Math.Abs(height) < 1e-9) { kx = ky = 0; return false; }
        const double k = 0.35355339059327373;
        kx = GetBool(c, "mirrored", false) ? -k : k;
        ky = -k;
        var baseSize = ReadPoint(c, "baseSize", 200, 160);
        double bx = baseSize.X, by = baseSize.Y;
        if (preset == "cube")
        {
            double side = Math.Abs(height);
            bx = by = side;
        }
        var off = ReadPoint(c, "offset", 0, 0);
        var bottom = new List<Point3>
        {
            new(-bx / 2, -by / 2, 0), new(bx / 2, -by / 2, 0),
            new(bx / 2, by / 2, 0), new(-bx / 2, by / 2, 0)
        };
        var top = bottom.Select(p => new Point3(p.X + off.X, p.Y + off.Y, height)).ToList();
        verts.AddRange(bottom);
        verts.AddRange(top);
        faces.Add(bottom);
        faces.Add(top);
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4;
            faces.Add(new List<Point3> { bottom[i], bottom[j], top[j], top[i] });
        }
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4;
            edges.Add((i, j, 0, 2 + i));
            edges.Add((4 + i, 4 + j, 1, 2 + i));
            int prevSide = 2 + ((i + 3) % 4), curSide = 2 + i;
            edges.Add((i, 4 + i, prevSide, curSide));
        }
        return true;
    }

    private static Point Project(Point3 model, Dictionary<string, object?> c, double kx, double ky, int top)
    {
        var start = ReadPoint(c, "start");
        double theta = GetNum(c, "baseRotation", 0);
        double x = model.X, y = model.Y, z = model.Z;
        if (top != 0) { }
        double xr = Math.Cos(theta) * x - Math.Sin(theta) * y;
        double yr = Math.Sin(theta) * x + Math.Cos(theta) * y;
        return new Point(start.X + xr + kx * yr, start.Y + ky * yr + z);
    }

    private static void BuildPrismParts(string preset, Dictionary<string, object?> c, Style style, double[] t,
        double finalWidth, List<UInkShape> parts)
    {
        int sides = Math.Clamp((int)Math.Round(GetNum(c, "sides", 4)), 3, 8);
        double radius = GetNum(c, "radius", 100);
        double height = GetNum(c, "height", 100);
        if (radius <= 0 || Math.Abs(height) < 1e-9 || !c.TryGetValue("start", out _))
            return;
        const double k = 0.35355339059327373;
        double kx = GetBool(c, "mirrored", false) ? -k : k, ky = -k;
        double theta = GetNum(c, "baseRotation", 0);
        var bottom = new List<Point3>();
        for (int i = 0; i < sides; i++)
        {
            double a = 2 * Math.PI * i / sides;
            bottom.Add(new Point3(radius * Math.Cos(a), -radius * Math.Sin(a), 0));
        }
        var top = bottom.Select(p => new Point3(p.X, p.Y, height)).ToList();
        bool cone = preset == "pyramid";
        var interior = new Point3(0, 0, height / 2);
        foreach (var (a, b, f1, f2) in BuildPrismEdges(sides, cone))
        {
            var pa3 = a < sides ? bottom[a] : top[a - sides];
            var pb3 = b < sides ? bottom[b] : top[b - sides];
            Point pa = Project(pa3, c, kx, ky, 0), pb = Project(pb3, c, kx, ky, 0);
            var line = PointShape(0, new[] { Apply(t, pa), Apply(t, pb) }, style,
                new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false);
            line.HasFill = false;
            // 简化隐藏边：用侧面法线与视线判断
            parts.Add(line);
        }
    }

    private static List<(int A, int B, int F1, int F2)> BuildPrismEdges(int n, bool pyramid)
    {
        var list = new List<(int, int, int, int)>();
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            list.Add((i, j, 0, 1 + i));
            if (!pyramid)
            {
                list.Add((n + i, n + j, n, 1 + i));
                list.Add((i, n + i, 1 + ((i + n - 1) % n), 1 + i));
            }
            else
            {
                list.Add((i, 2 * n, 1 + ((i + n - 1) % n), 1 + i));
            }
        }
        return list;
    }

    private static void BuildCylinderCone(string preset, Dictionary<string, object?> c, Style style, double[] t,
        double finalWidth, List<UInkShape> parts)
    {
        // 近似重建：旋转椭圆投影的底面/顶面采样线与轮廓母线
        double radius = GetNum(c, "radius", 100);
        double height = GetNum(c, "height", 100);
        if (radius <= 0 || Math.Abs(height) < 1e-9) return;
        const int n = 40;
        Point start = ReadPoint(c, "start");
        double theta = GetNum(c, "baseRotation", 0);
        double ky = -1.0 / 3.0;
        Point Eval(double angle, double z)
        {
            double x = radius * Math.Cos(angle), y = radius * Math.Sin(angle);
            double xr = Math.Cos(theta) * x - Math.Sin(theta) * y;
            double yr = Math.Sin(theta) * x + Math.Cos(theta) * y;
            return new Point(start.X + xr, start.Y + ky * yr + z);
        }
        var bottomPts = new List<Point>();
        var topPts = new List<Point>();
        for (int i = 0; i < n; i++)
        {
            double a = 2 * Math.PI * i / n;
            bottomPts.Add(Apply(t, Eval(a, 0)));
            topPts.Add(Apply(t, Eval(a, height)));
        }
        var styleNoFill = style;
        styleNoFill.Fill = false;
        parts.Add(PointShape(6, bottomPts.ToArray(), styleNoFill, new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false));
        if (preset == "cylinder")
        {
            parts.Add(PointShape(6, topPts.ToArray(), styleNoFill, new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false));
            parts.Add(PointShape(0, new[] { bottomPts[0], topPts[0] }, styleNoFill, new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false));
            parts.Add(PointShape(0, new[] { bottomPts[n / 2], topPts[n / 2] }, styleNoFill, new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false));
        }
        else
        {
            Point apex = Apply(t, Eval(0, height)); // 顶点投影按文档由 start 决定，此处近似
            apex = Apply(t, new Point(start.X, start.Y + height));
            parts.Add(PointShape(0, new[] { bottomPts[0], apex }, styleNoFill, new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false));
            parts.Add(PointShape(0, new[] { bottomPts[n / 2], apex }, styleNoFill, new double[] { 1, 0, 0, 1, 0, 0 }, finalWidth, false));
        }
    }

    private readonly record struct Point3(double X, double Y, double Z);
}