using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using SchoolPdf.Models;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Services;

/// <summary>UInk 1.0/1.1 读写实现（Header、Header Extension 隐式单例、Canvas 唯一键/按页追加、
/// 七种基础 Shape、Ink 逐点宽度、Clear/Erase 低等级回退、未知内容跳过与损坏恢复）。
/// 能力声明按核心级读写分别列出，基础级（虚线/箭头/圆角/对象层/Highlighter 合成等）不在此声明。</summary>
public static class UInkSerializer
{
    public const string FileExtension = ".uink";
    public const int VersionIccCe = 10;
    public const int Version11 = 11;

    public const string WriteLevelText = "UInk 1.0 核心级（兼容 ICC-CE）";
    public const string WriteLevelText11 = "UInk 1.1 核心级（新标准）";
    public const string ReadLevelText = "UInk 1.0/1.1 核心级";

    public const string SaveFilter =
        "UInk 1.1（新标准，默认） (*.uink)|*.uink|UInk 1.0（兼容 ICC-CE） (*.uink)|*.uink";

    public static int VersionFromFilterIndex(int filterIndex) =>
        filterIndex == 2 ? VersionIccCe : Version11;

    public static string VersionLabel(int formatVersion) =>
        formatVersion == Version11 ? "UInk 1.1" : "UInk 1.0（ICC-CE 可打开墨迹）";

    private const string SchoolPdfExtraKey = "schoolPdf";

    /// <summary>逻辑文件身份：完整保存同一逻辑文件时复用 Header/Device/Workspace/页面 GUID；
    /// 另存为新逻辑文件时只换 Header.guid（VER-7）。</summary>
    public sealed class UInkFileIdentity
    {
        public string HeaderGuid { get; set; } = "";
        public string DeviceGuid { get; set; } = "";
        public string WorkspaceGuid { get; set; } = "";
        public List<string> PageGuids { get; set; } = new();
    }

    public sealed class FileInfo
    {
        public int PageCount;
        public int Width;
        public int Height;

        public byte[]? PdfBytes;
        public string PdfName = "";
        public string PdfPassword = "";
        public List<int> PageWidths = new();
        public List<int> PageHeights = new();

        public int Version;
        public UInkFileIdentity Identity = new();
        public bool RequiresSaveAs;
        public bool HasFallbackContent;
        public bool HasCorruption;
        public bool Truncated;
        public int ValidPrefixBytes;
        public string WarningText = "";
    }

    // ══════════════════════════ 公开检查/身份 ══════════════════════════

    /// <summary>只读结构：校验 Header、允许缺省 Extension（隐式单例），按实际 Canvas 计算页数与页序。</summary>
    public static bool TryInspect(byte[] data, out FileInfo info, out string error)
    {
        info = new FileInfo();
        error = "";
        if (!ParseDocument(data, out var doc, out error))
            return false;

        info.Version = doc.Version;
        info.PageCount = doc.Pages.Count;
        var firstDevice = doc.Devices.Count > 0 ? doc.Devices[0] : null;
        info.Width = Math.Max(1, firstDevice?.Width ?? 1920);
        info.Height = Math.Max(1, firstDevice?.Height ?? 1080);
        info.PdfBytes = doc.PdfBytes;
        info.PdfName = doc.PdfName;
        info.PdfPassword = doc.PdfPassword;
        info.PageWidths.AddRange(doc.PageWidths);
        info.PageHeights.AddRange(doc.PageHeights);
        info.Identity = doc.Identity;
        info.RequiresSaveAs = doc.NeedsSaveAs;
        info.HasFallbackContent = doc.HasAnyFallback;
        info.HasCorruption = doc.HasCorruption;
        info.Truncated = doc.IsTruncated;
        info.ValidPrefixBytes = doc.ValidPrefixBytes;
        info.WarningText = BuildWarningText(doc, false);
        return true;
    }

    /// <summary>从已有 UInk 字节读取逻辑文件身份（覆盖保存时复用 GUID）。</summary>
    public static bool TryReadIdentity(byte[] data, out UInkFileIdentity identity, out string error)
    {
        identity = new UInkFileIdentity();
        if (!ParseDocument(data, out var doc, out error))
            return false;
        identity = doc.Identity;
        return true;
    }

