using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace SchoolPdf.Services;

/// <summary>PPTX 放映文档：按幻灯片顺序渲染出的位图（冻结，可跨线程使用）。</summary>
public sealed class PptxSlideshowDocument
{
    public int SlideWidth { get; init; }
    public int SlideHeight { get; init; }
    public IReadOnlyList<BitmapSource> Slides { get; init; } = Array.Empty<BitmapSource>();
}

/// <summary>
/// 轻量 PPTX 幻灯片渲染器：直接读取 OpenXML 包（zip + XML），用 WPF 矢量绘制到离屏位图。
/// 无需安装 PowerPoint/WPS，支持背景、母版/版式非占位符图形、占位符继承、常见预设/自定义几何、
/// 颜色/主题色与亮度变换、纯色/渐变/图片填充、描边、旋转翻转、组合、图片裁剪、表格与多段落富文本。
/// </summary>
public static class PptxSlideshowRenderer
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>在独立 STA 线程异步渲染 PPTX，避免阻塞界面。</summary>
    public static Task<PptxSlideshowDocument> RenderAsync(string path, int maxLongEdge = 1600,
        Action<int, int>? progress = null, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<PptxSlideshowDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var doc = Render(path, maxLongEdge, progress, ct);
                tcs.TrySetResult(doc);
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "STP-PPTX-Renderer"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    public static PptxSlideshowDocument Render(string path, int maxLongEdge = 1600,
        Action<int, int>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("找不到 PPT 文件", path);

        maxLongEdge = Math.Clamp(maxLongEdge, 320, 4096);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var package = new PptxPackage(zip);

        var presentation = package.TryGetXml("ppt/presentation.xml")
            ?? throw new InvalidDataException("不是有效的 PPTX 文件（缺少 ppt/presentation.xml）。请确认文件为 .pptx 格式，旧版 .ppt 请先另存为 .pptx。");
        XElement? sldSz = presentation.Root?.Element(P + "sldSz");
        long cx = ReadLong(sldSz?.Attribute("cx"), 12192000);
        long cy = ReadLong(sldSz?.Attribute("cy"), 6858000);
        if (cx <= 0 || cy <= 0)
        {
            cx = 12192000;
            cy = 6858000;
        }

        double scale = maxLongEdge / (double)Math.Max(cx, cy);
        int width = Math.Max(1, (int)Math.Round(cx * scale));
        int height = Math.Max(1, (int)Math.Round(cy * scale));

        var slideParts = new List<string>();
        var presRels = package.GetRels("ppt/presentation.xml");
        var sldIdLst = presentation.Root?.Element(P + "sldIdLst");
        if (sldIdLst != null)
        {
            foreach (var sldId in sldIdLst.Elements(P + "sldId"))
            {
                string? rid = (string?)sldId.Attribute(R + "id");
                if (rid != null && presRels.TryGetValue(rid, out var rel))
                {
                    string? target = package.ResolveTarget("ppt/presentation.xml", rel);
                    if (target != null && package.HasEntry(target))
                        slideParts.Add(target);
                }
            }
        }
        if (slideParts.Count == 0)
        {
            // 兼容极少数 presentation.xml 关系缺失的生成器：按文件名顺序扫描 ppt/slides/slideN.xml
            foreach (var name in package.EntryPaths
                         .Where(p => p.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase)
                                     && p.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
                slideParts.Add(name);
        }
        if (slideParts.Count == 0)
            throw new InvalidDataException("PPTX 文件中没有找到幻灯片。");

        var results = new List<BitmapSource>(slideParts.Count);
        for (int i = 0; i < slideParts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(i, slideParts.Count);
            results.Add(RenderSlide(package, slideParts[i], width, height, cx));
        }
        progress?.Invoke(slideParts.Count, slideParts.Count);

        return new PptxSlideshowDocument
        {
            SlideWidth = width,
            SlideHeight = height,
            Slides = results
        };
    }

    // ══════════════════ 包与关系 ══════════════════

    private sealed class PptxPackage
    {
        private readonly ZipArchive _zip;
        private readonly Dictionary<string, ZipArchiveEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, XDocument?> _xmlCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IReadOnlyDictionary<string, PptxRelationship>> _relsCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, BitmapSource?> _bitmapCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ThemeInfo> _themeCache = new(StringComparer.OrdinalIgnoreCase);

        public PptxPackage(ZipArchive zip)
        {
            _zip = zip;
            foreach (var entry in zip.Entries)
            {
                string key = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (key.Length == 0 || key.EndsWith("/", StringComparison.Ordinal))
                    continue;
                _entries[key] = entry;
            }
        }

        public IEnumerable<string> EntryPaths => _entries.Keys;
        public bool HasEntry(string path) => _entries.ContainsKey(Normalize(path));

        public XDocument? TryGetXml(string partPath)
        {
            string key = Normalize(partPath);
            if (_xmlCache.TryGetValue(key, out var cached))
                return cached;
            XDocument? doc = null;
            if (_entries.TryGetValue(key, out var entry))
            {
                try
                {
                    using var s = entry.Open();
                    doc = XDocument.Load(s, LoadOptions.None);
                }
                catch
                {
                    doc = null;
                }
            }
            _xmlCache[key] = doc;
            return doc;
        }

        public IReadOnlyDictionary<string, PptxRelationship> GetRels(string partPath)
        {
            string key = Normalize(partPath);
            if (_relsCache.TryGetValue(key, out var cached))
                return cached;
            var result = new Dictionary<string, PptxRelationship>(StringComparer.Ordinal);
            string dir = GetDirectory(key);
            string file = GetFileName(key);
            string relsPath = key.Length == 0
                ? "_rels/.rels"
                : (dir.Length == 0 ? $"_rels/{file}.rels" : $"{dir}/_rels/{file}.rels");
            var doc = TryGetXml(relsPath);
            if (doc?.Root != null)
            {
                foreach (var rel in doc.Root.Elements(Rel + "Relationship"))
                {
                    string? id = (string?)rel.Attribute("Id");
                    string? target = (string?)rel.Attribute("Target");
                    string? type = (string?)rel.Attribute("Type");
                    if (string.IsNullOrEmpty(id) || target == null || type == null)
                        continue;
                    bool external = string.Equals((string?)rel.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase);
                    result[id] = new PptxRelationship(type, target, external);
                }
            }
            _relsCache[key] = result;
            return result;
        }

        public string? FindRelatedPart(string sourcePartPath, string typeSuffix)
        {
            foreach (var rel in GetRels(sourcePartPath).Values)
            {
                if (rel.External)
                    continue;
                if (rel.Type.EndsWith("/" + typeSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    string? target = ResolveTarget(sourcePartPath, rel);
                    if (target != null && HasEntry(target))
                        return target;
                }
            }
            return null;
        }

        public string? ResolveTarget(string sourcePartPath, PptxRelationship rel)
        {
            if (rel.External)
                return null;
            string target = Uri.UnescapeDataString(rel.Target).Replace('\\', '/');
            string baseDir = GetDirectory(Normalize(sourcePartPath));
            string combined = target.StartsWith("/", StringComparison.Ordinal)
                ? target.TrimStart('/')
                : (baseDir.Length == 0 ? target : baseDir + "/" + target);
            var parts = new List<string>();
            foreach (string seg in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (seg == ".")
                    continue;
                if (seg == "..")
                {
                    if (parts.Count > 0)
                        parts.RemoveAt(parts.Count - 1);
                }
                else
                {
                    parts.Add(seg);
                }
            }
            return string.Join("/", parts);
        }

        public string? ResolveRid(string sourcePartPath, string? rid)
        {
            if (string.IsNullOrEmpty(rid))
                return null;
            var rels = GetRels(sourcePartPath);
            if (!rels.TryGetValue(rid, out var rel))
                return null;
            string? target = ResolveTarget(sourcePartPath, rel);
            return target != null && HasEntry(target) ? target : null;
        }

        public BitmapSource? LoadBitmap(string partPath)
        {
            string key = Normalize(partPath);
            if (_bitmapCache.TryGetValue(key, out var cached))
                return cached;
            BitmapSource? bmp = null;
            if (_entries.TryGetValue(key, out var entry))
            {
                try
                {
                    using var s = entry.Open();
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    ms.Position = 0;
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
                    bi.StreamSource = ms;
                    bi.EndInit();
                    bi.Freeze();
                    bmp = bi;
                }
                catch
                {
                    bmp = null;
                }
            }
            _bitmapCache[key] = bmp;
            return bmp;
        }

        public ThemeInfo GetTheme(string? themePartPath)
        {
            string key = themePartPath ?? string.Empty;
            if (_themeCache.TryGetValue(key, out var cached))
                return cached;
            var theme = new ThemeInfo();
            var doc = themePartPath != null ? TryGetXml(themePartPath) : null;
            var themeElements = doc?.Root?.Element(A + "themeElements");
            var clrScheme = themeElements?.Element(A + "clrScheme");
            if (clrScheme != null)
            {
                foreach (var item in clrScheme.Elements())
                {
                    string name = item.Name.LocalName;
                    if (name == "dk1" || name == "lt1" || name == "dk2" || name == "lt2"
                        || name.StartsWith("accent", StringComparison.OrdinalIgnoreCase)
                        || name is "hlink" or "folHlink")
                    {
                        var color = ParseColorElement(item, theme, null);
                        if (color.HasValue)
                            theme.Colors[name] = color.Value;
                    }
                }
            }
            var fontScheme = themeElements?.Element(A + "fontScheme");
            theme.MajorFont = ReadThemeFont(fontScheme?.Element(A + "majorFont"));
            theme.MinorFont = ReadThemeFont(fontScheme?.Element(A + "minorFont"));
            // 常见主题兜底，避免缺 theme 文件时颜色发黑
            if (!theme.Colors.ContainsKey("dk1")) theme.Colors["dk1"] = Color.FromRgb(0x00, 0x00, 0x00);
            if (!theme.Colors.ContainsKey("lt1")) theme.Colors["lt1"] = Color.FromRgb(0xFF, 0xFF, 0xFF);
            if (!theme.Colors.ContainsKey("dk2")) theme.Colors["dk2"] = Color.FromRgb(0x44, 0x54, 0x6A);
            if (!theme.Colors.ContainsKey("lt2")) theme.Colors["lt2"] = Color.FromRgb(0xE7, 0xE6, 0xE6);
            if (!theme.Colors.ContainsKey("accent1")) theme.Colors["accent1"] = Color.FromRgb(0x44, 0x72, 0xC4);
            if (!theme.Colors.ContainsKey("accent2")) theme.Colors["accent2"] = Color.FromRgb(0xED, 0x7D, 0x31);
            if (!theme.Colors.ContainsKey("accent3")) theme.Colors["accent3"] = Color.FromRgb(0xA5, 0xA5, 0xA5);
            if (!theme.Colors.ContainsKey("accent4")) theme.Colors["accent4"] = Color.FromRgb(0xFF, 0xC0, 0x00);
            _themeCache[key] = theme;
            return theme;
        }
    }

    private sealed record PptxRelationship(string Type, string Target, bool External);

    private sealed class ThemeInfo
    {
        public Dictionary<string, Color> Colors { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string MajorFont { get; set; } = "";
        public string MinorFont { get; set; } = "";
        public Color Get(string name, Color fallback)
            => Colors.TryGetValue(name, out var c) ? c : fallback;
    }

    private sealed class PlaceholderInfo
    {
        public string Type { get; init; } = "";
        public string Idx { get; init; } = "";
        public double X { get; init; }
        public double Y { get; init; }
        public double W { get; init; }
        public double H { get; init; }
        public double DefaultPt { get; init; } = 18;
        public string? Anchor { get; init; }
    }

    private sealed class SlideContext
    {
        public PptxPackage Package { get; init; } = null!;
        public string SlidePart { get; init; } = "";
        public IReadOnlyDictionary<string, PptxRelationship> SlideRels { get; init; } = new Dictionary<string, PptxRelationship>();
        public string? LayoutPart { get; init; }
        public IReadOnlyDictionary<string, PptxRelationship> LayoutRels { get; init; } = new Dictionary<string, PptxRelationship>();
        public string? MasterPart { get; init; }
        public IReadOnlyDictionary<string, PptxRelationship> MasterRels { get; init; } = new Dictionary<string, PptxRelationship>();
        public ThemeInfo Theme { get; set; } = new();
        public double SlideW { get; init; }
        public double SlideH { get; init; }
        public double PxPerEmu { get; init; }
        public double PtToPx => 12700.0 * PxPerEmu;
        public List<PlaceholderInfo> LayoutPlaceholders { get; set; } = new();
        public List<PlaceholderInfo> MasterPlaceholders { get; set; } = new();
        public double TitlePt { get; set; } = 44;
        public double BodyPt { get; set; } = 18;
        public double OtherPt { get; set; } = 18;

        public double DefaultPtForType(string? phType)
        {
            string t = (phType ?? "").ToLowerInvariant();
            if (t is "title" or "ctrtitle")
                return TitlePt > 0 ? TitlePt : 44;
            if (t is "body" or "obj" or "subtitle")
                return BodyPt > 0 ? BodyPt : 18;
            return OtherPt > 0 ? OtherPt : 18;
        }
    }

    // ══════════════════ 单页渲染 ══════════════════

    private static BitmapSource RenderSlide(PptxPackage package, string slidePart, int width, int height, long slideEmuWidth)
    {
        var slideDoc = package.TryGetXml(slidePart);
        var slideRels = package.GetRels(slidePart);
        string? layoutPart = package.FindRelatedPart(slidePart, "slideLayout");
        string? masterPart = layoutPart != null ? package.FindRelatedPart(layoutPart, "slideMaster") : null;
        if (masterPart == null)
        {
            // 有些极简 PPTX 跳过 layout：直接尝试从 presentation 的关系里找首个 slideMaster
            masterPart = package.FindRelatedPart("ppt/presentation.xml", "slideMaster");
        }
        var layoutDoc = layoutPart != null ? package.TryGetXml(layoutPart) : null;
        var masterDoc = masterPart != null ? package.TryGetXml(masterPart) : null;
        var layoutRels = layoutPart != null ? package.GetRels(layoutPart) : new Dictionary<string, PptxRelationship>();
        var masterRels = masterPart != null ? package.GetRels(masterPart) : new Dictionary<string, PptxRelationship>();

        string? themePart = masterPart != null ? package.FindRelatedPart(masterPart, "theme") : null;
        var ctx = new SlideContext
        {
            Package = package,
            SlidePart = slidePart,
            SlideRels = slideRels,
            LayoutPart = layoutPart,
            LayoutRels = layoutRels,
            MasterPart = masterPart,
            MasterRels = masterRels,
            Theme = package.GetTheme(themePart),
            SlideW = width,
            SlideH = height,
            PxPerEmu = width / (double)(slideEmuWidth > 0 ? slideEmuWidth : 12192000),
        };
        ReadMasterTextStyles(masterDoc, ctx);
        ctx.LayoutPlaceholders = CollectPlaceholders(layoutDoc, layoutPart, layoutRels, ctx);
        ctx.MasterPlaceholders = CollectPlaceholders(masterDoc, masterPart, masterRels, ctx);

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            var slideRect = new Rect(0, 0, width, height);
            dc.DrawRectangle(Brushes.White, null, slideRect);

            // 背景优先级：slide > layout > master
            Brush? bg = FindBackgroundBrush(slideDoc, slidePart, slideRels, ctx)
                        ?? FindBackgroundBrush(layoutDoc, layoutPart, layoutRels, ctx)
                        ?? FindBackgroundBrush(masterDoc, masterPart, masterRels, ctx);
            if (bg != null)
                dc.DrawRectangle(bg, null, slideRect);

            DrawShapeTree(dc, masterDoc?.Root?.Element(P + "cSld")?.Element(P + "spTree"),
                ctx, masterPart, masterRels, slideLevel: false);
            DrawShapeTree(dc, layoutDoc?.Root?.Element(P + "cSld")?.Element(P + "spTree"),
                ctx, layoutPart, layoutRels, slideLevel: false);
            DrawShapeTree(dc, slideDoc?.Root?.Element(P + "cSld")?.Element(P + "spTree"),
                ctx, slidePart, slideRels, slideLevel: true);
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static void ReadMasterTextStyles(XDocument? masterDoc, SlideContext ctx)
    {
        var txStyles = masterDoc?.Root?.Element(P + "txStyles");
        if (txStyles == null)
            return;
        double ReadStyle(string name, double fallback)
        {
            var def = txStyles.Element(P + name)?.Element(A + "lvl1pPr")?.Element(A + "defRPr");
            double? sz = ReadSz(def);
            return sz.HasValue && sz.Value > 0 ? sz.Value : fallback;
        }
        ctx.TitlePt = ReadStyle("titleStyle", 44);
        ctx.BodyPt = ReadStyle("bodyStyle", 18);
        ctx.OtherPt = ReadStyle("otherStyle", 18);
    }

    private static List<PlaceholderInfo> CollectPlaceholders(XDocument? doc, string? partPath,
        IReadOnlyDictionary<string, PptxRelationship> rels, SlideContext ctx)
    {
        var list = new List<PlaceholderInfo>();
        var spTree = doc?.Root?.Element(P + "cSld")?.Element(P + "spTree");
        if (spTree == null)
            return list;
        foreach (var sp in spTree.Elements(P + "sp"))
        {
            var ph = sp.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
            if (ph == null)
                continue;
            var xfrm = sp.Element(P + "spPr")?.Element(A + "xfrm");
            if (!TryReadXfrmRect(xfrm, ctx.PxPerEmu, out double x, out double y, out double w, out double h))
                continue;
            string type = (string?)ph.Attribute("type") ?? "";
            string idx = (string?)ph.Attribute("idx") ?? "";
            double pt = ReadPlaceholderDefaultPt(sp, ctx, type);
            string? anchor = sp.Element(P + "txBody")?.Element(A + "bodyPr")?.Attribute("anchor")?.Value;
            list.Add(new PlaceholderInfo
            {
                Type = type,
                Idx = idx,
                X = x,
                Y = y,
                W = w,
                H = h,
                DefaultPt = pt,
                Anchor = anchor
            });
        }
        return list;
    }

    private static double ReadPlaceholderDefaultPt(XElement sp, SlideContext ctx, string type)
    {
        var lvl = sp.Element(P + "txBody")?.Element(A + "lstStyle")?.Element(A + "lvl1pPr")?.Element(A + "defRPr");
        double? sz = ReadSz(lvl);
        if (sz.HasValue && sz.Value > 0)
            return sz.Value;
        return ctx.DefaultPtForType(type);
    }

    private static PlaceholderInfo? FindPlaceholder(XElement ph, SlideContext ctx)
    {
        string type = (string?)ph.Attribute("type") ?? "";
        string idx = (string?)ph.Attribute("idx") ?? "";
        foreach (var list in new[] { ctx.LayoutPlaceholders, ctx.MasterPlaceholders })
        {
            PlaceholderInfo? hit = null;
            if (!string.IsNullOrEmpty(idx))
                hit = list.FirstOrDefault(p => string.Equals(p.Idx, idx, StringComparison.OrdinalIgnoreCase));
            if (hit == null && !string.IsNullOrEmpty(type))
                hit = list.FirstOrDefault(p => string.Equals(p.Type, type, StringComparison.OrdinalIgnoreCase));
            if (hit == null && string.IsNullOrEmpty(idx) && string.IsNullOrEmpty(type))
                hit = list.FirstOrDefault(p => string.IsNullOrEmpty(p.Type));
            if (hit == null && (string.Equals(type, "obj", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(type)))
                hit = list.FirstOrDefault(p => string.Equals(p.Type, "body", StringComparison.OrdinalIgnoreCase));
            if (hit == null && string.Equals(type, "body", StringComparison.OrdinalIgnoreCase))
                hit = list.FirstOrDefault(p => string.Equals(p.Type, "obj", StringComparison.OrdinalIgnoreCase));
            if (hit == null && (string.Equals(type, "ctrTitle", StringComparison.OrdinalIgnoreCase) || string.Equals(type, "title", StringComparison.OrdinalIgnoreCase)))
                hit = list.FirstOrDefault(p => string.Equals(p.Type, "title", StringComparison.OrdinalIgnoreCase) || string.Equals(p.Type, "ctrTitle", StringComparison.OrdinalIgnoreCase));
            if (hit != null)
                return hit;
        }
        return null;
    }

    private static Brush? FindBackgroundBrush(XDocument? doc, string? partPath,
        IReadOnlyDictionary<string, PptxRelationship> rels, SlideContext ctx)
    {
        var bg = doc?.Root?.Element(P + "cSld")?.Element(P + "bg");
        if (bg == null)
            return null;
        var bgPr = bg.Element(P + "bgPr");
        if (bgPr != null)
        {
            var brush = ParseFillParent(bgPr, ctx, partPath ?? "", rels, null);
            if (brush != null)
                return brush;
        }
        var bgRef = bg.Element(P + "bgRef");
        if (bgRef != null)
        {
            var color = ParseColorElement(bgRef, ctx.Theme, null);
            if (color.HasValue)
            {
                var b = new SolidColorBrush(color.Value);
                b.Freeze();
                return b;
            }
        }
        return null;
    }

    // ══════════════════ 图形树遍历 ══════════════════

    private static void DrawShapeTree(DrawingContext dc, XElement? spTree, SlideContext ctx,
        string? partPath, IReadOnlyDictionary<string, PptxRelationship> rels, bool slideLevel)
    {
        if (spTree == null)
            return;
        foreach (var child in spTree.Elements())
        {
            try
            {
                switch (child.Name.LocalName)
                {
                    case "sp":
                    {
                        var ph = child.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
                        if (!slideLevel && ph != null)
                            break;   // 母版/版式占位符只作为继承模板，不直接绘制
                        DrawShape(dc, child, ctx, partPath ?? "", rels, slideLevel ? ph : null);
                        break;
                    }
                    case "pic":
                        DrawPicture(dc, child, ctx, partPath ?? "", rels);
                        break;
                    case "grpSp":
                        DrawGroup(dc, child, ctx, partPath ?? "", rels, slideLevel);
                        break;
                    case "graphicFrame":
                        DrawGraphicFrame(dc, child, ctx, partPath ?? "", rels);
                        break;
                    case "cxnSp":
                        DrawConnector(dc, child, ctx, partPath ?? "", rels);
                        break;
                }
            }
            catch
            {
                // 单个损坏/不支持对象不影响整页渲染
            }
        }
    }

    private static void DrawGroup(DrawingContext dc, XElement grp, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels, bool slideLevel)
    {
        var grpSpPr = grp.Element(P + "grpSpPr");
        var xfrm = grpSpPr?.Element(A + "xfrm");
        if (xfrm == null)
            return;
        var off = xfrm.Element(A + "off");
        var ext = xfrm.Element(A + "ext");
        var chOff = xfrm.Element(A + "chOff");
        var chExt = xfrm.Element(A + "chExt");
        if (off == null || ext == null || chOff == null || chExt == null)
            return;
        double ox = ReadLong(off.Attribute("x"), 0) * ctx.PxPerEmu;
        double oy = ReadLong(off.Attribute("y"), 0) * ctx.PxPerEmu;
        double ex = ReadLong(ext.Attribute("cx"), 0) * ctx.PxPerEmu;
        double ey = ReadLong(ext.Attribute("cy"), 0) * ctx.PxPerEmu;
        double cox = ReadLong(chOff.Attribute("x"), 0) * ctx.PxPerEmu;
        double coy = ReadLong(chOff.Attribute("y"), 0) * ctx.PxPerEmu;
        double cex = ReadLong(chExt.Attribute("cx"), 0) * ctx.PxPerEmu;
        double cey = ReadLong(chExt.Attribute("cy"), 0) * ctx.PxPerEmu;
        if (ex <= 0 || ey <= 0 || cex <= 0 || cey <= 0)
            return;
        double sx = ex / cex;
        double sy = ey / cey;
        var matrix = Matrix.Identity;
        matrix.Scale(sx, sy);
        matrix.Translate(ox - cox * sx, oy - coy * sy);
        int pushes = 0;
        double rot = ReadDouble(xfrm.Attribute("rot"), 0) / 60000.0;
        if (Math.Abs(rot) > 0.01)
        {
            dc.PushTransform(new RotateTransform(rot, ox + ex / 2, oy + ey / 2));
            pushes++;
        }
        dc.PushTransform(new MatrixTransform(matrix));
        pushes++;
        try
        {
            DrawShapeTree(dc, grp, ctx, partPath, rels, slideLevel);
        }
        finally
        {
            while (pushes-- > 0)
                dc.Pop();
        }
    }

    private static void DrawShape(DrawingContext dc, XElement sp, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels, XElement? ph)
    {
        var spPr = sp.Element(P + "spPr");
        var xfrm = spPr?.Element(A + "xfrm");
        PlaceholderInfo? phInfo = ph != null ? FindPlaceholder(ph, ctx) : null;

        double x, y, w, h;
        if (!TryReadXfrmRect(xfrm, ctx.PxPerEmu, out x, out y, out w, out h))
        {
            if (phInfo == null)
                return;
            x = phInfo.X;
            y = phInfo.Y;
            w = phInfo.W;
            h = phInfo.H;
        }
        if (w <= 0 || h <= 0)
            return;

        string? prst = spPr?.Element(A + "prstGeom")?.Attribute("prst")?.Value;
        bool custom = spPr?.Element(A + "custGeom") != null;
        if (string.IsNullOrEmpty(prst) && !custom)
            prst = "rect";

        double cx = x + w / 2, cy = y + h / 2;
        double rot = ReadDouble(xfrm?.Attribute("rot"), 0) / 60000.0;
        bool flipH = ReadBool(xfrm?.Attribute("flipH"));
        bool flipV = ReadBool(xfrm?.Attribute("flipV"));
        int pushes = 0;
        if (Math.Abs(rot) > 0.01)
        {
            dc.PushTransform(new RotateTransform(rot, cx, cy));
            pushes++;
        }
        if (flipH || flipV)
        {
            dc.PushTransform(new ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1, cx, cy));
            pushes++;
        }
        try
        {
            bool isLine = string.Equals(prst, "line", StringComparison.OrdinalIgnoreCase)
                          || string.Equals(prst, "straightConnector1", StringComparison.OrdinalIgnoreCase);
            Brush? fill = ParseShapeFill(sp, spPr, ctx, partPath, rels, null);
            Pen? pen = ParseShapePen(sp, spPr, ctx, partPath, rels);
            if (isLine)
            {
                pen ??= new Pen(Brushes.Black, 1);
                dc.DrawLine(pen, new Point(x, y), new Point(x + w, y + h));
            }
            else
            {
                Geometry? geometry = custom
                    ? BuildCustomGeometry(spPr!.Element(A + "custGeom")!, x, y, w, h)
                    : BuildPresetGeometry(prst ?? "rect", x, y, w, h);
                if (geometry != null)
                    dc.DrawGeometry(fill, pen, geometry);
            }

            var txBody = sp.Element(P + "txBody");
            if (txBody != null)
                DrawTextBody(dc, txBody, new Rect(x, y, w, h), ctx, phInfo, sp, partPath, rels);
        }
        finally
        {
            while (pushes-- > 0)
                dc.Pop();
        }
    }

    private static void DrawConnector(DrawingContext dc, XElement cxn, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels)
    {
        var spPr = cxn.Element(P + "spPr");
        var xfrm = spPr?.Element(A + "xfrm");
        if (!TryReadXfrmRect(xfrm, ctx.PxPerEmu, out double x, out double y, out double w, out double h))
            return;
        double cx = x + w / 2, cy = y + h / 2;
        double rot = ReadDouble(xfrm?.Attribute("rot"), 0) / 60000.0;
        bool flipH = ReadBool(xfrm?.Attribute("flipH"));
        bool flipV = ReadBool(xfrm?.Attribute("flipV"));
        int pushes = 0;
        if (Math.Abs(rot) > 0.01)
        {
            dc.PushTransform(new RotateTransform(rot, cx, cy));
            pushes++;
        }
        if (flipH || flipV)
        {
            dc.PushTransform(new ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1, cx, cy));
            pushes++;
        }
        try
        {
            Pen? pen = ParseShapePen(cxn, spPr, ctx, partPath, rels) ?? new Pen(Brushes.Black, 1);
            dc.DrawLine(pen, new Point(x, y), new Point(x + w, y + h));
        }
        finally
        {
            while (pushes-- > 0)
                dc.Pop();
        }
    }

    private static void DrawPicture(DrawingContext dc, XElement pic, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels)
    {
        var spPr = pic.Element(P + "spPr");
        var xfrm = spPr?.Element(A + "xfrm");
        if (!TryReadXfrmRect(xfrm, ctx.PxPerEmu, out double x, out double y, out double w, out double h))
            return;
        var blipFill = pic.Element(P + "blipFill");
        BitmapSource? bmp = LoadBlipFillBitmap(blipFill, ctx, partPath, rels);
        if (bmp == null)
            return;

        double cx = x + w / 2, cy = y + h / 2;
        double rot = ReadDouble(xfrm?.Attribute("rot"), 0) / 60000.0;
        bool flipH = ReadBool(xfrm?.Attribute("flipH"));
        bool flipV = ReadBool(xfrm?.Attribute("flipV"));
        int pushes = 0;
        string? prst = spPr?.Element(A + "prstGeom")?.Attribute("prst")?.Value;
        Geometry? clipGeometry = null;
        if (!string.IsNullOrEmpty(prst) && !string.Equals(prst, "rect", StringComparison.OrdinalIgnoreCase))
            clipGeometry = BuildPresetGeometry(prst, x, y, w, h);
        if (clipGeometry != null)
        {
            dc.PushClip(clipGeometry);
            pushes++;
        }
        if (Math.Abs(rot) > 0.01)
        {
            dc.PushTransform(new RotateTransform(rot, cx, cy));
            pushes++;
        }
        if (flipH || flipV)
        {
            dc.PushTransform(new ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1, cx, cy));
            pushes++;
        }
        try
        {
            // 简单处理 blipFill 拉伸/平铺：默认 stretch 填满，tile 则按原尺寸平铺近似为拉伸
            dc.DrawImage(bmp, new Rect(x, y, w, h));
        }
        finally
        {
            while (pushes-- > 0)
                dc.Pop();
        }
    }

    private static BitmapSource? LoadBlipFillBitmap(XElement? blipFill, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels)
    {
        var blip = blipFill?.Element(A + "blip");
        if (blip == null)
            return null;
        string? rid = (string?)blip.Attribute(R + "embed") ?? (string?)blip.Attribute(R + "link");
        string? target = ctx.Package.ResolveRid(partPath, rid);
        if (target == null)
            return null;
        var bmp = ctx.Package.LoadBitmap(target);
        if (bmp == null)
            return null;
        var srcRect = blipFill!.Element(A + "srcRect");
        if (srcRect != null)
        {
            double l = ReadDouble(srcRect.Attribute("l"), 0) / 100000.0;
            double t = ReadDouble(srcRect.Attribute("t"), 0) / 100000.0;
            double r = ReadDouble(srcRect.Attribute("r"), 0) / 100000.0;
            double b = ReadDouble(srcRect.Attribute("b"), 0) / 100000.0;
            if (l > 0 || t > 0 || r > 0 || b > 0)
            {
                int px = Math.Max(1, bmp.PixelWidth);
                int py = Math.Max(1, bmp.PixelHeight);
                int sx = (int)Math.Round(px * Math.Clamp(l, 0, 0.99));
                int sy = (int)Math.Round(py * Math.Clamp(t, 0, 0.99));
                int cw = Math.Max(1, (int)Math.Round(px * Math.Clamp(1 - l - r, 0.01, 1)));
                int ch = Math.Max(1, (int)Math.Round(py * Math.Clamp(1 - t - b, 0.01, 1)));
                if (sx + cw > px) cw = px - sx;
                if (sy + ch > py) ch = py - sy;
                if (cw > 0 && ch > 0)
                {
                    try
                    {
                        var cropped = new CroppedBitmap(bmp, new Int32Rect(sx, sy, cw, ch));
                        cropped.Freeze();
                        bmp = cropped;
                    }
                    catch { }
                }
            }
        }
        return bmp;
    }

    private static void DrawGraphicFrame(DrawingContext dc, XElement frame, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels)
    {
        var tbl = frame.Descendants(A + "tbl").FirstOrDefault();
        if (tbl == null)
            return;
        var xfrm = frame.Element(P + "xfrm");
        if (!TryReadXfrmRect(xfrm, ctx.PxPerEmu, out double x, out double y, out _, out _))
            return;
        double cx = x, cy = y;
        int pushes = 0;
        double rot = ReadDouble(xfrm?.Attribute("rot"), 0) / 60000.0;
        if (Math.Abs(rot) > 0.01)
        {
            double w = ReadLong(xfrm?.Element(A + "ext")?.Attribute("cx"), 0) * ctx.PxPerEmu;
            double h = ReadLong(xfrm?.Element(A + "ext")?.Attribute("cy"), 0) * ctx.PxPerEmu;
            dc.PushTransform(new RotateTransform(rot, x + w / 2, y + h / 2));
            pushes++;
        }
        try
        {
            var gridCols = tbl.Element(A + "tblGrid")?.Elements(A + "gridCol").ToList() ?? new List<XElement>();
            var colWidths = gridCols.Select(c => ReadLong(c.Attribute("w"), 0) * ctx.PxPerEmu).ToList();
            if (colWidths.Count == 0 || colWidths.All(v => v <= 0))
            {
                double totalW = ReadLong(xfrm?.Element(A + "ext")?.Attribute("cx"), 0) * ctx.PxPerEmu;
                colWidths = new List<double> { totalW };
            }
            foreach (var tr in tbl.Elements(A + "tr"))
            {
                double rowH = ReadLong(tr.Attribute("h"), 0) * ctx.PxPerEmu;
                if (rowH <= 0)
                    rowH = 30;
                int col = 0;
                foreach (var tc in tr.Elements(A + "tc"))
                {
                    if (col >= colWidths.Count)
                        break;
                    var tcPr = tc.Element(A + "tcPr");
                    int span = Math.Max(1, (int)ReadDouble(tcPr?.Attribute("gridSpan"), 1));
                    double cellW = 0;
                    for (int i = 0; i < span && col + i < colWidths.Count; i++)
                        cellW += colWidths[col + i];
                    bool hMerge = ReadBool(tc.Attribute("hMerge"));
                    bool vMerge = ReadBool(tc.Attribute("vMerge"));
                    var cellRect = new Rect(cx, cy, cellW, rowH);
                    if (!hMerge && !vMerge)
                    {
                        Brush? fill = ParseFillParent(tcPr, ctx, partPath, rels, null);
                        if (fill != null)
                            dc.DrawRectangle(fill, null, cellRect);
                        DrawCellBorders(dc, tcPr, cellRect, ctx, partPath, rels);
                        var txBody = tc.Element(A + "txBody");
                        if (txBody != null)
                        {
                            double lIns = EmuAttr(tcPr?.Attribute("marL"), 91440) * ctx.PxPerEmu;
                            double rIns = EmuAttr(tcPr?.Attribute("marR"), 91440) * ctx.PxPerEmu;
                            double tIns = EmuAttr(tcPr?.Attribute("marT"), 45720) * ctx.PxPerEmu;
                            double bIns = EmuAttr(tcPr?.Attribute("marB"), 45720) * ctx.PxPerEmu;
                            var inner = new Rect(cellRect.X + lIns, cellRect.Y + tIns,
                                Math.Max(1, cellRect.Width - lIns - rIns), Math.Max(1, cellRect.Height - tIns - bIns));
                            DrawTextBody(dc, txBody, inner, ctx, null, null, partPath, rels, 18);
                        }
                    }
                    cx += cellW;
                    col += span;
                }
                cx = x;
                cy += rowH;
            }
        }
        finally
        {
            while (pushes-- > 0)
                dc.Pop();
        }
    }

    private static void DrawCellBorders(DrawingContext dc, XElement? tcPr, Rect rect, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels)
    {
        if (tcPr == null)
            return;
        void DrawBorder(string name, bool left, bool right, bool top, bool bottom, Point p1, Point p2)
        {
            var ln = tcPr.Element(A + name);
            if (ln == null || ln.Element(A + "noFill") != null)
                return;
            var brush = ParseFillParent(ln, ctx, partPath, rels, null) ?? Brushes.Black;
            double width = Math.Max(0.5, ReadDouble(ln.Attribute("w"), 12700) * ctx.PxPerEmu);
            var pen = new Pen(brush, width);
            pen.Freeze();
            dc.DrawLine(pen, p1, p2);
        }
        DrawBorder("lnL", true, false, false, false, rect.TopLeft, rect.BottomLeft);
        DrawBorder("lnR", false, true, false, false, rect.TopRight, rect.BottomRight);
        DrawBorder("lnT", false, false, true, false, rect.TopLeft, rect.TopRight);
        DrawBorder("lnB", false, false, false, true, rect.BottomLeft, rect.BottomRight);
    }

    // ══════════════════ 填充 / 描边 / 颜色 ══════════════════

    private static Brush? ParseShapeFill(XElement sp, XElement? spPr, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels, Color? phColor)
    {
        if (spPr != null)
        {
            bool explicitFill = spPr.Element(A + "solidFill") != null
                                || spPr.Element(A + "gradFill") != null
                                || spPr.Element(A + "blipFill") != null
                                || spPr.Element(A + "pattFill") != null
                                || spPr.Element(A + "noFill") != null;
            if (explicitFill)
                return ParseFillParent(spPr, ctx, partPath, rels, phColor);
        }
        var fillRef = sp.Element(P + "style")?.Element(A + "fillRef");
        return ParseStyleBrush(fillRef, ctx);
    }

    private static Brush? ParseStyleBrush(XElement? styleRef, SlideContext ctx)
    {
        if (styleRef == null)
            return null;
        int idx = (int)ReadDouble(styleRef.Attribute("idx"), 0);
        if (idx == 0)
            return null;
        var color = ParseColorElement(styleRef, ctx.Theme, null);
        if (!color.HasValue)
            return null;
        var brush = new SolidColorBrush(color.Value);
        brush.Freeze();
        return brush;
    }

    private static Brush? ParseFillParent(XElement? parent, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels, Color? phColor)
    {
        if (parent == null)
            return null;
        if (parent.Name == A + "noFill")
            return null;
        if (parent.Name == A + "solidFill" || parent.Name == A + "gradFill" || parent.Name == A + "blipFill")
            return ParseFillElement(parent, ctx, partPath, rels, phColor);
        if (parent.Element(A + "noFill") != null)
            return null;
        var solid = parent.Element(A + "solidFill");
        if (solid != null)
            return ParseFillElement(solid, ctx, partPath, rels, phColor);
        var grad = parent.Element(A + "gradFill");
        if (grad != null)
            return ParseFillElement(grad, ctx, partPath, rels, phColor);
        var blip = parent.Element(A + "blipFill");
        if (blip != null)
            return ParseFillElement(blip, ctx, partPath, rels, phColor);
        var patt = parent.Element(A + "pattFill");
        if (patt != null)
        {
            var fg = patt.Element(A + "fgClr");
            var color = fg != null ? ParseColorElement(fg, ctx.Theme, phColor) : null;
            if (color.HasValue)
            {
                var b = new SolidColorBrush(color.Value);
                b.Freeze();
                return b;
            }
        }
        return null;
    }

    private static Brush? ParseFillElement(XElement fillEl, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels, Color? phColor)
    {
        if (fillEl.Name == A + "solidFill")
        {
            var color = ParseColorElement(fillEl, ctx.Theme, phColor);
            if (!color.HasValue)
                return null;
            var b = new SolidColorBrush(color.Value);
            b.Freeze();
            return b;
        }
        if (fillEl.Name == A + "gradFill")
        {
            var stops = new GradientStopCollection();
            foreach (var gs in fillEl.Element(A + "gsLst")?.Elements(A + "gs") ?? Enumerable.Empty<XElement>())
            {
                var color = ParseColorElement(gs, ctx.Theme, phColor);
                if (!color.HasValue)
                    continue;
                double pos = Math.Clamp(ReadDouble(gs.Attribute("pos"), 0) / 100000.0, 0, 1);
                stops.Add(new GradientStop(color.Value, pos));
            }
            if (stops.Count == 0)
                return null;
            if (stops.Count == 1)
            {
                var b = new SolidColorBrush(stops[0].Color);
                b.Freeze();
                return b;
            }
            var lin = fillEl.Element(A + "lin");
            if (lin != null || fillEl.Element(A + "path") == null)
            {
                double angle = ReadDouble(lin?.Attribute("ang"), 0) / 60000.0 * Math.PI / 180.0;
                var start = new Point(0.5 - 0.5 * Math.Cos(angle), 0.5 - 0.5 * Math.Sin(angle));
                var end = new Point(0.5 + 0.5 * Math.Cos(angle), 0.5 + 0.5 * Math.Sin(angle));
                var gb = new LinearGradientBrush(stops, start, end);
                gb.Freeze();
                return gb;
            }
            else
            {
                var rb = new RadialGradientBrush(stops);
                rb.Freeze();
                return rb;
            }
        }
        if (fillEl.Name == A + "blipFill")
        {
            var bmp = LoadBlipFillBitmap(fillEl, ctx, partPath, rels);
            if (bmp == null)
                return null;
            var ib = new ImageBrush(bmp) { Stretch = Stretch.Fill };
            ib.Freeze();
            return ib;
        }
        return null;
    }

    private static Pen? ParseShapePen(XElement sp, XElement? spPr, SlideContext ctx,
        string partPath, IReadOnlyDictionary<string, PptxRelationship> rels)
    {
        var ln = spPr?.Element(A + "ln");
        XElement? lnRef = sp.Element(P + "style")?.Element(A + "lnRef");
        if (ln == null)
        {
            // 无显式线：PPT 默认无描边，仅 style lnRef 非 0 时补一条
            if (lnRef == null || (int)ReadDouble(lnRef.Attribute("idx"), 0) == 0)
                return null;
            var styleBrush = ParseStyleBrush(lnRef, ctx);
            if (styleBrush == null)
                return null;
            var stylePen = new Pen(styleBrush, Math.Max(0.5, 12700 * ctx.PxPerEmu));
            stylePen.Freeze();
            return stylePen;
        }
        if (ln.Element(A + "noFill") != null)
            return null;
        double width = Math.Max(0.4, ReadDouble(ln.Attribute("w"), 12700) * ctx.PxPerEmu);
        Brush? brush = ParseFillParent(ln, ctx, partPath, rels, null);
        if (brush == null && lnRef != null)
            brush = ParseStyleBrush(lnRef, ctx);
        brush ??= Brushes.Black;
        var pen = new Pen(brush, width);
        string? dash = (string?)ln.Element(A + "prstDash")?.Attribute("val");
        switch (dash)
        {
            case "dash":
            case "sysDash":
                pen.DashStyle = DashStyles.Dash;
                break;
            case "dot":
            case "sysDot":
                pen.DashStyle = DashStyles.Dot;
                break;
            case "dashDot":
            case "lgDashDot":
                pen.DashStyle = DashStyles.DashDot;
                break;
        }
        if (ln.Element(A + "round") != null)
        {
            pen.LineJoin = PenLineJoin.Round;
            pen.StartLineCap = PenLineCap.Round;
            pen.EndLineCap = PenLineCap.Round;
        }
        pen.Freeze();
        return pen;
    }

    private static Color? ParseColorElement(XElement? container, ThemeInfo theme, Color? phColor)
    {
        if (container == null)
            return null;
        XElement? colorEl = container.Name.Namespace == A && IsColorElementName(container.Name.LocalName)
            ? container
            : container.Elements().FirstOrDefault(e => e.Name.Namespace == A && IsColorElementName(e.Name.LocalName));
        if (colorEl == null)
            return null;
        Color? baseColor = null;
        string name = colorEl.Name.LocalName;
        switch (name)
        {
            case "srgbClr":
            {
                string hex = (string?)colorEl.Attribute("val") ?? "";
                baseColor = ParseHexColor(hex);
                break;
            }
            case "sysClr":
            {
                string hex = (string?)colorEl.Attribute("lastClr") ?? "";
                baseColor = ParseHexColor(hex) ?? Colors.Black;
                break;
            }
            case "schemeClr":
            {
                string val = ((string?)colorEl.Attribute("val") ?? "").ToLowerInvariant();
                string mapped = val switch
                {
                    "tx1" => "dk1",
                    "bg1" => "lt1",
                    "tx2" => "dk2",
                    "bg2" => "lt2",
                    _ => val
                };
                if (mapped == "phclr")
                    baseColor = phColor ?? Colors.Black;
                else
                    baseColor = theme.Get(mapped, Color.FromRgb(0x26, 0x26, 0x26));
                break;
            }
            case "prstClr":
            {
                string val = ((string?)colorEl.Attribute("val") ?? "").ToLowerInvariant();
                baseColor = val switch
                {
                    "black" => Colors.Black,
                    "white" => Colors.White,
                    "red" => Color.FromRgb(0xFF, 0x00, 0x00),
                    "green" => Color.FromRgb(0x00, 0x80, 0x00),
                    "blue" => Color.FromRgb(0x00, 0x00, 0xFF),
                    "yellow" => Color.FromRgb(0xFF, 0xFF, 0x00),
                    "orange" => Color.FromRgb(0xFF, 0xA5, 0x00),
                    "gray" or "grey" => Color.FromRgb(0x80, 0x80, 0x80),
                    "darkgray" or "darkgrey" => Color.FromRgb(0xA9, 0xA9, 0xA9),
                    _ => Colors.Black
                };
                break;
            }
            case "scrgbClr":
            {
                double r = ReadDouble(colorEl.Attribute("r"), 0) / 100000.0;
                double g = ReadDouble(colorEl.Attribute("g"), 0) / 100000.0;
                double b = ReadDouble(colorEl.Attribute("b"), 0) / 100000.0;
                baseColor = Color.FromRgb((byte)Math.Clamp(r * 255, 0, 255), (byte)Math.Clamp(g * 255, 0, 255), (byte)Math.Clamp(b * 255, 0, 255));
                break;
            }
            case "hslClr":
            {
                double h = ReadDouble(colorEl.Attribute("hue"), 0) / 60000.0;
                double s = Math.Clamp(ReadDouble(colorEl.Attribute("sat"), 0) / 100000.0, 0, 1);
                double l = Math.Clamp(ReadDouble(colorEl.Attribute("lum"), 0) / 100000.0, 0, 1);
                baseColor = HslToRgb(h, s, l);
                break;
            }
        }
        if (!baseColor.HasValue)
            return null;
        return ApplyColorTransforms(baseColor.Value, colorEl);
    }

    private static bool IsColorElementName(string name)
        => name is "srgbClr" or "schemeClr" or "sysClr" or "prstClr" or "scrgbClr" or "hslClr";

    private static Color ApplyColorTransforms(Color color, XElement colorEl)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0, a = color.A / 255.0;
        foreach (var mod in colorEl.Elements())
        {
            if (mod.Name.Namespace != A)
                continue;
            double val = ReadDouble(mod.Attribute("val"), 100000);
            switch (mod.Name.LocalName)
            {
                case "alpha":
                    a *= Math.Clamp(val / 100000.0, 0, 1);
                    break;
                case "alphaMod":
                    a = Math.Clamp(a * val / 100000.0, 0, 1);
                    break;
                case "alphaOff":
                    a = Math.Clamp(a + val / 100000.0, 0, 1);
                    break;
                case "lumMod":
                case "lumOff":
                {
                    var hsl = RgbToHsl(r, g, b);
                    if (mod.Name.LocalName == "lumMod")
                        hsl.L *= val / 100000.0;
                    else
                        hsl.L += val / 100000.0;
                    hsl.L = Math.Clamp(hsl.L, 0, 1);
                    var c = HslToRgb(hsl.H, hsl.S, hsl.L);
                    r = c.R / 255.0; g = c.G / 255.0; b = c.B / 255.0;
                    break;
                }
                case "tint":
                {
                    double t = Math.Clamp(val / 100000.0, 0, 1);
                    r = r * t + (1 - t); g = g * t + (1 - t); b = b * t + (1 - t);
                    break;
                }
                case "shade":
                {
                    double t = Math.Clamp(val / 100000.0, 0, 1);
                    r *= t; g *= t; b *= t;
                    break;
                }
            }
        }
        return Color.FromArgb(
            (byte)Math.Clamp(Math.Round(a * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(r * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(g * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(b * 255), 0, 255));
    }

    private static Color? ParseHexColor(string hex)
    {
        hex = hex.Trim().TrimStart('#');
        if (hex.Length == 8)
        {
            // ARGB 或 RRGGBBAA？OOXML srgbClr 只写 RRGGBB；若出现 8 位按 AARRGGBB 容错
            if (byte.TryParse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a8)
                && byte.TryParse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8)
                && byte.TryParse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8)
                && byte.TryParse(hex.Substring(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8))
                return Color.FromArgb(a8, r8, g8, b8);
        }
        if (hex.Length == 6
            && byte.TryParse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r)
            && byte.TryParse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g)
            && byte.TryParse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
            return Color.FromRgb(r, g, b);
        return null;
    }

    private static (double H, double S, double L) RgbToHsl(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2.0;
        if (Math.Abs(max - min) < 1e-6)
            return (0, 0, l);
        double d = max - min;
        double s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
        double h;
        if (max == r)
            h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g)
            h = (b - r) / d + 2;
        else
            h = (r - g) / d + 4;
        return (h * 60.0, s, l);
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        l = Math.Clamp(l, 0, 1);
        if (s <= 1e-6)
        {
            byte gray = (byte)Math.Clamp(Math.Round(l * 255), 0, 255);
            return Color.FromRgb(gray, gray, gray);
        }
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        double m = l - c / 2;
        double r1, g1, b1;
        if (h < 60) { r1 = c; g1 = x; b1 = 0; }
        else if (h < 120) { r1 = x; g1 = c; b1 = 0; }
        else if (h < 180) { r1 = 0; g1 = c; b1 = x; }
        else if (h < 240) { r1 = 0; g1 = x; b1 = c; }
        else if (h < 300) { r1 = x; g1 = 0; b1 = c; }
        else { r1 = c; g1 = 0; b1 = x; }
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255), 0, 255));
    }

    // ══════════════════ 几何图形 ══════════════════

    private static Geometry? BuildPresetGeometry(string prst, double x, double y, double w, double h)
    {
        var rect = new Rect(x, y, w, h);
        switch (prst.ToLowerInvariant())
        {
            case "rect":
            case "textbox":
                return new RectangleGeometry(rect);
            case "roundrect":
            case "round2samerect":
            case "round1rect":
            case "round2diagrect":
            {
                double r = Math.Min(w, h) * 0.1667;
                return new RectangleGeometry(rect, r, r);
            }
            case "ellipse":
            case "circle":
                return new EllipseGeometry(rect);
            case "triangle":
                return Polygon(new Point(x + w / 2, y), new Point(x + w, y + h), new Point(x, y + h));
            case "rtTriangle":
                return Polygon(new Point(x, y), new Point(x + w, y + h), new Point(x, y + h));
            case "diamond":
                return Polygon(new Point(x + w / 2, y), new Point(x + w, y + h / 2),
                    new Point(x + w / 2, y + h), new Point(x, y + h / 2));
            case "parallelogram":
                return Polygon(new Point(x + w * 0.25, y), new Point(x + w, y),
                    new Point(x + w * 0.75, y + h), new Point(x, y + h));
            case "trapezoid":
                return Polygon(new Point(x + w * 0.25, y), new Point(x + w * 0.75, y),
                    new Point(x + w, y + h), new Point(x, y + h));
            case "pentagon":
            {
                var pts = new List<Point>();
                for (int i = 0; i < 5; i++)
                {
                    double ang = -Math.PI / 2 + i * 2 * Math.PI / 5;
                    pts.Add(new Point(x + w / 2 + w / 2 * Math.Cos(ang), y + h / 2 + h / 2 * Math.Sin(ang)));
                }
                return Polygon(pts.ToArray());
            }
            case "hexagon":
                return Polygon(new Point(x + w * 0.25, y), new Point(x + w * 0.75, y),
                    new Point(x + w, y + h / 2), new Point(x + w * 0.75, y + h),
                    new Point(x + w * 0.25, y + h), new Point(x, y + h / 2));
            case "chevron":
                return Polygon(new Point(x, y), new Point(x + w * 0.75, y), new Point(x + w, y + h / 2),
                    new Point(x + w * 0.75, y + h), new Point(x, y + h), new Point(x + w * 0.25, y + h / 2));
            case "homeplate":
                return Polygon(new Point(x, y), new Point(x + w * 0.8, y), new Point(x + w, y + h / 2),
                    new Point(x + w * 0.8, y + h), new Point(x, y + h));
            case "rightarrow":
                return Polygon(new Point(x, y + h * 0.25), new Point(x + w * 0.6, y + h * 0.25),
                    new Point(x + w * 0.6, y), new Point(x + w, y + h / 2),
                    new Point(x + w * 0.6, y + h), new Point(x + w * 0.6, y + h * 0.75),
                    new Point(x, y + h * 0.75));
            case "leftarrow":
                return Polygon(new Point(x + w, y + h * 0.25), new Point(x + w * 0.4, y + h * 0.25),
                    new Point(x + w * 0.4, y), new Point(x, y + h / 2),
                    new Point(x + w * 0.4, y + h), new Point(x + w * 0.4, y + h * 0.75),
                    new Point(x + w, y + h * 0.75));
            case "downarrow":
                return Polygon(new Point(x + w * 0.25, y), new Point(x + w * 0.75, y),
                    new Point(x + w * 0.75, y + h * 0.6), new Point(x + w, y + h * 0.6),
                    new Point(x + w / 2, y + h), new Point(x, y + h * 0.6),
                    new Point(x + w * 0.25, y + h * 0.6));
            case "uparrow":
                return Polygon(new Point(x + w * 0.25, y + h), new Point(x + w * 0.75, y + h),
                    new Point(x + w * 0.75, y + h * 0.4), new Point(x + w, y + h * 0.4),
                    new Point(x + w / 2, y), new Point(x, y + h * 0.4),
                    new Point(x + w * 0.25, y + h * 0.4));
            case "plus":
                return Polygon(
                    new Point(x + w / 3, y), new Point(x + w * 2 / 3, y),
                    new Point(x + w * 2 / 3, y + h / 3), new Point(x + w, y + h / 3),
                    new Point(x + w, y + h * 2 / 3), new Point(x + w * 2 / 3, y + h * 2 / 3),
                    new Point(x + w * 2 / 3, y + h), new Point(x + w / 3, y + h),
                    new Point(x + w / 3, y + h * 2 / 3), new Point(x, y + h * 2 / 3),
                    new Point(x, y + h / 3), new Point(x + w / 3, y + h / 3));
            case "star5":
            case "star":
            {
                var pts = new List<Point>();
                double outer = Math.Min(w, h) / 2;
                double inner = outer * 0.382;
                double cx = x + w / 2, cy = y + h / 2;
                for (int i = 0; i < 10; i++)
                {
                    double ang = -Math.PI / 2 + i * Math.PI / 5;
                    double r = i % 2 == 0 ? outer : inner;
                    pts.Add(new Point(cx + r * Math.Cos(ang) * (w / Math.Min(w, h)), cy + r * Math.Sin(ang) * (h / Math.Min(w, h))));
                }
                return Polygon(pts.ToArray());
            }
            case "donut":
            {
                var outerGeo = new EllipseGeometry(rect);
                double innerR = Math.Min(w, h) * 0.25;
                var innerRect = new Rect(x + w / 2 - innerR, y + h / 2 - innerR, innerR * 2, innerR * 2);
                return Geometry.Combine(outerGeo, new EllipseGeometry(innerRect), GeometryCombineMode.Exclude, null);
            }
            case "flowchartdelay":
            case "arc":
            case "pie":
            case "chord":
            default:
                return new RectangleGeometry(rect);
        }
    }

    private static Geometry? BuildCustomGeometry(XElement custGeom, double x, double y, double w, double h)
    {
        var pathLst = custGeom.Element(A + "pathLst");
        if (pathLst == null)
            return new RectangleGeometry(new Rect(x, y, w, h));
        var geo = new StreamGeometry();
        bool any = false;
        using (var gctx = geo.Open())
        {
            foreach (var path in pathLst.Elements(A + "path"))
            {
                double pw = ReadDouble(path.Attribute("w"), 0);
                double ph = ReadDouble(path.Attribute("h"), 0);
                double sx = pw > 0 ? w / pw : 1;
                double sy = ph > 0 ? h / ph : 1;
                if (pw <= 0) sx = w;
                if (ph <= 0) sy = h;
                Point Map(double px, double py) => new Point(x + px * sx, y + py * sy);
                bool figureOpen = false;
                foreach (var cmd in path.Elements())
                {
                    switch (cmd.Name.LocalName)
                    {
                        case "moveTo":
                        {
                            var pt = cmd.Element(A + "pt");
                            if (pt == null) break;
                            if (figureOpen)
                            {
                                gctx.BeginFigure(Map(ReadLong(pt.Attribute("x"), 0), ReadLong(pt.Attribute("y"), 0)), true, true);
                                figureOpen = false;
                            }
                            else
                            {
                                gctx.BeginFigure(Map(ReadLong(pt.Attribute("x"), 0), ReadLong(pt.Attribute("y"), 0)), true, true);
                            }
                            figureOpen = true;
                            break;
                        }
                        case "lnTo":
                        {
                            var pt = cmd.Element(A + "pt");
                            if (pt == null) break;
                            if (!figureOpen)
                            {
                                gctx.BeginFigure(Map(ReadLong(pt.Attribute("x"), 0), ReadLong(pt.Attribute("y"), 0)), true, true);
                                figureOpen = true;
                            }
                            else
                            {
                                gctx.LineTo(Map(ReadLong(pt.Attribute("x"), 0), ReadLong(pt.Attribute("y"), 0)), true, true);
                            }
                            break;
                        }
                        case "cubicBezTo":
                        {
                            var pts = cmd.Elements(A + "pt").ToList();
                            if (pts.Count >= 3 && figureOpen)
                            {
                                gctx.BezierTo(
                                    Map(ReadLong(pts[0].Attribute("x"), 0), ReadLong(pts[0].Attribute("y"), 0)),
                                    Map(ReadLong(pts[1].Attribute("x"), 0), ReadLong(pts[1].Attribute("y"), 0)),
                                    Map(ReadLong(pts[2].Attribute("x"), 0), ReadLong(pts[2].Attribute("y"), 0)),
                                    true, true);
                            }
                            break;
                        }
                        case "quadBezTo":
                        {
                            var pts = cmd.Elements(A + "pt").ToList();
                            if (pts.Count >= 2 && figureOpen)
                            {
                                gctx.QuadraticBezierTo(
                                    Map(ReadLong(pts[0].Attribute("x"), 0), ReadLong(pts[0].Attribute("y"), 0)),
                                    Map(ReadLong(pts[1].Attribute("x"), 0), ReadLong(pts[1].Attribute("y"), 0)),
                                    true, true);
                            }
                            break;
                        }
                        case "close":
                            figureOpen = false;
                            break;
                    }
                }
                any = true;
            }
        }
        if (!any)
            return new RectangleGeometry(new Rect(x, y, w, h));
        geo.Freeze();
        return geo;
    }

    private static StreamGeometry Polygon(params Point[] points)
    {
        var geo = new StreamGeometry();
        using (var gctx = geo.Open())
        {
            if (points.Length >= 2)
            {
                gctx.BeginFigure(points[0], true, true);
                for (int i = 1; i < points.Length; i++)
                    gctx.LineTo(points[i], true, true);
            }
        }
        geo.Freeze();
        return geo;
    }

    // ══════════════════ 文本 ══════════════════

    private static void DrawTextBody(DrawingContext dc, XElement txBody, Rect shapeRect, SlideContext ctx,
        PlaceholderInfo? phInfo, XElement? sp, string partPath, IReadOnlyDictionary<string, PptxRelationship> rels,
        double? forcedDefaultPt = null)
    {
        bool hasAnyText = txBody.Descendants(A + "t").Any(t => !string.IsNullOrEmpty(t.Value));
        bool hasParagraph = txBody.Elements(A + "p").Any();
        if (!hasAnyText && !hasParagraph)
            return;

        var bodyPr = txBody.Element(A + "bodyPr");
        double lIns = EmuAttr(bodyPr?.Attribute("lIns"), 91440) * ctx.PxPerEmu;
        double rIns = EmuAttr(bodyPr?.Attribute("rIns"), 91440) * ctx.PxPerEmu;
        double tIns = EmuAttr(bodyPr?.Attribute("tIns"), 45720) * ctx.PxPerEmu;
        double bIns = EmuAttr(bodyPr?.Attribute("bIns"), 45720) * ctx.PxPerEmu;
        var textRect = new Rect(shapeRect.X + lIns, shapeRect.Y + tIns,
            Math.Max(1, shapeRect.Width - lIns - rIns), Math.Max(1, shapeRect.Height - tIns - bIns));

        string phType = GetPhType(sp);
        double defPt = forcedDefaultPt ?? phInfo?.DefaultPt ?? ctx.DefaultPtForType(phType);
        if (defPt <= 0)
            defPt = 18;
        string anchor = bodyPr?.Attribute("anchor")?.Value
                        ?? phInfo?.Anchor
                        ?? (phInfo != null && (phType is "title" or "ctrTitle") ? "ctr" : "t");
        bool wrap = !string.Equals(bodyPr?.Attribute("wrap")?.Value, "none", StringComparison.OrdinalIgnoreCase);

        var defRPr = txBody.Element(A + "lstStyle")?.Element(A + "lvl1pPr")?.Element(A + "defRPr");
        double baseDefPt = ReadSz(defRPr) ?? defPt;
        Color defColor = ReadRunColor(defRPr, ctx.Theme) ?? Color.FromRgb(0x26, 0x26, 0x26);
        FontFamily defFont = ResolveFont(GetRunFont(defRPr), ctx.Theme);

        var panel = new StackPanel { Orientation = Orientation.Vertical };
        int paragraphCount = 0;
        foreach (var para in txBody.Elements(A + "p"))
        {
            var pPr = para.Element(A + "pPr");
            var pDefRPr = pPr?.Element(A + "defRPr");
            double paraDefPt = ReadSz(pDefRPr) ?? baseDefPt;
            var tb = new TextBlock
            {
                TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                TextAlignment = ParseAlignment((string?)pPr?.Attribute("algn") ?? "l"),
                FontFamily = ResolveFont(GetRunFont(pDefRPr), ctx.Theme),
                FontSize = Math.Max(1, paraDefPt * ctx.PtToPx),
                Foreground = FreezeBrush(ReadRunColor(pDefRPr, ctx.Theme) ?? defColor)
            };
            double afterPx = 0;
            var spcAftPts = pPr?.Element(A + "spcAft")?.Element(A + "spcPts");
            if (spcAftPts != null)
                afterPx = ReadDouble(spcAftPts.Attribute("val"), 0) / 100.0 * ctx.PtToPx;
            double beforePx = 0;
            var spcBefPts = pPr?.Element(A + "spcBef")?.Element(A + "spcPts");
            if (spcBefPts != null)
                beforePx = ReadDouble(spcBefPts.Attribute("val"), 0) / 100.0 * ctx.PtToPx;
            double marL = EmuAttr(pPr?.Attribute("marL"), 0) * ctx.PxPerEmu;
            tb.Margin = new Thickness(Math.Max(0, marL), beforePx, 0, afterPx);

            // 项目符号
            var buChar = (string?)pPr?.Element(A + "buChar")?.Attribute("char");
            var buAuto = (string?)pPr?.Element(A + "buAutoNum")?.Attribute("type");
            var buNone = pPr?.Element(A + "buNone");
            if (buNone == null)
            {
                if (!string.IsNullOrEmpty(buChar))
                    AddTextRun(tb, buChar + " ", pDefRPr, ctx, paraDefPt, defFont, defColor);
                else if (!string.IsNullOrEmpty(buAuto))
                    AddTextRun(tb, "• ", pDefRPr, ctx, paraDefPt, defFont, defColor);
            }

            bool hasRunContent = false;
            foreach (var node in para.Elements())
            {
                if (node.Name == A + "r")
                {
                    var rPr = node.Element(A + "rPr");
                    string text = node.Element(A + "t")?.Value ?? "";
                    if (text.Length > 0)
                    {
                        AddTextRun(tb, text, rPr, ctx, paraDefPt, defFont, defColor);
                        hasRunContent = true;
                    }
                }
                else if (node.Name == A + "fld")
                {
                    var rPr = node.Element(A + "rPr");
                    string text = node.Element(A + "t")?.Value ?? "";
                    if (text.Length > 0)
                    {
                        AddTextRun(tb, text, rPr, ctx, paraDefPt, defFont, defColor);
                        hasRunContent = true;
                    }
                }
                else if (node.Name == A + "br")
                {
                    tb.Inlines.Add(new LineBreak());
                    hasRunContent = true;
                }
            }
            if (!hasRunContent)
            {
                var endRPr = para.Element(A + "endParaRPr");
                double endPt = ReadSz(endRPr) ?? paraDefPt;
                var blank = new Run(" ") { FontSize = Math.Max(1, endPt * ctx.PtToPx) };
                tb.Inlines.Add(blank);
            }

            var lnSpc = pPr?.Element(A + "lnSpc")?.Element(A + "spcPct");
            if (lnSpc != null && lnSpc.Attribute("val") != null)
            {
                double pct = ReadDouble(lnSpc.Attribute("val"), 100000) / 100000.0;
                if (pct > 0.1 && pct < 5)
                {
                    tb.LineHeight = Math.Max(1, paraDefPt * ctx.PtToPx * pct * 1.2);
                    tb.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                }
            }
            panel.Children.Add(tb);
            paragraphCount++;
        }
        if (paragraphCount == 0)
            return;

        // 先用实际文本区宽度测量，再按测量高度离屏栅格化（最终像素坐标系，1 DIP = 1 px）
        panel.Measure(new Size(textRect.Width, double.PositiveInfinity));
        double desiredHeight = panel.DesiredSize.Height;
        if (double.IsNaN(desiredHeight) || desiredHeight <= 0)
            return;
        int pw = Math.Max(1, (int)Math.Ceiling(textRect.Width));
        int ph = Math.Max(1, (int)Math.Ceiling(Math.Min(textRect.Height, desiredHeight)));
        panel.Width = pw;
        panel.Measure(new Size(pw, double.PositiveInfinity));
        panel.Arrange(new Rect(0, 0, pw, ph));
        panel.UpdateLayout();

        var textBitmap = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        textBitmap.Render(panel);
        textBitmap.Freeze();

        double drawY = textRect.Y;
        if (anchor == "ctr" || anchor == "c")
            drawY = textRect.Y + (textRect.Height - ph) / 2.0;
        else if (anchor == "b")
            drawY = textRect.Y + textRect.Height - ph;
        if (anchor != "ctr" && anchor != "c" && anchor != "b")
            drawY = Math.Max(textRect.Y, Math.Min(drawY, textRect.Bottom - ph));

        dc.PushClip(new RectangleGeometry(textRect));
        try
        {
            dc.DrawImage(textBitmap, new Rect(textRect.X, drawY, pw, ph));
        }
        finally
        {
            dc.Pop();
        }
    }

    private static void AddTextRun(TextBlock tb, string text, XElement? rPr, SlideContext ctx,
        double basePt, FontFamily defFont, Color defColor)
    {
        if (string.IsNullOrEmpty(text))
            return;
        var run = new Run(text);
        double pt = ReadSz(rPr) ?? basePt;
        run.FontSize = Math.Max(1, pt * ctx.PtToPx);
        if (ReadBool(rPr?.Attribute("b")))
            run.FontWeight = FontWeights.Bold;
        if (ReadBool(rPr?.Attribute("i")))
            run.FontStyle = FontStyles.Italic;
        if (ReadBool(rPr?.Attribute("u")))
            run.TextDecorations = TextDecorations.Underline;
        var color = ReadRunColor(rPr, ctx.Theme);
        if (color.HasValue)
            run.Foreground = FreezeBrush(color.Value);
        string? typeface = GetRunFont(rPr);
        if (!string.IsNullOrWhiteSpace(typeface))
            run.FontFamily = ResolveFont(typeface, ctx.Theme);
        else
            run.FontFamily = defFont;
        if (!string.IsNullOrEmpty((string?)rPr?.Attribute("baseline")))
        {
            // 上标/下标轻微处理：只调整字号
            double baseline = ReadDouble(rPr?.Attribute("baseline"), 0);
            if (Math.Abs(baseline) > 1000)
                run.FontSize = Math.Max(1, run.FontSize * 0.75);
        }
        tb.Inlines.Add(run);
    }

    private static Color? ReadRunColor(XElement? rPr, ThemeInfo theme)
    {
        if (rPr == null)
            return null;
        var solid = rPr.Element(A + "solidFill");
        if (solid != null)
            return ParseColorElement(solid, theme, null);
        var grad = rPr.Element(A + "gradFill");
        if (grad != null)
        {
            var gs = grad.Element(A + "gsLst")?.Elements(A + "gs").FirstOrDefault();
            if (gs != null)
                return ParseColorElement(gs, theme, null);
        }
        return null;
    }

    private static string? GetRunFont(XElement? rPr)
    {
        if (rPr == null)
            return null;
        string? latin = (string?)rPr.Element(A + "latin")?.Attribute("typeface");
        if (!string.IsNullOrWhiteSpace(latin) && !latin.StartsWith("+", StringComparison.Ordinal))
            return latin;
        string? ea = (string?)rPr.Element(A + "ea")?.Attribute("typeface");
        if (!string.IsNullOrWhiteSpace(ea) && !ea.StartsWith("+", StringComparison.Ordinal))
            return ea;
        return null;
    }

    private static FontFamily ResolveFont(string? typeface, ThemeInfo theme)
    {
        if (string.IsNullOrWhiteSpace(typeface) || typeface.StartsWith("+", StringComparison.Ordinal))
            return new FontFamily("Microsoft YaHei");
        // 若指定字体缺失，WPF 复合字体回退会自动选择可用中文字体；显式追加微软雅黑提升中文命中率
        return new FontFamily($"{typeface}, Microsoft YaHei");
    }

    private static string ReadThemeFont(XElement? fontGroup)
    {
        string? latin = (string?)fontGroup?.Element(A + "latin")?.Attribute("typeface");
        if (!string.IsNullOrWhiteSpace(latin))
            return latin;
        string? ea = (string?)fontGroup?.Element(A + "ea")?.Attribute("typeface");
        return string.IsNullOrWhiteSpace(ea) ? "" : ea;
    }

    private static TextAlignment ParseAlignment(string algn) => algn switch
    {
        "ctr" => TextAlignment.Center,
        "r" => TextAlignment.Right,
        "just" or "dist" => TextAlignment.Justify,
        _ => TextAlignment.Left
    };

    private static string GetPhType(XElement? sp)
        => (string?)sp?.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph")?.Attribute("type") ?? "";

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    // ══════════════════ 基础解析工具 ══════════════════

    private static bool TryReadXfrmRect(XElement? xfrm, double pxPerEmu, out double x, out double y, out double w, out double h)
    {
        x = y = w = h = 0;
        var off = xfrm?.Element(A + "off");
        var ext = xfrm?.Element(A + "ext");
        if (off == null || ext == null)
            return false;
        long ox = ReadLong(off.Attribute("x"), 0);
        long oy = ReadLong(off.Attribute("y"), 0);
        long cx = ReadLong(ext.Attribute("cx"), 0);
        long cy = ReadLong(ext.Attribute("cy"), 0);
        if (cx <= 0 || cy <= 0)
            return false;
        x = ox * pxPerEmu;
        y = oy * pxPerEmu;
        w = cx * pxPerEmu;
        h = cy * pxPerEmu;
        return true;
    }

    private static double? ReadSz(XElement? rPr)
    {
        var attr = rPr?.Attribute("sz");
        if (attr == null)
            return null;
        if (double.TryParse(attr.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) && val > 0)
            return val / 100.0;
        return null;
    }

    private static long ReadLong(XAttribute? attr, long fallback)
    {
        if (attr == null)
            return fallback;
        return long.TryParse(attr.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val) ? val : fallback;
    }

    private static double ReadDouble(XAttribute? attr, double fallback)
    {
        if (attr == null)
            return fallback;
        return double.TryParse(attr.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) ? val : fallback;
    }

    private static double EmuAttr(XAttribute? attr, double fallback)
        => ReadDouble(attr, fallback);

    private static bool ReadBool(XAttribute? attr)
    {
        if (attr == null)
            return false;
        string v = attr.Value.Trim();
        return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "on", StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
    private static string GetDirectory(string path)
    {
        int idx = path.LastIndexOf('/');
        return idx < 0 ? "" : path.Substring(0, idx);
    }
    private static string GetFileName(string path)
    {
        int idx = path.LastIndexOf('/');
        return idx < 0 ? path : path.Substring(idx + 1);
    }
}