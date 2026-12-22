using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using SchoolPdf.Models;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Services;

// UInk 1.1 完整级 + Inkeys 附加级：解析校验、运行时合成（图层/对象层/renderOnlyWhenLatest/多设备窗口叠加）与页面元数据。
public static partial class UInkSerializer
{
    private sealed class RuntimeBlock
    {
        public int Kind; // 0 占位/边界, 3 Ink, 4 Media, 5 Shape, 6 Clear
        public bool IsErase;
        public bool RenderOnlyWhenLatest;
        public List<Stroke> Strokes = new();
        public List<UInkShape> Shapes = new();
        public UInkMedia? Media;
        public int UndoId;
        public ContentEntry? Entry;
    }

    private sealed class ObjectPending
    {
        public string Id = "";
        public long Revision = 1;
        public string Preset = "";
        public int PartCount;
        public double[]? Transform;
        public Dictionary<string, object?>? Construction;
        public Dictionary<string, object?>? Style;
        public int Aux;
        public int RootUndoId;
        public readonly List<UInkShape> Parts = new();
        public readonly List<RuntimeBlock> PartBlocks = new();
    }

    private static ImportResult ApplyFull(byte[] data, IList<PageModel> pages, string? sourceFilePath)
    {
        var result = new ImportResult();
        try
        {
            if (!ParseDocument(data, out var doc, out string error))
            {
                result.Error = error;
                return result;
            }

            result.Version = doc.Version;
            result.PageCount = doc.Pages.Count;
            result.HasFallback = doc.HasAnyFallback;
            result.IsTruncated = doc.IsTruncated;
            result.HasCorruption = doc.HasCorruption;
            result.ValidPrefixBytes = doc.ValidPrefixBytes;

            var extra = UInkExtraPackage.TryOpen(sourceFilePath);
            for (int i = 0; i < pages.Count; i++)
                ResetPageForUInk(pages[i]);

            for (int i = 0; i < doc.Pages.Count && i < pages.Count; i++)
            {
                var display = doc.Pages[i];
                var target = pages[i];
                var workspace = doc.Workspaces.FirstOrDefault(w => w.Guid == display.WorkspaceKey);
                ApplyPageMetadata(doc, display, workspace, target);
                ApplyLayersToPage(doc, display.Layers, target, extra, display.Layers.Count == 1,
                    out bool hasInkeys, out int strokeCount, out int shapeCount, out int mediaCount);
                if (hasInkeys) doc.HasInkeysFeatures = true;
                result.StrokeCount += strokeCount;
                result.ShapeCount += shapeCount;
                result.MediaCount += mediaCount;
            }

            BuildFullCompositions(doc, pages, extra);

            result.NeedsSaveAs = doc.NeedsSaveAs;
            result.Note = BuildImportNote(doc, result);
            var slideWarnings = new List<string>();
            for (int i = 0; i < doc.Pages.Count && i < pages.Count; i++)
            {
                string? warning = pages[i].UInkSlideWarning;
                if (!string.IsNullOrWhiteSpace(warning) && !slideWarnings.Contains(warning!))
                    slideWarnings.Add(warning!);
            }
            if (slideWarnings.Count > 0)
            {
                string extraNote = string.Join("；", slideWarnings);
                result.Note = string.IsNullOrWhiteSpace(result.Note)
                    ? "；" + extraNote + "。"
                    : result.Note.TrimEnd('。') + "；" + extraNote + "。";
            }
            return result;
        }
        catch (Exception ex)
        {
            result.Error = "读取 UInk 失败：" + ex.Message;
            return result;
        }
    }

    private static void ResetPageForUInk(PageModel page)
    {
        page.Strokes.Clear();
        page.Shapes.Clear();
        page.MediaItems.Clear();
        page.UInkUndoSnapshots.Clear();
        page.ObjectGroups.Clear();
        page.UInkHiddenStrokes.Clear();
        page.UInkHiddenShapes.Clear();
        page.Background = new UInkBackground();
        page.UInkComposition = null;
        page.UInkPageGuid = null;
        page.UInkWorkspaceType = 1;
        page.UInkWorkspaceHostId = null;
        page.UInkWorkspaceCurrentPageIndex = 0;
        page.UInkWorkspaceGuid = null;
        page.UInkDeviceGuid = null;
        page.UInkPageState = 0;
        page.UInkPageKind = 0;
        page.UInkBinding = 0;
        page.UInkSlideId = null;
        page.UInkSlideBound = true;
        page.UInkSlideWarning = null;
        page.UInkPageNumber = 0;
        page.UInkViewportX = 0;
        page.UInkViewportY = 0;
        page.UInkViewportScale = 1;
    }

    private static void ApplyPageMetadata(ParsedDocument doc, DisplayPage display, WorkspaceEntry? workspace, PageModel target)
    {
        var meta = display.Layers.Count > 0 ? display.Layers[0] : null;
        target.UInkPageGuid = display.PageGuidValid ? display.PageGuid : null;
        target.UInkWorkspaceType = NormalizeWorkspaceType(workspace?.Type ?? 0);
        target.UInkWorkspaceHostId = workspace?.HostId;
        target.UInkWorkspaceCurrentPageIndex = workspace?.CurrentPageIndex ?? 0;
        target.UInkWorkspaceGuid = string.IsNullOrEmpty(display.WorkspaceKey) ? null : display.WorkspaceKey;
        target.UInkDeviceGuid = string.IsNullOrEmpty(display.DeviceKey) ? null : display.DeviceKey;
        target.UInkPageState = meta?.PageState ?? display.PageState;
        target.UInkPageKind = meta?.PageKind ?? display.PageKind;
        target.UInkBinding = meta?.Binding ?? display.Binding;
        target.UInkSlideId = meta?.SlideId ?? display.SlideId;
        target.UInkPageNumber = display.PageNumber;
        target.UInkViewportX = meta?.ViewportX ?? 0;
        target.UInkViewportY = meta?.ViewportY ?? 0;
        target.UInkViewportScale = meta?.ViewportScale ?? 1.0;
        target.UInkSlideBound = true;
        target.UInkSlideWarning = null;

        if (target.UInkWorkspaceType == 2 && !doc.WorkspacesImplicit)
        {
            int normalCount = doc.Pages.Count(p => p.PageState != 1);
            if (target.UInkWorkspaceCurrentPageIndex < 0
                || (normalCount > 0 && target.UInkWorkspaceCurrentPageIndex >= normalCount))
            {
                doc.HasInvalidFields = true;
                target.UInkSlideWarning = "currentPageIndex 越界，显示第 1 页";
                target.UInkWorkspaceCurrentPageIndex = 0;
            }
            if (target.UInkBinding == 0)
            {
                if (string.IsNullOrEmpty(target.UInkSlideId))
                {
                    target.UInkSlideBound = false;
                    target.UInkSlideWarning ??= "缺少 SlideID，幻灯片未绑定";
                }
                else
                {
                    // B 线主机尚未连接 PPT 宿主：保留 SlideID，不伪附着。
                    target.UInkSlideBound = false;
                    target.UInkSlideWarning ??= "未找到 SlideID 对应幻灯片，已保留为未绑定";
                }
            }
            else if (target.UInkBinding == 1)
            {
                target.UInkSlideBound = true;
            }
        }
    }

    private static int NormalizeWorkspaceType(int raw)
    {
        if (raw == 0) return 0;
        if (raw == 2) return 2;
        return 1; // 1 白板；3–127 保留按白板；128+ 私有按白板显示，保留原值由写回/提示处理
    }

    // ══════════════════════════ 字段检查（完整级） ══════════════════════════

    private static string? ReadScalarId(object? node, ParsedDocument doc)
    {
        if (node is null) return null;
        if (node is string s)
            return s.Length > 0 ? s : null;
        try
        {
            if (MpValues.AsInt(node) is { } i) return i.ToString(CultureInfo.InvariantCulture);
            if (node is long l) return l.ToString(CultureInfo.InvariantCulture);
            if (node is ulong ul) return ul.ToString(CultureInfo.InvariantCulture);
            if (node is uint ui) return ui.ToString(CultureInfo.InvariantCulture);
        }
        catch { }
        doc.HasInvalidFields = true;
        return null;
    }