    public static bool TryReadIdentityFromFile(string path, out UInkFileIdentity identity, out string error)
    {
        identity = new UInkFileIdentity();
        try
        {
            return TryReadIdentity(File.ReadAllBytes(path), out identity, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>完整保存前的校验：Header 合法，且整个对象流都能完整解码到 EOF（不含损坏/截断）。</summary>
    public static bool TryValidateComplete(byte[] data, out string error)
    {
        if (!ParseDocument(data, out var doc, out error))
            return false;
        if (doc.HasCorruption)
        {
            error = "文件对象流中存在无法解码的内容。";
            return false;
        }
        if (doc.IsTruncated || doc.ValidPrefixBytes != data.Length)
        {
            error = "文件对象流在末尾被截断。";
            return false;
        }
        return true;
    }

    // ══════════════════════════ 写入 ══════════════════════════

    public static byte[] Build(IEnumerable<PageModel> pages, string documentName)
        => Build(pages, documentName, null, null);

    public static byte[] Build(IEnumerable<PageModel> pages, string documentName, byte[]? pdfBytes,
        string? pdfFileName, string? pdfPassword = null, int formatVersion = VersionIccCe,
        double coordinateScale = 1.0, UInkFileIdentity? identity = null, bool newLogicalFile = false)
    {
        double coord = formatVersion >= Version11 && coordinateScale > 0 ? coordinateScale : 1.0;
        var list = new List<PageModel>();
        int maxWidth = 1, maxHeight = 1;
        var pageSizes = new List<(int W, int H)>();
        foreach (var page in pages)
        {
            int pageW = (int)Math.Max(1, Math.Round(page.ContentWidth * coord));
            int pageH = (int)Math.Max(1, Math.Round(page.ContentHeight * coord));
            if (pageW > maxWidth) maxWidth = pageW;
            if (pageH > maxHeight) maxHeight = pageH;
            pageSizes.Add((pageW, pageH));
            list.Add(page);
        }

        bool reuseDevice = identity is not null && IsValidUuid(identity.DeviceGuid);
        bool reuseWorkspace = identity is not null && IsValidUuid(identity.WorkspaceGuid);
        string headerGuid = identity is not null && !newLogicalFile && IsValidUuid(identity.HeaderGuid)
            ? NormalizeUuid(identity.HeaderGuid)
            : Guid.NewGuid().ToString();
        string deviceGuid = reuseDevice ? NormalizeUuid(identity!.DeviceGuid) : Guid.NewGuid().ToString();
        string workspaceGuid = reuseWorkspace ? NormalizeUuid(identity!.WorkspaceGuid) : Guid.NewGuid().ToString();

        var writer = new MpWriter();
        writer.WriteArray(7);
        writer.WriteUInt16(0);
        writer.WriteUInt16((ushort)formatVersion);
        writer.WriteString(headerGuid);
        writer.WriteUInt32(1);
        writer.WriteUInt32(1);
        writer.WriteUInt32((uint)list.Count);
        writer.WriteUInt64((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        bool hasPdf = pdfBytes is { Length: > 0 };
        writer.WriteMap(hasPdf ? 5 : 4);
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
        writer.WriteInt32(0);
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
        writer.WriteInt32(1);
        writer.WriteString("name");
        writer.WriteString(string.IsNullOrWhiteSpace(documentName) ? "墨迹" : documentName);
        writer.WriteString("currentPageIndex");
        writer.WriteUInt32(0);

        if (hasPdf)
        {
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

        for (int pagePos = 0; pagePos < list.Count; pagePos++)
        {
            var page = list[pagePos];
            string pageGuid = ResolveBuildPageGuid(page, pagePos, identity);
            writer.WriteMap(10);
            writer.WriteString("type");
            writer.WriteUInt16(2);
            writer.WriteString("workspaceGuid");
            writer.WriteString(workspaceGuid);
            writer.WriteString("deviceGuid");
            writer.WriteString(deviceGuid);
            writer.WriteString("pageGuid");
            writer.WriteString(pageGuid);
            writer.WriteString("pageIndex");
            writer.WriteUInt32((uint)pagePos);
            writer.WriteString("pageNumber");
            writer.WriteUInt32((uint)(pagePos + 1));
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
                WriteStrokeBlock(writer, stroke, ref contentId, coord, formatVersion);
            foreach (var shape in page.Shapes)
                WriteShapeBlock(writer, shape, ref contentId, coord);
        }
        return writer.ToArray();
    }

    private static string ResolveBuildPageGuid(PageModel page, int pagePos, UInkFileIdentity? identity)
    {
        // 页面模型自带 pageGuid（首次保存、同一逻辑文件保存、另存为新逻辑文件）时一律保留；
        // 新建文档没有页面 GUID 时才新生成。
        if (IsValidUuid(page.UInkPageGuid))
            return NormalizeUuid(page.UInkPageGuid!);
        if (identity is not null && pagePos < identity.PageGuids.Count && IsValidUuid(identity.PageGuids[pagePos]))
            return NormalizeUuid(identity.PageGuids[pagePos]);
        return Guid.NewGuid().ToString();
    }

    /// <summary>写一个标准 Ink 笔迹块（类型 3，含逐点宽度）；侧车与完整 .uink 共用同一实现，避免两套编码漂移。</summary>
    internal static void WriteStrokeBlock(MpWriter writer, Stroke stroke, ref int contentId, double coord, int formatVersion)
    {
        var da = stroke.DrawingAttributes;
        var points = stroke.StylusPoints;
        if (points.Count == 0)
            return;
        bool highlighter = da.IsHighlighter;
        double baseHeight = highlighter ? Math.Max(1.0, da.Height) : Math.Max(1.0, da.Width);

        writer.WriteMap(highlighter ? 9 : 8);
        writer.WriteString("type");
        writer.WriteUInt16(3);
        writer.WriteString("contentId");
        writer.WriteUInt32((uint)contentId);
        writer.WriteString("undoId");
        writer.WriteUInt32((uint)contentId);
        writer.WriteString("inkType");
        writer.WriteInt32(highlighter ? 2 : 1);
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
            writer.WriteInt32(1);
            writer.WriteString("aspect");
            writer.WriteFloat32(0.125f);
            writer.WriteString("orientation");
            writer.WriteInt32(0);
        }
        writer.WriteString("points");
        writer.WriteArray(points.Count);

        double prevX = 0, prevY = 0;
        for (int i = 0; i < points.Count; i++)
        {
            double x = points[i].X * coord;
            double y = points[i].Y * coord;
            double widthValue;
            if (highlighter)
            {
                widthValue = baseHeight * coord;
            }
            else if (da.IgnorePressure)
            {
                widthValue = baseHeight * coord;
            }
            else
            {
                // WPF 实际渲染宽度 = DrawingAttributes.Width * (1.5 * StylusPoint.PressureFactor + 0.25)。
                widthValue = baseHeight * coord * (0.25 + 1.5 * Math.Clamp(points[i].PressureFactor, 0f, 1f));
            }
            float width = (float)Math.Max(0.05, widthValue);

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

    /// <summary>把一组图形编码成标准 Shape 块字节流（供侧车画板槽位单独保存图形，配合 <see cref="ParseShapeBlocks"/>）。</summary>
    internal static byte[] SerializeShapeBlocks(IEnumerable<UInkShape> shapes, double coord = 1.0)
    {
        var writer = new MpWriter();
        int contentId = 0;
        foreach (var shape in shapes)
            WriteShapeBlock(writer, shape, ref contentId, coord);
        return writer.ToArray();
    }

    /// <summary>从只含标准 Shape 块的字节流还原图形列表；损坏/非 Shape 块跳过，不抛异常。</summary>
    internal static List<UInkShape> ParseShapeBlocks(byte[]? data)
    {
        var list = new List<UInkShape>();
        if (data is null || data.Length == 0)
            return list;
        int pos = 0;
        while (pos < data.Length)
        {
            try
            {
                var map = MpValues.AsMap(MpReader.Read(data, ref pos, materializeBinary: true));
                if (map is null)
                    continue;
                int type = MpValues.AsInt(map.TryGetValue("type", out var tv) ? tv : null) ?? -1;
                if (type != 5)
                    continue;
                var shape = BuildShape(map);
                if (shape is not null)
                    list.Add(shape);
            }
            catch
            {
                break;
            }
        }
        return list;
    }

    /// <summary>把标准块字典（类型 5）解析为图形，供侧车解析器按页收集。</summary>
    internal static UInkShape? ParseShapeBlock(Dictionary<string, object?> map) => BuildShape(map);

    /// <summary>写一个标准 Shape 图形块（类型 5）；侧车与完整 .uink 共用同一实现。</summary>
    internal static void WriteShapeBlock(MpWriter writer, UInkShape shape, ref int contentId, double coord)
    {
        var s = shape.Clone();
        s.Scale(coord, coord);
        int shapeType = s.ShapeType;
        if (shapeType is < 0 or > 6)
            return;

        int keyCount = 5 + (s.HasStroke ? 1 : 0) + (s.HasFill ? 1 : 0);
        writer.WriteMap(keyCount);
        writer.WriteString("type");
        writer.WriteUInt16(5);
        writer.WriteString("contentId");
        writer.WriteUInt32((uint)contentId);
        writer.WriteString("undoId");
        writer.WriteUInt32((uint)contentId);
        writer.WriteString("shapeType");
        writer.WriteInt32(shapeType);
        writer.WriteString("geometry");
        WriteGeometry(writer, s);

        if (s.HasStroke)
        {
            writer.WriteString("stroke");
            writer.WriteMap(3);
            writer.WriteString("color");
            WriteColor(writer, s.StrokeColor);
            writer.WriteString("opacity");
            writer.WriteFloat32((float)Math.Clamp(s.StrokeOpacity, 0, 1));
            writer.WriteString("width");
            writer.WriteFloat32((float)Math.Max(0.05, s.StrokeWidth));
        }
        if (s.HasFill)
        {
            writer.WriteString("fill");
            writer.WriteMap(3);
            writer.WriteString("fillType");
            writer.WriteInt32(0);
            writer.WriteString("color");
            WriteColor(writer, s.FillColor);
            writer.WriteString("opacity");
            writer.WriteFloat32((float)Math.Clamp(s.FillOpacity, 0, 1));
        }
        contentId++;
    }

    private static void WriteColor(MpWriter writer, Color color)
    {
        writer.WriteMap(1);
        writer.WriteString("fallback");
        writer.WriteUInt32((uint)((color.R << 16) | (color.G << 8) | color.B));
    }

    private static void WriteGeometry(MpWriter writer, UInkShape s)
    {
        if (s.ShapeType is 0 or 1 or 6)
        {
            writer.WriteMap(1);
            writer.WriteString("points");
            writer.WriteArray(s.Points.Count);
            foreach (var pt in s.Points)
            {
                writer.WriteMap(2);
                writer.WriteString("x");
                writer.WriteFloat32((float)pt.X);
                writer.WriteString("y");
                writer.WriteFloat32((float)pt.Y);
            }
            return;
        }

        switch (s.ShapeType)
        {
            case 2:
            {
                bool hasCorner = s.CornerRadiusX > 0 || s.CornerRadiusY > 0;
                writer.WriteMap(hasCorner ? 7 : 5);
                writer.WriteString("centerX"); writer.WriteFloat32((float)s.CenterX);
                writer.WriteString("centerY"); writer.WriteFloat32((float)s.CenterY);
                writer.WriteString("width"); writer.WriteFloat32((float)s.Width);
                writer.WriteString("height"); writer.WriteFloat32((float)s.Height);
                writer.WriteString("rotation"); writer.WriteFloat32((float)s.Rotation);
                if (hasCorner)
                {
                    writer.WriteString("cornerRadiusX"); writer.WriteFloat32((float)s.CornerRadiusX);
                    writer.WriteString("cornerRadiusY"); writer.WriteFloat32((float)s.CornerRadiusY);
                }
                break;
            }
            case 3:
                writer.WriteMap(4);
                writer.WriteString("centerX"); writer.WriteFloat32((float)s.CenterX);
                writer.WriteString("centerY"); writer.WriteFloat32((float)s.CenterY);
                writer.WriteString("size"); writer.WriteFloat32((float)s.Size);
                writer.WriteString("rotation"); writer.WriteFloat32((float)s.Rotation);
                break;
            case 4:
                writer.WriteMap(5);
                writer.WriteString("centerX"); writer.WriteFloat32((float)s.CenterX);
                writer.WriteString("centerY"); writer.WriteFloat32((float)s.CenterY);
                writer.WriteString("width"); writer.WriteFloat32((float)s.Width);
                writer.WriteString("height"); writer.WriteFloat32((float)s.Height);
                writer.WriteString("rotation"); writer.WriteFloat32((float)s.Rotation);
                break;
            case 5:
                writer.WriteMap(3);
                writer.WriteString("centerX"); writer.WriteFloat32((float)s.CenterX);
                writer.WriteString("centerY"); writer.WriteFloat32((float)s.CenterY);
                writer.WriteString("radius"); writer.WriteFloat32((float)s.Radius);
                break;
        }
    }

    public static byte[] BuildFromStrokes(IList<StrokeCollection> pageStrokes, double pageWidth, double pageHeight,
        string documentName, int formatVersion = Version11, double coordinateScale = 1.0,
        UInkFileIdentity? identity = null, bool newLogicalFile = true,
        IList<IReadOnlyList<UInkShape>>? pageShapes = null,
        IReadOnlyList<string?>? pageGuids = null)
    {
        var pages = new List<PageModel>();
        int w = (int)Math.Max(1, Math.Round(pageWidth));
        int h = (int)Math.Max(1, Math.Round(pageHeight));
        for (int i = 0; i < pageStrokes.Count; i++)
        {
            string? pageGuid = pageGuids is not null && i < pageGuids.Count ? pageGuids[i] : null;
            var page = new PageModel
            {
                PageIndex = i,
                ContentWidth = w,
                ContentHeight = h,
                UInkPageGuid = IsValidUuid(pageGuid) ? NormalizeUuid(pageGuid!) : null
            };
            foreach (var stroke in pageStrokes[i])
                page.Strokes.Add(stroke.Clone());
            if (pageShapes is not null && i < pageShapes.Count && pageShapes[i] is not null)
                foreach (var shape in pageShapes[i])
                    page.Shapes.Add(shape.Clone());
            pages.Add(page);
        }
        if (pages.Count == 0)
        {
            var blank = new PageModel { PageIndex = 0, ContentWidth = w, ContentHeight = h };
            pages.Add(blank);
        }
        return Build(pages, documentName, null, null, null, formatVersion, coordinateScale, identity, newLogicalFile);
    }

    // ══════════════════════════ 读取 / 回退 ══════════════════════════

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
        public bool HasFallback;
        public bool NeedsSaveAs;
        public bool IsTruncated;
        public bool HasCorruption;
        public int ValidPrefixBytes;
    }

    /// <summary>读取 .uink 并写入 pages（按页序重编号后的第 i 页替换第 i 页内容；空白页也保留）。</summary>
    public static ImportResult Apply(byte[] data, IList<PageModel> pages)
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
            result.NeedsSaveAs = doc.NeedsSaveAs;
            result.IsTruncated = doc.IsTruncated;
            result.HasCorruption = doc.HasCorruption;
            result.ValidPrefixBytes = doc.ValidPrefixBytes;

            for (int i = 0; i < doc.Pages.Count && i < pages.Count; i++)
            {
                var display = doc.Pages[i];
                var target = pages[i];
                target.Strokes.Clear();
                target.Shapes.Clear();
                target.UInkPageGuid = display.PageGuidValid ? display.PageGuid : null;

                foreach (var layer in display.Layers)
                {
                    int lastClear = -1;
                    for (int k = 0; k < layer.Entries.Count; k++)
                        if (layer.Entries[k].BlockType == 6)
                            lastClear = k;

                    for (int k = lastClear + 1; k < layer.Entries.Count; k++)
                    {
                        var entry = layer.Entries[k];
                        if (entry.BlockType == 3)
                        {
                            var stroke = BuildStroke(entry.Map);
                            if (stroke is not null)
                            {
                                target.Strokes.Add(stroke);
                                result.StrokeCount++;
                            }
                        }
                        else if (entry.BlockType == 5)
                        {
                            var shape = BuildShape(entry.Map);
                            if (shape is not null)
                            {
                                target.Shapes.Add(shape);
                                result.ShapeCount++;
                            }
                        }
                        else if (entry.BlockType == 4)
                        {
                            result.MediaCount++;
                        }
                    }
                }
            }

            result.Note = BuildImportNote(doc, result);
            return result;
        }
        catch (Exception ex)
        {
            result.Error = "读取 UInk 失败：" + ex.Message;
            return result;
        }
    }

    private static string BuildImportNote(ParsedDocument doc, ImportResult result)
    {
        var parts = new List<string>();
        if (doc.HasCorruption)
            parts.Add("文件已损坏，损坏位置之后的内容无法读取；已保留可读部分（恢复结果仅供显示，请另存为新文件）");
        else if (doc.IsTruncated)
            parts.Add("文件末尾不完整，已丢弃不完整的最后一个对象（请另存为新文件）");
        if (doc.Version > Version11)
            parts.Add($"文件来自更新的 UInk 版本（v{doc.Version}），部分内容可能无法显示");
        else if (doc.Version < 11)
            parts.Add("文件来自 UInk 1.0，已按 1.1 规则尽力读取");
        if (doc.HasUnknownBlocks)
            parts.Add("已跳过不认识的块");
        if (doc.HasUnknownKeys)
            parts.Add("已忽略不认识的字段");
        if (doc.HasEraseSkip)
            parts.Add("已跳过 Erase Ink（橡皮轨迹）");
        if (doc.HasClearFallback)
            parts.Add("已按低等级规则只显示最后一个 Clear 之后的内容");
        if (doc.HasSkippedShape)
            parts.Add("已跳过未知或无效的图形");
        if (result.MediaCount > 0)
            parts.Add($"已跳过 {result.MediaCount} 个媒体");
        if (doc.NeedsSaveAs)
            parts.Add("保存时默认另存为新文件，避免丢失未知内容");
        if (parts.Count == 0)
        {
            if (result.StrokeCount == 0 && result.ShapeCount == 0)
                return "文件里没有可见内容，已保留空白页。";
            return "";
        }
        return "；" + string.Join("；", parts) + "。";
    }

    private static string BuildWarningText(ParsedDocument doc, bool includeCorruption)
    {
        var parts = new List<string>();
        if (doc.HasCorruption) parts.Add("文件已损坏，已保留可读部分");
        if (doc.IsTruncated) parts.Add("文件末尾不完整");
        if (doc.Version > Version11) parts.Add("文件来自更新的版本");
        if (doc.Version < 11) parts.Add("文件来自 UInk 1.0");
        if (doc.HasUnknownBlocks || doc.HasUnknownKeys) parts.Add("含未知块或字段");
        if (doc.HasEraseSkip || doc.HasClearFallback) parts.Add("含橡皮/Clear 回退");
        if (doc.NeedsSaveAs) parts.Add("保存时请另存为新文件");
        return parts.Count == 0 ? "" : string.Join("；", parts);
    }

    // ── 内容解析 ──

    private static Stroke? BuildStroke(Dictionary<string, object?> map)
    {
        int? inkTypeValue = MpValues.AsInt(map.TryGetValue("inkType", out var it) ? it : null);
        if (inkTypeValue is null || inkTypeValue.Value == 0)
            return null;

        var pointsNode = MpValues.AsList(map.TryGetValue("points", out var pn) ? pn : null);
        if (pointsNode is null || pointsNode.Count == 0)
            return null;

        if (!TryParseColor(map.TryGetValue("color", out var cn) ? cn : null, out var color))
            color = Colors.Black;

        // 核心级：所有非 Erase 的 Ink（含 Highlighter 与未知 inkType）都按 Pen 绘制：
        // 不透明、圆形笔尖、端头圆头，宽度含义不变（每条点 width 即实际直径）。
        var raw = new List<(double X, double Y, double W)>(pointsNode.Count);
        double x = 0, y = 0;
        double sumWidth = 0;
        double minWidth = double.MaxValue, maxWidth = 0;
        foreach (var node in pointsNode)
        {
            var pm = MpValues.AsMap(node);
            if (pm is null)
                continue;
            double? dxVal = MpValues.AsDouble(pm.TryGetValue("x", out var px) ? px : null);
            double? dyVal = MpValues.AsDouble(pm.TryGetValue("y", out var py) ? py : null);
            double? pwVal = MpValues.AsDouble(pm.TryGetValue("width", out var wv) ? wv : null);
            if (dxVal is null || dyVal is null || pwVal is null || !IsFinite(dxVal.Value)
                || !IsFinite(dyVal.Value) || !IsFinite(pwVal.Value) || pwVal.Value <= 0)
                continue;
            x += dxVal.Value;
            y += dyVal.Value;
            double pw = pwVal.Value;
            raw.Add((x, y, pw));
            sumWidth += pw;
            if (pw < minWidth) minWidth = pw;
            if (pw > maxWidth) maxWidth = pw;
        }
        if (raw.Count == 0)
            return null;

        double meanWidth = sumWidth / raw.Count;
        bool uniform = maxWidth - minWidth < 1e-4;
        double baseWidth;
        var pointCollection = new StylusPointCollection(raw.Count);
        if (!uniform)
        {
            // WPF 实际渲染宽度 = DrawingAttributes.Width * normalizedPressure，
            // 其中 normalizedPressure = 1.5 * PressureFactor + 0.25（StrokeNodeEnumerator）。
            // 以最大宽度为基准反算每点 PressureFactor，使逐点宽度精确还原。
            baseWidth = Math.Max(0.05, maxWidth / 1.75);
            foreach (var (px, py, pw) in raw)
            {
                double ratio = pw / baseWidth;
                float pressure = (float)Math.Clamp((ratio - 0.25) / 1.5, 0.0, 1.0);
                pointCollection.Add(new StylusPoint(px, py, pressure));
            }
        }
        else
        {
            baseWidth = Math.Max(0.05, meanWidth);
            foreach (var (px, py, _) in raw)
                pointCollection.Add(new StylusPoint(px, py, 0.5f));
        }

        var attributes = new DrawingAttributes
        {
            Color = Color.FromRgb(color.R, color.G, color.B),
            FitToCurve = false,
            IgnorePressure = uniform,
            Width = Math.Max(0.5, baseWidth),
            Height = Math.Max(0.5, baseWidth),
            StylusTip = StylusTip.Ellipse
        };
        return new Stroke(pointCollection, attributes);
    }

    private static UInkShape? BuildShape(Dictionary<string, object?> map)
    {
        int? shapeTypeValue = MpValues.AsInt(map.TryGetValue("shapeType", out var stv) ? stv : null);
        if (shapeTypeValue is null || shapeTypeValue.Value is < 0 or > 6)
            return null;
        int shapeType = shapeTypeValue.Value;
        if (!map.TryGetValue("geometry", out var gv) || MpValues.AsMap(gv) is not { } geometry)
            return null;

        var shape = new UInkShape { ShapeType = shapeType };
        if (shapeType is 0 or 1 or 6)
        {
            var ptList = MpValues.AsList(geometry.TryGetValue("points", out var pts) ? pts : null);
            if (ptList is null) return null;
            foreach (var item in ptList)
            {
                var pm = MpValues.AsMap(item);
                if (pm is null) return null;
                double? px = MpValues.AsDouble(pm.TryGetValue("x", out var xv) ? xv : null);
                double? py = MpValues.AsDouble(pm.TryGetValue("y", out var yv) ? yv : null);
                if (px is null || py is null || !IsFinite(px.Value) || !IsFinite(py.Value)) return null;
                shape.Points.Add(new Point(px.Value, py.Value));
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
                    // 核心级忽略圆角（基础级能力），矩形按直角绘制。
                    shape.CornerRadiusX = 0;
                    shape.CornerRadiusY = 0;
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

        if (map.TryGetValue("stroke", out var strokeObj) && MpValues.AsMap(strokeObj) is { } strokeMap)
        {
            if (TryParseStrokeStyle(strokeMap, out var strokeColor, out var strokeWidth, out var strokeOpacity))
            {
                shape.HasStroke = true;
                shape.StrokeColor = strokeColor;
                shape.StrokeWidth = strokeWidth;
                shape.StrokeOpacity = 1.0;   // 核心级忽略透明度，按不透明绘制
            }
        }
        if (shapeType is 2 or 3 or 4 or 5 or 6 && map.TryGetValue("fill", out var fillObj)
            && MpValues.AsMap(fillObj) is { } fillMap)
        {
            if (TryParseFillStyle(fillMap, out var fillColor, out var fillOpacity))
            {
                shape.HasFill = true;
                shape.FillColor = fillColor;
                shape.FillOpacity = 1.0;   // 核心级忽略透明度，按不透明绘制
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
        return shape;
    }

    // ══════════════════════════ 结构解析器 ══════════════════════════

    private sealed class DeviceEntry
    {
        public string Guid = "";
        public int Width = 1920;
        public int Height = 1080;
    }

    private sealed class WorkspaceEntry
    {
        public string Guid = "";
        public int Type;
        public string Name = "";
        public int CurrentPageIndex;
    }

    private sealed class ContentEntry
    {
        public int BlockType;
        public Dictionary<string, object?> Map = null!;
    }

    private sealed class CanvasEntry
    {
        public Dictionary<string, object?> Map = null!;
        public string WorkspaceKey = "";
        public string DeviceKey = "";
        public string PageGuid = "";
        public bool PageGuidValid;
        public int PageIndex;
        public int PageNumber;
        public int LayerIndex;
        public int LayerNumber;
        public long LastOrder;
        public readonly List<ContentEntry> Entries = new();
    }

    private sealed class DisplayPage
    {
        public string WorkspaceKey = "";
        public string DeviceKey = "";
        public string PageGuid = "";
        public bool PageGuidValid;
        public int PageIndex;
        public int PageNumber;
        public long LastOrder;
        public readonly List<CanvasEntry> Layers = new();
    }

    private sealed class ParsedDocument
    {
        public int Version;
        public string HeaderGuid = "";
        public UInkFileIdentity Identity = new();
        public readonly List<DeviceEntry> Devices = new();
        public readonly List<WorkspaceEntry> Workspaces = new();
        public bool DevicesImplicit = true;
        public bool WorkspacesImplicit = true;
        public readonly List<DisplayPage> Pages = new();

        public byte[]? PdfBytes;
        public string PdfName = "";
        public string PdfPassword = "";
        public readonly List<int> PageWidths = new();
        public readonly List<int> PageHeights = new();

        public bool HasUnknownBlocks;
        public bool HasUnknownKeys;
        public bool HasUnknownInkType;
        public bool HasEraseSkip;
        public bool HasClearFallback;
        public bool HasSkippedShape;
        public bool HasMediaSkip;
        public bool HasInvalidFields;
        public bool HasCorruption;
        public bool IsTruncated;
        public int ValidPrefixBytes;

        public bool NeedsSaveAs =>
            Version != Version11 || HasUnknownBlocks || HasUnknownKeys || HasUnknownInkType || HasEraseSkip
            || HasClearFallback || HasSkippedShape || HasMediaSkip || HasInvalidFields || HasCorruption || IsTruncated;

        public bool HasAnyFallback =>
            HasUnknownBlocks || HasUnknownKeys || HasUnknownInkType || HasEraseSkip || HasClearFallback
            || HasSkippedShape || HasMediaSkip || HasInvalidFields || HasCorruption || IsTruncated
            || Version != Version11;
    }

    private static readonly HashSet<string> ExtensionKeys = new(StringComparer.Ordinal)
    { "type", "name", "devices", "workspaces", "extra" };
    private static readonly HashSet<string> DeviceKeys = new(StringComparer.Ordinal)
    { "guid", "deviceType", "name", "hardware", "extra", "parentDeviceGuid", "x", "y", "width", "height", "zIndex" };
    private static readonly HashSet<string> WorkspaceKeys = new(StringComparer.Ordinal)
    { "guid", "workspaceType", "name", "hostId", "currentPageIndex", "parentWorkspaceGuid", "extra" };
    private static readonly HashSet<string> CanvasKeys = new(StringComparer.Ordinal)
    { "type", "workspaceGuid", "deviceGuid", "pageGuid", "pageIndex", "pageNumber", "layerIndex", "layerNumber",
      "background", "viewport", "pageState", "pageKind", "binding", "slideId", "extra" };
    private static readonly HashSet<string> InkKeys = new(StringComparer.Ordinal)
    { "type", "contentId", "undoId", "inkType", "color", "opacity", "texture", "points", "nib", "cap", "renderOnlyWhenLatest", "extra" };
    private static readonly HashSet<string> PointKeys = new(StringComparer.Ordinal) { "x", "y", "width" };
    private static readonly HashSet<string> ColorKeys = new(StringComparer.Ordinal) { "fallback", "space", "components" };
    private static readonly HashSet<string> NibKeys = new(StringComparer.Ordinal) { "shape", "aspect", "orientation" };
    private static readonly HashSet<string> ShapeKeys = new(StringComparer.Ordinal)
    { "type", "contentId", "undoId", "shapeType", "geometry", "stroke", "fill", "object", "renderOnlyWhenLatest", "extra" };
    private static readonly HashSet<string> GeometryKeys = new(StringComparer.Ordinal)
    { "points", "centerX", "centerY", "width", "height", "size", "radius", "rotation", "cornerRadiusX", "cornerRadiusY" };
    private static readonly HashSet<string> StrokeKeys = new(StringComparer.Ordinal)
    { "color", "opacity", "width", "dashArray", "dashOffset", "lineCap", "lineJoin", "startMarker", "endMarker" };
    private static readonly HashSet<string> FillKeys = new(StringComparer.Ordinal) { "fillType", "color", "opacity" };
    private static readonly HashSet<string> ClearKeys = new(StringComparer.Ordinal) { "type", "contentId", "undoId", "extra" };

    private static bool HasUnknownKeys(Dictionary<string, object?> map, HashSet<string> known)
    {
        foreach (var key in map.Keys)
        {
            if (key == MpReader.DuplicateKeyMarker)
                continue;
            if (!known.Contains(key))
                return true;
        }
        return false;
    }

    private static bool ParseDocument(byte[] data, out ParsedDocument doc, out string error)
    {
        doc = new ParsedDocument { ValidPrefixBytes = data.Length };
        error = "";
        int pos = 0;
        List<object?>? header;
        try
        {
            header = MpValues.AsList(MpReader.Read(data, ref pos, materializeBinary: true));
        }
        catch (Exception ex)
        {
            error = "无效文件：文件头无法解码：" + ex.Message;
            return false;
        }

        // HDR-2 / VER-3–5：Header 必须恰好 7 项、type=0、合法 36 字符 UUID、version 10–19。
        if (header is null || header.Count != 7)
        {
            error = "无效文件：Header 必须为 7 项数组。";
            return false;
        }
        if (MpValues.AsInt(header[0]) != 0)
        {
            error = "无效文件：首块 type 不是 0（Header）。";
            return false;
        }
        int? version = MpValues.AsInt(header[1]);
        if (version is null || version.Value < 10 || version.Value > 19)
        {
            error = "无效文件：UInk 版本不在支持范围（仅接受 10–19）。";
            return false;
        }
        string? headerGuid = MpValues.AsString(header[2]);
        if (!IsValidUuid(headerGuid))
        {
            error = "无效文件：Header.guid 不是合法的 36 字符 UUID。";
            return false;
        }
        doc.Version = version.Value;
        doc.HeaderGuid = NormalizeUuid(headerGuid!);
        doc.Identity.HeaderGuid = doc.HeaderGuid;

        // 可选 Header Extension 必须紧跟 Header；缺失时建立隐式 Device / Workspace 单例。
        bool hasExtension = false;
        if (pos < data.Length)
        {
            int extStart = pos;
            object? second = null;
            bool secondOk = false;
            try
            {
                second = MpReader.Read(data, ref pos, materializeBinary: true);
                secondOk = true;
            }
            catch (MpTruncatedException)
            {
                doc.IsTruncated = true;
                doc.ValidPrefixBytes = extStart;
                pos = extStart;
            }
            catch (Exception)
            {
                doc.HasCorruption = true;
                doc.ValidPrefixBytes = extStart;
                pos = extStart;
            }

            if (secondOk)
            {
                var secondMap = MpValues.AsMap(second);
                int secondType = secondMap is not null && secondMap.TryGetValue("type", out var st)
                    ? MpValues.AsInt(st) ?? -1 : -1;
                if (secondType == 1)
                {
                    hasExtension = true;
                    ParseExtension(secondMap!, doc);
                }
                else
                {
                    // 不是 Extension：把位置退回，让主循环按普通对象解析。
                    pos = extStart;
                }
            }
        }

        if (!hasExtension)
        {
            if (!doc.Devices.Any())
            {
                doc.Devices.Clear();
                doc.Devices.Add(new DeviceEntry { Guid = "", Width = 1920, Height = 1080 });
                doc.DevicesImplicit = true;
            }
            if (!doc.Workspaces.Any())
            {
                doc.Workspaces.Clear();
                doc.Workspaces.Add(new WorkspaceEntry { Guid = "" });
                doc.WorkspacesImplicit = true;
            }
        }

        var canvases = new Dictionary<string, CanvasEntry>(StringComparer.Ordinal);
        CanvasEntry? currentCanvas = null;
        long order = 0;
        int tempPageCounter = 0;

        while (pos < data.Length)
        {
            int objStart = pos;
            object? block;
            try
            {
                block = MpReader.Read(data, ref pos, materializeBinary: false);
            }
            catch (MpTruncatedException)
            {
                doc.IsTruncated = true;
                doc.ValidPrefixBytes = objStart;
                break;
            }
            catch (Exception)
            {
                doc.HasCorruption = true;
                doc.ValidPrefixBytes = objStart;
                break;
            }

            if (block is not Dictionary<string, object?> map)
            {
                doc.HasInvalidFields = true;
                continue;
            }
            if (MpValues.HasDuplicateKey(map))
            {
                // TYPE-7：同一 Map 重复已知键，整个已知块无效（跳过，不影响后续块）。
                doc.HasInvalidFields = true;
                continue;
            }
            int type = MpValues.AsInt(map.TryGetValue("type", out var tv) ? tv : null) ?? -1;
            switch (type)
            {
                case 1:
                    // 第二个 Extension 或不在 Header 后的 Extension：不合法，跳过并标记。
                    doc.HasUnknownBlocks = true;
                    continue;

                case 2:
                {
                    currentCanvas = ParseCanvas(map, doc, ref tempPageCounter, ++order);
                    if (currentCanvas is not null)
                    {
                        string key = CanvasKey(currentCanvas.WorkspaceKey, currentCanvas.DeviceKey,
                            currentCanvas.PageGuid, currentCanvas.LayerIndex);
                        canvases[key] = currentCanvas;   // FILE-8：同唯一键后出现整体替代先前
                    }
                    break;
                }
                case 3:
                {
                    if (currentCanvas is null)
                    {
                        doc.HasInvalidFields = true;
                        break;
                    }
                    int inkKind = CheckInkMap(map, doc);
                    if (inkKind < 0)
                        break; // 无效块跳过
                    if (inkKind == 0)
                    {
                        doc.HasEraseSkip = true;
                        break; // Erase Ink 跳过
                    }
                    currentCanvas.Entries.Add(new ContentEntry { BlockType = 3, Map = map });
                    break;
                }
                case 5:
                {
                    if (currentCanvas is null)
                    {
                        doc.HasInvalidFields = true;
                        break;
                    }
                    int shapeCheck = CheckShapeMap(map, doc);
                    if (shapeCheck == 1)
                        currentCanvas.Entries.Add(new ContentEntry { BlockType = 5, Map = map });
                    break;
                }
                case 4:
                {
                    if (currentCanvas is null)
                    {
                        doc.HasInvalidFields = true;
                        break;
                    }
                    doc.HasMediaSkip = true;
                    if (HasUnknownKeys(map, new HashSet<string>(StringComparer.Ordinal)
                        { "type", "contentId", "undoId", "mediaType", "resourceId", "geometry", "width", "height",
                          "crop", "fit", "transform", "opacity", "renderOnlyWhenLatest", "extra" }))
                        doc.HasUnknownKeys = true;
                    currentCanvas.Entries.Add(new ContentEntry { BlockType = 4, Map = map });
                    break;
                }
                case 6:
                {
                    if (currentCanvas is null)
                    {
                        doc.HasInvalidFields = true;
                        break;
                    }
                    if (CheckClearMap(map, doc))
                        currentCanvas.Entries.Add(new ContentEntry { BlockType = 6, Map = map });
                    break;
                }
                default:
                    // 未知 Type ID：对象已完整解码，直接跳过（TYPE-9）。
                    doc.HasUnknownBlocks = true;
                    continue;
            }
        }

        if (hasExtension && doc.Devices.Count == 0)
        {
            doc.Devices.Add(new DeviceEntry { Guid = "", Width = 1920, Height = 1080 });
            doc.DevicesImplicit = true;
        }
        if (hasExtension && doc.Workspaces.Count == 0)
        {
            doc.Workspaces.Add(new WorkspaceEntry { Guid = "" });
            doc.WorkspacesImplicit = true;
        }

        BuildDisplayPages(doc, canvases);
        return true;
    }

    private static bool HasUnknownKeys(Dictionary<string, object?> map, HashSet<string> known, ParsedDocument doc)
    {
        if (HasUnknownKeys(map, known))
        {
            doc.HasUnknownKeys = true;
            return true;
        }
        return false;
    }

    private static void ParseExtension(Dictionary<string, object?> extension, ParsedDocument doc)
    {
        HasUnknownKeys(extension, ExtensionKeys, doc);
        doc.Devices.Clear();
        doc.Workspaces.Clear();

        if (MpValues.AsList(extension.TryGetValue("devices", out var dv) ? dv : null) is { Count: > 0 } devices)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in devices)
            {
                var dm = MpValues.AsMap(item);
                if (dm is null) { doc.HasInvalidFields = true; continue; }
                if (HasUnknownKeys(dm, DeviceKeys, doc)) { }
                string? guid = MpValues.AsString(dm.TryGetValue("guid", out var gv) ? gv : null);
                if (!IsValidUuid(guid)) { doc.HasInvalidFields = true; continue; }
                string normalized = NormalizeUuid(guid!);
                if (!seen.Add(normalized)) { doc.HasInvalidFields = true; continue; }
                int w = MpValues.AsInt(dm.TryGetValue("width", out var wv) ? wv : null) ?? 0;
                int h = MpValues.AsInt(dm.TryGetValue("height", out var hv) ? hv : null) ?? 0;
                if (w <= 0 || w > 100000 || h <= 0 || h > 100000)
                {
                    doc.HasInvalidFields = true;
                    w = 1920; h = 1080;
                }
                doc.Devices.Add(new DeviceEntry { Guid = normalized, Width = w, Height = h });
            }
        }
        if (doc.Devices.Count == 0)
        {
            doc.Devices.Add(new DeviceEntry { Guid = "", Width = 1920, Height = 1080 });
            doc.DevicesImplicit = true;
        }
        else
        {
            doc.DevicesImplicit = false;
            doc.Identity.DeviceGuid = doc.Devices[0].Guid;
        }

        if (MpValues.AsList(extension.TryGetValue("workspaces", out var wsv) ? wsv : null) is { Count: > 0 } workspaces)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in workspaces)
            {
                var wm = MpValues.AsMap(item);
                if (wm is null) { doc.HasInvalidFields = true; continue; }
                if (HasUnknownKeys(wm, WorkspaceKeys, doc)) { }
                string? guid = MpValues.AsString(wm.TryGetValue("guid", out var gv) ? gv : null);
                if (!IsValidUuid(guid)) { doc.HasInvalidFields = true; continue; }
                string normalized = NormalizeUuid(guid!);
                if (!seen.Add(normalized)) { doc.HasInvalidFields = true; continue; }
                doc.Workspaces.Add(new WorkspaceEntry
                {
                    Guid = normalized,
                    Type = MpValues.AsInt(wm.TryGetValue("workspaceType", out var wt) ? wt : null) ?? 0,
                    Name = MpValues.AsString(wm.TryGetValue("name", out var nm) ? nm : null) ?? "",
                    CurrentPageIndex = MpValues.AsInt(wm.TryGetValue("currentPageIndex", out var cp) ? cp : null) ?? 0
                });
            }
        }
        if (doc.Workspaces.Count == 0)
        {
            doc.Workspaces.Add(new WorkspaceEntry { Guid = "" });
            doc.WorkspacesImplicit = true;
        }
        else
        {
            doc.WorkspacesImplicit = false;
            doc.Identity.WorkspaceGuid = doc.Workspaces[0].Guid;
        }

        if (MpValues.AsMap(extension.TryGetValue("extra", out var ev) ? ev : null) is { } extra
            && MpValues.AsMap(extra.TryGetValue(SchoolPdfExtraKey, out var spv) ? spv : null) is { } school)
        {
            doc.PdfBytes = MpValues.AsBinary(school.TryGetValue("data", out var pd) ? pd : null);
            doc.PdfName = MpValues.AsString(school.TryGetValue("name", out var pn) ? pn : null) ?? "";
            doc.PdfPassword = MpValues.AsString(school.TryGetValue("password", out var pp) ? pp : null) ?? "";
            if (MpValues.AsList(school.TryGetValue("pageWidths", out var pw) ? pw : null) is { } widths)
                foreach (var item in widths)
                    doc.PageWidths.Add(Math.Max(1, MpValues.AsInt(item) ?? 1));
            if (MpValues.AsList(school.TryGetValue("pageHeights", out var ph) ? ph : null) is { } heights)
                foreach (var item in heights)
                    doc.PageHeights.Add(Math.Max(1, MpValues.AsInt(item) ?? 1));
        }
    }

    private static CanvasEntry? ParseCanvas(Dictionary<string, object?> map, ParsedDocument doc,
        ref int tempPageCounter, long order)
    {
        if (HasUnknownKeys(map, CanvasKeys, doc)) { }

        string? pageGuidRaw = MpValues.AsString(map.TryGetValue("pageGuid", out var pg) ? pg : null);
        bool pageGuidValid = IsValidUuid(pageGuidRaw);
        string pageGuid = pageGuidValid ? NormalizeUuid(pageGuidRaw!) : Guid.NewGuid().ToString("N");
        if (!pageGuidValid)
            doc.HasInvalidFields = true;

        string? workspaceRaw = MpValues.AsString(map.TryGetValue("workspaceGuid", out var wg) ? wg : null);
        string? deviceRaw = MpValues.AsString(map.TryGetValue("deviceGuid", out var dg) ? dg : null);
        string workspaceKey;
        string deviceKey;
        if (doc.WorkspacesImplicit)
        {
            workspaceKey = "";
        }
        else
        {
            if (!IsValidUuid(workspaceRaw) || !doc.Workspaces.Any(w => w.Guid == NormalizeUuid(workspaceRaw!)))
            {
                doc.HasInvalidFields = true;
                return null;   // HEXT-5：显式注册表必须引用已注册 Workspace
            }
            workspaceKey = NormalizeUuid(workspaceRaw!);
        }
        if (doc.DevicesImplicit)
        {
            deviceKey = "";
        }
        else
        {
            if (!IsValidUuid(deviceRaw) || !doc.Devices.Any(d => d.Guid == NormalizeUuid(deviceRaw!)))
            {
                doc.HasInvalidFields = true;
                return null;
            }
            deviceKey = NormalizeUuid(deviceRaw!);
        }

        int? pageIndexValue = MpValues.AsInt(map.TryGetValue("pageIndex", out var piv) ? piv : null);
        int pageIndex;
        if (pageIndexValue is null || pageIndexValue < 0)
        {
            pageIndex = tempPageCounter++;
            doc.HasInvalidFields = true;
        }
        else
        {
            pageIndex = pageIndexValue.Value;
            if (pageIndex >= tempPageCounter) tempPageCounter = pageIndex + 1;
        }
        int pageNumber = MpValues.AsInt(map.TryGetValue("pageNumber", out var pnv) ? pnv : null) ?? (pageIndex + 1);
        int? layerIndexValue = MpValues.AsInt(map.TryGetValue("layerIndex", out var liv) ? liv : null);
        int layerIndex = layerIndexValue ?? 0;
        if (layerIndexValue is null || layerIndex < 0)
        {
            layerIndex = 0;
            doc.HasInvalidFields = true;
        }
        int layerNumber = MpValues.AsInt(map.TryGetValue("layerNumber", out var lnv) ? lnv : null) ?? 0;

        return new CanvasEntry
        {
            Map = map,
            WorkspaceKey = workspaceKey,
            DeviceKey = deviceKey,
            PageGuid = pageGuid,
            PageGuidValid = pageGuidValid,
            PageIndex = pageIndex,
            PageNumber = pageNumber,
            LayerIndex = layerIndex,
            LayerNumber = layerNumber,
            LastOrder = order
        };
    }

    private static string CanvasKey(string workspaceKey, string deviceKey, string pageGuid, int layerIndex)
        => workspaceKey + "\u001F" + deviceKey + "\u001F" + pageGuid + "\u001F" + layerIndex;

    private static void BuildDisplayPages(ParsedDocument doc, Dictionary<string, CanvasEntry> canvases)
    {
        doc.Pages.Clear();
        foreach (var workspace in doc.Workspaces)
        {
            var wsPages = new List<DisplayPage>();
            var groups = canvases.Values
                .Where(c => c.WorkspaceKey == workspace.Guid)
                .GroupBy(c => c.PageGuid, StringComparer.Ordinal);
            foreach (var group in groups)
            {
                DeviceEntry? chosenDevice = null;
                foreach (var device in doc.Devices)
                {
                    if (group.Any(c => c.DeviceKey == device.Guid))
                    {
                        chosenDevice = device;
                        break;
                    }
                }
                if (chosenDevice is null)
                    continue;
                var layers = group.Where(c => c.DeviceKey == chosenDevice.Guid)
                    .OrderBy(c => c.LayerIndex).ThenBy(c => c.LastOrder).ToList();
                if (layers.Count == 0)
                    continue;
                var meta = layers[0];
                wsPages.Add(new DisplayPage
                {
                    WorkspaceKey = workspace.Guid,
                    DeviceKey = chosenDevice.Guid,
                    PageGuid = meta.PageGuid,
                    PageGuidValid = meta.PageGuidValid,
                    PageIndex = meta.PageIndex,
                    PageNumber = meta.PageNumber,
                    LastOrder = layers.Max(l => l.LastOrder)
                });
                var display = wsPages[^1];
                display.Layers.AddRange(layers);
            }

            // FILE-7 / SAVE-14：按 pageIndex 升序，同 pageIndex 按最终版本最后出现的位置升序。
            wsPages.Sort((a, b) =>
            {
                int cmp = a.PageIndex.CompareTo(b.PageIndex);
                if (cmp != 0) return cmp;
                cmp = a.LastOrder.CompareTo(b.LastOrder);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.PageGuid, b.PageGuid);
            });
            doc.Pages.AddRange(wsPages);
        }

        doc.Identity.PageGuids = doc.Pages.Select(p => p.PageGuidValid ? p.PageGuid : "").ToList();
        if (doc.Devices.Count > 0 && !doc.DevicesImplicit)
            doc.Identity.DeviceGuid = doc.Devices[0].Guid;
        if (doc.Workspaces.Count > 0 && !doc.WorkspacesImplicit)
            doc.Identity.WorkspaceGuid = doc.Workspaces[0].Guid;
    }

    // ── 已知块字段检查（只检查/标回退，不构建 WPF 对象；绘制时再解析一次） ──

    /// <summary>返回 1=可绘制 Pen/Highlighter，0=Erase（跳过），-1=无效块跳过。</summary>
    private static int CheckInkMap(Dictionary<string, object?> map, ParsedDocument doc)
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
        if (inkType.Value == 0)
            return 0;
        if (inkType.Value is not (1 or 2 or 3))
            doc.HasUnknownInkType = true;

        if (!TryParseColor(map.TryGetValue("color", out var cn) ? cn : null, out _, doc))
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        if (map.TryGetValue("opacity", out var op) && op is not null && MpValues.AsFloat(op) is null)
        {
            doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("texture", out var tx) && tx is not null && MpValues.AsInt(tx) is { } tex && tex != 0)
            doc.HasInvalidFields = true;   // INK-14：未知纹理按 0 绘制，保存时写入会归一化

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
        }

        if (MpValues.AsMap(map.TryGetValue("nib", out var nb) ? nb : null) is { } nibMap)
        {
            HasUnknownKeys(nibMap, NibKeys, doc);
            if (nibMap.TryGetValue("shape", out var sh) && MpValues.AsInt(sh) is { } shape
                && shape is not (0 or 1))
                doc.HasInvalidFields = true;
            if (nibMap.TryGetValue("orientation", out var ori) && MpValues.AsInt(ori) is { } orientation
                && orientation is not (0 or 1))
                doc.HasInvalidFields = true;
            if (nibMap.ContainsKey("aspect"))
            {
                var aspectValue = MpValues.AsFloat(nibMap["aspect"]);
                if (aspectValue is null || aspectValue <= 0)
                    doc.HasInvalidFields = true;
            }
        }
        if (map.TryGetValue("cap", out var capObj) && capObj is not null)
        {
            int? cap = MpValues.AsInt(capObj);
            if (cap is null || cap is < 0 or > 2)
                doc.HasInvalidFields = true;
        }
        return 1;
    }

    private static bool CheckClearMap(Dictionary<string, object?> map, ParsedDocument doc)
    {
        HasUnknownKeys(map, ClearKeys, doc);
        if (!TryRequiredInt(map, "contentId") || !TryRequiredInt(map, "undoId"))
        {
            doc.HasInvalidFields = true;
            return false;
        }
        doc.HasClearFallback = true;
        return true;
    }

    /// <summary>返回 1=有效 Shape，0=未知 shapeType 跳过，-1=无效跳过。</summary>
    private static int CheckShapeMap(Dictionary<string, object?> map, ParsedDocument doc)
    {
        HasUnknownKeys(map, ShapeKeys, doc);
        if (!TryRequiredInt(map, "contentId") || !TryRequiredInt(map, "undoId"))
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        int? shapeType = MpValues.AsInt(map.TryGetValue("shapeType", out var stv) ? stv : null);
        if (shapeType is null)
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        if (shapeType.Value is < 0 or > 6)
        {
            doc.HasSkippedShape = true;
            return 0;
        }
        if (MpValues.AsMap(map.TryGetValue("geometry", out var gv) ? gv : null) is not { } geo)
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        HasUnknownKeys(geo, GeometryKeys, doc);

        bool geometryOk;
        switch (shapeType.Value)
        {
            case 0:
            case 1:
            case 6:
            {
                var pts = MpValues.AsList(geo.TryGetValue("points", out var pv) ? pv : null);
                if (pts is null)
                {
                    doc.HasInvalidFields = true;
                    return -1;
                }
                int min = shapeType.Value == 6 ? 3 : 2;
                if (pts.Count < min || (shapeType.Value == 0 && pts.Count != 2))
                {
                    doc.HasInvalidFields = true;
                    return -1;
                }
                foreach (var item in pts)
                {
                    var pm = MpValues.AsMap(item);
                    if (pm is null || !TryGetFinite(pm, "x", out _) || !TryGetFinite(pm, "y", out _))
                    {
                        doc.HasInvalidFields = true;
                        return -1;
                    }
                }
                geometryOk = true;
                break;
            }
            case 2:
                geometryOk = TryGetFinite(geo, "centerX", out _) && TryGetFinite(geo, "centerY", out _)
                    && TryGetPositive(geo, "width", out _) && TryGetPositive(geo, "height", out _);
                break;
            case 3:
                geometryOk = TryGetFinite(geo, "centerX", out _) && TryGetFinite(geo, "centerY", out _)
                    && TryGetPositive(geo, "size", out _);
                break;
            case 4:
                geometryOk = TryGetFinite(geo, "centerX", out _) && TryGetFinite(geo, "centerY", out _)
                    && TryGetPositive(geo, "width", out _) && TryGetPositive(geo, "height", out _);
                break;
            case 5:
                geometryOk = TryGetFinite(geo, "centerX", out _) && TryGetFinite(geo, "centerY", out _)
                    && TryGetPositive(geo, "radius", out _);
                break;
            default:
                geometryOk = false;
                break;
        }
        if (!geometryOk)
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        if (geo.TryGetValue("rotation", out var rotObj) && MpValues.AsFloat(rotObj) is null)
            doc.HasInvalidFields = true;

        bool hasStroke = false, hasFill = false;
        if (map.TryGetValue("stroke", out var so) && MpValues.AsMap(so) is { } strokeMap)
        {
            HasUnknownKeys(strokeMap, StrokeKeys, doc);
            if (TryParseStrokeStyle(strokeMap, out _, out _, out _, doc))
                hasStroke = true;
            else
                doc.HasInvalidFields = true;
        }
        if (map.TryGetValue("fill", out var fo) && MpValues.AsMap(fo) is { } fillMap)
        {
            HasUnknownKeys(fillMap, FillKeys, doc);
            if (TryParseFillStyle(fillMap, out _, out _, doc))
                hasFill = true;
            else
                doc.HasInvalidFields = true;
        }
        if (shapeType.Value is 0 or 1)
        {
            if (map.ContainsKey("fill"))
                doc.HasInvalidFields = true;   // Line/Polyline 不得有 fill
            if (!hasStroke)
            {
                doc.HasInvalidFields = true;
                return -1;
            }
        }
        else if (!hasStroke && !hasFill)
        {
            doc.HasInvalidFields = true;
            return -1;
        }
        return 1;
    }

    private static bool TryRequiredInt(Dictionary<string, object?> map, string key)
    {
        if (!map.TryGetValue(key, out var v))
            return false;
        return MpValues.AsInt(v) is >= 0;
    }

    private static bool TryParseColor(object? node, out Color color, ParsedDocument? doc = null)
    {
        color = Colors.Black;
        if (MpValues.AsMap(node) is not { } cm)
            return false;
        if (doc is not null && HasUnknownKeys(cm, ColorKeys, doc)) { }
        int? fallback = MpValues.AsInt(cm.TryGetValue("fallback", out var fb) ? fb : null);
        if (fallback is null || fallback < 0 || fallback > 0xFFFFFF)
        {
            if (doc is not null) doc.HasInvalidFields = true;
            return false;
        }
        color = Color.FromRgb((byte)((fallback.Value >> 16) & 0xFF),
            (byte)((fallback.Value >> 8) & 0xFF), (byte)(fallback.Value & 0xFF));
        return true;
    }

    private static bool TryParseStrokeStyle(Dictionary<string, object?> map, out Color color,
        out double width, out double opacity, ParsedDocument? doc = null)
    {
        color = Colors.Black; width = 1; opacity = 1;
        if (!TryParseColor(map.TryGetValue("color", out var cn) ? cn : null, out color, doc))
            return false;
        if (!TryGetFinite(map, "width", out width) || width <= 0)
            return false;
        if (map.TryGetValue("opacity", out var op))
        {
            var f = MpValues.AsFloat(op);
            if (f is null) return false;
            opacity = Math.Clamp(f.Value, 0, 1);
        }
        return true;
    }

    private static bool TryParseFillStyle(Dictionary<string, object?> map, out Color color, out double opacity,
        ParsedDocument? doc = null)
    {
        color = Colors.White; opacity = 1;
        if (!TryParseColor(map.TryGetValue("color", out var cn) ? cn : null, out color, doc))
            return false;
        if (map.TryGetValue("opacity", out var op))
        {
            var f = MpValues.AsFloat(op);
            if (f is null) return false;
            opacity = Math.Clamp(f.Value, 0, 1);
        }
        if (map.TryGetValue("fillType", out var ft) && ft is not null)
        {
            int? fillType = MpValues.AsInt(ft);
            if (fillType is null) return false;
            if (fillType != 0 && doc is not null)
                doc.HasInvalidFields = true; // 未知 fillType 按 Solid 显示（SHAPE-21）
        }
        return true;
    }

    // ── 小工具 ──

    private static bool IsValidUuid(string? value)
        => value is { Length: 36 } && Guid.TryParseExact(value, "D", out _);

    private static string NormalizeUuid(string value) => Guid.ParseExact(value, "D").ToString("D");

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static bool TryGetFinite(Dictionary<string, object?> map, string key, out double value)
    {
        value = 0;
        if (!map.TryGetValue(key, out var node))
            return false;
        double? d = MpValues.AsDouble(node);
        if (d is null || !IsFinite(d.Value))
            return false;
        value = d.Value;
        return true;
    }

    private static bool TryGetPositive(Dictionary<string, object?> map, string key, out double value)
        => TryGetFinite(map, key, out value) && value > 0;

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
