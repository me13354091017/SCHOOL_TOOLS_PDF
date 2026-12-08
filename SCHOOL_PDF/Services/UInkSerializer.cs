using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using SchoolPdf.Models;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Services;

/// <summary>UInk 1.0/1.1（Header.version = 10/11）读写实现，按 https://www.inkeys.top/standard/ 的公开规范：
/// 主文件是一串连续 MessagePack 对象——Header(Array 7) → Header Extension(Map) → 每页 Canvas(Map) + 若干 Ink(Map)。
///
/// 能力声明（规范允许读取与写入分别声明等级）：
/// 写入：基础级（Pen / Highlighter、opacity、nib 笔尖、逐点 width）；
/// 读取：核心级（Ink 笔迹按点位置与宽度还原；Shape / Media 跳过；Erase Ink 按 INK-11 跳过）。
/// 曲线插值、抗锯齿由各软件自行决定，点的位置、宽度、颜色与顺序保持一致（规范"通用"要求）。</summary>
public static class UInkSerializer
{
    public const string FileExtension = ".uink";
    /// <summary>UInk 1.0：ICC-CE 读取器硬性要求 Header.version = 10。</summary>
    public const int VersionIccCe = 10;
    /// <summary>UInk 1.1：规范要求 Header.version = 11；ICC-CE 会拒绝，Inkeys 可读。</summary>
    public const int Version11 = 11;

    public const string WriteLevelText = "UInk 1.0 基础级（兼容 ICC-CE）";
    public const string WriteLevelText11 = "UInk 1.1 基础级（新标准）";
    public const string ReadLevelText = "UInk 1.0/1.1 核心级";

    /// <summary>另存为对话框的版本选项：默认写 1.1（新标准），第二项才回退 1.0（兼容 ICC-CE）。</summary>
    public const string SaveFilter =
        "UInk 1.1（新标准，默认） (*.uink)|*.uink|UInk 1.0（兼容 ICC-CE） (*.uink)|*.uink";

    public static int VersionFromFilterIndex(int filterIndex) =>
        filterIndex == 2 ? VersionIccCe : Version11;

    public static string VersionLabel(int formatVersion) =>
        formatVersion == Version11 ? "UInk 1.1" : "UInk 1.0（ICC-CE 可打开墨迹）";

    /// <summary>私有扩展：把原始 PDF 一起塞进 Header Extension 的 extra 里。
    /// 键名和结构只由本程序识别；ICC-CE 读到 extra 会跳过非字符串值，不会因此判无效。</summary>
    private const string SchoolPdfExtraKey = "schoolPdf";

    public sealed class FileInfo
    {
        public int PageCount;
        public int Width;
        public int Height;

        /// <summary>内嵌的原始 PDF（旧文件/仅墨迹文件为 null）。</summary>
        public byte[]? PdfBytes;
        public string PdfName = "";
        public string PdfPassword = "";

        /// <summary>保存时每页的坐标宽高；用于打开内嵌 PDF 后按页精确缩放墨迹（缺省回退到全局 Width/Height）。</summary>
        public List<int> PageWidths = new();
        public List<int> PageHeights = new();
    }

