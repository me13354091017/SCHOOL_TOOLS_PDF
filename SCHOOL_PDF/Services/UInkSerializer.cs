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
/// 七种基础 Shape、Ink 逐点宽度、Inkeys 附加级 Erase Ink/Clear 区间与撤回快照、未知内容跳过与损坏恢复）。
/// 读取声明核心级 + Inkeys 附加级；写入核心级，并在保存 Inkeys 文件时烘焙橡皮、删除 Clear 前内容后紧凑导出。
/// 基础级（虚线/箭头/圆角/对象层/Highlighter 合成等）不在声明范围。</summary>
public static partial class UInkSerializer
{
    public const string FileExtension = ".uink";
    public const int VersionIccCe = 10;
    public const int Version11 = 11;

    public const string WriteLevelText = "UInk 1.0 基础级（兼容 ICC-CE，含 Inkeys 兼容导出）";
    public const string WriteLevelText11 = "UInk 1.1 完整级（新标准，含 Inkeys 兼容导出）";
    public const string ReadLevelText = "UInk 1.0/1.1 完整级 + Inkeys 附加级";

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
        public bool HasInkeysFeatures;
        public bool HasCorruption;
        public bool Truncated;
        public int ValidPrefixBytes;
        public string WarningText = "";

        // 标准级 Workspace / 页序摘要
        public int WorkspaceType;
        public string WorkspaceHostId = "";
        public int CurrentPageIndex;
        public int NormalPageCount;
        public int RetainedPageCount;
        public List<int> PageStates = new();
        public List<int> PageKinds = new();
        public List<int> Bindings = new();
        public List<string> SlideIds = new();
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
        info.HasInkeysFeatures = doc.HasInkeysFeatures;
        info.HasCorruption = doc.HasCorruption;
        info.Truncated = doc.IsTruncated;
        info.ValidPrefixBytes = doc.ValidPrefixBytes;
        info.WarningText = BuildWarningText(doc, false);
        var primaryWorkspace = doc.Pages.Count > 0
            ? doc.Workspaces.FirstOrDefault(w => w.Guid == doc.Pages[0].WorkspaceKey) ?? doc.Workspaces.FirstOrDefault()
            : doc.Workspaces.FirstOrDefault();
        if (primaryWorkspace is not null)
        {
            info.WorkspaceType = NormalizeWorkspaceType(primaryWorkspace.Type);
            info.WorkspaceHostId = primaryWorkspace.HostId ?? "";
            info.CurrentPageIndex = primaryWorkspace.CurrentPageIndex;
        }
        info.RetainedPageCount = doc.Pages.Count(p => p.PageState == 1);
        info.NormalPageCount = doc.Pages.Count(p => p.PageState != 1);
        foreach (var page in doc.Pages)
        {
            info.PageStates.Add(page.PageState);
            info.PageKinds.Add(page.PageKind);
            info.Bindings.Add(page.Binding);
            info.SlideIds.Add(page.SlideId ?? "");
        }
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
        var firstPage = list.Count > 0 ? list[0] : null;
        int workspaceType = firstPage?.UInkWorkspaceType ?? 1;
        if (workspaceType is not (0 or 1 or 2)) workspaceType = 1;
        string? hostId = firstPage?.UInkWorkspaceHostId;
        bool hasHost = !string.IsNullOrEmpty(hostId);
        writer.WriteString("workspaces");
        writer.WriteArray(1);
        writer.WriteMap(hasHost ? 5 : 4);
        writer.WriteString("guid");
        writer.WriteString(workspaceGuid);
        writer.WriteString("workspaceType");
        writer.WriteInt32(workspaceType);
        writer.WriteString("name");
        writer.WriteString(string.IsNullOrWhiteSpace(documentName) ? "墨迹" : documentName);
        if (hasHost)
        {
            writer.WriteString("hostId");
            writer.WriteString(hostId!);
        }
        writer.WriteString("currentPageIndex");
        writer.WriteUInt32((uint)Math.Max(0, firstPage?.UInkWorkspaceCurrentPageIndex ?? 0));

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
            bool writePageState = page.UInkPageState != 0;
            bool writePageKind = page.UInkPageKind != 0;
            bool writeBinding = page.UInkBinding != 0;
            bool writeSlideId = !string.IsNullOrEmpty(page.UInkSlideId);
            writer.WriteMap(10 + (writePageState ? 1 : 0) + (writePageKind ? 1 : 0)
                + (writeBinding ? 1 : 0) + (writeSlideId ? 1 : 0));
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
            writer.WriteUInt32((uint)Math.Max(1, page.UInkPageNumber > 0 ? page.UInkPageNumber : pagePos + 1));
            writer.WriteString("layerIndex");
            writer.WriteUInt32(0);
            writer.WriteString("layerNumber");
            writer.WriteUInt32(0);
            if (writePageState)
            {
                writer.WriteString("pageState");
                writer.WriteInt32(page.UInkPageState);
            }
            if (writePageKind)
            {
                writer.WriteString("pageKind");
                writer.WriteInt32(page.UInkPageKind);
            }
            if (writeBinding)
            {
                writer.WriteString("binding");
                writer.WriteInt32(page.UInkBinding);
            }
            if (writeSlideId)
            {
                writer.WriteString("slideId");
                writer.WriteString(page.UInkSlideId!);
            }
            writer.WriteString("background");
            if (page.Background.HasBackground)
            {
                writer.WriteMap(2);
                writer.WriteString("color");
                WriteColorFull(writer, page.Background.Color);
                writer.WriteString("pattern");
                writer.WriteInt32(page.Background.Pattern);
            }
            else
            {
                writer.WriteMap(2);
                writer.WriteString("color");
                writer.WriteMap(1);
                writer.WriteString("fallback");
                writer.WriteUInt32(0xFFFFFF);
                writer.WriteString("pattern");
                writer.WriteInt32(0);
            }
            writer.WriteString("viewport");
            writer.WriteMap(3);
            writer.WriteString("x");
            writer.WriteFloat32(0);
            writer.WriteString("y");
            writer.WriteFloat32(0);
            writer.WriteString("scale");
            writer.WriteFloat32(1);

