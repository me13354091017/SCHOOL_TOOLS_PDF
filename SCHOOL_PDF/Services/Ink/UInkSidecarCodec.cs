using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Ink;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Services.Ink;

/// <summary>侧车 .uink 编解码。文件是标准 UInk 1.1 对象流：
/// Header → Header Extension（extra.schoolSidecar 保存 pdfHash/视图/画板槽位）→ 每页 Canvas（extra.schoolSidecar.isf
/// 保存本程序精确 ISF）+ 标准 Ink 块。不再写出未注册的顶层 Type ID 1001/1002；旧版侧车仍可读取兼容。</summary>
internal static class UInkSidecarCodec
{
    // 仅用于读取旧版侧车；新写入器不再写出这两个类型。
    internal const int LegacyStateBlockType = 1001;
    internal const int LegacyPageBlockType = 1002;

    private const string SidecarKey = "schoolSidecar";
    private const string SidecarFormat = "schooltools-pdf-sidecar";

    internal sealed class Parsed
    {
        public string HeaderGuid = "";
        public string DeviceGuid = "";
        public string WorkspaceGuid = "";
        public int Width = 1;
        public int Height = 1;
        public int PageCount;
        public string PdfHash = "";
        public string PdfName = "";
        public bool HasSidecarMark;
        public readonly Dictionary<int, byte[]> PageIsf = new();
        public readonly Dictionary<int, string> PageGuids = new();
        public readonly Dictionary<int, byte[]> BoardSlots = new();
        public readonly Dictionary<string, string> ViewState = new(StringComparer.OrdinalIgnoreCase);
    }