    /// <summary>只读文件头：页数、画布尺寸，以及 Header Extension.extra 里内嵌的原始 PDF。
    /// 旧文件没有内嵌 PDF 时，调用方仍按画布尺寸建空白 PDF。</summary>
    public static bool TryInspect(byte[] data, out FileInfo info, out string error)
    {
        info = new FileInfo();
        error = "";
        int pos = 0;
        try
        {
            var header = MpValues.AsList(MpReader.Read(data, ref pos));
            if (header is null || header.Count < 7 || MpValues.AsInt(header[0]) != 0)
            {
                error = "无效文件：不是 UInk 墨迹（首块不是 Header）。";
                return false;
            }
            info.PageCount = Math.Max(1, MpValues.AsInt(header[5]) ?? 1);   // Header[5] = pageNum（[6] 是时间戳）

            var extension = MpValues.AsMap(MpReader.Read(data, ref pos));
            var devices = extension is not null && extension.TryGetValue("devices", out var d)
                ? MpValues.AsList(d) : null;
            if (devices is null || devices.Count == 0)
            {
                error = "无效文件：缺少画布尺寸（Header Extension.devices）。";
                return false;
            }
            var device = MpValues.AsMap(devices[0]);
            if (device is null)
            {
                error = "无效文件：画布尺寸无法解析。";
                return false;
            }
            info.Width = Math.Max(1, MpValues.AsInt(device.TryGetValue("width", out var w) ? w : null) ?? 1);
            info.Height = Math.Max(1, MpValues.AsInt(device.TryGetValue("height", out var h) ? h : null) ?? 1);

            var extra = extension is not null && extension.TryGetValue("extra", out var e)
                ? MpValues.AsMap(e) : null;
            if (extra is not null && extra.TryGetValue(SchoolPdfExtraKey, out var sp))
            {
                var school = MpValues.AsMap(sp);
                if (school is not null)
                {
                    info.PdfBytes = MpValues.AsBinary(school.TryGetValue("data", out var pd) ? pd : null);
                    info.PdfName = MpValues.AsString(school.TryGetValue("name", out var pn) ? pn : null) ?? "";
                    info.PdfPassword = MpValues.AsString(school.TryGetValue("password", out var pp) ? pp : null) ?? "";
                    if (MpValues.AsList(school.TryGetValue("pageWidths", out var pw) ? pw : null) is { } widths)
                        foreach (var item in widths)
                            info.PageWidths.Add(Math.Max(1, MpValues.AsInt(item) ?? 1));
                    if (MpValues.AsList(school.TryGetValue("pageHeights", out var ph) ? ph : null) is { } heights)
                        foreach (var item in heights)
                            info.PageHeights.Add(Math.Max(1, MpValues.AsInt(item) ?? 1));
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "无效文件：文件头无法解码：" + ex.Message;
            return false;
        }
    }

    /// <summary>把整份文档的墨迹写成 UInk 主文件字节（.uink）。空页不写，页序由 Canvas 的 pageIndex 决定。</summary>
    public static byte[] Build(IEnumerable<PageModel> pages, string documentName)
        => Build(pages, documentName, null, null);

    /// <summary>连同原始 PDF 一起写成单文件 .uink：PDF 放在 Header Extension.extra.schoolPdf，
    /// 本程序打开时还原原 PDF + 墨迹；其他 UInk 软件会跳过私有 extra，只显示墨迹。</summary>
    public static byte[] Build(IEnumerable<PageModel> pages, string documentName, byte[]? pdfBytes,
        string? pdfFileName, string? pdfPassword = null, int formatVersion = VersionIccCe,
        double coordinateScale = 1.0)
    {
        // 1.0 用平台无关逻辑像素；1.1 用设备像素，按当前 DPI 把 DIP 坐标换算成物理像素。
        double coord = formatVersion >= Version11 && coordinateScale > 0 ? coordinateScale : 1.0;
        var list = new List<PageModel>();
        int maxWidth = 1, maxHeight = 1;
        int pageNum = 0;
        var pageSizes = new List<(int W, int H)>();
        foreach (var page in pages)
        {
            int pageW = (int)Math.Max(1, Math.Round(page.ContentWidth * coord));
            int pageH = (int)Math.Max(1, Math.Round(page.ContentHeight * coord));
            if (pageW > maxWidth)
                maxWidth = pageW;
            if (pageH > maxHeight)
                maxHeight = pageH;
            pageSizes.Add((pageW, pageH));
            list.Add(page);
            pageNum++;   // 空白页也计入：每页都会写出一个 Canvas（FILE-5）
        }

        var deviceGuid = Guid.NewGuid().ToString();
        var workspaceGuid = Guid.NewGuid().ToString();
        var writer = new MpWriter();

        // ── Header：固定 array(7)，字段位宽不可变（HDR-1）──
        writer.WriteArray(7);
        writer.WriteUInt16(0);                          // type
        writer.WriteUInt16((ushort)formatVersion);      // 10 = ICC-CE 兼容；11 = UInk 1.1
        writer.WriteString(Guid.NewGuid().ToString());  // guid（str8，36 字符）
        writer.WriteUInt32(1);                          // deviceNum
        writer.WriteUInt32(1);                          // workspaceNum
        writer.WriteUInt32((uint)pageNum);              // pageNum
        writer.WriteUInt64((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        // ── Header Extension：一块显示区域 + 一个白板场景（HEXT-5：写了显式条目，Canvas 就必须引用 GUID）──
        bool hasPdf = pdfBytes is { Length: > 0 };
        writer.WriteMap(hasPdf ? 5 : 4);   // type / name / devices / workspaces [/ extra]
        writer.WriteString("type");
        writer.WriteUInt16(1);
        writer.WriteString("name");
        writer.WriteString(string.IsNullOrWhiteSpace(documentName) ? "墨迹" : documentName);
        writer.WriteString("devices");
        writer.WriteArray(1);
        writer.WriteMap(6);
        writer.WriteString("guid");
        writer.WriteString(deviceGuid);
        writer.WriteString("deviceType");
        writer.WriteInt32(0);                           // 0 Display
        writer.WriteString("x");
        writer.WriteInt32(0);
        writer.WriteString("y");
        writer.WriteInt32(0);
        writer.WriteString("width");
        writer.WriteUInt32((uint)Math.Max(1, maxWidth));
        writer.WriteString("height");
        writer.WriteUInt32((uint)Math.Max(1, maxHeight));
        writer.WriteString("workspaces");
        writer.WriteArray(1);
        writer.WriteMap(4);
        writer.WriteString("guid");
        writer.WriteString(workspaceGuid);
        writer.WriteString("workspaceType");
        writer.WriteInt32(1);                           // 1 Whiteboard
        writer.WriteString("name");
        writer.WriteString(string.IsNullOrWhiteSpace(documentName) ? "墨迹" : documentName);
        writer.WriteString("currentPageIndex");
        writer.WriteUInt32(0);

        if (hasPdf)
        {
            // 私有扩展：extra 是规范允许的软件私有字段；ICC-CE 的 ReadStringMap 遇到非字符串值会 Skip，
            // 所以内嵌 PDF 不会让 ICC-CE 判无效，它只是看不到 PDF 背景。
            writer.WriteString("extra");
            writer.WriteMap(1);
            writer.WriteString(SchoolPdfExtraKey);
            writer.WriteMap(string.IsNullOrEmpty(pdfPassword) ? 5 : 6);
            writer.WriteString("data");
            writer.WriteBinary(pdfBytes!);
            writer.WriteString("name");
            writer.WriteString(string.IsNullOrWhiteSpace(pdfFileName)
                ? (string.IsNullOrWhiteSpace(documentName) ? "document.pdf" : documentName + ".pdf")
                : pdfFileName);
            writer.WriteString("pageWidths");
            writer.WriteArray(pageSizes.Count);
            foreach (var size in pageSizes)
                writer.WriteUInt32((uint)size.W);
            writer.WriteString("pageHeights");
            writer.WriteArray(pageSizes.Count);
            foreach (var size in pageSizes)
                writer.WriteUInt32((uint)size.H);
            writer.WriteString("mimeType");
            writer.WriteString("application/pdf");
            if (!string.IsNullOrEmpty(pdfPassword))
            {
                writer.WriteString("password");
                writer.WriteString(pdfPassword);
            }
        }

        foreach (var page in list)
        {
            // ── Canvas：这一页在唯一 Device 上的第 0 层 ──
            writer.WriteMap(10);
            writer.WriteString("type");
            writer.WriteUInt16(2);
            writer.WriteString("workspaceGuid");
            writer.WriteString(workspaceGuid);
            writer.WriteString("deviceGuid");
            writer.WriteString(deviceGuid);
            writer.WriteString("pageGuid");
            writer.WriteString(Guid.NewGuid().ToString());
            writer.WriteString("pageIndex");
            writer.WriteUInt32((uint)page.PageIndex);
            writer.WriteString("pageNumber");
            writer.WriteUInt32((uint)(page.PageIndex + 1));
            writer.WriteString("layerIndex");
            writer.WriteUInt32(0);
            writer.WriteString("layerNumber");
            writer.WriteUInt32(0);
            writer.WriteString("background");
            writer.WriteMap(2);
            writer.WriteString("color");
            writer.WriteMap(1);
            writer.WriteString("fallback");
            writer.WriteUInt32(0xFFFFFF);
            writer.WriteString("pattern");
            writer.WriteInt32(0);
            writer.WriteString("viewport");
            writer.WriteMap(3);
            writer.WriteString("x");
            writer.WriteFloat32(0);
            writer.WriteString("y");
            writer.WriteFloat32(0);
            writer.WriteString("scale");
            writer.WriteFloat32(1);

            int contentId = 0;
            foreach (var stroke in page.Strokes)
            {
                var da = stroke.DrawingAttributes;
                var points = stroke.StylusPoints;
                if (points.Count == 0)
                    continue;
                bool highlighter = da.IsHighlighter;
                double baseHeight = highlighter
                    ? Math.Max(1.0, da.Height)
                    : Math.Max(1.0, da.Width);

                int keyCount = highlighter ? 9 : 8;
                writer.WriteMap(keyCount);
                writer.WriteString("type");
                writer.WriteUInt16(3);
                writer.WriteString("contentId");
                writer.WriteUInt32((uint)contentId);
                writer.WriteString("undoId");
                writer.WriteUInt32((uint)contentId);
                writer.WriteString("inkType");
                writer.WriteInt32(highlighter ? 2 : 1);          // 2 Highlighter / 1 Pen
                writer.WriteString("color");
                writer.WriteMap(1);
                writer.WriteString("fallback");
                writer.WriteUInt32((uint)((da.Color.R << 16) | (da.Color.G << 8) | da.Color.B));
                writer.WriteString("opacity");
                writer.WriteFloat32(highlighter ? Math.Clamp(da.Color.A / 255.0f, 0f, 1f) : 1f);
                writer.WriteString("texture");
                writer.WriteInt32(0);
                if (highlighter)
                {
                    writer.WriteString("nib");
                    writer.WriteMap(3);
                    writer.WriteString("shape");
                    writer.WriteInt32(1);                        // Rectangle
                    writer.WriteString("aspect");
                    writer.WriteFloat32(0.125f);                 // 1:8 竖直荧光笔
                    writer.WriteString("orientation");
                    writer.WriteInt32(0);                        // Fixed
                }
                writer.WriteString("points");
                writer.WriteArray(points.Count);

                double prevX = 0, prevY = 0;
                for (int i = 0; i < points.Count; i++)
                {
                    double x = points[i].X * coord;
                    double y = points[i].Y * coord;
                    // 压感直接烘焙进逐点 width（INK-8：UInk 不注册压感通道，笔锋只能体现在 width）
                    float pressure = points[i].PressureFactor;
                    float width = (float)(baseHeight * coord * (0.5 + Math.Clamp(pressure, 0f, 1f)));
                    if (width <= 0.05f)
                        width = 0.05f;

                    writer.WriteMap(3);
                    writer.WriteString("x");
                    writer.WriteFloat32(i == 0 ? (float)x : (float)(x - prevX));
                    writer.WriteString("y");
                    writer.WriteFloat32(i == 0 ? (float)y : (float)(y - prevY));
                    writer.WriteString("width");
                    writer.WriteFloat32(width);
                    prevX = x;
                    prevY = y;
                }
                contentId++;
            }
        }
        return writer.ToArray();
    }

    /// <summary>把若干页墨迹（无 PDF 背景，例如画板白板页）写成 UInk 主文件字节。
    /// 画板保存按钮走这里：默认 UInk 1.1，可直接被 Inkeys 等外部软件打开。</summary>
    public static byte[] BuildFromStrokes(IList<StrokeCollection> pageStrokes, double pageWidth, double pageHeight,
        string documentName, int formatVersion = Version11, double coordinateScale = 1.0)
    {
        var pages = new List<PageModel>();
        int w = (int)Math.Max(1, Math.Round(pageWidth));
        int h = (int)Math.Max(1, Math.Round(pageHeight));
        for (int i = 0; i < pageStrokes.Count; i++)
        {
            var page = new PageModel { PageIndex = i, ContentWidth = w, ContentHeight = h };
            foreach (var stroke in pageStrokes[i])
                page.Strokes.Add(stroke.Clone());   // 复制一份：保存不改动画布上的原始笔画
            pages.Add(page);
        }
        if (pages.Count == 0)
        {
            var blank = new PageModel { PageIndex = 0, ContentWidth = w, ContentHeight = h };
            pages.Add(blank);
        }
        return Build(pages, documentName, null, null, null, formatVersion, coordinateScale);
    }

    public sealed class ImportResult
    {
        public int PageCount;
        public int StrokeCount;
        public int ShapeCount;
        public int MediaCount;
        public int Version;
        public string Note = "";
        public string Error = "";
        public bool Ok => Error.Length == 0;
    }

    internal sealed class CanvasAcc
    {
        public int PageIndex;
        public readonly StrokeCollection Strokes = new();
    }

    /// <summary>读取 .uink 主文件，按 pageIndex 写回本文档对应页（文件中出现的页整体替换原有墨迹）。
    /// 崩溃恢复：解码失败即停，保留此前完整对象（FILE-16/17）；不认识的块跳过（TYPE-9）。</summary>
    public static ImportResult Apply(byte[] data, IList<PageModel> pages)
    {
        var result = new ImportResult();
        int pos = 0;
        object? headerObject;
        try
        {
            headerObject = MpReader.Read(data, ref pos, materializeBinary: false);
        }
        catch (Exception ex)
        {
            result.Error = "文件无法解码：" + ex.Message;
            return result;
        }

        var header = MpValues.AsList(headerObject);
        if (header is null || header.Count < 7 || MpValues.AsInt(header[0]) != 0)
        {
            result.Error = "无效文件：不是 UInk 墨迹（首块不是 Header）。";
            return result;
        }
        int version = MpValues.AsInt(header[1]) ?? -1;
        if (version < 10 || version > 19)
        {
            result.Error = $"不支持的 UInk 版本（Header.version = {version}）。";
            return result;
        }
        result.Version = version;

        var canvases = new Dictionary<string, CanvasAcc>(StringComparer.Ordinal);
        CanvasAcc? current = null;
        int fallbackIndex = 0;

        while (pos < data.Length)
        {
            object? block;
            try
            {
                block = MpReader.Read(data, ref pos, materializeBinary: false);
            }
            catch
            {
                break;   // 结尾截断/中间损坏：保留已经读完的部分
            }
            var map = MpValues.AsMap(block);
            if (map is null)
                continue;
            object? typeValue = map.TryGetValue("type", out var tv) ? tv : null;
            int type = MpValues.AsInt(typeValue) ?? -1;
            switch (type)
            {
                case 2:   // Canvas
                    {
                        string guid = MpValues.AsString(map.TryGetValue("pageGuid", out var g) ? g : null) ?? "";
                        int index = MpValues.AsInt(map.TryGetValue("pageIndex", out var pi) ? pi : null) ?? fallbackIndex;
                        fallbackIndex++;
                        if (guid.Length == 0)
                            guid = "temp-" + fallbackIndex;
                        var acc = new CanvasAcc { PageIndex = index };
                        canvases[guid] = acc;   // 同键后出现者整体替代（FILE-8）
                        current = acc;
                        break;
                    }
                case 3:   // Ink
                    if (current is null)
                        break;
                    var stroke = BuildStroke(map);
                    if (stroke is not null)
                        current.Strokes.Add(stroke);
                    break;
                case 6:   // Clear：按对象流顺序作用于此前内容
                    current?.Strokes.Clear();
                    break;
                case 5:
                    result.ShapeCount++;
                    break;
                case 4:
                    result.MediaCount++;
                    break;
            }
        }

        var ordered = new List<CanvasAcc>();
        foreach (var acc in canvases.Values)
            ordered.Add(acc);
        ordered.Sort((a, b) => a.PageIndex.CompareTo(b.PageIndex));

        foreach (var acc in ordered)
        {
            if (acc.PageIndex < 0 || acc.PageIndex >= pages.Count || acc.Strokes.Count == 0)
                continue;
            pages[acc.PageIndex].Strokes.Clear();
            foreach (var stroke in acc.Strokes)
                pages[acc.PageIndex].Strokes.Add(stroke);
            result.PageCount++;
            result.StrokeCount += acc.Strokes.Count;
        }

        if (result.PageCount == 0)
            result.Note = "文件里没有墨迹，已按原 PDF 打开。";
        else if (result.ShapeCount > 0 || result.MediaCount > 0)
            result.Note = $"（另有 {result.ShapeCount} 个图形、{result.MediaCount} 个媒体已跳过：本应用按核心级读取）";
        return result;
    }

    /// <summary>把一条 Ink 块还原为 WPF Stroke：点按 INK-4 逐点累加位移（float64 防误差），
    /// 宽度取整条平均作为 DrawingAttributes（WPF 不支持逐点变宽，压感用宽度相对值近似回填）。</summary>
    private static Stroke? BuildStroke(Dictionary<string, object?> map)
    {
        int inkType = MpValues.AsInt(map.TryGetValue("inkType", out var it) ? it : null) ?? 1;
        if (inkType == 0)
            return null;   // Erase Ink：未实现 Inkeys 附加级，按 INK-11 跳过

        var pointsNode = MpValues.AsList(map.TryGetValue("points", out var pn) ? pn : null);
        if (pointsNode is null || pointsNode.Count == 0)
            return null;

        int colorValue = 0;
        float opacity = 1f;
        if (MpValues.AsMap(map.TryGetValue("color", out var cn) ? cn : null) is { } colorMap)
        {
            int? fallback = MpValues.AsInt(colorMap.TryGetValue("fallback", out var fb) ? fb : null);
            if (fallback is not null)
                colorValue = fallback.Value & 0xFFFFFF;
        }
        if (MpValues.AsFloat(map.TryGetValue("opacity", out var op) ? op : null) is { } opv)
            opacity = Math.Clamp(opv, 0f, 1f);

        bool highlighter = inkType is 2 or 3;
        float aspect = 0.125f;
        if (MpValues.AsMap(map.TryGetValue("nib", out var nb) ? nb : null) is { } nibMap)
        {
            int shape = MpValues.AsInt(nibMap.TryGetValue("shape", out var sh) ? sh : null) ?? 0;
            if (shape == 1
                && MpValues.AsFloat(nibMap.TryGetValue("aspect", out var asp) ? asp : null) is { } a
                && a > 0)
                aspect = a;
        }

        var raw = new List<(double X, double Y, double W)>(pointsNode.Count);
        double x = 0, y = 0;
        double sumWidth = 0;
        double maxWidth = 0;
        foreach (var node in pointsNode)
        {
            var pm = MpValues.AsMap(node);
            if (pm is null)
                continue;
            double dx = MpValues.AsDouble(pm.TryGetValue("x", out var px) ? px : null) ?? 0;
            double dy = MpValues.AsDouble(pm.TryGetValue("y", out var py) ? py : null) ?? 0;
            double pw = MpValues.AsDouble(pm.TryGetValue("width", out var wv) ? wv : null) ?? 1;
            x += dx;
            y += dy;
            if (pw <= 0)
                pw = 1;
            raw.Add((x, y, pw));
            sumWidth += pw;
            if (pw > maxWidth)
                maxWidth = pw;
        }
        if (raw.Count == 0)
            return null;

        double meanWidth = sumWidth / raw.Count;

        var pointCollection = new StylusPointCollection();
        foreach (var (px, py, pw) in raw)
        {
            float pressure = maxWidth > 0
                ? (float)Math.Clamp(pw / maxWidth, 0.05, 1.0)
                : 0.5f;
            pointCollection.Add(new StylusPoint(px, py, pressure));
        }

        var attributes = new DrawingAttributes
        {
            Color = Color.FromRgb((byte)((colorValue >> 16) & 0xFF), (byte)((colorValue >> 8) & 0xFF), (byte)(colorValue & 0xFF)),
            FitToCurve = true
        };
        if (highlighter)
        {
            attributes.IsHighlighter = true;
            attributes.IgnorePressure = true;
            attributes.Color = Color.FromArgb(
                (byte)Math.Round(Math.Clamp(opacity, 0.02f, 1f) * 255),
                attributes.Color.R, attributes.Color.G, attributes.Color.B);
            attributes.Height = Math.Max(0.5, meanWidth);
            attributes.Width = Math.Max(0.5, meanWidth * Math.Max(0.02, aspect));
        }
        else
        {
            attributes.Width = Math.Max(0.5, meanWidth);
            attributes.Height = Math.Max(0.5, meanWidth);
        }
        return new Stroke(pointCollection, attributes);
    }

    /// <summary>建议文件名：<pdf 名>.uink。</summary>
    public static string SuggestFileName(string pdfPath)
    {
        string name = Path.GetFileNameWithoutExtension(pdfPath);
        if (string.IsNullOrWhiteSpace(name))
            name = "墨迹";
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return name + FileExtension;
    }
}