            int contentId = 0;
            // 隐藏原稿先写并且带 renderOnlyWhenLatest=true：后续有可见内容时自动隐藏，撤回可见修正后恢复。
            foreach (var hidden in page.UInkHiddenStrokes)
            {
                var clone = hidden.Ink.Clone();
                clone.RenderOnlyWhenLatest = true;
                WriteRichStrokeBlock(writer, clone, ref contentId, coord);
            }
            foreach (var hiddenShape in page.UInkHiddenShapes)
            {
                var clone = hiddenShape.Clone();
                clone.RenderOnlyWhenLatest = true;
                WriteShapeBlock(writer, clone, ref contentId, coord, null, true);
            }
            foreach (var stroke in page.Strokes)
                WriteStrokeBlock(writer, stroke, ref contentId, coord, formatVersion);
            var groupUndoIds = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var shape in page.Shapes)
            {
                int? undoOverride = null;
                if (!string.IsNullOrEmpty(shape.ObjectGroupId))
                {
                    if (!groupUndoIds.TryGetValue(shape.ObjectGroupId!, out int groupUndo))
                    {
                        groupUndo = contentId;
                        groupUndoIds[shape.ObjectGroupId!] = groupUndo;
                    }
                    undoOverride = groupUndo;
                }
                WriteShapeBlock(writer, shape, ref contentId, coord, undoOverride);
            }
            foreach (var media in page.MediaItems)
                WriteMediaBlock(writer, media, ref contentId, coord);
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
        if (stroke is UInkStroke rich)
        {
            var scaled = rich.Ink.Clone();
            if (Math.Abs(coord - 1) > 1e-9)
                scaled.Scale(coord, coord);
            WriteRichStrokeBlock(writer, scaled, ref contentId, 1.0);
            return;
        }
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
                var shape = BuildShapeFull(map, new ParsedDocument());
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
    internal static UInkShape? ParseShapeBlock(Dictionary<string, object?> map) => BuildShapeFull(map, new ParsedDocument());

    /// <summary>写一个标准 Shape 图形块（类型 5）；侧车与完整 .uink 共用同一实现。
    /// 含 Inkeys 擦除遮罩的图形在导出时烘焙成可见区域的 Polygon 片段（COMPAT-5/6），不写出私有字段。</summary>
    internal static void WriteShapeBlock(MpWriter writer, UInkShape shape, ref int contentId, double coord,
        int? undoIdOverride = null, bool stripObject = false)
    {
        if (shape.EraseMasks.Count > 0)
        {
            int groupUndo = undoIdOverride ?? contentId;
            foreach (var baked in BakeErasedShape(shape))
                WriteSingleShapeBlock(writer, baked, ref contentId, coord, groupUndo, true);
            return;
        }
        WriteSingleShapeBlock(writer, shape, ref contentId, coord, undoIdOverride, stripObject);
    }

    private static void WriteSingleShapeBlock(MpWriter writer, UInkShape shape, ref int contentId, double coord,
        int? undoIdOverride = null, bool stripObject = false)
    {
        var s = shape.Clone();
        s.Scale(coord, coord);
        int shapeType = s.ShapeType;
        if (shapeType is < 0 or > 6)
            return;
        int undoId = undoIdOverride ?? contentId;
        bool writeObject = !stripObject && !string.IsNullOrEmpty(s.ObjectGroupId)
            && (s.ObjectId is not null || s.ObjectRefId is not null);
        bool writeRol = s.RenderOnlyWhenLatest;
        int keyCount = 5 + (s.HasStroke ? 1 : 0) + (s.HasFill ? 1 : 0)
            + (writeObject ? 1 : 0) + (writeRol ? 1 : 0);
        writer.WriteMap(keyCount);
        writer.WriteString("type");
        writer.WriteUInt16(5);
        writer.WriteString("contentId");
        writer.WriteUInt32((uint)contentId);
        writer.WriteString("undoId");
        writer.WriteUInt32((uint)undoId);
        writer.WriteString("shapeType");
        writer.WriteInt32(shapeType);
        writer.WriteString("geometry");
        WriteGeometry(writer, s);

        if (s.HasStroke)
        {
            writer.WriteString("stroke");
            bool hasDash = s.DashArray.Count >= 2 && s.DashArray.Count % 2 == 0;
            int strokeKeys = 3 + (hasDash ? 1 : 0) + (Math.Abs(s.DashOffset) > 1e-9 ? 1 : 0)
                + (s.LineCap != 0 ? 1 : 0) + (s.LineJoin != 0 ? 1 : 0)
                + (s.StartMarker != 0 ? 1 : 0) + (s.EndMarker != 0 ? 1 : 0);
            writer.WriteMap(strokeKeys);
            writer.WriteString("color");
            WriteColorFull(writer, s.StrokeColorValue);
            writer.WriteString("opacity");
            writer.WriteFloat32((float)Math.Clamp(s.StrokeOpacity, 0, 1));
            writer.WriteString("width");
            writer.WriteFloat32((float)Math.Max(0.05, s.StrokeWidth));
            if (s.LineCap != 0)
            {
                writer.WriteString("lineCap"); writer.WriteInt32(s.LineCap);
            }
            if (s.LineJoin != 0)
            {
                writer.WriteString("lineJoin"); writer.WriteInt32(s.LineJoin);
            }
            if (hasDash)
            {
                writer.WriteString("dashArray");
                writer.WriteArray(s.DashArray.Count);
                foreach (var d in s.DashArray) writer.WriteFloat32((float)d);
            }
            if (Math.Abs(s.DashOffset) > 1e-9)
            {
                writer.WriteString("dashOffset"); writer.WriteFloat32((float)s.DashOffset);
            }
            if (s.StartMarker != 0)
            {
                writer.WriteString("startMarker"); writer.WriteInt32(s.StartMarker);
            }
            if (s.EndMarker != 0)
            {
                writer.WriteString("endMarker"); writer.WriteInt32(s.EndMarker);
            }
        }
        if (s.HasFill)
        {
            writer.WriteString("fill");
            writer.WriteMap(3);
            writer.WriteString("fillType");
            writer.WriteInt32(0);
            writer.WriteString("color");
            WriteColorFull(writer, s.FillColorValue);
            writer.WriteString("opacity");
            writer.WriteFloat32((float)Math.Clamp(s.FillOpacity, 0, 1));
        }
        if (writeObject)
            WriteObjectMeta(writer, s);
        if (writeRol)
        {
            writer.WriteString("renderOnlyWhenLatest");
            writer.WriteBool(true);
        }
        contentId++;
    }

    /// <summary>把带擦除遮罩的图形烘焙成若干仅填充的 Polygon 片段，视觉与原图一致。</summary>
    private static List<UInkShape> BakeErasedShape(UInkShape shape)
    {
        var result = new List<UInkShape>();
        var mask = shape.BuildEraseMaskUnion();
        if (mask is null)
        {
            result.Add(shape);
            return result;
        }
        try
        {
            var geometry = shape.BuildGeometry();
            if (geometry is null || geometry == Geometry.Empty)
                return result;

            if (shape.HasFill)
            {
                var visibleFill = Geometry.Combine(geometry, mask, GeometryCombineMode.Exclude,
                    null, 0.001, ToleranceType.Absolute);
                AddBakedPolygons(result, visibleFill, shape.FillColor, shape.FillOpacity);
            }
            if (shape.HasStroke && shape.StrokeWidth > 0)
            {
                var pen = new Pen(Brushes.Black, shape.StrokeWidth)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    DashCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                pen.Freeze();
                var widened = geometry.GetWidenedPathGeometry(pen, 0.001, ToleranceType.Absolute);
                var visibleStroke = Geometry.Combine(widened, mask, GeometryCombineMode.Exclude,
                    null, 0.001, ToleranceType.Absolute);
                AddBakedPolygons(result, visibleStroke, shape.StrokeColor, shape.StrokeOpacity);
            }
        }
        catch
        {
            // 几何布尔运算失败时不输出错误图形，避免破坏整个文件。
        }
        return result;
    }

    private static void AddBakedPolygons(List<UInkShape> output, Geometry? geometry, Color color, double opacity)
    {
        if (geometry is null || geometry.IsEmpty())
            return;
        PathGeometry flat;
        try
        {
            flat = geometry.GetFlattenedPathGeometry(0.25, ToleranceType.Absolute);
        }
        catch
        {
            return;
        }
        foreach (var figure in flat.Figures)
        {
            var pts = new List<Point> { figure.StartPoint };
            foreach (var segment in figure.Segments)
            {
                if (segment is PolyLineSegment poly)
                {
                    foreach (var p in poly.Points)
                        AppendDistinctPoint(pts, p);
                }
                else if (segment is LineSegment line)
                {
                    AppendDistinctPoint(pts, line.Point);
                }
                else if (segment is QuadraticBezierSegment quad)
                {
                    AppendDistinctPoint(pts, quad.Point1);
                    AppendDistinctPoint(pts, quad.Point2);
                }
                else if (segment is BezierSegment bez)
                {
                    AppendDistinctPoint(pts, bez.Point1);
                    AppendDistinctPoint(pts, bez.Point2);
                    AppendDistinctPoint(pts, bez.Point3);
                }
            }
            if (pts.Count > 1 && Math.Abs(pts[0].X - pts[^1].X) < 1e-4 && Math.Abs(pts[0].Y - pts[^1].Y) < 1e-4)
                pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 3)
                continue;
            var polyShape = new UInkShape
            {
                ShapeType = 6,
                HasFill = true,
                FillColor = color,
                FillOpacity = Math.Clamp(opacity, 0, 1),
                HasStroke = false
            };
            foreach (var pt in pts)
                polyShape.Points.Add(pt);
            output.Add(polyShape);
        }
    }

    private static void AppendDistinctPoint(List<Point> pts, Point p)
    {
        if (pts.Count == 0)
        {
            pts.Add(p);
            return;
        }
        var last = pts[^1];
        if (Math.Abs(last.X - p.X) < 1e-6 && Math.Abs(last.Y - p.Y) < 1e-6)
            return;
        pts.Add(p);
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
    public static ImportResult Apply(byte[] data, IList<PageModel> pages, string? sourceFilePath = null)
    {
        return ApplyFull(data, pages, sourceFilePath);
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
        if (doc.HasInvalidClear)
            parts.Add("含无效的 Clear（撤回组编号冲突或字段错误），已忽略并默认只读恢复/另存");
        if (doc.HasInkeysFeatures)
            parts.Add("已按 Inkeys 附加级显示橡皮轨迹与 Clear 区间（保存时会烘焙为兼容格式，默认需另存）");
        if (doc.HasSkippedShape)
            parts.Add("已跳过未知或无效的图形");
        if (result.MediaCount > 0)
            parts.Add($"已读取 {result.MediaCount} 个媒体（资源包缺失项保留占位）");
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
        if (doc.HasInvalidClear) parts.Add("含无效 Clear");
        if (doc.HasInkeysFeatures) parts.Add("含 Inkeys 橡皮/Clear（保存另存为烘焙版）");
        if (doc.NeedsSaveAs) parts.Add("保存时请另存为新文件");
        return parts.Count == 0 ? "" : string.Join("；", parts);
    }

    // ── 内容解析 ──

    private static Stroke? BuildStroke(Dictionary<string, object?> map)
    {
        int? inkTypeValue = MpValues.AsInt(map.TryGetValue("inkType", out var it) ? it : null);
        if (inkTypeValue is null || inkTypeValue.Value == 0)
            return null;

        if (!TryParseColor(map.TryGetValue("color", out var cn) ? cn : null, out var color))
            color = Colors.Black;

        var raw = ParseRawInkPoints(map);
        if (raw.Count == 0)
            return null;
        return CreateStrokeFromRaw(raw, color);
    }

    private static List<(double X, double Y, double W)> ParseRawInkPoints(Dictionary<string, object?> map)
    {
        var raw = new List<(double X, double Y, double W)>();
        var pointsNode = MpValues.AsList(map.TryGetValue("points", out var pn) ? pn : null);
        if (pointsNode is null)
            return raw;
        double x = 0, y = 0;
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
            raw.Add((x, y, pwVal.Value));
        }
        return raw;
    }

    private static Stroke? CreateStrokeFromRaw(List<(double X, double Y, double W)> raw, Color color,
        bool? forceUniform = null)
    {
        if (raw.Count == 0)
            return null;
        double sumWidth = 0;
        double minWidth = double.MaxValue, maxWidth = 0;
        foreach (var (_, _, pw) in raw)
        {
            sumWidth += pw;
            if (pw < minWidth) minWidth = pw;
            if (pw > maxWidth) maxWidth = pw;
        }
        double meanWidth = sumWidth / raw.Count;
        bool uniform = forceUniform ?? (maxWidth - minWidth < 1e-4);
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

    // ── Inkeys 附加级：内容流合成、Erase Ink 轨迹与擦除裁剪 ──

    private sealed class LayerRuntimeState
    {
        public readonly List<Stroke> Strokes = new();
        public readonly List<UInkShape> Shapes = new();
        public readonly List<PageInkSnapshot> Snapshots = new();
        public int MediaCount;
        public bool HasInkeysFeature;
    }

    private static void ProcessContentEntry(ContentEntry entry, LayerRuntimeState state)
    {
        switch (entry.BlockType)
        {
            case 3:
                if (entry.IsErase)
                {
                    state.HasInkeysFeature = true;
                    var footprint = BuildEraseFootprint(entry.Map);
                    if (footprint is not null)
                        ApplyEraseToState(footprint, state);
                }
                else
                {
                    var stroke = BuildStroke(entry.Map);
                    if (stroke is not null)
                        state.Strokes.Add(stroke);
                }
                break;
            case 5:
            {
                var shape = BuildShape(entry.Map);
                if (shape is not null)
                    state.Shapes.Add(shape);
                break;
            }
            case 4:
                state.MediaCount++;
                break;
            case 6:
                state.HasInkeysFeature = true;
                state.Strokes.Clear();
                state.Shapes.Clear();
                state.MediaCount = 0;
                break;
        }
    }

    private static void ApplyEraseToState(Geometry footprint, LayerRuntimeState state)
    {
        if (state.Strokes.Count > 0)
        {
            var next = new List<Stroke>(state.Strokes.Count);
            foreach (var stroke in state.Strokes)
                next.AddRange(SplitStrokeByErase(stroke, footprint));
            state.Strokes.Clear();
            state.Strokes.AddRange(next);
        }
        if (state.Shapes.Count > 0)
        {
            foreach (var shape in state.Shapes)
            {
                try
                {
                    var bounds = shape.BuildGeometry().Bounds;
                    if (bounds.IsEmpty)
                        continue;
                    double pad = Math.Max(0, shape.StrokeWidth) / 2.0 + 0.5;
                    bounds.Inflate(pad, pad);
                    if (!bounds.IntersectsWith(footprint.Bounds))
                        continue;
                }
                catch { }
                shape.AddEraseMask(footprint);
            }
        }
    }

    private static List<Stroke> SplitStrokeByErase(Stroke stroke, Geometry footprint)
    {
        var original = new List<Stroke> { stroke };
        if (stroke.StylusPoints.Count == 0 || footprint.Bounds.IsEmpty)
            return original;
        var raw = new List<(double X, double Y, double W)>(stroke.StylusPoints.Count);
        var da = stroke.DrawingAttributes;
        double baseDiameter = Math.Max(da.Width, da.Height);
        double maxWidth = 0;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var point in stroke.StylusPoints)
        {
            double width = da.IgnorePressure
                ? baseDiameter
                : baseDiameter * (0.25 + 1.5 * Math.Clamp(point.PressureFactor, 0f, 1f));
            width = Math.Max(0.05, width);
            raw.Add((point.X, point.Y, width));
            if (width > maxWidth) maxWidth = width;
            if (point.X < minX) minX = point.X;
            if (point.Y < minY) minY = point.Y;
            if (point.X > maxX) maxX = point.X;
            if (point.Y > maxY) maxY = point.Y;
        }
        double half = maxWidth / 2.0;
        var strokeBounds = new Rect(minX - half, minY - half, (maxX - minX) + maxWidth, (maxY - minY) + maxWidth);
        if (!strokeBounds.IntersectsWith(footprint.Bounds))
            return original;

        Geometry? expanded = null;
        try
        {
            expanded = ExpandGeometry(footprint, half + 0.02);
        }
        catch { }
        if (expanded is null || expanded.Bounds.IsEmpty || !strokeBounds.IntersectsWith(expanded.Bounds))
            return original;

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
            if (same)
                return original;
        }
        var result = new List<Stroke>(fragments.Count);
        foreach (var fragment in fragments)
        {
            var clipped = CreateStrokeFromRaw(fragment, da.Color);
            if (clipped is not null)
                result.Add(clipped);
        }
        return result;
    }

    private static Geometry ExpandGeometry(Geometry geometry, double radius)
    {
        if (radius <= 0)
            return geometry;
        var pen = new Pen(Brushes.Black, radius * 2.0)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            DashCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        var widened = geometry.GetWidenedPathGeometry(pen, 0.001, ToleranceType.Absolute);
        var combined = Geometry.Combine(geometry, widened, GeometryCombineMode.Union,
            null, 0.001, ToleranceType.Absolute);
        if (!combined.IsEmpty() && combined.CanFreeze)
            combined.Freeze();
        return combined;
    }

    private static List<List<(double X, double Y, double W)>> ClipPolylineOutside(
        List<(double X, double Y, double W)> raw, Geometry exclusion)
    {
        var result = new List<List<(double X, double Y, double W)>>();
        var current = new List<(double X, double Y, double W)>();

        void Flush()
        {
            if (current.Count > 0)
                result.Add(current);
            current = new List<(double X, double Y, double W)>();
        }

        static void Append(List<(double X, double Y, double W)> list, (double X, double Y, double W) p)
        {
            if (list.Count > 0)
            {
                var last = list[^1];
                if (Math.Abs(last.X - p.X) < 1e-6 && Math.Abs(last.Y - p.Y) < 1e-6)
                    return;
            }
            list.Add(p);
        }

        static bool Outside(Geometry geo, double x, double y)
            => !geo.FillContains(new Point(x, y), 0.001, ToleranceType.Absolute);

        static (double X, double Y, double W) Lerp((double X, double Y, double W) a,
            (double X, double Y, double W) b, double t)
            => (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.W + (b.W - a.W) * t);

        if (raw.Count == 1)
        {
            if (Outside(exclusion, raw[0].X, raw[0].Y))
                result.Add(new List<(double X, double Y, double W)> { raw[0] });
            return result;
        }

        for (int seg = 0; seg < raw.Count - 1; seg++)
        {
            var a = raw[seg];
            var b = raw[seg + 1];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9)
            {
                if (Outside(exclusion, a.X, a.Y))
                    Append(current, a);
                else
                    Flush();
                continue;
            }

            double yMin = Math.Min(a.Y, b.Y), yMax = Math.Max(a.Y, b.Y);
            double xMin = Math.Min(a.X, b.X), xMax = Math.Max(a.X, b.X);
            var segBounds = new Rect(new Point(xMin, yMin), new Point(xMax, yMax));
            if (!segBounds.IntersectsWith(exclusion.Bounds))
            {
                Append(current, a);
                Append(current, b);
                continue;
            }

            int steps = Math.Clamp((int)Math.Ceiling(len / 0.75), 2, 2000);
            bool prevOutside = Outside(exclusion, a.X, a.Y);
            if (prevOutside)
                Append(current, a);
            else if (current.Count > 0)
                Flush();

            double prevT = 0;
            for (int k = 1; k <= steps; k++)
            {
                double t = k / (double)steps;
                double x = a.X + dx * t, y = a.Y + dy * t;
                bool outside = Outside(exclusion, x, y);
                if (outside != prevOutside)
                {
                    double lo = prevT, hi = t;
                    bool loOut = prevOutside;
                    for (int it = 0; it < 20; it++)
                    {
                        double mid = (lo + hi) / 2.0;
                        double mx = a.X + dx * mid, my = a.Y + dy * mid;
                        bool mo = Outside(exclusion, mx, my);
                        if (mo == loOut) lo = mid; else hi = mid;
                    }
                    var boundaryPoint = Lerp(a, b, (lo + hi) / 2.0);
                    if (prevOutside)
                    {
                        Append(current, boundaryPoint);
                        Flush();
                    }
                    else
                    {
                        if (current.Count > 0)
                            Flush();
                        Append(current, boundaryPoint);
                    }
                    prevOutside = outside;
                }
                if (prevOutside)
                    Append(current, Lerp(a, b, t));
                prevT = t;
            }
        }
        Flush();
        return result;
    }

    private static Geometry? BuildEraseFootprint(Dictionary<string, object?> map)
    {
        var raw = ParseRawInkPoints(map);
        if (raw.Count == 0)
            return null;

        int nibShape = 0;
        double aspect = 1.0;
        int orientation = 0;
        var nibMap = MpValues.AsMap(map.TryGetValue("nib", out var nb) ? nb : null);
        if (nibMap is not null)
        {
            int? shapeVal = MpValues.AsInt(nibMap.TryGetValue("shape", out var sv) ? sv : null);
            if (shapeVal == 1)
            {
                var aspectVal = MpValues.AsFloat(nibMap.TryGetValue("aspect", out var av) ? av : null);
                if (aspectVal is > 0 && IsFinite(aspectVal.Value))
                {
                    nibShape = 1;
                    aspect = aspectVal.Value;
                }
            }
            int? orientVal = MpValues.AsInt(nibMap.TryGetValue("orientation", out var ov) ? ov : null);
            orientation = orientVal == 1 ? 1 : 0;
        }
        int cap = 0;
        if (map.TryGetValue("cap", out var capObj) && MpValues.AsInt(capObj) is { } capVal && capVal is >= 0 and <= 2)
            cap = capVal;

        var polygons = new List<List<Point>>();
        if (nibShape == 0)
        {
            if (raw.Count == 1)
            {
                AddCircularNib(polygons, raw[0].X, raw[0].Y, raw[0].W);
            }
            else
            {
                for (int i = 0; i < raw.Count - 1; i++)
                {
                    var a = raw[i];
                    var b = raw[i + 1];
                    double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                    double diameter = Math.Min(a.W, b.W);
                    int steps = Math.Clamp((int)Math.Ceiling(len / Math.Max(1.0, diameter / 2.5)), 1, 400);
                    for (int s = 0; s <= steps; s++)
                    {
                        double t = s / (double)steps;
                        AddCircularNib(polygons, a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t,
                            a.W + (b.W - a.W) * t);
                    }
                    if (cap == 1)
                    {
                        // Square 端帽沿方向向外延伸半个宽度。
                        double nx = len > 1e-9 ? (b.X - a.X) / len : 0;
                        double ny = len > 1e-9 ? (b.Y - a.Y) / len : 0;
                        AddSquareCap(polygons, a.X - nx * a.W / 2, a.Y - ny * a.W / 2, a.W, nx, ny);
                        AddSquareCap(polygons, b.X + nx * b.W / 2, b.Y + ny * b.W / 2, b.W, nx, ny);
                    }
                }
            }
        }
        else if (orientation == 0)
        {
            for (int i = 0; i < raw.Count; i++)
            {
                var p = raw[i];
                double h = p.W;
                double w = aspect * h;
                polygons.Add(RectCorners(p.X, p.Y, 0, w, h));
                if (i < raw.Count - 1)
                {
                    var q = raw[i + 1];
                    double qh = q.W;
                    double qw = aspect * qh;
                    var corners = new List<Point>(8);
                    corners.AddRange(RectCorners(p.X, p.Y, 0, w, h));
                    corners.AddRange(RectCorners(q.X, q.Y, 0, qw, qh));
                    var hull = ConvexHull(corners);
                    if (hull.Count >= 3)
                        polygons.Add(hull);
                }
            }
        }
        else
        {
            var angles = ComputeDirections(raw);
            for (int i = 0; i < raw.Count; i++)
            {
                double h = raw[i].W;
                double w = aspect * h;
                polygons.Add(RectCorners(raw[i].X, raw[i].Y, angles[i], w, h));
                if (i < raw.Count - 1)
                {
                    var a = raw[i];
                    var b = raw[i + 1];
                    double len = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
                    int steps = Math.Clamp((int)Math.Ceiling(len / 4.0), 1, 400);
                    double da = angles[i + 1] - angles[i];
                    while (da > Math.PI) da -= Math.PI * 2;
                    while (da < -Math.PI) da += Math.PI * 2;
                    for (int s = 1; s < steps; s++)
                    {
                        double t = s / (double)steps;
                        double hh = a.W + (b.W - a.W) * t;
                        double ww = aspect * hh;
                        polygons.Add(RectCorners(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t,
                            angles[i] + da * t, ww, hh));
                    }
                }
            }
        }

        if (polygons.Count == 0)
            return null;
        var group = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var poly in polygons)
        {
            if (poly.Count < 3)
                continue;
            var normalized = EnsureCounterClockwise(poly);
            var geo = BuildPolygonGeometry(normalized);
            if (geo is not null)
                group.Children.Add(geo);
        }
        return group.Children.Count > 0 ? group : null;
    }

    private static double[] ComputeDirections(List<(double X, double Y, double W)> raw)
    {
        var angles = new double[raw.Count];
        if (raw.Count == 1)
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
                dirX = inX + outX;
                dirY = inY + outY;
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

    private static void AddCircularNib(List<List<Point>> polygons, double x, double y, double diameter)
    {
        double r = Math.Max(0.05, diameter / 2.0);
        const int sides = 24;
        var pts = new List<Point>(sides);
        for (int i = 0; i < sides; i++)
        {
            double a = i * Math.PI * 2.0 / sides;
            pts.Add(new Point(x + Math.Cos(a) * r, y + Math.Sin(a) * r));
        }
        polygons.Add(pts);
    }

    private static void AddSquareCap(List<List<Point>> polygons, double x, double y, double width,
        double dirX, double dirY)
    {
        double half = width / 2.0;
        double px = -dirY, py = dirX;
        polygons.Add(new List<Point>
        {
            new(x - px * half, y - py * half),
            new(x + px * half, y + py * half),
            new(x + px * half + dirX * half * 2, y + py * half + dirY * half * 2),
            new(x - px * half + dirX * half * 2, y - py * half + dirY * half * 2)
        });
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

    private static List<Point> EnsureCounterClockwise(List<Point> poly)
    {
        double area = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            area += a.X * b.Y - b.X * a.Y;
        }
        if (area < 0)
        {
            var reversed = new List<Point>(poly);
            reversed.Reverse();
            return reversed;
        }
        return poly;
    }

    private static Geometry? BuildPolygonGeometry(IReadOnlyList<Point> poly)
    {
        if (poly.Count < 3)
            return null;
        var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(poly[0], true, true);
            var rest = new List<Point>(poly.Count - 1);
            for (int i = 1; i < poly.Count; i++)
                rest.Add(poly[i]);
            ctx.PolyLineTo(rest, true, false);
        }
        geo.Freeze();
        return geo;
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
        public int DeviceType;
        public string Name = "";
        public double X, Y;
        public int Width = 1920;
        public int Height = 1080;
        public string? ParentDeviceGuid;
        public int ZIndex;
        public double ScaleFactor = 1.0;
    }

    private sealed class WorkspaceEntry
    {
        public string Guid = "";
        public int Type;
        public string Name = "";
        public string? HostId;
        public int CurrentPageIndex;
        public string? ParentWorkspaceGuid;
    }

    private sealed class ContentEntry
    {
        public int BlockType;
        public int ContentId;
        public int UndoId;
        public bool IsErase;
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
        public UInkBackground Background = new();
        public double ViewportX;
        public double ViewportY;
        public double ViewportScale = 1.0;
        public int PageState;
        public int PageKind;
        public int Binding;
        public string? SlideId;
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
        public int PageState;
        public int PageKind;
        public int Binding;
        public string? SlideId;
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
        public readonly List<CanvasEntry> AllCanvases = new();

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
        public bool HasInkeysFeatures;
        public bool HasInvalidClear;
        public bool HasSkippedShape;
        public bool HasMediaSkip;
        public bool HasInvalidFields;
        public bool HasCorruption;
        public bool IsTruncated;
        public int ValidPrefixBytes;

        public bool NeedsSaveAs =>
            Version != Version11 || HasUnknownBlocks || HasUnknownKeys || HasUnknownInkType || HasEraseSkip
            || HasClearFallback || HasInkeysFeatures || HasInvalidClear || HasSkippedShape || HasMediaSkip
            || HasInvalidFields || HasCorruption || IsTruncated;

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
    private static readonly HashSet<string> PointKeys = new(StringComparer.Ordinal) { "x", "y", "width", "color", "opacity" };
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
    private static readonly HashSet<string> MediaKeys = new(StringComparer.Ordinal)
    { "type", "contentId", "undoId", "path", "mimeType", "width", "height", "transform", "opacity", "fit", "crop",
      "pageCount", "pageIndex", "autoplay", "loop", "volume", "startTime", "playbackRate", "renderOnlyWhenLatest", "extra" };
    private static readonly HashSet<string> ObjectKeys = new(StringComparer.Ordinal)
    { "id", "ref", "partIndex", "revision", "preset", "partCount", "transform", "construction", "style", "aux", "extra" };
    private static readonly HashSet<string> BackgroundKeys = new(StringComparer.Ordinal) { "color", "pattern", "extra" };
    private static readonly HashSet<string> ViewportKeys = new(StringComparer.Ordinal) { "x", "y", "scale", "extra" };
    private static readonly HashSet<string> CropKeys = new(StringComparer.Ordinal) { "x", "y", "width", "height", "extra" };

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
                    int inkKind = CheckInkMapFull(map, doc);
                    if (inkKind < 0)
                        break; // 无效块跳过
                    int inkContentId = MpValues.AsInt(map.TryGetValue("contentId", out var ic) ? ic : null) ?? 0;
                    int inkUndoId = MpValues.AsInt(map.TryGetValue("undoId", out var iu) ? iu : null) ?? 0;
                    currentCanvas.Entries.Add(new ContentEntry
                    {
                        BlockType = 3,
                        Map = map,
                        ContentId = inkContentId,
                        UndoId = inkUndoId,
                        IsErase = inkKind == 0
                    });
                    break;
                }
                case 5:
                {
                    if (currentCanvas is null)
                    {
                        doc.HasInvalidFields = true;
                        break;
                    }
                    int shapeCheck = CheckShapeMapFull(map, doc);
                    if (shapeCheck == 1)
                        currentCanvas.Entries.Add(new ContentEntry
                        {
                            BlockType = 5,
                            Map = map,
                            ContentId = MpValues.AsInt(map.TryGetValue("contentId", out var sc) ? sc : null) ?? 0,
                            UndoId = MpValues.AsInt(map.TryGetValue("undoId", out var su) ? su : null) ?? 0
                        });
                    break;
                }
                case 4:
                {
                    if (currentCanvas is null)
                    {
                        doc.HasInvalidFields = true;
                        break;
                    }
                    int mediaCheck = CheckMediaMapFull(map, doc);
                    if (mediaCheck == 1)
                    {
                        currentCanvas.Entries.Add(new ContentEntry
                        {
                            BlockType = 4,
                            Map = map,
                            ContentId = MpValues.AsInt(map.TryGetValue("contentId", out var mc) ? mc : null) ?? 0,
                            UndoId = MpValues.AsInt(map.TryGetValue("undoId", out var mu) ? mu : null) ?? 0
                        });
                    }
                    else if (mediaCheck == 0)
                    {
                        doc.HasMediaSkip = true;
                    }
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
                    {
                        currentCanvas.Entries.Add(new ContentEntry
                        {
                            BlockType = 6,
                            Map = map,
                            ContentId = MpValues.AsInt(map.TryGetValue("contentId", out var cc) ? cc : null) ?? 0,
                            UndoId = MpValues.AsInt(map.TryGetValue("undoId", out var cu) ? cu : null) ?? 0
                        });
                    }
                    else
                    {
                        doc.HasInvalidClear = true;
                    }
                    break;
                }
                default:
                    // 未知 Type ID：对象已完整解码，直接跳过（TYPE-9）。
                    doc.HasUnknownBlocks = true;
                    continue;
            }
        }

        ValidateClearEntries(canvases.Values, doc);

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
        doc.AllCanvases.AddRange(canvases.Values);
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
                int deviceType = MpValues.AsInt(dm.TryGetValue("deviceType", out var dt) ? dt : null) ?? 0;
                if (deviceType is not (0 or 1))
                {
                    doc.HasInvalidFields = true;
                    deviceType = 0;
                }
                double x = MpValues.AsDouble(dm.TryGetValue("x", out var xv) ? xv : null) ?? 0;
                double y = MpValues.AsDouble(dm.TryGetValue("y", out var yv) ? yv : null) ?? 0;
                if (!IsFinite(x) || !IsFinite(y))
                {
                    doc.HasInvalidFields = true; x = 0; y = 0;
                }
                string? parentRaw = MpValues.AsString(dm.TryGetValue("parentDeviceGuid", out var pdv) ? pdv : null);
                string? parentGuid = null;
                if (parentRaw is not null)
                {
                    if (IsValidUuid(parentRaw)) parentGuid = NormalizeUuid(parentRaw);
                    else doc.HasInvalidFields = true;
                }
                int zIndex = MpValues.AsInt(dm.TryGetValue("zIndex", out var ziv) ? ziv : null) ?? 0;
                double scaleFactor = 1.0;
                if (MpValues.AsMap(dm.TryGetValue("hardware", out var hw) ? hw : null) is { } hwMap)
                {
                    var sf = MpValues.AsFloat(hwMap.TryGetValue("scaleFactor", out var sfv) ? sfv : null);
                    if (sf is > 0 && IsFinite(sf.Value)) scaleFactor = sf.Value;
                }
                doc.Devices.Add(new DeviceEntry
                {
                    Guid = normalized,
                    DeviceType = deviceType,
                    Name = MpValues.AsString(dm.TryGetValue("name", out var nm) ? nm : null) ?? "",
                    X = x, Y = y, Width = w, Height = h,
                    ParentDeviceGuid = parentGuid,
                    ZIndex = zIndex,
                    ScaleFactor = scaleFactor
                });
            }
            ResolveDeviceParents(doc);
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
                string? parentRaw = MpValues.AsString(wm.TryGetValue("parentWorkspaceGuid", out var wpv) ? wpv : null);
                string? parentGuid = null;
                if (parentRaw is not null)
                {
                    if (IsValidUuid(parentRaw)) parentGuid = NormalizeUuid(parentRaw);
                    else doc.HasInvalidFields = true;
                }
                doc.Workspaces.Add(new WorkspaceEntry
                {
                    Guid = normalized,
                    Type = MpValues.AsInt(wm.TryGetValue("workspaceType", out var wt) ? wt : null) ?? 0,
                    Name = MpValues.AsString(wm.TryGetValue("name", out var nm) ? nm : null) ?? "",
                    HostId = MpValues.AsString(wm.TryGetValue("hostId", out var hi) ? hi : null),
                    CurrentPageIndex = MpValues.AsInt(wm.TryGetValue("currentPageIndex", out var cp) ? cp : null) ?? 0,
                    ParentWorkspaceGuid = parentGuid
                });
            }
            ResolveWorkspaceParents(doc);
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

        var background = new UInkBackground();
        if (map.TryGetValue("background", out var bgObj) && bgObj is not null)
        {
            if (MpValues.AsMap(bgObj) is { } bgMap)
            {
                HasUnknownKeys(bgMap, BackgroundKeys, doc);
                background.HasBackground = true;
                if (bgMap.TryGetValue("color", out var bgColor) && bgColor is not null)
                {
                    if (TryParseColorFull(bgColor, out var parsedBg, doc))
                        background.Color = parsedBg;
                    else
                        background.Color = UInkColor.FromColor(Colors.White);
                }
                int pattern = MpValues.AsInt(bgMap.TryGetValue("pattern", out var bp) ? bp : null) ?? 0;
                if (pattern < 0 || pattern > 2)
                {
                    doc.HasInvalidFields = true;
                    pattern = 0;
                }
                background.Pattern = pattern;
            }
            else
            {
                doc.HasInvalidFields = true;
                background.HasBackground = true;
            }
        }

        double vpX = 0, vpY = 0, vpScale = 1;
        if (map.TryGetValue("viewport", out var vpObj) && vpObj is not null)
        {
            if (MpValues.AsMap(vpObj) is { } vpMap)
            {
                HasUnknownKeys(vpMap, ViewportKeys, doc);
                vpX = MpValues.AsDouble(vpMap.TryGetValue("x", out var vx) ? vx : null) ?? 0;
                vpY = MpValues.AsDouble(vpMap.TryGetValue("y", out var vy) ? vy : null) ?? 0;
                vpScale = MpValues.AsDouble(vpMap.TryGetValue("scale", out var vs) ? vs : null) ?? 1;
                if (!IsFinite(vpX) || !IsFinite(vpY) || !IsFinite(vpScale) || vpScale <= 0)
                {
                    doc.HasInvalidFields = true;
                    vpX = 0; vpY = 0; vpScale = 1;
                }
            }
            else
            {
                doc.HasInvalidFields = true;
            }
        }

        int pageState = MpValues.AsInt(map.TryGetValue("pageState", out var psv) ? psv : null) ?? 0;
        if (pageState != 0 && pageState != 1)
        {
            doc.HasInvalidFields = true;
            pageState = 0;
        }
        int pageKind = MpValues.AsInt(map.TryGetValue("pageKind", out var pkv) ? pkv : null) ?? 0;
        if (pageKind != 0 && pageKind != 1)
        {
            doc.HasInvalidFields = true;
            pageKind = 0;
        }
        int binding = MpValues.AsInt(map.TryGetValue("binding", out var bv) ? bv : null) ?? 0;
        if (binding != 0 && binding != 1)
        {
            doc.HasInvalidFields = true;
            binding = 0;
        }
        string? slideId = null;
        if (map.TryGetValue("slideId", out var sidRaw) && sidRaw is not null)
            slideId = ReadScalarId(sidRaw, doc);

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
            LastOrder = order,
            Background = background,
            ViewportX = vpX,
            ViewportY = vpY,
            ViewportScale = vpScale,
            PageState = pageState,
            PageKind = pageKind,
            Binding = binding,
            SlideId = slideId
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
                int targetIdx = wsPages.Count;
                wsPages.Add(new DisplayPage
                {
                    WorkspaceKey = workspace.Guid,
                    DeviceKey = chosenDevice.Guid,
                    PageGuid = meta.PageGuid,
                    PageGuidValid = meta.PageGuidValid,
                    PageIndex = meta.PageIndex,
                    PageNumber = meta.PageNumber,
                    PageState = meta.PageState,
                    PageKind = meta.PageKind,
                    Binding = meta.Binding,
                    SlideId = meta.SlideId,
                    LastOrder = layers.Max(l => l.LastOrder)
                });
                var display = wsPages[targetIdx];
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
        if (inkType.Value is not (0 or 1 or 2 or 3))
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
        return inkType.Value == 0 ? 0 : 1;
    }

    private static bool CheckClearMap(Dictionary<string, object?> map, ParsedDocument doc)
    {
        HasUnknownKeys(map, ClearKeys, doc);
        if (!TryRequiredInt(map, "contentId") || !TryRequiredInt(map, "undoId"))
        {
            doc.HasInvalidFields = true;
            return false;
        }
        return true;
    }

    /// <summary>CLEAR-4 / CLEAR-12 / CLEAR-13：Clear 必须独占撤回组且不能与相邻块共用 undoId；
    /// 无效 Clear 忽略（保留其前面的可见内容）并标记文档需另存。</summary>
    private static void ValidateClearEntries(IEnumerable<CanvasEntry> canvases, ParsedDocument doc)
    {
        doc.HasInkeysFeatures = false;
        foreach (var canvas in canvases)
        {
            var entries = canvas.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.BlockType != 6)
                    continue;
                bool valid = true;
                if (i == 0)
                {
                    if (entry.UndoId != 0)
                        valid = false;
                }
                else if (entries[i - 1].UndoId >= entry.UndoId)
                {
                    valid = false;
                }
                if (i + 1 < entries.Count && entries[i + 1].UndoId <= entry.UndoId)
                    valid = false;
                if (!valid)
                {
                    entry.BlockType = 0;
                    doc.HasInvalidClear = true;
                    doc.HasInvalidFields = true;
                }
            }
            foreach (var e in entries)
            {
                if ((e.BlockType == 3 && e.IsErase) || e.BlockType == 6)
                    doc.HasInkeysFeatures = true;
            }
        }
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
