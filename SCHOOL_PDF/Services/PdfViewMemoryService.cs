using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using SchoolPdf.Services;

namespace SchoolPdf.Services;

/// <summary>最近关闭文档的显示位置轻量缓存（AppData\LastPdfViews.json）。
/// 打开 PDF 时无需先计算大文件哈希/解析侧车即可立即定位上次关闭页，实现“先加载上次关闭所在页”。
/// 侧车里的 view_state 仍是跨设备/拷贝后的真源；本缓存只记录本机最近一次关闭位置（每份文档一条，最多 60 条）。</summary>
public static class PdfViewMemoryService
{
    private sealed class Entry
    {
        public int Page { get; set; } = 1;
        public double Zoom { get; set; } = 1.0;
        public double Offset { get; set; }
        public long UpdatedTicks { get; set; }
    }

    private static readonly string FilePath = Path.Combine(AppDataPaths.DataDirectory, "LastPdfViews.json");
    private static readonly object Sync = new();
    private static Dictionary<string, Entry>? _map;
    private const int MaxEntries = 60;

    private static string KeyFor(string pdfPath)
    {
        try { return Path.GetFullPath(pdfPath).Trim(); }
        catch { return pdfPath.Trim(); }
    }

    private static Dictionary<string, Entry> LoadMap()
    {
        if (_map != null)
            return _map;
        try
        {
            if (File.Exists(FilePath))
            {
                _map = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(FilePath))
                       ?? new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            }
            else _map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            _map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        }
        if (!(_map.Comparer is StringComparer sc && sc.Equals(StringComparer.OrdinalIgnoreCase)))
            _map = new Dictionary<string, Entry>(_map, StringComparer.OrdinalIgnoreCase);
        return _map;
    }

    /// <summary>记住某文档关闭时的显示位置（页码/缩放/滚动偏移）。</summary>
    public static void Remember(string pdfPath, int page, double zoom, double offset)
    {
        if (string.IsNullOrWhiteSpace(pdfPath) || page < 1)
            return;
        lock (Sync)
        {
            try
            {
                var map = LoadMap();
                map[KeyFor(pdfPath)] = new Entry
                {
                    Page = page,
                    Zoom = double.IsFinite(zoom) ? zoom : 1.0,
                    Offset = double.IsFinite(offset) ? Math.Max(0, offset) : 0,
                    UpdatedTicks = DateTime.UtcNow.Ticks,
                };
                if (map.Count > MaxEntries)
                {
                    foreach (var key in map.OrderByDescending(kv => kv.Value.UpdatedTicks)
                                 .Skip(MaxEntries).Select(kv => kv.Key).ToList())
                        map.Remove(key);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath) ?? ".");
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, FilePath, overwrite: true);
            }
            catch
            {
                // 轻量缓存失败不影响主流程（侧车仍保存位置）
            }
        }
    }

    /// <summary>读取上次关闭位置，转换为与 view_state 同名的键表（无缓存返回空表）。</summary>
    public static Dictionary<string, string> TryLoadViewState(string pdfPath)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(pdfPath))
            return result;
        lock (Sync)
        {
            try
            {
                var map = LoadMap();
                if (!map.TryGetValue(KeyFor(pdfPath), out var entry) || entry == null || entry.Page < 1)
                    return result;
                result["pdf_page"] = entry.Page.ToString(CultureInfo.InvariantCulture);
                result["pdf_zoom"] = entry.Zoom.ToString("R", CultureInfo.InvariantCulture);
                result["pdf_offset"] = entry.Offset.ToString("R", CultureInfo.InvariantCulture);
            }
            catch { }
        }
        return result;
    }
}