    private static int CheckInkMapFull(Dictionary<string, object?> map, ParsedDocument doc)
    {
        HasUnknownKeys(map, InkKeys, doc);
        if (!TryRequiredInt(map, "contentId") || !TryRequiredInt(map, "undoId"))
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        int? inkType = MpValues.AsInt(map.TryGetValue("inkType", out var it) ? it : null);
        if (inkType is null)
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        if (inkType.Value is not (0 or 1 or 2 or 3))
            doc.HasUnknownInkType = true;

        if (!TryParseColorFull(map.TryGetValue("color", out var cn) ? cn : null, out _, doc))
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        if (map.TryGetValue("opacity", out var op) && op is not null)
        {
            var f = MpValues.AsFloat(op);
            if (f is null) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("texture", out var tx) && tx is not null && MpValues.AsInt(tx) is null)
            doc.HasInvalidFields = true;
        if (map.TryGetValue("renderOnlyWhenLatest", out var rol) && rol is not null && MpValues.AsBool(rol) is null)
            doc.HasInvalidFields = true;

        var points = MpValues.AsList(map.TryGetValue("points", out var pn) ? pn : null);
        if (points is null || points.Count == 0)
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        foreach (var item in points)
        {
            var pm = MpValues.AsMap(item);
            if (pm is null)
            {
                doc.HasInvalidFields = true;
                return -1;
            }
            HasUnknownKeys(pm, PointKeys, doc);
            double? x = MpValues.AsDouble(pm.TryGetValue("x", out var xv) ? xv : null);
            double? y = MpValues.AsDouble(pm.TryGetValue("y", out var yv) ? yv : null);
            double? w = MpValues.AsDouble(pm.TryGetValue("width", out var wv) ? wv : null);
            if (x is null || y is null || w is null || !IsFinite(x.Value) || !IsFinite(y.Value)
                || !IsFinite(w.Value) || w.Value <= 0)
            {
                doc.HasInvalidFields = true;
                return -1;
            }
            bool hasColor = pm.ContainsKey("color") && pm["color"] is not null;
            bool hasOpacity = pm.TryGetValue("opacity", out var pop) && pop is not null;
            if (hasColor != hasOpacity)
            {
                doc.HasInvalidFields = true; // 点级锚点必须成对，否则忽略
            }
            else if (hasColor)
            {
                if (!TryParseColorFull(pm["color"], out _, doc)) doc.HasInvalidFields = true;
                var pf = MpValues.AsFloat(pm["opacity"]);
                if (pf is null || !IsFinite(pf.Value) || pf.Value < 0 || pf.Value > 1)
                    doc.HasInvalidFields = true;
            }
        }

        if (map.TryGetValue("nib", out var nibObj) && nibObj is not null)
        {
            if (MpValues.AsMap(nibObj) is { } nibMap)
            {
                HasUnknownKeys(nibMap, NibKeys, doc);
                if (nibMap.TryGetValue("shape", out var sh) && sh is not null
                    && (MpValues.AsInt(sh) is not { } shape || shape is not (0 or 1)))
                    doc.HasInvalidFields = true;
                else if (nibMap.TryGetValue("shape", out var sh2) && sh2 is null)
                    doc.HasInvalidFields = true;
                if (nibMap.TryGetValue("orientation", out var ori) && ori is not null
                    && (MpValues.AsInt(ori) is not { } orientation || orientation is not (0 or 1)))
                    doc.HasInvalidFields = true;
                else if (nibMap.TryGetValue("orientation", out var ori2) && ori2 is null)
                    doc.HasInvalidFields = true;
                if (nibMap.TryGetValue("aspect", out var asp) && asp is not null)
                {
                    var aspectValue = MpValues.AsFloat(asp);
                    if (aspectValue is null || !IsFinite(aspectValue.Value) || aspectValue.Value <= 0)
                        doc.HasInvalidFields = true;
                }
                else if (nibMap.ContainsKey("aspect"))
                {
                    doc.HasInvalidFields = true;
                }
            }
            else
            {
                doc.HasInvalidFields = true;
            }
        }
        if (map.TryGetValue("cap", out var capObj) && capObj is not null)
        {
            int? cap = MpValues.AsInt(capObj);
            if (cap is null || cap is < 0 or > 2)
                doc.HasInvalidFields = true;
        }
        return inkType.Value == 0 ? 0 : 1;
    }

    private static int CheckShapeMapFull(Dictionary<string, object?> map, ParsedDocument doc)
    {
        int core = CheckShapeMap(map, doc);
        if (core != 1) return core;

        if (map.TryGetValue("shapeType", out var stv) && MpValues.AsInt(stv) == 2
            && MpValues.AsMap(map.TryGetValue("geometry", out var gv) ? gv : null) is { } geo)
        {
            bool hasX = geo.TryGetValue("cornerRadiusX", out var crx) && crx is not null;
            bool hasY = geo.TryGetValue("cornerRadiusY", out var cry) && cry is not null;
            if (hasX != hasY)
            {
                doc.HasInvalidFields = true;
            }
            else if (hasX)
            {
                var fx = MpValues.AsFloat(crx);
                var fy = MpValues.AsFloat(cry);
                if (fx is null || fy is null || !IsFinite(fx.Value) || !IsFinite(fy.Value)
                    || fx.Value < 0 || fy.Value < 0)
                    doc.HasInvalidFields = true;
            }
        }

        if (map.TryGetValue("stroke", out var so))
        {
            if (so is null) { }
            else if (MpValues.AsMap(so) is { } strokeMap)
            {
                ValidateStrokeExtrasFull(strokeMap, doc);
            }
            else doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("fill", out var fo) && fo is not null)
        {
            if (MpValues.AsMap(fo) is { } fillMap)
            {
                if (fillMap.TryGetValue("fillType", out var ft) && ft is not null)
                {
                    if (MpValues.AsInt(ft) is null || MpValues.AsInt(ft) != 0)
                        doc.HasInvalidFields = true;
                }
            }
            else doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("renderOnlyWhenLatest", out var rol) && rol is not null && MpValues.AsBool(rol) is null)
            doc.HasInvalidFields = true;
        if (map.TryGetValue("object", out var obj) && obj is not null)
        {
            if (MpValues.AsMap(obj) is { } om)
                HasUnknownKeys(om, ObjectKeys, doc);
            else
                doc.HasInvalidFields = true;
        }
        return 1;
    }

    private static void ValidateStrokeExtrasFull(Dictionary<string, object?> map, ParsedDocument doc)
    {
        if (map.TryGetValue("lineCap", out var lc) && lc is not null
            && (MpValues.AsInt(lc) is not { } cap || cap is < 0 or > 2))
            doc.HasInvalidFields = true;
        if (map.TryGetValue("lineJoin", out var lj) && lj is not null
            && (MpValues.AsInt(lj) is not { } join || join is < 0 or > 2))
            doc.HasInvalidFields = true;
        if (map.TryGetValue("startMarker", out var sm) && sm is not null
            && (MpValues.AsInt(sm) is not { } startMarker || startMarker is not (0 or 1)))
            doc.HasInvalidFields = true;
        if (map.TryGetValue("endMarker", out var em) && em is not null
            && (MpValues.AsInt(em) is not { } endMarker || endMarker is not (0 or 1)))
            doc.HasInvalidFields = true;
        if (map.TryGetValue("dashOffset", out var dfo) && dfo is not null)
        {
            var off = MpValues.AsFloat(dfo);
            if (off is null || !IsFinite(off.Value)) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("dashArray", out var daObj) && daObj is not null)
        {
            if (daObj is List<object?> dash && dash.Count >= 2 && dash.Count % 2 == 0)
            {
                bool anyPositive = false;
                foreach (var d in dash)
                {
                    var f = MpValues.AsFloat(d);
                    if (f is null || !IsFinite(f.Value) || f.Value < 0)
                        doc.HasInvalidFields = true;
                    else if (f.Value > 0) anyPositive = true;
                }
                if (!anyPositive) doc.HasInvalidFields = true;
            }
            else
            {
                doc.HasInvalidFields = true;
            }
        }
    }