    internal static byte[] BuildHeader(string headerGuid, string deviceGuid, string workspaceGuid,
        string documentName, string pdfHash, string pdfName, int pageCount, int width, int height,
        IReadOnlyDictionary<string, string>? view = null, IReadOnlyDictionary<int, byte[]>? board = null)
    {
        if (string.IsNullOrWhiteSpace(headerGuid) || !Guid.TryParseExact(headerGuid, "D", out _))
            headerGuid = Guid.NewGuid().ToString("D");
        if (string.IsNullOrWhiteSpace(deviceGuid) || !Guid.TryParseExact(deviceGuid, "D", out _))
            deviceGuid = Guid.NewGuid().ToString("D");
        if (string.IsNullOrWhiteSpace(workspaceGuid) || !Guid.TryParseExact(workspaceGuid, "D", out _))
            workspaceGuid = Guid.NewGuid().ToString("D");

        var writer = new MpWriter();
        writer.WriteArray(7);
        writer.WriteUInt16(0);
        writer.WriteUInt16(11);
        writer.WriteString(Guid.ParseExact(headerGuid, "D").ToString("D"));
        writer.WriteUInt32(1);
        writer.WriteUInt32(1);
        writer.WriteUInt32((uint)Math.Max(0, pageCount));
        writer.WriteUInt64((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        writer.WriteMap(5);
        writer.WriteString("type");
        writer.WriteUInt16(1);
        writer.WriteString("name");
        writer.WriteString(string.IsNullOrWhiteSpace(documentName) ? "墨迹" : documentName);
        writer.WriteString("devices");
        writer.WriteArray(1);
        writer.WriteMap(6);
        writer.WriteString("guid");
        writer.WriteString(Guid.ParseExact(deviceGuid, "D").ToString("D"));
        writer.WriteString("deviceType");
        writer.WriteInt32(0);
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
        writer.WriteString(Guid.ParseExact(workspaceGuid, "D").ToString("D"));
        writer.WriteString("workspaceType");
        writer.WriteInt32(1);
        writer.WriteString("name");
        writer.WriteString(string.IsNullOrWhiteSpace(documentName) ? "墨迹" : documentName);
        writer.WriteString("currentPageIndex");
        writer.WriteUInt32(0);

        writer.WriteString("extra");
        writer.WriteMap(1);
        writer.WriteString(SidecarKey);
        writer.WriteMap(7);
        writer.WriteString("format");
        writer.WriteString(SidecarFormat);
        writer.WriteString("version");
        writer.WriteUInt32(2);
        writer.WriteString("pdfHash");
        writer.WriteString(pdfHash ?? "");
        writer.WriteString("pdfName");
        writer.WriteString(pdfName ?? "");
        writer.WriteString("pageCount");
        writer.WriteUInt32((uint)Math.Max(0, pageCount));

        writer.WriteString("view");
        view ??= new Dictionary<string, string>();
        writer.WriteMap(view.Count);
        foreach (var (k, v) in view)
        {
            writer.WriteString(k);
            writer.WriteString(v);
        }
        writer.WriteString("board");
        board ??= new Dictionary<int, byte[]>();
        writer.WriteMap(board.Count);
        foreach (var (slot, data) in board)
        {
            writer.WriteString(slot.ToString(System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteBinary(data);
        }

        return writer.ToArray();
    }

    /// <summary>编码一页：Canvas（extra 内嵌 ISF）+ 可选标准 Ink 块（给别家软件直接查看）。</summary>
    internal static byte[] EncodePage(int pageIndex, StrokeCollection strokes, string deviceGuid,
        string workspaceGuid, string pageGuid, bool includeStandardInk, out byte[] isf)
    {
        isf = InkStoreService.Serialize(strokes);
        var writer = new MpWriter();
        WriteCanvas(writer, pageIndex, deviceGuid, workspaceGuid, pageGuid, isf);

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
                    double x = points[i].X;
                    double y = points[i].Y;
                    double widthValue;
                    if (highlighter || da.IgnorePressure)
                        widthValue = baseHeight;
                    else
                        widthValue = baseHeight * (0.25 + 1.5 * Math.Clamp(points[i].PressureFactor, 0f, 1f));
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
        }
        return writer.ToArray();
    }

    private static void WriteCanvas(MpWriter writer, int pageIndex, string deviceGuid, string workspaceGuid,
        string pageGuid, byte[] isf)
    {
        if (string.IsNullOrWhiteSpace(pageGuid) || !Guid.TryParseExact(pageGuid, "D", out _))
            pageGuid = Guid.NewGuid().ToString("D");
        writer.WriteMap(11);
        writer.WriteString("type");
        writer.WriteUInt16(2);
        writer.WriteString("workspaceGuid");
        writer.WriteString(Guid.ParseExact(workspaceGuid, "D").ToString("D"));
        writer.WriteString("deviceGuid");
        writer.WriteString(Guid.ParseExact(deviceGuid, "D").ToString("D"));
        writer.WriteString("pageGuid");
        writer.WriteString(Guid.ParseExact(pageGuid, "D").ToString("D"));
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
        writer.WriteString("extra");
        writer.WriteMap(1);
        writer.WriteString(SidecarKey);
        writer.WriteMap(1);
        writer.WriteString("isf");
        writer.WriteBinary(isf);
    }

    internal static byte[] EncodeIsfOnlyPage(int pageIndex, byte[] isf, string deviceGuid,
        string workspaceGuid, string pageGuid)
    {
        var writer = new MpWriter();
        WriteCanvas(writer, pageIndex, deviceGuid, workspaceGuid, pageGuid, isf);
        return writer.ToArray();
    }

    /// <summary>从编码好的页段中取出私有 ISF（新格式在 Canvas.extra，旧格式兜底读 1002）。</summary>
    internal static byte[]? TryExtractIsf(byte[] segment)
    {
        try
        {
            int pos = 0;
            var first = MpValues.AsMap(MpReader.Read(segment, ref pos, materializeBinary: true));
            if (first is not null)
            {
                int type = MpValues.AsInt(first.TryGetValue("type", out var tv) ? tv : null) ?? -1;
                if (type == 2 && TryGetCanvasIsf(first) is { Length: > 0 } isf)
                    return isf;
                // 旧页段首块可能不是 Canvas（防御性扫描整段）
            }
            pos = 0;
            while (pos < segment.Length)
            {
                var map = MpValues.AsMap(MpReader.Read(segment, ref pos, materializeBinary: true));
                if (map is null) continue;
                int type = MpValues.AsInt(map.TryGetValue("type", out var tv) ? tv : null) ?? -1;
                if (type == LegacyPageBlockType)
                    return MpValues.AsBinary(map.TryGetValue("data", out var data) ? data : null);
                if (type == 2 && TryGetCanvasIsf(map) is { Length: > 0 } isf2)
                    return isf2;
            }
        }
        catch (Exception ex)
        {
            App.Log("InkStore.TryExtractIsf", ex);
        }
        return null;
    }

    private static byte[]? TryGetCanvasIsf(Dictionary<string, object?> canvas)
    {
        if (MpValues.AsMap(canvas.TryGetValue("extra", out var ev) ? ev : null) is not { } extra)
            return null;
        if (MpValues.AsMap(extra.TryGetValue(SidecarKey, out var sv) ? sv : null) is not { } sidecar)
            return null;
        return MpValues.AsBinary(sidecar.TryGetValue("isf", out var iv) ? iv : null);
    }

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
        if (header is null || header.Count != 7 || MpValues.AsInt(header[0]) != 0)
        {
            error = "首块不是合法的 UInk Header";
            return false;
        }
        int? version = MpValues.AsInt(header[1]);
        string? guid = MpValues.AsString(header[2]);
        if (version is null || version.Value < 10 || version.Value > 19
            || guid is null || guid.Length != 36 || !Guid.TryParseExact(guid, "D", out _))
        {
            error = "Header 校验失败";
            return false;
        }
        parsed.HeaderGuid = Guid.ParseExact(guid, "D").ToString("D");
        parsed.PageCount = Math.Max(0, MpValues.AsInt(header[5]) ?? 0);

        if (pos >= data.Length)
            return true;
        int extStart = pos;
        Dictionary<string, object?>? extension = null;
        try
        {
            var maybe = MpValues.AsMap(MpReader.Read(data, ref pos, materializeBinary: true));
            int maybeType = maybe is not null && maybe.TryGetValue("type", out var mt)
                ? MpValues.AsInt(mt) ?? -1 : -1;
            if (maybeType == 1)
                extension = maybe;
            else
                pos = extStart;
        }
        catch
        {
            pos = extStart;
        }

        if (extension is null)
            return true;

        if (MpValues.AsList(extension.TryGetValue("devices", out var dv) ? dv : null) is { Count: > 0 } devices
            && MpValues.AsMap(devices[0]) is { } device)
        {
            parsed.Width = Math.Max(1, MpValues.AsInt(device.TryGetValue("width", out var w) ? w : null) ?? 1);
            parsed.Height = Math.Max(1, MpValues.AsInt(device.TryGetValue("height", out var h) ? h : null) ?? 1);
            string? dg = MpValues.AsString(device.TryGetValue("guid", out var dgv) ? dgv : null);
            if (dg is { Length: 36 } && Guid.TryParseExact(dg, "D", out _))
                parsed.DeviceGuid = Guid.ParseExact(dg, "D").ToString("D");
        }
        if (MpValues.AsList(extension.TryGetValue("workspaces", out var wv) ? wv : null) is { Count: > 0 } workspaces
            && MpValues.AsMap(workspaces[0]) is { } workspace)
        {
            string? wg = MpValues.AsString(workspace.TryGetValue("guid", out var wgv) ? wgv : null);
            if (wg is { Length: 36 } && Guid.TryParseExact(wg, "D", out _))
                parsed.WorkspaceGuid = Guid.ParseExact(wg, "D").ToString("D");
        }
        if (MpValues.AsMap(extension.TryGetValue("extra", out var ev) ? ev : null) is { } extra
            && MpValues.AsMap(extra.TryGetValue(SidecarKey, out var sv) ? sv : null) is { } sidecar)
        {
            parsed.HasSidecarMark = string.Equals(
                MpValues.AsString(sidecar.TryGetValue("format", out var f) ? f : null),
                SidecarFormat, StringComparison.Ordinal);
            parsed.PdfHash = MpValues.AsString(sidecar.TryGetValue("pdfHash", out var ph) ? ph : null) ?? "";
            parsed.PdfName = MpValues.AsString(sidecar.TryGetValue("pdfName", out var pn) ? pn : null) ?? "";
            if (MpValues.AsInt(sidecar.TryGetValue("pageCount", out var pc) ? pc : null) is { } pageCount)
                parsed.PageCount = Math.Max(0, pageCount);
            if (MpValues.AsMap(sidecar.TryGetValue("view", out var vv) ? vv : null) is { } view)
                ReadView(view, parsed);
            if (MpValues.AsMap(sidecar.TryGetValue("board", out var bv) ? bv : null) is { } board)
                ReadBoard(board, parsed);
        }
        return true;
    }

    private static void ReadView(Dictionary<string, object?> view, Parsed parsed)
    {
        foreach (var (k, v) in view)
        {
            if (MpValues.AsString(v) is { } s)
                parsed.ViewState[k] = s;
        }
    }

    private static void ReadBoard(Dictionary<string, object?> board, Parsed parsed)
    {
        foreach (var (k, v) in board)
        {
            if (int.TryParse(k, out var slot) && MpValues.AsBinary(v) is { Length: > 0 } bytes)
                parsed.BoardSlots[slot] = bytes;
        }
    }

    internal static bool TryReadViewStateOnly(byte[] data, out Dictionary<string, string> view)
    {
        view = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int pos = 0;
        try
        {
            var parsed = new Parsed();
            if (!ReadLeading(data, ref pos, parsed, out _))
                return false;
            if (parsed.ViewState.Count > 0)
            {
                foreach (var (k, v) in parsed.ViewState)
                    view[k] = v;
                return true;
            }

            // 旧版侧车：状态在文件末尾 Type 1001 块中。
            while (pos < data.Length)
            {
                object? block;
                try { block = MpReader.Read(data, ref pos, materializeBinary: false); }
                catch { break; }
                var map = MpValues.AsMap(block);
                if (map is null)
                    continue;
                int type = MpValues.AsInt(map.TryGetValue("type", out var tv) ? tv : null) ?? -1;
                if (type != LegacyStateBlockType)
                    continue;
                if (MpValues.AsMap(map.TryGetValue("view", out var vv) ? vv : null) is { } stateView)
                {
                    foreach (var (k, v) in stateView)
                    {
                        if (MpValues.AsString(v) is { } text)
                            view[k] = text;
                    }
                }
                break;
            }
            return view.Count > 0;
        }
        catch
        {
            return false;
        }
    }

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
                    break;
                }
                var map = MpValues.AsMap(block);
                if (map is null)
                    continue;
                int type = MpValues.AsInt(map.TryGetValue("type", out var tv) ? tv : null) ?? -1;
                if (type == 2)
                {
                    int index = MpValues.AsInt(map.TryGetValue("pageIndex", out var pi) ? pi : null) ?? -1;
                    string? pageGuid = MpValues.AsString(map.TryGetValue("pageGuid", out var pg) ? pg : null);
                    if (index >= 0 && pageGuid is { Length: 36 } && Guid.TryParseExact(pageGuid, "D", out _))
                        parsed.PageGuids[index] = Guid.ParseExact(pageGuid, "D").ToString("D");
                    if (index >= 0 && TryGetCanvasIsf(map) is { Length: > 0 } isf)
                        parsed.PageIsf[index] = isf;
                    if (string.IsNullOrEmpty(parsed.DeviceGuid))
                    {
                        string? dg = MpValues.AsString(map.TryGetValue("deviceGuid", out var dgv) ? dgv : null);
                        if (dg is { Length: 36 } && Guid.TryParseExact(dg, "D", out _))
                            parsed.DeviceGuid = Guid.ParseExact(dg, "D").ToString("D");
                    }
                    if (string.IsNullOrEmpty(parsed.WorkspaceGuid))
                    {
                        string? wg = MpValues.AsString(map.TryGetValue("workspaceGuid", out var wgv) ? wgv : null);
                        if (wg is { Length: 36 } && Guid.TryParseExact(wg, "D", out _))
                            parsed.WorkspaceGuid = Guid.ParseExact(wg, "D").ToString("D");
                    }
                }
                else if (type == LegacyPageBlockType)
                {
                    int index = MpValues.AsInt(map.TryGetValue("pageIndex", out var pi) ? pi : null) ?? -1;
                    var bytes = MpValues.AsBinary(map.TryGetValue("data", out var bd) ? bd : null);
                    if (index >= 0 && bytes is { Length: > 0 })
                        parsed.PageIsf[index] = bytes;
                }
                else if (type == LegacyStateBlockType)
                {
                    if (MpValues.AsMap(map.TryGetValue("view", out var vv) ? vv : null) is { } view)
                        ReadView(view, parsed);
                    if (MpValues.AsMap(map.TryGetValue("board", out var bv) ? bv : null) is { } board)
                        ReadBoard(board, parsed);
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
