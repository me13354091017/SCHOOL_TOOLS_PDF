using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Ink;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Services.Ink;

/// <summary>侧车 .uink 的编解码：文件本身是标准 UInk 1.0 流（Header → Extension → 每页 Canvas + Ink），
/// 别家 UInk 软件能直接看到墨迹；本程序额外写两块私有块（规范允许未知块跳过 TYPE-9）：
///   · 1002 页块：该页的 ISF 原始字节（保留逐点宽度/压感/荧光笔 α，重开像素级一致）
///   · 1001 状态块：视图状态（缩放/滚动/当前页/逐页旋转/菜单记忆）+ 画板槽位墨迹
/// 私有块只追加在各自页后面/文件末尾，外部读取器按"不认识就跳过"处理。</summary>
internal static class UInkSidecarCodec
{
    internal const int StateBlockType = 1001;   // 文件末尾：视图状态 + 画板槽位
    internal const int PageBlockType = 1002;    // 每页 Canvas 之后：该页 ISF 精确字节

    private const string SidecarKey = "schoolSidecar";
    private const string SidecarFormat = "schooltools-pdf-sidecar";

    /// <summary>解析结果：元信息 + 每页 ISF + 画板槽位 + 视图状态。</summary>
    internal sealed class Parsed
    {
        public string DeviceGuid = Guid.NewGuid().ToString();
        public string WorkspaceGuid = Guid.NewGuid().ToString();
        public int Width = 1;
        public int Height = 1;
        public int PageCount;
        public string PdfHash = "";
        public string PdfName = "";
        public bool HasSidecarMark;
        public readonly Dictionary<int, byte[]> PageIsf = new();
        public readonly Dictionary<int, byte[]> BoardSlots = new();
        public readonly Dictionary<string, string> ViewState = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>写文件头 + Header Extension（含私有 schoolSidecar 元信息）。宽度/高度是整份文档的最大页尺寸（DIP）。</summary>
    internal static byte[] BuildHeader(string deviceGuid, string workspaceGuid, string documentName,
        string pdfHash, string pdfName, int pageCount, int width, int height)
    {
        var writer = new MpWriter();

        // Header：array(7)，位宽固定（HDR-1）
        writer.WriteArray(7);
        writer.WriteUInt16(0);                              // type
        writer.WriteUInt16(11);                             // 1.1（默认；旧版 1.0 的侧车仍能读，见 UInkDocumentLoader）
        writer.WriteString(Guid.NewGuid().ToString());      // guid
        writer.WriteUInt32(1);                              // deviceNum
        writer.WriteUInt32(1);                              // workspaceNum
        writer.WriteUInt32((uint)Math.Max(0, pageCount));   // pageNum
        writer.WriteUInt64((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        // Header Extension：type + name + devices[1] + workspaces[1] + extra.schoolSidecar（共 5 键）
        writer.WriteMap(5);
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
        writer.WriteInt32(0);                               // Display
        writer.WriteString("x");
        writer.WriteInt32(0);
        writer.WriteString("y");
        writer.WriteInt32(0);
        writer.WriteString("width");
        writer.WriteUInt32((uint)Math.Max(1, width));
        writer.WriteString("height");
        writer.WriteUInt32((uint)Math.Max(1, height));
        writer.WriteString("workspaces");
        writer.WriteArray(1);
        writer.WriteMap(4);
        writer.WriteString("guid");
        writer.WriteString(workspaceGuid);
        writer.WriteString("workspaceType");
        writer.WriteInt32(1);                               // Whiteboard
        writer.WriteString("name");
        writer.WriteString(string.IsNullOrWhiteSpace(documentName) ? "墨迹" : documentName);
        writer.WriteString("currentPageIndex");
        writer.WriteUInt32(0);

        writer.WriteString("extra");
        writer.WriteMap(1);
        writer.WriteString(SidecarKey);
        writer.WriteMap(5);
        writer.WriteString("format");
        writer.WriteString(SidecarFormat);
        writer.WriteString("version");
        writer.WriteUInt32(1);
        writer.WriteString("pdfHash");
        writer.WriteString(pdfHash ?? "");
        writer.WriteString("pdfName");
        writer.WriteString(pdfName ?? "");
        writer.WriteString("pageCount");
        writer.WriteUInt32((uint)Math.Max(0, pageCount));

        return writer.ToArray();
    }

    /// <summary>编码一页：Canvas + 可选的标准 Ink 块（给别家软件看）+ 私有页块（ISF，给本程序精确还原）。
    /// 必须在 UI 线程调用（StrokeCollection 有线程亲和）。</summary>
    internal static byte[] EncodePage(int pageIndex, StrokeCollection strokes, string deviceGuid,
        string workspaceGuid, bool includeStandardInk, out byte[] isf)
    {
        isf = InkStoreService.Serialize(strokes);
        var writer = new MpWriter();
        WriteCanvas(writer, pageIndex, deviceGuid, workspaceGuid);

        if (includeStandardInk)
        {
            int contentId = 0;
            foreach (var stroke in strokes)
            {
                var da = stroke.DrawingAttributes;
                var points = stroke.StylusPoints;
                if (points.Count == 0)
                    continue;
                bool highlighter = da.IsHighlighter;
                double baseHeight = highlighter ? Math.Max(1.0, da.Height) : Math.Max(1.0, da.Width);

                writer.WriteMap(highlighter ? 9 : 8);
                writer.WriteString("type");
                writer.WriteUInt16(3);                      // Ink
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
                    writer.WriteInt32(1);                   // Rectangle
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
                    double x = points[i].X;
                    double y = points[i].Y;
                    float pressure = points[i].PressureFactor;
                    float width = (float)(baseHeight * (0.5 + Math.Clamp(pressure, 0f, 1f)));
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

        // 私有页块：本程序的精确数据（别家软件按未知类型跳过）
        writer.WriteMap(3);
        writer.WriteString("type");
        writer.WriteUInt16(PageBlockType);
        writer.WriteString("pageIndex");
        writer.WriteUInt32((uint)pageIndex);
        writer.WriteString("data");
        writer.WriteBinary(isf);

        return writer.ToArray();
    }


    /// <summary>写一页的 Canvas 头（背景白、视口原点缩放 1）。</summary>
    private static void WriteCanvas(MpWriter writer, int pageIndex, string deviceGuid, string workspaceGuid)
    {
        writer.WriteMap(10);
        writer.WriteString("type");
        writer.WriteUInt16(2);                              // Canvas
        writer.WriteString("workspaceGuid");
        writer.WriteString(workspaceGuid);
        writer.WriteString("deviceGuid");
        writer.WriteString(deviceGuid);
        writer.WriteString("pageGuid");
        writer.WriteString(Guid.NewGuid().ToString());
        writer.WriteString("pageIndex");
        writer.WriteUInt32((uint)pageIndex);
        writer.WriteString("pageNumber");
        writer.WriteUInt32((uint)(pageIndex + 1));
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
    }

    /// <summary>迁移/无笔画场景：只有 ISF、不写标准 Ink 块的一页（外部软件看到空白页，本程序能完整还原）。</summary>
    internal static byte[] EncodeIsfOnlyPage(int pageIndex, byte[] isf, string deviceGuid, string workspaceGuid)
    {
        var writer = new MpWriter();
        WriteCanvas(writer, pageIndex, deviceGuid, workspaceGuid);
        writer.WriteMap(3);
        writer.WriteString("type");
        writer.WriteUInt16(PageBlockType);
        writer.WriteString("pageIndex");
        writer.WriteUInt32((uint)pageIndex);
        writer.WriteString("data");
        writer.WriteBinary(isf);
        return writer.ToArray();
    }

    /// <summary>编码文件末尾的状态块：视图状态（字符串表）+ 画板槽位墨迹（ISF 二进制）。</summary>
    internal static byte[] EncodeState(IReadOnlyDictionary<string, string> view, IReadOnlyDictionary<int, byte[]> slots)
    {
        var writer = new MpWriter();
        writer.WriteMap(3);
        writer.WriteString("type");
        writer.WriteUInt16(StateBlockType);
        writer.WriteString("view");
        writer.WriteMap(view.Count);
        foreach (var (k, v) in view)
        {
            writer.WriteString(k);
            writer.WriteString(v);
        }
        writer.WriteString("board");
        writer.WriteMap(slots.Count);
        foreach (var (slot, data) in slots)
        {
            // 键必须是字符串：MessagePack 读取器只收字符串键的 map 条目
            writer.WriteString(slot.ToString(System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteBinary(data);
        }
        return writer.ToArray();
    }

    /// <summary>只读文件头 + Header Extension（用于快速认版本/认文档，不需要解析整份文件）。</summary>
    internal static bool TryReadMeta(byte[] data, out Parsed parsed, out string error)
    {
        parsed = new Parsed();
        error = "";
        int pos = 0;
        try
        {
            return ReadLeading(data, ref pos, parsed, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool ReadLeading(byte[] data, ref int pos, Parsed parsed, out string error)
    {
        error = "";
        var header = MpValues.AsList(MpReader.Read(data, ref pos, materializeBinary: true));
        if (header is null || header.Count < 7 || MpValues.AsInt(header[0]) != 0)
        {
            error = "首块不是 UInk Header";
            return false;
        }
        parsed.PageCount = Math.Max(0, MpValues.AsInt(header[5]) ?? 0);

        var extension = MpValues.AsMap(MpReader.Read(data, ref pos, materializeBinary: true));
            if (extension is not null)
            {
                if (MpValues.AsList(extension.TryGetValue("devices", out var dv) ? dv : null) is { Count: > 0 } devices
                    && MpValues.AsMap(devices[0]) is { } device)
                {
                    parsed.Width = Math.Max(1, MpValues.AsInt(device.TryGetValue("width", out var w) ? w : null) ?? 1);
                    parsed.Height = Math.Max(1, MpValues.AsInt(device.TryGetValue("height", out var h) ? h : null) ?? 1);
                    parsed.DeviceGuid = MpValues.AsString(device.TryGetValue("guid", out var dg) ? dg : null) ?? parsed.DeviceGuid;
                }
                if (MpValues.AsList(extension.TryGetValue("workspaces", out var wv) ? wv : null) is { Count: > 0 } workspaces
                    && MpValues.AsMap(workspaces[0]) is { } workspace)
                {
                    parsed.WorkspaceGuid = MpValues.AsString(workspace.TryGetValue("guid", out var wg) ? wg : null) ?? parsed.WorkspaceGuid;
                }
                if (MpValues.AsMap(extension.TryGetValue("extra", out var ev) ? ev : null) is { } extra
                    && MpValues.AsMap(extra.TryGetValue(SidecarKey, out var sv) ? sv : null) is { } sidecar)
                {
                    parsed.HasSidecarMark = string.Equals(
                        MpValues.AsString(sidecar.TryGetValue("format", out var f) ? f : null),
                        SidecarFormat, StringComparison.Ordinal);
                    parsed.PdfHash = MpValues.AsString(sidecar.TryGetValue("pdfHash", out var ph) ? ph : null) ?? "";
                    parsed.PdfName = MpValues.AsString(sidecar.TryGetValue("pdfName", out var pn) ? pn : null) ?? "";
                }
            }

        return true;
    }

    /// <summary>只读取状态块中的视图状态（跳过每页 ISF 二进制内容，不复制墨迹数据）。
    /// 用于打开 PDF 前快速确定“上次关闭时所在的页面”，避免首屏先加载第 1 页再跳页。</summary>
    internal static bool TryReadViewStateOnly(byte[] data, out Dictionary<string, string> view)
    {
        view = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int pos = 0;
        try
        {
            ReadLeading(data, ref pos, new Parsed(), out _);
            while (pos < data.Length)
            {
                object? block;
                try { block = MpReader.Read(data, ref pos, materializeBinary: false); }
                catch { break; }
                var map = MpValues.AsMap(block);
                if (map is null)
                    continue;
                int type = MpValues.AsInt(map.TryGetValue("type", out var tv) ? tv : null) ?? -1;
                if (type != StateBlockType)
                    continue;
                if (MpValues.AsMap(map.TryGetValue("view", out var vv) ? vv : null) is { } stateView)
                {
                    foreach (var (k, v) in stateView)
                    {
                        if (MpValues.AsString(v) is { } text)
                            view[k] = text;
                    }
                }
                break;   // 状态块在文件末尾
            }
            return view.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>解析整份侧车文件。失败返回 false（调用方按损坏处理：改名留底后当空文档）。</summary>
    internal static bool TryParse(byte[] data, out Parsed parsed, out string error)
    {
        parsed = new Parsed();
        error = "";
        int pos = 0;
        try
        {
            if (!ReadLeading(data, ref pos, parsed, out error))
                return false;

            while (pos < data.Length)
            {
                object? block;
                try
                {
                    block = MpReader.Read(data, ref pos, materializeBinary: true);
                }
                catch
                {
                    break;   // 尾部截断：保留已读完的部分
                }
                var map = MpValues.AsMap(block);
                if (map is null)
                    continue;
                int type = MpValues.AsInt(map.TryGetValue("type", out var tv) ? tv : null) ?? -1;
                if (type == PageBlockType)
                {
                    int index = MpValues.AsInt(map.TryGetValue("pageIndex", out var pi) ? pi : null) ?? -1;
                    var bytes = MpValues.AsBinary(map.TryGetValue("data", out var bd) ? bd : null);
                    if (index >= 0 && bytes is { Length: > 0 })
                        parsed.PageIsf[index] = bytes;
                }
                else if (type == StateBlockType)
                {
                    if (MpValues.AsMap(map.TryGetValue("view", out var vv) ? vv : null) is { } view)
                        foreach (var (k, v) in view)
                        {
                            if (MpValues.AsString(v) is { } s)
                                parsed.ViewState[k] = s;
                        }
                    if (MpValues.AsMap(map.TryGetValue("board", out var bv) ? bv : null) is { } board)
                        foreach (var (k, v) in board)
                        {
                            if (int.TryParse(k, out var slot) && MpValues.AsBinary(v) is { Length: > 0 } bytes)
                                parsed.BoardSlots[slot] = bytes;
                        }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}