    private static int CheckMediaMapFull(Dictionary<string, object?> map, ParsedDocument doc)
    {
        HasUnknownKeys(map, MediaKeys, doc);
        if (!TryRequiredInt(map, "contentId") || !TryRequiredInt(map, "undoId"))
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        string? path = MpValues.AsString(map.TryGetValue("path", out var pv) ? pv : null);
        string? mime = MpValues.AsString(map.TryGetValue("mimeType", out var mv) ? mv : null);
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(mime))
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        bool visual = mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mime, "application/pdf", StringComparison.OrdinalIgnoreCase);
        bool audio = mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
        if (!visual && !audio)
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        if (visual)
        {
            if (!TryGetPositive(map, "width", out _) || !TryGetPositive(map, "height", out _))
            {
                doc.HasInvalidFields = true;
                return -1;
            }
        }
        if (map.TryGetValue("width", out var wv) && wv is not null)
        {
            var w = MpValues.AsDouble(wv);
            if (w is null || !IsFinite(w.Value) || w.Value < 0) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("height", out var hv) && hv is not null)
        {
            var h = MpValues.AsDouble(hv);
            if (h is null || !IsFinite(h.Value) || h.Value < 0) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("transform", out var tv) && tv is not null)
        {
            if (!TryReadMatrix6(tv, out _)) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("opacity", out var ov) && ov is not null)
        {
            var o = MpValues.AsFloat(ov);
            if (o is null || !IsFinite(o.Value)) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("fit", out var fv) && fv is not null)
        {
            int? fit = MpValues.AsInt(fv);
            if (fit is null || fit < 0 || fit > 3) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("crop", out var cv) && cv is not null)
        {
            if (MpValues.AsMap(cv) is { } cropMap)
            {
                HasUnknownKeys(cropMap, CropKeys, doc);
                if (!TryGetFinite(cropMap, "x", out _) || !TryGetFinite(cropMap, "y", out _)
                    || !TryGetPositive(cropMap, "width", out _) || !TryGetPositive(cropMap, "height", out _))
                    doc.HasInvalidFields = true;
            }
            else doc.HasInvalidFields = true;
        }
        foreach (string intKey in new[] { "pageCount", "pageIndex" })
        {
            if (map.TryGetValue(intKey, out var iv) && iv is not null)
            {
                if (MpValues.AsInt(iv) is not { } value || value < 0) doc.HasInvalidFields = true;
            }
        }
        foreach (string boolKey in new[] { "autoplay", "loop", "renderOnlyWhenLatest" })
        {
            if (map.TryGetValue(boolKey, out var bv) && bv is not null && MpValues.AsBool(bv) is null)
                doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("volume", out var volObj) && volObj is not null)
        {
            var vol = MpValues.AsFloat(volObj);
            if (vol is null || !IsFinite(vol.Value)) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("startTime", out var stObj) && stObj is not null)
        {
            var st = MpValues.AsFloat(stObj);
            if (st is null || !IsFinite(st.Value) || st.Value < 0) doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("playbackRate", out var prObj) && prObj is not null)
        {
            var pr = MpValues.AsFloat(prObj);
            if (pr is null || !IsFinite(pr.Value) || pr.Value <= 0) doc.HasInvalidFields = true;
        }
        return 1;
    }

    private static bool TryReadMatrix6(object? node, out double[] matrix)
    {
        matrix = new double[] { 1, 0, 0, 1, 0, 0 };
        if (MpValues.AsList(node) is not { } list || list.Count != 6)
            return false;
        for (int i = 0; i < 6; i++)
        {
            var f = MpValues.AsFloat(list[i]);
            if (f is null || !IsFinite(f.Value))
                return false;
            matrix[i] = f.Value;
        }
        return true;
    }

    private static bool TryParseColorFull(object? node, out UInkColor color, ParsedDocument? doc = null)
    {
        color = UInkColor.FromColor(Colors.Black);
        if (MpValues.AsMap(node) is not { } cm)
            return false;
        if (doc is not null) HasUnknownKeys(cm, ColorKeys, doc);
        int? fallback = MpValues.AsInt(cm.TryGetValue("fallback", out var fb) ? fb : null);
        if (fallback is null || fallback < 0 || fallback > 0xFFFFFF)
        {
            if (doc is not null) doc.HasInvalidFields = true;
            return false;
        }
        var baseColor = Color.FromRgb((byte)((fallback.Value >> 16) & 0xFF),
            (byte)((fallback.Value >> 8) & 0xFF), (byte)(fallback.Value & 0xFF));
        bool hasSpace = cm.TryGetValue("space", out var spaceObj) && spaceObj is not null;
        bool hasComp = cm.TryGetValue("components", out var compObj) && compObj is not null;
        if (hasSpace || hasComp)
        {
            string? space = MpValues.AsString(spaceObj);
            var comps = MpValues.AsList(compObj);
            bool valid = space is "srgb" or "scrgb" && comps is { Count: 3 };
            float[]? vals = null;
            if (valid)
            {
                vals = new float[3];
                for (int i = 0; i < 3; i++)
                {
                    var f = MpValues.AsFloat(comps![i]);
                    if (f is null || !IsFinite(f.Value))
                    {
                        valid = false;
                        break;
                    }
                    vals[i] = f.Value;
                }
                if (valid && space == "srgb" && vals!.Any(v => v < 0f || v > 1f))
                    valid = false;
            }
            if (!valid)
            {
                if (doc is not null) doc.HasInvalidFields = true;
                color = UInkColor.FromColor(baseColor);
                return true;
            }
            var parsed = UInkColor.Create(baseColor, space, vals);
            color = parsed.HasExtended ? parsed : UInkColor.FromColor(baseColor);
            if (!parsed.HasExtended && doc is not null) doc.HasInvalidFields = true;
            return true;
        }
        color = UInkColor.FromColor(baseColor);
        return true;
    }

    private static UInkNib ParseNibFull(object? node, ParsedDocument? doc)
    {
        var nib = new UInkNib();
        if (node is null) return nib;
        if (MpValues.AsMap(node) is not { } nibMap)
        {
            if (doc is not null) doc.HasInvalidFields = true;
            return nib;
        }
        if (doc is not null) HasUnknownKeys(nibMap, NibKeys, doc);
        int shape = MpValues.AsInt(nibMap.TryGetValue("shape", out var sv) ? sv : null) ?? 0;
        if (shape is 0 or 1) nib.Shape = shape;
        else if (doc is not null) doc.HasInvalidFields = true;
        double aspect = MpValues.AsFloat(nibMap.TryGetValue("aspect", out var av) ? av : null) ?? 1.0;
        if (IsFinite(aspect) && aspect > 0) nib.Aspect = aspect;
        else if (doc is not null) doc.HasInvalidFields = true;
        int orientation = MpValues.AsInt(nibMap.TryGetValue("orientation", out var ov) ? ov : null) ?? 0;
        if (orientation is 0 or 1) nib.Orientation = orientation;
        else if (doc is not null) doc.HasInvalidFields = true;
        return nib;
    }

    // ══════════════════════════ 构建模型 ══════════════════════════

    private static Stroke? BuildRichStroke(Dictionary<string, object?> map, ParsedDocument doc)
    {
        var ink = new UInkInk
        {
            ContentId = MpValues.AsInt(map.TryGetValue("contentId", out var ci) ? ci : null) ?? 0,
            UndoId = MpValues.AsInt(map.TryGetValue("undoId", out var ui) ? ui : null) ?? 0
        };
        int rawInkType = MpValues.AsInt(map.TryGetValue("inkType", out var it) ? it : null) ?? 1;
        ink.InkType = rawInkType is 0 or 1 or 2 or 3 ? rawInkType : 1;
        if (!TryParseColorFull(map.TryGetValue("color", out var cn) ? cn : null, out var color, doc))
            return null;
        ink.Color = color;
        double opacity = MpValues.AsFloat(map.TryGetValue("opacity", out var op) ? op : null) ?? 1.0;
        ink.Opacity = IsFinite(opacity) ? Math.Clamp(opacity, 0, 1) : 1.0;
        ink.Texture = MpValues.AsInt(map.TryGetValue("texture", out var tx) ? tx : null) ?? 0;
        ink.Nib = ParseNibFull(map.TryGetValue("nib", out var nb) ? nb : null, doc);
        int cap = MpValues.AsInt(map.TryGetValue("cap", out var cv) ? cv : null) ?? 0;
        ink.Cap = cap is 0 or 1 or 2 ? cap : 0;
        ink.RenderOnlyWhenLatest = map.TryGetValue("renderOnlyWhenLatest", out var rol) && MpValues.AsBool(rol) == true;

        if (MpValues.AsList(map.TryGetValue("points", out var ptsObj) ? ptsObj : null) is not { } pts)
            return null;
        double cursorX = 0, cursorY = 0;
        foreach (var item in pts)
        {
            if (MpValues.AsMap(item) is not { } pm) continue;
            double dx = MpValues.AsDouble(pm.TryGetValue("x", out var xv) ? xv : null) ?? 0;
            double dy = MpValues.AsDouble(pm.TryGetValue("y", out var yv) ? yv : null) ?? 0;
            double w = MpValues.AsDouble(pm.TryGetValue("width", out var wv) ? wv : null) ?? 1;
            if (!IsFinite(dx) || !IsFinite(dy)) continue;
            cursorX += dx; // INK-4：首点绝对坐标，后续点为相对前一点的位移，按 float64 累加
            cursorY += dy;
            if (!IsFinite(cursorX) || !IsFinite(cursorY) || !IsFinite(w) || w <= 0)
                continue;
            var point = new UInkInkPoint { X = cursorX, Y = cursorY, Width = w };
            bool hasColor = pm.TryGetValue("color", out var pc) && pc is not null;
            bool hasOpacity = pm.TryGetValue("opacity", out var po) && po is not null;
            if (hasColor && hasOpacity && TryParseColorFull(pc, out var pointColor, doc))
            {
                var pf = MpValues.AsFloat(po);
                if (pf is not null && IsFinite(pf.Value) && pf.Value >= 0 && pf.Value <= 1)
                {
                    point.Color = pointColor;
                    point.Opacity = pf.Value;
                }
            }
            ink.Points.Add(point);
        }
        if (ink.Points.Count == 0) return null;
        return new UInkStroke(ink);
    }

    private static UInkMedia? BuildMedia(Dictionary<string, object?> map, ParsedDocument doc, UInkExtraPackage? extra)
    {
        string? path = MpValues.AsString(map.TryGetValue("path", out var pv) ? pv : null);
        string? mime = MpValues.AsString(map.TryGetValue("mimeType", out var mv) ? mv : null);
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(mime)) return null;
        var media = new UInkMedia
        {
            ContentId = MpValues.AsInt(map.TryGetValue("contentId", out var ci) ? ci : null) ?? 0,
            UndoId = MpValues.AsInt(map.TryGetValue("undoId", out var ui) ? ui : null) ?? 0,
            Path = path,
            MimeType = mime,
            Width = MpValues.AsDouble(map.TryGetValue("width", out var wv) ? wv : null) ?? 0,
            Height = MpValues.AsDouble(map.TryGetValue("height", out var hv) ? hv : null) ?? 0
        };
        if (!IsFinite(media.Width) || media.Width < 0) media.Width = 0;
        if (!IsFinite(media.Height) || media.Height < 0) media.Height = 0;
        if (map.TryGetValue("transform", out var tv) && tv is not null && TryReadMatrix6(tv, out var matrix))
            media.Transform = matrix;
        double opacity = MpValues.AsFloat(map.TryGetValue("opacity", out var ov) ? ov : null) ?? 1.0;
        media.Opacity = IsFinite(opacity) ? Math.Clamp(opacity, 0, 1) : 1.0;
        int fit = MpValues.AsInt(map.TryGetValue("fit", out var fv) ? fv : null) ?? 0;
        media.Fit = fit is >= 0 and <= 3 ? fit : 0;
        if (map.TryGetValue("crop", out var cv) && cv is not null && MpValues.AsMap(cv) is { } cropMap)
        {
            if (TryGetFinite(cropMap, "x", out double cx) && TryGetFinite(cropMap, "y", out double cy)
                && TryGetPositive(cropMap, "width", out double cw) && TryGetPositive(cropMap, "height", out double ch))
                media.Crop = new UInkCrop { X = cx, Y = cy, Width = cw, Height = ch };
        }
        media.PageCount = MpValues.AsInt(map.TryGetValue("pageCount", out var pc) ? pc : null);
        media.PageIndex = MpValues.AsInt(map.TryGetValue("pageIndex", out var pi) ? pi : null);
        media.Autoplay = map.TryGetValue("autoplay", out var ap) && MpValues.AsBool(ap) == true;
        media.Loop = map.TryGetValue("loop", out var lp) && MpValues.AsBool(lp) == true;
        double volume = MpValues.AsFloat(map.TryGetValue("volume", out var vol) ? vol : null) ?? 1.0;
        media.Volume = IsFinite(volume) ? Math.Clamp(volume, 0, 1) : 1.0;
        double start = MpValues.AsFloat(map.TryGetValue("startTime", out var st) ? st : null) ?? 0;
        media.StartTime = IsFinite(start) && start >= 0 ? start : 0;
        double rate = MpValues.AsFloat(map.TryGetValue("playbackRate", out var pr) ? pr : null) ?? 1.0;
        media.PlaybackRate = IsFinite(rate) && rate > 0 ? rate : 1.0;
        media.RenderOnlyWhenLatest = map.TryGetValue("renderOnlyWhenLatest", out var rol) && MpValues.AsBool(rol) == true;
        if (extra is not null)
            extra.Resolve(media);
        else
        {
            media.IsMissing = true;
            media.Status = "缺少 .uink.extra 资源包";
        }
        return media;
    }

    private static UInkShape? BuildShapeFull(Dictionary<string, object?> map, ParsedDocument doc)
    {
        int? shapeTypeValue = MpValues.AsInt(map.TryGetValue("shapeType", out var stv) ? stv : null);
        if (shapeTypeValue is null || shapeTypeValue.Value is < 0 or > 6)
            return null;
        int shapeType = shapeTypeValue.Value;
        if (MpValues.AsMap(map.TryGetValue("geometry", out var gv) ? gv : null) is not { } geometry)
            return null;

        var shape = new UInkShape
        {
            ShapeType = shapeType,
            ContentId = MpValues.AsInt(map.TryGetValue("contentId", out var ci) ? ci : null) ?? 0,
            UndoId = MpValues.AsInt(map.TryGetValue("undoId", out var ui) ? ui : null) ?? 0,
            RenderOnlyWhenLatest = map.TryGetValue("renderOnlyWhenLatest", out var rol) && MpValues.AsBool(rol) == true
        };

        if (shapeType is 0 or 1 or 6)
        {
            var ptList = MpValues.AsList(geometry.TryGetValue("points", out var pts) ? pts : null);
            if (ptList is null) return null;
            foreach (var item in ptList)
            {
                if (MpValues.AsMap(item) is not { } pm) return null;
                if (!TryGetFinite(pm, "x", out double px) || !TryGetFinite(pm, "y", out double py)) return null;
                shape.Points.Add(new Point(px, py));
            }
            int minPoints = shapeType == 0 ? 2 : shapeType == 1 ? 2 : 3;
            if (shapeType == 0 && shape.Points.Count != 2) return null;
            if (shape.Points.Count < minPoints) return null;
        }
        else
        {
            if (!TryGetFinite(geometry, "centerX", out double cx) || !TryGetFinite(geometry, "centerY", out double cy))
                return null;
            shape.CenterX = cx;
            shape.CenterY = cy;
            if (geometry.TryGetValue("rotation", out var rv) && MpValues.AsFloat(rv) is { } rotation && IsFinite(rotation))
                shape.Rotation = rotation;
            switch (shapeType)
            {
                case 2:
                    if (!TryGetPositive(geometry, "width", out double w) || !TryGetPositive(geometry, "height", out double h))
                        return null;
                    shape.Width = w; shape.Height = h;
                    bool hasCrx = geometry.TryGetValue("cornerRadiusX", out var crx) && crx is not null;
                    bool hasCry = geometry.TryGetValue("cornerRadiusY", out var cry) && cry is not null;
                    if (hasCrx && hasCry && MpValues.AsFloat(crx) is { } rx && MpValues.AsFloat(cry) is { } ry
                        && IsFinite(rx) && IsFinite(ry) && rx >= 0 && ry >= 0)
                    {
                        shape.CornerRadiusX = rx;
                        shape.CornerRadiusY = ry;
                    }
                    else if (hasCrx || hasCry || geometry.ContainsKey("cornerRadiusX") || geometry.ContainsKey("cornerRadiusY"))
                    {
                        doc.HasInvalidFields = true;
                    }
                    break;
                case 3:
                    if (!TryGetPositive(geometry, "size", out double size)) return null;
                    shape.Size = size;
                    break;
                case 4:
                    if (!TryGetPositive(geometry, "width", out double ew) || !TryGetPositive(geometry, "height", out double eh))
                        return null;
                    shape.Width = ew; shape.Height = eh;
                    break;
                case 5:
                    if (!TryGetPositive(geometry, "radius", out double radius)) return null;
                    shape.Radius = radius;
                    break;
            }
        }

        bool hasClosedShapeFill = shapeType is 2 or 3 or 4 or 5 or 6;
        if (map.TryGetValue("stroke", out var strokeObj) && MpValues.AsMap(strokeObj) is { } strokeMap)
        {
            if (TryParseStrokeStyleFull(strokeMap, out var style, doc))
            {
                shape.HasStroke = true;
                shape.StrokeColorValue = style.Color;
                shape.StrokeWidth = style.Width;
                shape.StrokeOpacity = style.Opacity;
                shape.LineCap = style.LineCap;
                shape.LineJoin = style.LineJoin;
                shape.DashArray.Clear();
                shape.DashArray.AddRange(style.DashArray);
                shape.DashOffset = style.DashOffset;
                shape.StartMarker = style.StartMarker;
                shape.EndMarker = style.EndMarker;
                if (shapeType is not (0 or 1))
                {
                    if (shape.StartMarker != 0 || shape.EndMarker != 0)
                    {
                        doc.HasInvalidFields = true;
                        shape.StartMarker = 0;
                        shape.EndMarker = 0;
                    }
                }
                else if (shapeType == 1 && shape.Points.Count >= 2
                    && Math.Abs(shape.Points[0].X - shape.Points[^1].X) < 1e-6
                    && Math.Abs(shape.Points[0].Y - shape.Points[^1].Y) < 1e-6)
                {
                    if (shape.StartMarker != 0 || shape.EndMarker != 0)
                    {
                        doc.HasInvalidFields = true;
                        shape.StartMarker = 0;
                        shape.EndMarker = 0;
                    }
                }
            }
            else
            {
                doc.HasInvalidFields = true;
            }
        }
        if (hasClosedShapeFill && map.TryGetValue("fill", out var fillObj) && MpValues.AsMap(fillObj) is { } fillMap)
        {
            if (TryParseFillStyleFull(fillMap, out var fillColor, out double fillOpacity, doc))
            {
                shape.HasFill = true;
                shape.FillColorValue = fillColor;
                shape.FillOpacity = fillOpacity;
            }
            else
            {
                doc.HasInvalidFields = true;
            }
        }
        if (shapeType is 0 or 1)
        {
            shape.HasFill = false;
            if (!shape.HasStroke) return null;
        }
        else if (!shape.HasStroke && !shape.HasFill)
        {
            return null;
        }

        if (map.TryGetValue("object", out var objObj) && objObj is not null)
        {
            if (MpValues.AsMap(objObj) is { } objMap)
            {
                HasUnknownKeys(objMap, ObjectKeys, doc);
                if (!ParseObjectMetaFull(objMap, shape, doc))
                {
                    shape.ObjectMalformed = true;
                    doc.HasInvalidFields = true;
                }
            }
            else
            {
                shape.ObjectMalformed = true;
                doc.HasInvalidFields = true;
            }
        }
        return shape;
    }

    private static bool TryParseStrokeStyleFull(Dictionary<string, object?> map, out FullStrokeStyle style, ParsedDocument doc)
    {
        style = new FullStrokeStyle();
        if (!TryParseColorFull(map.TryGetValue("color", out var cn) ? cn : null, out var color, doc))
            return false;
        style.Color = color;
        if (!TryGetFinite(map, "width", out double width) || width <= 0)
            return false;
        style.Width = width;
        double opacity = MpValues.AsFloat(map.TryGetValue("opacity", out var op) ? op : null) ?? 1.0;
        if (!IsFinite(opacity)) { doc.HasInvalidFields = true; opacity = 1.0; }
        style.Opacity = Math.Clamp(opacity, 0, 1);
        int lineCap = MpValues.AsInt(map.TryGetValue("lineCap", out var lc) ? lc : null) ?? 0;
        if (lineCap is >= 0 and <= 2) style.LineCap = lineCap;
        else { doc.HasInvalidFields = true; style.LineCap = 0; }
        int lineJoin = MpValues.AsInt(map.TryGetValue("lineJoin", out var lj) ? lj : null) ?? 0;
        if (lineJoin is >= 0 and <= 2) style.LineJoin = lineJoin;
        else { doc.HasInvalidFields = true; style.LineJoin = 0; }
        double dashOffset = MpValues.AsFloat(map.TryGetValue("dashOffset", out var dfo) ? dfo : null) ?? 0;
        if (IsFinite(dashOffset)) style.DashOffset = dashOffset;
        else { doc.HasInvalidFields = true; style.DashOffset = 0; }
        if (map.TryGetValue("dashArray", out var daObj) && daObj is not null)
        {
            if (daObj is List<object?> dash && dash.Count >= 2 && dash.Count % 2 == 0)
            {
                var parsed = new List<double>(dash.Count);
                bool valid = true;
                bool anyPositive = false;
                foreach (var item in dash)
                {
                    var f = MpValues.AsFloat(item);
                    if (f is null || !IsFinite(f.Value) || f.Value < 0) { valid = false; break; }
                    if (f.Value > 0) anyPositive = true;
                    parsed.Add(f.Value);
                }
                if (valid && anyPositive) style.DashArray = parsed;
                else doc.HasInvalidFields = true;
            }
            else
            {
                doc.HasInvalidFields = true;
            }
        }
        int startMarker = MpValues.AsInt(map.TryGetValue("startMarker", out var sm) ? sm : null) ?? 0;
        if (startMarker is 0 or 1) style.StartMarker = startMarker;
        else { doc.HasInvalidFields = true; style.StartMarker = 0; }
        int endMarker = MpValues.AsInt(map.TryGetValue("endMarker", out var em) ? em : null) ?? 0;
        if (endMarker is 0 or 1) style.EndMarker = endMarker;
        else { doc.HasInvalidFields = true; style.EndMarker = 0; }
        return true;
    }

    private sealed class FullStrokeStyle
    {
        public UInkColor Color = UInkColor.FromColor(Colors.Black);
        public double Width = 1;
        public double Opacity = 1;
        public int LineCap;
        public int LineJoin;
        public List<double> DashArray = new();
        public double DashOffset;
        public int StartMarker;
        public int EndMarker;
    }

    private static bool TryParseFillStyleFull(Dictionary<string, object?> map, out UInkColor color,
        out double opacity, ParsedDocument doc)
    {
        color = UInkColor.FromColor(Colors.White);
        opacity = 1;
        if (map.TryGetValue("fillType", out var ft) && ft is not null)
        {
            int? fillType = MpValues.AsInt(ft);
            if (fillType is null) return false;
            if (fillType != 0) doc.HasInvalidFields = true; // 未知按 Solid
        }
        if (!TryParseColorFull(map.TryGetValue("color", out var cn) ? cn : null, out color, doc))
            return false;
        double op = MpValues.AsFloat(map.TryGetValue("opacity", out var opObj) ? opObj : null) ?? 1.0;
        if (!IsFinite(op)) { doc.HasInvalidFields = true; op = 1.0; }
        opacity = Math.Clamp(op, 0, 1);
        return true;
    }

    private static bool ParseObjectMetaFull(Dictionary<string, object?> om, UInkShape shape, ParsedDocument doc)
    {
        bool isRef = om.ContainsKey("ref");
        if (isRef)
        {
            string? refRaw = MpValues.AsString(om.TryGetValue("ref", out var rv) ? rv : null);
            if (!IsValidUuid(refRaw)) return false;
            int? partIndex = MpValues.AsInt(om.TryGetValue("partIndex", out var piv) ? piv : null);
            if (partIndex is null or < 0) return false;
            shape.ObjectPartRef = true;
            shape.ObjectRefId = NormalizeUuid(refRaw!);
            shape.ObjectPartIndex = partIndex.Value;
            return true;
        }
        string? idRaw = MpValues.AsString(om.TryGetValue("id", out var iv) ? iv : null);
        if (!IsValidUuid(idRaw)) return false;
        int? revision = MpValues.AsInt(om.TryGetValue("revision", out var rev) ? rev : null);
        int? partCount = MpValues.AsInt(om.TryGetValue("partCount", out var pc) ? pc : null);
        if (revision is null || revision < 1 || partCount is null || partCount < 1) return false;
        shape.ObjectId = NormalizeUuid(idRaw!);
        shape.ObjectRevision = revision.Value;
        shape.ObjectPartCount = partCount.Value;
        shape.ObjectPartIndex = 0;
        shape.ObjectPartRef = false;
        shape.ObjectPreset = MpValues.AsString(om.TryGetValue("preset", out var pv) ? pv : null);
        if (om.TryGetValue("transform", out var tv) && tv is not null)
        {
            if (!TryReadMatrix6(tv, out var matrix)) return false;
            shape.ObjectTransform = matrix;
        }
        if (om.TryGetValue("construction", out var cv) && cv is not null)
        {
            if (MpValues.AsMap(cv) is not { } cm) return false;
            shape.ObjectConstruction = cm;
        }
        if (om.TryGetValue("style", out var sv) && sv is not null)
        {
            if (MpValues.AsMap(sv) is not { } sm) return false;
            shape.ObjectStyle = sm;
        }
        if (om.TryGetValue("aux", out var av) && av is not null)
        {
            int? aux = MpValues.AsInt(av);
            if (aux is null or < 0) return false;
            shape.ObjectAux = aux.Value;
        }
        return true;
    }

    // ══════════════════════════ 图层运行时合成 ══════════════════════════

    private static void ApplyLayersToPage(ParsedDocument doc, List<CanvasEntry> layers, PageModel target,
        UInkExtraPackage? extra, bool captureSnapshots, out bool hasInkeys,
        out int strokeCount, out int shapeCount, out int mediaCount)
    {
        hasInkeys = false;
        strokeCount = 0;
        shapeCount = 0;
        mediaCount = 0;

        double width = 0, height = 0;
        if (doc.Devices.Count > 0 && !doc.DevicesImplicit)
        {
            var dev = doc.Devices.FirstOrDefault(d => d.Guid == layers.FirstOrDefault()?.DeviceKey);
            if (dev is not null) { width = dev.Width; height = dev.Height; }
        }
        if (width <= 0) width = 1920;
        if (height <= 0) height = 1080;

        // 背景：层序从底到上，取最低层中首个声明的背景（若上层也有背景，仍以页面共享背景为准）。
        foreach (var layer in layers.OrderBy(l => l.LayerIndex).ThenBy(l => l.LastOrder))
        {
            if (layer.Background.HasBackground)
            {
                target.Background = layer.Background.Clone();
                break;
            }
        }

        foreach (var layer in layers.OrderBy(l => l.LayerIndex).ThenBy(l => l.LastOrder))
        {
            var blocks = new List<RuntimeBlock>();
            var snapshotsLocal = new List<List<PageInkSnapshot>>();
            bool layerInkeys = false;
            var validEntries = layer.Entries.Where(e => e.BlockType != 0).ToList();
            for (int k = 0; k < validEntries.Count; k++)
            {
                var entry = validEntries[k];
                switch (entry.BlockType)
                {
                    case 3:
                        if (entry.IsErase)
                        {
                            layerInkeys = true;
                            var footprint = BuildEraseFootprint(entry.Map);
                            if (footprint is not null)
                                ApplyEraseToBlocks(footprint, blocks);
                            blocks.Add(new RuntimeBlock { Kind = 0, IsErase = true, UndoId = entry.UndoId, Entry = entry });
                        }
                        else
                        {
                            var stroke = BuildRichStroke(entry.Map, doc);
                            if (stroke is not null)
                            {
                                var ink = stroke is UInkStroke us ? us.Ink : null;
                                blocks.Add(new RuntimeBlock
                                {
                                    Kind = 3,
                                    Strokes = new List<Stroke> { stroke },
                                    RenderOnlyWhenLatest = ink?.RenderOnlyWhenLatest ?? false,
                                    UndoId = entry.UndoId,
                                    Entry = entry
                                });
                            }
                            else
                            {
                                blocks.Add(new RuntimeBlock { Kind = 0, UndoId = entry.UndoId, Entry = entry });
                            }
                        }
                        break;
                    case 5:
                    {
                        var shape = BuildShapeFull(entry.Map, doc);
                        if (shape is not null)
                        {
                            blocks.Add(new RuntimeBlock
                            {
                                Kind = 5,
                                Shapes = new List<UInkShape> { shape },
                                RenderOnlyWhenLatest = shape.RenderOnlyWhenLatest,
                                UndoId = entry.UndoId,
                                Entry = entry
                            });
                        }
                        else
                        {
                            blocks.Add(new RuntimeBlock { Kind = 0, UndoId = entry.UndoId, Entry = entry });
                        }
                        break;
                    }
                    case 4:
                    {
                        var media = BuildMedia(entry.Map, doc, extra);
                        if (media is not null)
                        {
                            blocks.Add(new RuntimeBlock
                            {
                                Kind = 4,
                                Media = media,
                                RenderOnlyWhenLatest = media.RenderOnlyWhenLatest,
                                UndoId = entry.UndoId,
                                Entry = entry
                            });
                        }
                        else
                        {
                            blocks.Add(new RuntimeBlock { Kind = 0, UndoId = entry.UndoId, Entry = entry });
                        }
                        break;
                    }
                    case 6:
                        layerInkeys = true;
                        blocks.Clear();
                        blocks.Add(new RuntimeBlock { Kind = 6, UndoId = entry.UndoId, Entry = entry });
                        break;
                }

                bool groupEnds = k == validEntries.Count - 1
                    || validEntries[k + 1].UndoId != entry.UndoId
                    || entry.BlockType == 6;
                if (captureSnapshots && groupEnds)
                {
                    var snap = CaptureTransformedSnapshot(blocks, layer);
                    snapshotsLocal.Add(new List<PageInkSnapshot> { snap });
                }
            }

            ValidateObjectGroups(doc, blocks, target.ObjectGroups);

            var visibleStrokes = new List<Stroke>();
            var visibleShapes = new List<UInkShape>();
            var visibleMedia = new List<UInkMedia>();
            var hiddenStrokes = new List<Stroke>();
            var hiddenShapes = new List<UInkShape>();
            CollectVisibleFull(blocks, visibleStrokes, visibleShapes, visibleMedia, hiddenStrokes, hiddenShapes);

            foreach (var stroke in visibleStrokes)
                target.Strokes.Add(TransformStroke(stroke, layer.ViewportScale, -layer.ViewportX * layer.ViewportScale, -layer.ViewportY * layer.ViewportScale));
            var transformedShapeMap = new Dictionary<UInkShape, UInkShape>(ReferenceEqualityComparer.Instance);
            foreach (var shape in visibleShapes)
            {
                var copy = shape.Clone();
                ApplyTransform(copy, layer.ViewportScale, -layer.ViewportX * layer.ViewportScale, -layer.ViewportY * layer.ViewportScale);
                target.Shapes.Add(copy);
                transformedShapeMap[shape] = copy;
            }
            // 导入时 target.Shapes 存的是变换后的克隆；对象组的 Parts/Root 必须同步指向这些克隆，
            // 否则后续对象选择、整体移动和预设重建会在页面图形集合里找不到根部件。
            foreach (var group in target.ObjectGroups)
            {
                if (group.Root is not null && transformedShapeMap.TryGetValue(group.Root, out var newRoot))
                {
                    var mappedParts = new List<UInkShape>(group.Parts.Count);
                    foreach (var part in group.Parts)
                        mappedParts.Add(transformedShapeMap.TryGetValue(part, out var mapped) ? mapped : part);
                    group.Parts = mappedParts;
                    group.Root = newRoot;
                }
            }
            foreach (var media in visibleMedia)
            {
                var copy = media.Clone();
                ApplyTransform(copy, layer.ViewportScale, -layer.ViewportX * layer.ViewportScale, -layer.ViewportY * layer.ViewportScale);
                target.MediaItems.Add(copy);
            }
            foreach (var stroke in hiddenStrokes)
            {
                if (TransformStroke(stroke, layer.ViewportScale, -layer.ViewportX * layer.ViewportScale, -layer.ViewportY * layer.ViewportScale) is UInkStroke rich)
                    target.UInkHiddenStrokes.Add(rich);
            }
            foreach (var shape in hiddenShapes)
            {
                var copy = shape.Clone();
                ApplyTransform(copy, layer.ViewportScale, -layer.ViewportX * layer.ViewportScale, -layer.ViewportY * layer.ViewportScale);
                target.UInkHiddenShapes.Add(copy);
            }
            strokeCount += visibleStrokes.Count;
            shapeCount += visibleShapes.Count;
            mediaCount += visibleMedia.Count;
            hasInkeys |= layerInkeys;
            if (captureSnapshots)
            {
                foreach (var group in snapshotsLocal)
                    target.UInkUndoSnapshots.AddRange(group);
            }
        }
    }

    private static void ApplyEraseToBlocks(Geometry footprint, List<RuntimeBlock> blocks)
    {
        if (footprint.Bounds.IsEmpty) return;
        foreach (var block in blocks)
        {
            if (block.Kind == 3 && block.Strokes.Count > 0)
            {
                var next = new List<Stroke>();
                foreach (var stroke in block.Strokes)
                    next.AddRange(SplitRichStrokeByErase(stroke, footprint));
                block.Strokes = next;
            }
            else if (block.Kind == 5)
            {
                foreach (var shape in block.Shapes)
                {
                    try
                    {
                        var bounds = shape.BuildGeometry().Bounds;
                        if (bounds.IsEmpty) continue;
                        double pad = Math.Max(0, shape.StrokeWidth) / 2.0 + 0.5;
                        bounds.Inflate(pad, pad);
                        if (!bounds.IntersectsWith(footprint.Bounds)) continue;
                    }
                    catch { }
                    shape.AddEraseMask(footprint);
                }
            }
        }
    }

    private static List<Stroke> SplitRichStrokeByErase(Stroke stroke, Geometry footprint)
    {
        if (stroke is not UInkStroke rich)
            return SplitStrokeByErase(stroke, footprint);
        var ink = rich.Ink;
        if (ink.Points.Count == 0 || footprint.Bounds.IsEmpty)
            return new List<Stroke> { stroke };
        var raw = new List<(double X, double Y, double W)>(ink.Points.Count);
        double maxWidth = 0;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var p in ink.Points)
        {
            double w = Math.Max(0.05, p.Width);
            raw.Add((p.X, p.Y, w));
            if (w > maxWidth) maxWidth = w;
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        double half = maxWidth / 2.0;
        var bounds = new Rect(minX - half, minY - half, (maxX - minX) + maxWidth, (maxY - minY) + maxWidth);
        if (!bounds.IntersectsWith(footprint.Bounds))
            return new List<Stroke> { stroke };
        Geometry? expanded = null;
        try { expanded = ExpandGeometry(footprint, half + 0.02); } catch { }
        if (expanded is null || expanded.Bounds.IsEmpty || !bounds.IntersectsWith(expanded.Bounds))
            return new List<Stroke> { stroke };
        var fragments = ClipPolylineOutside(raw, expanded);
        if (fragments.Count == 1 && fragments[0].Count == raw.Count)
        {
            bool same = true;
            for (int i = 0; i < raw.Count; i++)
            {
                if (Math.Abs(fragments[0][i].X - raw[i].X) > 1e-4
                    || Math.Abs(fragments[0][i].Y - raw[i].Y) > 1e-4
                    || Math.Abs(fragments[0][i].W - raw[i].W) > 1e-3)
                {
                    same = false;
                    break;
                }
            }
            if (same) return new List<Stroke> { stroke };
        }
        var result = new List<Stroke>(fragments.Count);
        foreach (var fragment in fragments)
        {
            var clone = ink.Clone();
            clone.Points.Clear();
            foreach (var item in fragment)
            {
                var point = new UInkInkPoint { X = item.X, Y = item.Y, Width = Math.Max(0.05, item.W) };
                // 保留同坐标原点的点级颜色/透明度锚点。
                for (int i = 0; i < ink.Points.Count; i++)
                {
                    var src = ink.Points[i];
                    if (Math.Abs(src.X - item.X) < 1e-4 && Math.Abs(src.Y - item.Y) < 1e-4)
                    {
                        if (src.Color is not null) point.Color = src.Color.Clone();
                        point.Opacity = src.Opacity;
                        break;
                    }
                }
                clone.Points.Add(point);
            }
            if (clone.Points.Count > 0)
                result.Add(new UInkStroke(clone));
        }
        return result;
    }

    private static void CollectVisibleFull(List<RuntimeBlock> blocks,
        List<Stroke> strokes, List<UInkShape> shapes, List<UInkMedia> media,
        List<Stroke> hiddenStrokes, List<UInkShape> hiddenShapes)
    {
        int n = blocks.Count;
        var hidden = new bool[n];
        bool stopped = false;
        for (int i = n - 1; i >= 0; i--)
        {
            var block = blocks[i];
            if (block.Kind == 4) continue; // Media 不参与隐藏规则
            if (block.Kind == 0) continue;
            if (block.Kind == 6) { stopped = true; continue; }
            if (block.RenderOnlyWhenLatest)
            {
                if (stopped) hidden[i] = true;
            }
            else
            {
                stopped = true;
            }
        }
        for (int i = 0; i < n; i++)
        {
            var block = blocks[i];
            if (block.Kind == 3)
            {
                foreach (var stroke in block.Strokes)
                {
                    if (hidden[i])
                    {
                        if (stroke is UInkStroke rich) hiddenStrokes.Add(rich.CloneRich());
                    }
                    else strokes.Add(stroke);
                }
            }
            else if (block.Kind == 5)
            {
                foreach (var shape in block.Shapes)
                {
                    if (hidden[i]) hiddenShapes.Add(shape.Clone());
                    else shapes.Add(shape);
                }
            }
            else if (block.Kind == 4 && block.Media is not null)
            {
                media.Add(block.Media);
            }
        }
    }

    private static PageInkSnapshot CaptureTransformedSnapshot(List<RuntimeBlock> blocks, CanvasEntry layer)
    {
        var strokes = new List<Stroke>();
        var shapes = new List<UInkShape>();
        var media = new List<UInkMedia>();
        List<Stroke> hiddenStrokes = new();
        List<UInkShape> hiddenShapes = new();
        CollectVisibleFull(blocks, strokes, shapes, media, hiddenStrokes, hiddenShapes);
        var transformedStrokes = new List<Stroke>(strokes.Count);
        foreach (var stroke in strokes)
            transformedStrokes.Add(TransformStroke(stroke, layer.ViewportScale, -layer.ViewportX * layer.ViewportScale, -layer.ViewportY * layer.ViewportScale));
        var transformedShapes = new List<UInkShape>(shapes.Count);
        foreach (var shape in shapes)
        {
            var copy = shape.Clone();
            ApplyTransform(copy, layer.ViewportScale, -layer.ViewportX * layer.ViewportScale, -layer.ViewportY * layer.ViewportScale);
            transformedShapes.Add(copy);
        }
        var transformedMedia = new List<UInkMedia>(media.Count);
        foreach (var item in media)
        {
            var copy = item.Clone();
            ApplyTransform(copy, layer.ViewportScale, -layer.ViewportX * layer.ViewportScale, -layer.ViewportY * layer.ViewportScale);
            transformedMedia.Add(copy);
        }
        return PageInkSnapshot.Capture(transformedStrokes, transformedShapes, transformedMedia);
    }

    private static Stroke TransformStroke(Stroke stroke, double scale, double dx, double dy)
    {
        if (Math.Abs(scale - 1) < 1e-9 && Math.Abs(dx) < 1e-9 && Math.Abs(dy) < 1e-9)
            return stroke is UInkStroke r ? r.CloneRich() : CloneStandardStroke(stroke);
        if (stroke is UInkStroke rich)
        {
            var clone = rich.Ink.Clone();
            if (Math.Abs(scale - 1) >= 1e-9) clone.Scale(scale, scale);
            if (Math.Abs(dx) >= 1e-9 || Math.Abs(dy) >= 1e-9) clone.Translate(dx, dy);
            return new UInkStroke(clone);
        }
        var da = stroke.DrawingAttributes.Clone();
        double avg = Math.Abs(scale - 1) < 1e-9 ? 1 : scale;
        da.Width = Math.Max(0.4, da.Width * avg);
        da.Height = Math.Max(0.4, da.Height * avg);
        var points = new StylusPointCollection(stroke.StylusPoints.Count);
        foreach (var point in stroke.StylusPoints)
            points.Add(new StylusPoint(point.X * scale + dx, point.Y * scale + dy, point.PressureFactor));
        return new Stroke(points, da);
    }

    private static Stroke CloneStandardStroke(Stroke stroke)
    {
        var da = stroke.DrawingAttributes.Clone();
        var points = new StylusPointCollection(stroke.StylusPoints.Count);
        foreach (var p in stroke.StylusPoints)
            points.Add(new StylusPoint(p.X, p.Y, p.PressureFactor));
        return new Stroke(points, da);
    }

    private static void ApplyTransform(UInkShape shape, double scale, double dx, double dy)
    {
        if (Math.Abs(scale - 1) >= 1e-9) shape.Scale(scale, scale);
        if (Math.Abs(dx) >= 1e-9 || Math.Abs(dy) >= 1e-9) shape.Translate(dx, dy);
    }

    private static void ApplyTransform(UInkMedia media, double scale, double dx, double dy)
    {
        if (Math.Abs(scale - 1) >= 1e-9) media.Scale(scale, scale);
        if (Math.Abs(dx) >= 1e-9 || Math.Abs(dy) >= 1e-9) media.Translate(dx, dy);
    }

    private static void ValidateObjectGroups(ParsedDocument doc, List<RuntimeBlock> blocks, List<UInkObjectGroup> outGroups)
    {
        ObjectPending? pending = null;

        void InvalidatePending()
        {
            if (pending is null) return;
            foreach (var part in pending.Parts)
                part.ObjectGroupId = null;
            doc.HasInvalidFields = true;
            pending = null;
        }

        foreach (var block in blocks)
        {
            if (block.Kind != 5 || block.Shapes.Count == 0)
            {
                InvalidatePending();
                continue;
            }
            var shape = block.Shapes[0];
            if (shape.ObjectMalformed || (shape.ObjectId is null && shape.ObjectRefId is null))
            {
                if (shape.ObjectRefId is not null || shape.ObjectId is not null)
                {
                    InvalidatePending();
                    doc.HasInvalidFields = true;
                }
                else
                {
                    InvalidatePending();
                }
                continue;
            }
            if (!shape.ObjectPartRef)
            {
                InvalidatePending();
                if (shape.ObjectId is null || !IsValidUuid(shape.ObjectId)
                    || shape.ObjectPartCount is null or < 1
                    || shape.ObjectRevision is null or < 1)
                {
                    shape.ObjectMalformed = true;
                    doc.HasInvalidFields = true;
                    continue;
                }
                pending = new ObjectPending
                {
                    Id = shape.ObjectId,
                    Revision = shape.ObjectRevision ?? 1,
                    Preset = shape.ObjectPreset ?? "",
                    PartCount = shape.ObjectPartCount ?? 0,
                    Transform = shape.ObjectTransform,
                    Construction = shape.ObjectConstruction,
                    Style = shape.ObjectStyle,
                    Aux = shape.ObjectAux,
                    RootUndoId = block.UndoId
                };
                pending.Parts.Add(shape);
                pending.PartBlocks.Add(block);
                if (pending.PartCount == 1)
                    FinalizePending();
            }
            else
            {
                if (pending is null || shape.ObjectRefId != pending.Id
                    || shape.ObjectPartIndex != pending.Parts.Count
                    || block.UndoId != pending.RootUndoId)
                {
                    InvalidatePending();
                    shape.ObjectGroupId = null;
                    shape.ObjectMalformed = true;
                    doc.HasInvalidFields = true;
                    continue;
                }
                pending.Parts.Add(shape);
                pending.PartBlocks.Add(block);
                if (pending.Parts.Count == pending.PartCount)
                    FinalizePending();
            }
        }
        InvalidatePending();

        void FinalizePending()
        {
            if (pending is null) return;
            if (pending.Parts.Count != pending.PartCount)
            {
                InvalidatePending();
                return;
            }
            var group = new UInkObjectGroup
            {
                Id = pending.Id,
                Revision = pending.Revision,
                Preset = pending.Preset,
                PartCount = pending.PartCount,
                Transform = pending.Transform,
                Construction = pending.Construction,
                Style = pending.Style,
                Aux = pending.Aux,
                Root = pending.Parts[0],
                Parts = new List<UInkShape>(pending.Parts)
            };
            foreach (var part in pending.Parts)
                part.ObjectGroupId = pending.Id;
            outGroups.Add(group);
            pending = null;
        }
    }

    // ══════════════════════════ 多设备 / 嵌套 Workspace 合成 ══════════════════════════

    private static void BuildFullCompositions(ParsedDocument doc, IList<PageModel> pages, UInkExtraPackage? extra)
    {
        var deviceInfos = doc.Devices.Select(d => new UInkDeviceInfo
        {
            Guid = d.Guid,
            DeviceType = d.DeviceType,
            Name = d.Name,
            X = d.X, Y = d.Y, Width = d.Width, Height = d.Height,
            ParentDeviceGuid = d.ParentDeviceGuid,
            ZIndex = d.ZIndex,
            ScaleFactor = d.ScaleFactor
        }).ToList();
        var workspaceInfos = doc.Workspaces.Select(w => new UInkWorkspaceInfo
        {
            Guid = w.Guid,
            WorkspaceType = NormalizeWorkspaceType(w.Type),
            Name = w.Name,
            HostId = w.HostId,
            CurrentPageIndex = w.CurrentPageIndex,
            ParentWorkspaceGuid = w.ParentWorkspaceGuid
        }).ToList();

        for (int i = 0; i < doc.Pages.Count && i < pages.Count; i++)
        {
            var display = doc.Pages[i];
            var target = pages[i];
            var workspace = doc.Workspaces.FirstOrDefault(w => w.Guid == display.WorkspaceKey);
            var primaryDevice = doc.Devices.FirstOrDefault(d => d.Guid == display.DeviceKey);
            var comp = new UInkFullComposition
            {
                PrimaryWorkspaceGuid = display.WorkspaceKey,
                PrimaryDeviceGuid = display.DeviceKey,
                Devices = deviceInfos,
                Workspaces = workspaceInfos
            };

            // 同页其他 Device 的表面（独立保留，不混入主表面）。
            var otherDeviceKeys = doc.AllCanvases
                .Where(c => c.WorkspaceKey == display.WorkspaceKey && c.PageGuid == display.PageGuid
                    && c.DeviceKey != display.DeviceKey)
                .Select(c => c.DeviceKey)
                .Distinct()
                .OrderBy(key => IndexOfDevice(doc, key))
                .ToList();
            foreach (string deviceKey in otherDeviceKeys)
            {
                var device = doc.Devices.FirstOrDefault(d => d.Guid == deviceKey);
                if (device is null) continue;
                var layers = doc.AllCanvases
                    .Where(c => c.WorkspaceKey == display.WorkspaceKey && c.PageGuid == display.PageGuid
                        && c.DeviceKey == deviceKey)
                    .OrderBy(c => c.LayerIndex).ThenBy(c => c.LastOrder).ToList();
                if (layers.Count == 0) continue;
                var temp = new PageModel();
                ApplyLayersToPage(doc, layers, temp, extra, false, out _, out _, out _, out _);
                comp.Surfaces.Add(new UInkSurface
                {
                    Kind = "Secondary",
                    WorkspaceGuid = display.WorkspaceKey,
                    WorkspaceName = workspace?.Name ?? "",
                    DeviceGuid = device.Guid,
                    PageGuid = display.PageGuid,
                    X = device.X, Y = device.Y, Width = device.Width, Height = device.Height,
                    ZIndex = device.ZIndex,
                    LayerCount = layers.Select(l => l.LayerIndex).Distinct().Count(),
                    Transform = new double[] { 1, 0, 0, 1, device.X, device.Y },
                    ClipRect = new Rect(device.X, device.Y, device.Width, device.Height),
                    Background = temp.Background,
                    Strokes = temp.Strokes.Cast<Stroke>().ToList(),
                    Shapes = temp.Shapes.ToList(),
                    MediaItems = temp.MediaItems.ToList()
                });
            }

            // 子 Workspace 的 Window Device：以父表面坐标叠加（平移 + 裁剪）。
            if (workspace is not null && !doc.WorkspacesImplicit && primaryDevice is not null)
            {
                var childWorkspaces = doc.Workspaces
                    .Where(w => w.Guid != workspace.Guid && w.ParentWorkspaceGuid == workspace.Guid)
                    .ToList();
                foreach (var childWs in childWorkspaces)
                {
                    var childPages = doc.Pages.Where(p => p.WorkspaceKey == childWs.Guid).ToList();
                    if (childPages.Count == 0) continue;
                    var childPage = childPages.FirstOrDefault(p => p.PageIndex == display.PageIndex) ?? childPages[0];
                    var childDeviceKeys = doc.AllCanvases
                        .Where(c => c.WorkspaceKey == childWs.Guid && c.PageGuid == childPage.PageGuid)
                        .Select(c => c.DeviceKey).Distinct().ToList();
                    foreach (string deviceKey in childDeviceKeys)
                    {
                        var device = doc.Devices.FirstOrDefault(d => d.Guid == deviceKey);
                        if (device is null || device.DeviceType != 1) continue;
                        if (!DeviceChainContains(doc, device, primaryDevice.Guid)) continue;
                        var layers = doc.AllCanvases
                            .Where(c => c.WorkspaceKey == childWs.Guid && c.PageGuid == childPage.PageGuid
                                && c.DeviceKey == deviceKey)
                            .OrderBy(c => c.LayerIndex).ThenBy(c => c.LastOrder).ToList();
                        if (layers.Count == 0) continue;
                        var temp = new PageModel();
                        ApplyLayersToPage(doc, layers, temp, extra, false, out _, out _, out _, out _);
                        var clip = new Rect(device.X, device.Y, device.Width, device.Height);
                        var surface = new UInkSurface
                        {
                            Kind = "WindowOverlay",
                            WorkspaceGuid = childWs.Guid,
                            WorkspaceName = childWs.Name,
                            DeviceGuid = device.Guid,
                            PageGuid = childPage.PageGuid,
                            X = device.X, Y = device.Y, Width = device.Width, Height = device.Height,
                            ZIndex = device.ZIndex,
                            LayerCount = layers.Select(l => l.LayerIndex).Distinct().Count(),
                            Transform = new double[] { 1, 0, 0, 1, device.X, device.Y },
                            ClipRect = clip,
                            Background = temp.Background,
                            Strokes = temp.Strokes.Cast<Stroke>().ToList(),
                            Shapes = temp.Shapes.ToList(),
                            MediaItems = temp.MediaItems.ToList()
                        };
                        comp.Surfaces.Add(surface);

                        // 将窗口内容平移/裁剪后合成到父页面（外观与表面列表同源）。
                        foreach (var stroke in surface.Strokes)
                        {
                            var copy = TransformStroke(stroke, 1, device.X, device.Y);
                            if (copy is UInkStroke rich)
                                rich.Ink.ClipRect = clip;
                            target.Strokes.Add(copy);
                        }
                        foreach (var shape in surface.Shapes)
                        {
                            var copy = shape.Clone();
                            copy.Translate(device.X, device.Y);
                            copy.ClipRect = clip;
                            target.Shapes.Add(copy);
                        }
                        foreach (var media in surface.MediaItems)
                        {
                            var copy = media.Clone();
                            copy.Translate(device.X, device.Y);
                            copy.ClipRect = clip;
                            target.MediaItems.Add(copy);
                        }
                    }
                }
            }
            target.UInkComposition = comp;
        }
    }

    private static int IndexOfDevice(ParsedDocument doc, string key)
    {
        for (int i = 0; i < doc.Devices.Count; i++)
            if (doc.Devices[i].Guid == key) return i;
        return int.MaxValue;
    }

    private static bool DeviceChainContains(ParsedDocument doc, DeviceEntry device, string ancestorGuid)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = device;
        while (current is not null && seen.Add(current.Guid))
        {
            if (current.Guid == ancestorGuid) return true;
            current = current.ParentDeviceGuid is null
                ? null
                : doc.Devices.FirstOrDefault(d => d.Guid == current.ParentDeviceGuid);
        }
        return false;
    }

    private static void ResolveDeviceParents(ParsedDocument doc)
    {
        var map = doc.Devices.GroupBy(d => d.Guid).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var device in doc.Devices)
        {
            if (device.ParentDeviceGuid is null) continue;
            if (!map.ContainsKey(device.ParentDeviceGuid))
            {
                device.ParentDeviceGuid = null;
                doc.HasInvalidFields = true;
                continue;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal) { device.Guid };
            var cursor = device.ParentDeviceGuid;
            bool cycle = false;
            while (cursor is not null)
            {
                if (!seen.Add(cursor)) { cycle = true; break; }
                cursor = map.TryGetValue(cursor, out var parent) ? parent.ParentDeviceGuid : null;
            }
            if (cycle)
            {
                device.ParentDeviceGuid = null;
                doc.HasInvalidFields = true;
            }
        }
    }

    private static void ResolveWorkspaceParents(ParsedDocument doc)
    {
        var map = doc.Workspaces.GroupBy(w => w.Guid).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var ws in doc.Workspaces)
        {
            if (ws.ParentWorkspaceGuid is null) continue;
            if (!map.ContainsKey(ws.ParentWorkspaceGuid))
            {
                ws.ParentWorkspaceGuid = null;
                doc.HasInvalidFields = true;
                continue;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal) { ws.Guid };
            var cursor = ws.ParentWorkspaceGuid;
            bool cycle = false;
            while (cursor is not null)
            {
                if (!seen.Add(cursor)) { cycle = true; break; }
                cursor = map.TryGetValue(cursor, out var parent) ? parent.ParentWorkspaceGuid : null;
            }
            if (cycle)
            {
                ws.ParentWorkspaceGuid = null;
                doc.HasInvalidFields = true;
            }
        }
    }
}