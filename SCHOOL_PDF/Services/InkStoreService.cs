using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Ink;
using SchoolPdf.Services.Ink;
using SchoolPdf.Models;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Services;

/// <summary>单个文档的墨迹侧车持久化：与文档同名同目录的 <c>文档名.uink</c>（如 讲义.pdf → 讲义.pdf.uink）。
/// 文件本身是标准 UInk（外部软件能读到墨迹），另带两块私有块保存本程序的精确墨迹与视图状态，见 UInkSidecarCodec。
///
/// 为什么不再是 SQLite：用户要求侧车统一成 .uink 单文件，能跟着 PDF 一起拷走、也能被 SCHOOL_TOOLS 其他应用打开。
/// 写入策略：UI 线程编码（StrokeCollection 有线程亲和）→ 只重编码变化的那几页 → 后台合并落盘。
/// 单文件只能整份重写，所以做了合并与节流：改动后至少静置 700ms 才写，最长不超过 4s 必写一次；
/// 关闭/切换文档走 Flush 强制写。目录不可写（只读共享盘）自动回退到数据目录 Ink\。
///
/// 线程模型：Save* 必须在 UI 线程调用；Load* 由打开流程在后台线程调用（只碰 byte[]）；
/// Flush 在 UI 线程调用，等待后台写队列排空。</summary>
public sealed class InkStoreService : IDisposable
{
    private static readonly string InkDir = Path.Combine(AppDataPaths.DataDirectory, "Ink");

    /// <summary>数据目录下的墨迹根目录（回退侧车与旧库都在这；自检也用它造数据）。</summary>
    internal static string DataInkDirectory => InkDir;
    private const string SidecarSuffix = ".uink";
    private const string LegacySuffix = ".db";
    private const int WriteIdleMs = 700;      // 静置多久后落盘
    private const int WriteMaxDelayMs = 4000; // 一直在写也至少这么久落一次盘

    private string _path;
    private readonly string _documentPath;
    private readonly object _sync = new();

    // 内存态：页 → 编码后的 UInk 页段（Canvas + 标准 Ink + 私有 ISF 块）
    private readonly Dictionary<int, byte[]> _pageSegments = new();
    // 只有 ISF、没有标准 Ink 的页（迁移来的旧数据）：写文件时补一个 canvas-only 页段
    private readonly Dictionary<int, byte[]> _pageIsfOnly = new();
    private readonly Dictionary<int, byte[]> _slots = new();
    private readonly Dictionary<int, List<UInkShape>> _pageShapes = new();
    private readonly Dictionary<int, byte[]> _slotShapes = new();
    private readonly Dictionary<string, string> _view = new(StringComparer.OrdinalIgnoreCase);

    private string _headerGuid = Guid.NewGuid().ToString();
    private string _deviceGuid = Guid.NewGuid().ToString();
    private string _workspaceGuid = Guid.NewGuid().ToString();
    private readonly Dictionary<int, string> _pageGuids = new();
    private string _pdfHash = "";
    private string _pdfName = "";
    private int _pageCount;
    private int _width = 1;
    private int _height = 1;

    private bool _dirty;
    private DateTime _lastChangeUtc = DateTime.UtcNow;
    private DateTime _lastWriteUtc = DateTime.UtcNow;
    private readonly CancellationTokenSource _cts = new();
    private Task? _writer;
    private volatile bool _closed;
    private bool _disposed;

    private InkStoreService(string path, string documentPath) => (_path, _documentPath) = (path, documentPath);

    // ══════════════════════════ 打开 / 迁移 ══════════════════════════

    /// <summary>按文档路径定位（或新建）其 .uink 侧车。必须在非 UI 线程调用（要算文件哈希、读整份侧车）。
    /// 匹配顺序：文档同目录同名 → 数据目录回退位置 → 旧版 .db（迁移）→ 新建。失败返回 null（降级为不持久化）。</summary>
    public static InkStoreService? TryOpen(string pdfPath)
    {
        try
        {
            Directory.CreateDirectory(InkDir);

            var stopwatch = Stopwatch.StartNew();
            string hash = ComputePdfHash(pdfPath);
            stopwatch.Stop();

            string sidecar = SidecarPathFor(pdfPath);
            string fallback = Path.Combine(InkDir, MakeStem(pdfPath, hash) + SidecarSuffix);
            string? legacy = null;

            string target;
            if (File.Exists(sidecar))
            {
                target = sidecar;   // 有侧车就先用侧车（哪怕同目录不可写，读得到就不影响打开）
                ConsoleLog.Write("侧车", $"命中侧车: {Path.GetFileName(sidecar)}");
            }
            else if (File.Exists(fallback))
            {
                target = fallback;
                ConsoleLog.Write("侧车", $"命中数据目录侧车: {Path.GetFileName(fallback)}");
            }
            else
            {
                legacy = FindLegacyDb(hash);
                // 文档被改名/复制过：同目录或数据目录里可能有内容哈希相同、名字对不上的侧车，认回来
                string? renamed = FindSidecarByHash(Path.GetDirectoryName(sidecar) ?? ".", hash, sidecar)
                                  ?? FindSidecarByHash(InkDir, hash, fallback);
                if (renamed is not null && CanWriteTo(sidecar))
                {
                    try
                    {
                        File.Move(renamed, sidecar, overwrite: false);
                        ConsoleLog.Write("侧车", $"文档已改名，侧车随之改名: {Path.GetFileName(renamed)} → {Path.GetFileName(sidecar)}");
                        renamed = sidecar;
                    }
                    catch (Exception ex)
                    {
                        App.Log("InkStore.RenameSidecar", ex);
                    }
                }
                target = renamed ?? (CanWriteTo(sidecar) ? sidecar : fallback);
                ConsoleLog.Write("侧车", renamed is not null
                    ? $"按内容哈希找回侧车: {Path.GetFileName(target)}"
                    : legacy is null
                        ? $"无侧车，新建: {Path.GetFileName(target)} ({stopwatch.ElapsedMilliseconds}ms 哈希)"
                        : $"发现旧版墨迹库，迁移到: {Path.GetFileName(target)}");
            }

            var store = new InkStoreService(target, pdfPath);
            store._pdfHash = hash;
            store._pdfName = Path.GetFileName(pdfPath);

            if (!store.LoadFile())
            {
                // 文件损坏：改名留底，按空侧车继续（不阻塞打开）
                store.MoveCorruptAside();
            }
            else if (!store._hasSidecarMark && store._loadedFromExisting)
            {
                // 同名 .uink 不是本程序的侧车（可能是用户自己另存的墨迹）：不能覆盖，改用数据目录
                ConsoleLog.Write("侧车", "同名 .uink 不是侧车文件，改用数据目录位置");
                store._path = fallback;
                store._pageSegments.Clear();
                store._pageIsfOnly.Clear();
                store._slots.Clear();
                store._pageShapes.Clear();
                store._slotShapes.Clear();
                store._view.Clear();
                store._pageGuids.Clear();
                store._headerGuid = Guid.NewGuid().ToString();
                store._deviceGuid = Guid.NewGuid().ToString();
                store._workspaceGuid = Guid.NewGuid().ToString();
                store._hasSidecarMark = false;
                store._loadedFromExisting = false;
            }

            if (legacy is not null && store.ImportLegacy(legacy))
            {
                store.WriteNow(force: true);
                RenameLegacyMigrated(legacy);
            }

            store.StartWriter();
            return store;
        }
        catch (Exception ex)
        {
            ConsoleLog.Write("侧车", $"打开异常: {ex.Message}");
            App.Log("InkStore.TryOpen", ex);
            return null;
        }
    }

    private bool _hasSidecarMark;
    private bool _loadedFromExisting;

    private bool LoadFile()
    {
        if (!File.Exists(_path))
            return true;
        _loadedFromExisting = true;
        try
        {
            byte[] data = File.ReadAllBytes(_path);
            if (data.Length == 0)
                return true;
            if (!UInkSidecarCodec.TryParse(data, out var parsed, out string error))
            {
                ConsoleLog.Write("侧车", $"解析失败: {error}");
                return false;
            }
            _hasSidecarMark = parsed.HasSidecarMark;
            if (!string.IsNullOrWhiteSpace(parsed.HeaderGuid))
                _headerGuid = parsed.HeaderGuid;
            if (!string.IsNullOrWhiteSpace(parsed.DeviceGuid))
                _deviceGuid = parsed.DeviceGuid;
            if (!string.IsNullOrWhiteSpace(parsed.WorkspaceGuid))
                _workspaceGuid = parsed.WorkspaceGuid;
            foreach (var (page, guid) in parsed.PageGuids)
                _pageGuids[page] = guid;
            _pageCount = parsed.PageCount;
            _width = parsed.Width;
            _height = parsed.Height;
            if (!string.IsNullOrEmpty(parsed.PdfHash))
                _pdfHash = parsed.PdfHash;
            if (!string.IsNullOrEmpty(parsed.PdfName))
                _pdfName = parsed.PdfName;
            foreach (var (page, isf) in parsed.PageIsf)
                _pageIsfOnly[page] = isf;
            foreach (var (page, shapes) in parsed.PageShapes)
                _pageShapes[page] = shapes.Select(x => x.Clone()).ToList();
            foreach (var (slot, isf) in parsed.BoardSlots)
                _slots[slot] = isf;
            foreach (var (slot, shapes) in parsed.BoardShapes)
                _slotShapes[slot] = shapes;
            foreach (var (k, v) in parsed.ViewState)
                _view[k] = v;
            ConsoleLog.Write("侧车",
                $"已载入 {Path.GetFileName(_path)}：墨迹页={_pageIsfOnly.Count}, 图形页={_pageShapes.Count}, 槽位={_slots.Count}, 视图键={_view.Count}");
            return true;
        }
        catch (Exception ex)
        {
            ConsoleLog.Write("侧车", $"读取失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>旧版 .db 导入内存（只取 ISF，标准 Ink 块等下次编辑该页时补上）。</summary>
    private bool ImportLegacy(string dbPath)
    {
        var snapshot = LegacyInkDb.TryRead(dbPath);
        if (snapshot is null)
            return false;
        foreach (var (page, isf) in snapshot.Pages)
            _pageIsfOnly[page] = isf;
        foreach (var (slot, isf) in snapshot.Slots)
            _slots[slot] = isf;
        foreach (var (k, v) in snapshot.View)
            _view[k] = v;
        _loadedFromExisting = true;
        ConsoleLog.Write("侧车",
            $"旧库迁移：墨迹页={snapshot.Pages.Count}, 槽位={snapshot.Slots.Count}, 视图键={snapshot.View.Count}");
        return true;
    }

    private void MoveCorruptAside()
    {
        try
        {
            if (!File.Exists(_path))
                return;
            string bad = _path + ".bad";
            File.Move(_path, bad, overwrite: true);
            ConsoleLog.Write("侧车", $"损坏文件已改名: {Path.GetFileName(bad)}");
        }
        catch (Exception ex)
        {
            App.Log("InkStore.MoveCorruptAside", ex);
        }
    }

    private static void RenameLegacyMigrated(string dbPath)
    {
        try
        {
            if (File.Exists(dbPath))
                File.Move(dbPath, dbPath + ".migrated", overwrite: true);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                string side = dbPath + suffix;
                if (File.Exists(side))
                    File.Delete(side);
            }
        }
        catch (Exception ex)
        {
            App.Log("InkStore.RenameLegacyMigrated", ex);
        }
    }

    // ══════════════════════════ 读取 ══════════════════════════

    /// <summary>读出全部 PDF 页墨迹（key=页码 0-based，value=ISF 字节）。
    /// 页被重新编码后会从 _pageIsfOnly 移走（省一半内存），这里再从页段里按需取一次。</summary>
    public Dictionary<int, byte[]> LoadPages()
    {
        lock (_sync)
        {
            var result = new Dictionary<int, byte[]>(_pageIsfOnly);
            foreach (var (page, segment) in _pageSegments)
            {
                if (result.ContainsKey(page))
                    continue;
                if (TryExtractIsf(segment) is { } isf)
                    result[page] = isf;
            }
            return result;
        }
    }

    /// <summary>读出全部 PDF 页的 UInk 标准图形（key=页码 0-based）。图形与笔迹一起随侧车原子落盘。</summary>
    public Dictionary<int, List<UInkShape>> LoadPageShapes()
    {
        lock (_sync)
        {
            var result = new Dictionary<int, List<UInkShape>>();
            foreach (var (page, shapes) in _pageShapes)
                result[page] = shapes.Select(x => x.Clone()).ToList();
            return result;
        }
    }

    /// <summary>从编码好的页段里取出私有 ISF 块（只在需要回读时走，正常不调用）。</summary>
    private static byte[]? TryExtractIsf(byte[] segment) => UInkSidecarCodec.TryExtractIsf(segment);

    /// <summary>只读取同目录侧车里的显示位置键（页码/缩放/偏移/旋转），用于打开首屏前确定上次关闭页。
    /// 不计算 PDF 哈希、不解析墨迹，找不到/损坏时返回 null。</summary>
    public static Dictionary<string, string>? TryReadQuickViewState(string pdfPath)
    {
        try
        {
            string sidecar = SidecarPathFor(pdfPath);
            if (!File.Exists(sidecar))
                return null;
            byte[] data = File.ReadAllBytes(sidecar);
            if (!UInkSidecarCodec.TryReadViewStateOnly(data, out var all) || all.Count == 0)
                return null;
            var view = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in all)
            {
                if (k.Equals("pdf_page", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("pdf_zoom", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("pdf_offset", StringComparison.OrdinalIgnoreCase)
                    || k.StartsWith("pdf_rot_", StringComparison.OrdinalIgnoreCase))
                    view[k] = v;
            }
            return view.Count > 0 ? view : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读出全部画板槽位墨迹（key=槽位 1..99）。</summary>
    public Dictionary<int, byte[]> LoadBoardSlots()
    {
        lock (_sync)
            return new Dictionary<int, byte[]>(_slots);
    }

    /// <summary>读出全部画板槽位的 UInk 标准图形（key=槽位 1..99）。</summary>
    public Dictionary<int, List<UInkShape>> LoadBoardSlotShapes()
    {
        lock (_sync)
        {
            var result = new Dictionary<int, List<UInkShape>>();
            foreach (var (slot, bytes) in _slotShapes)
            {
                var shapes = UInkSerializer.ParseShapeBlocks(bytes);
                if (shapes.Count > 0)
                    result[slot] = shapes;
            }
            return result;
        }
    }

    /// <summary>读出视图状态键值（pdf_zoom/pdf_offset/pdf_page/board_current/board_total 等）。</summary>
    public Dictionary<string, string> LoadViewState()
    {
        lock (_sync)
            return new Dictionary<string, string>(_view, StringComparer.OrdinalIgnoreCase);
    }

    // ══════════════════════════ 写入 ══════════════════════════

    /// <summary>写一页 PDF 墨迹（UI 线程：同步编码本页，落盘交给后台合并）。</summary>
    public void SavePage(int page, StrokeCollection strokes, IReadOnlyList<UInkShape>? shapes = null)
    {
        if (_closed || strokes is null)
            return;
        if (!_pageGuids.TryGetValue(page, out var pageGuid) || string.IsNullOrWhiteSpace(pageGuid))
        {
            pageGuid = Guid.NewGuid().ToString("D");
            _pageGuids[page] = pageGuid;
        }
        var segment = UInkSidecarCodec.EncodePage(page, strokes, shapes, _deviceGuid, _workspaceGuid, pageGuid,
            includeStandardInk: true, out byte[] isf);
        lock (_sync)
        {
            _pageSegments[page] = segment;
            _pageIsfOnly.Remove(page);   // 段里已含 ISF，重复留一份等于双倍内存
            _pageShapes[page] = shapes is null ? new List<UInkShape>() : shapes.Select(x => x.Clone()).ToList();
            MarkDirtyLocked();
        }
    }

    /// <summary>写一个画板槽位墨迹（1..99）。</summary>
    public void SaveBoardSlot(int slot, StrokeCollection strokes, IReadOnlyList<UInkShape>? shapes = null)
    {
        if (_closed || strokes is null)
            return;
        var bytes = Serialize(strokes);
        byte[]? shapeBytes = shapes is { Count: > 0 } ? UInkSerializer.SerializeShapeBlocks(shapes) : null;
        lock (_sync)
        {
            _slots[slot] = bytes;
            if (shapeBytes is { Length: > 0 })
                _slotShapes[slot] = shapeBytes;
            else
                _slotShapes.Remove(slot);
            MarkDirtyLocked();
        }
    }

    /// <summary>写显示位置键值（整表替换）。</summary>
    public void SaveViewState(IReadOnlyDictionary<string, string> values)
    {
        if (_closed || values is null)
            return;
        lock (_sync)
        {
            _view.Clear();
            foreach (var (k, v) in values)
                _view[k] = v;
            MarkDirtyLocked();
        }
    }

    /// <summary>删除槽位号 &gt; total 的槽位（防删页后残留陈旧槽位）。</summary>
    public void TrimBoardSlots(int total)
    {
        if (_closed)
            return;
        lock (_sync)
        {
            var stale = _slots.Keys.Where(k => k > total).Concat(_slotShapes.Keys.Where(k => k > total)).Distinct().ToArray();
            if (stale.Length == 0)
                return;
            foreach (var key in stale)
            {
                _slots.Remove(key);
                _slotShapes.Remove(key);
            }
            MarkDirtyLocked();
        }
    }

    /// <summary>清空全部画板槽位（黑板「删除全部页」）。</summary>
    public void ClearBoardSlots()
    {
        if (_closed || (_slots.Count == 0 && _slotShapes.Count == 0))
            return;
        lock (_sync)
        {
            _slots.Clear();
            _slotShapes.Clear();
            MarkDirtyLocked();
        }
    }

    /// <summary>画板中间加页：槽位 &gt;= from 整体 +delta。</summary>
    public void ShiftBoardSlots(int from, int delta)
    {
        if (_closed || delta == 0)
            return;
        lock (_sync)
        {
            var moved = new List<(int Slot, byte[] Data)>();
            foreach (var key in _slots.Keys.OrderByDescending(k => k).ToArray())
            {
                if (key < from)
                    continue;
                moved.Add((key + delta, _slots[key]));
                _slots.Remove(key);
            }
            foreach (var (slot, data) in moved)
                _slots[slot] = data;
            var movedShapes = new List<(int Slot, byte[] Data)>();
            foreach (var key in _slotShapes.Keys.OrderByDescending(k => k).ToArray())
            {
                if (key < from)
                    continue;
                movedShapes.Add((key + delta, _slotShapes[key]));
                _slotShapes.Remove(key);
            }
            foreach (var (slot, data) in movedShapes)
                _slotShapes[slot] = data;
            if (moved.Count > 0 || movedShapes.Count > 0)
                MarkDirtyLocked();
        }
    }

    /// <summary>画板删页：删除 removed，并把 &gt;= shiftFrom 的槽位整体 -1。</summary>
    public void DeleteBoardSlot(int removed, int shiftFrom)
    {
        if (_closed)
            return;
        lock (_sync)
        {
            _slots.Remove(removed);
            _slotShapes.Remove(removed);
            var moved = new List<(int Slot, byte[] Data)>();
            foreach (var key in _slots.Keys.OrderBy(k => k).ToArray())
            {
                if (key < shiftFrom)
                    continue;
                moved.Add((key - 1, _slots[key]));
                _slots.Remove(key);
            }
            foreach (var (slot, data) in moved)
                _slots[slot] = data;
            var movedShapes = new List<(int Slot, byte[] Data)>();
            foreach (var key in _slotShapes.Keys.OrderBy(k => k).ToArray())
            {
                if (key < shiftFrom)
                    continue;
                movedShapes.Add((key - 1, _slotShapes[key]));
                _slotShapes.Remove(key);
            }
            foreach (var (slot, data) in movedShapes)
                _slotShapes[slot] = data;
            MarkDirtyLocked();
        }
    }

    /// <summary>清掉侧车里全部 PDF 页墨迹（保留画板槽位与视图状态）：烘焙保存到 PDF 后调用，
    /// 避免重开时把已写入 PDF 的旧矢量笔画又恢复一遍（双层叠墨 → 黑边/颜色发暗，且拖慢打开）。</summary>
    public void ClearAllPageInk()
    {
        if (_closed)
            return;
        lock (_sync)
        {
            if (_pageSegments.Count == 0 && _pageIsfOnly.Count == 0 && _pageShapes.Count == 0)
                return;
            _pageSegments.Clear();
            _pageIsfOnly.Clear();
            _pageShapes.Clear();
            MarkDirtyLocked();
        }
    }

    /// <summary>抛弃一个尚未交给任何文档的库（打开流程竞态/失败时用）：停后台写入但不落盘、不覆盖磁盘上的现有侧车。</summary>
    public void Discard()
    {
        if (_closed)
            return;
        _closed = true;
        try { _cts.Cancel(); } catch { /* 已释放/已取消：忽略 */ }
    }

    /// <summary>文档信息（页数/最大页尺寸）由打开流程回填：UInk 头里的画布尺寸与页数靠它。</summary>
    public void SetDocumentInfo(int pageCount, double maxWidth, double maxHeight)
    {
        lock (_sync)
        {
            int width = (int)Math.Max(1, Math.Round(maxWidth));
            int height = (int)Math.Max(1, Math.Round(maxHeight));
            bool changed = pageCount != _pageCount || width != _width || height != _height;
            _pageCount = Math.Max(0, pageCount);
            _width = width;
            _height = height;
            if (changed)
                MarkDirtyLocked();
        }
    }

    private void MarkDirtyLocked()
    {
        _dirty = true;
        _lastChangeUtc = DateTime.UtcNow;
    }

    // ══════════════════════════ 后台落盘 ══════════════════════════

    private void StartWriter()
    {
        if (_writer is not null)
            return;
        _writer = Task.Run(WriterLoopAsync);
    }

    private async Task WriterLoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(200, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            bool due;
            lock (_sync)
            {
                if (!_dirty)
                    continue;
                var now = DateTime.UtcNow;
                due = (now - _lastChangeUtc).TotalMilliseconds >= WriteIdleMs
                      || (now - _lastWriteUtc).TotalMilliseconds >= WriteMaxDelayMs;
            }
            if (due)
                WriteNow(force: false);
        }
    }

    /// <summary>把当前内存态整份写成 .uink（临时文件 + 原子替换）。失败保持脏标记，下次再试。</summary>
    private bool WriteNow(bool force)
    {
        byte[] payload;
        lock (_sync)
        {
            if (!_dirty && !force)
                return true;
            _dirty = false;
            try
            {
                payload = BuildPayloadLocked();
            }
            catch (Exception ex)
            {
                _dirty = true;
                App.Log("InkStore.BuildPayload", ex);
                return false;
            }
        }

        try
        {
            AtomicFileWriter.WriteAllBytes(_path, payload, bytes =>
            {
                if (!UInkSidecarCodec.TryParse(bytes, out var check, out string parseError))
                    throw new InvalidDataException("侧车校验失败：" + parseError);
                if (!check.HasSidecarMark)
                    throw new InvalidDataException("侧车校验失败：缺少 schoolSidecar 标记。");
            });
            lock (_sync)
                _lastWriteUtc = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex)
        {
            lock (_sync)
                _dirty = true;
            App.Log("InkStore.WriteNow", ex);
            ConsoleLog.Write("侧车", $"写盘失败: {ex.Message}");
            return false;
        }
    }

    private byte[] BuildPayloadLocked()
    {
        var pages = new SortedDictionary<int, byte[]>();
        foreach (var (page, isf) in _pageIsfOnly)
        {
            if (_pageSegments.TryGetValue(page, out var existing))
            {
                pages[page] = existing;
            }
            else
            {
                if (!_pageGuids.TryGetValue(page, out var pageGuid) || string.IsNullOrWhiteSpace(pageGuid))
                {
                    pageGuid = Guid.NewGuid().ToString("D");
                    _pageGuids[page] = pageGuid;
                }
                pages[page] = UInkSidecarCodec.EncodeIsfOnlyPage(page, isf, _deviceGuid, _workspaceGuid, pageGuid);
            }
        }
        foreach (var (page, segment) in _pageSegments)
            pages[page] = segment;

        int pageCount = Math.Max(_pageCount, pages.Count == 0 ? 0 : pages.Keys.Max() + 1);

        byte[] header = UInkSidecarCodec.BuildHeader(_headerGuid, _deviceGuid, _workspaceGuid, _pdfName,
            _pdfHash, _pdfName, pageCount, _width, _height, _view, _slots, _slotShapes);

        int total = header.Length;
        foreach (var segment in pages.Values)
            total += segment.Length;

        var buffer = new byte[total];
        int offset = 0;
        Buffer.BlockCopy(header, 0, buffer, offset, header.Length);
        offset += header.Length;
        foreach (var segment in pages.Values)
        {
            Buffer.BlockCopy(segment, 0, buffer, offset, segment.Length);
            offset += segment.Length;
        }
        return buffer;
    }

    // ══════════════════════════ 清理 / 生命周期 ══════════════════════════

    /// <summary>启动时删除保留期外的墨迹数据（只扫数据目录：PDF 旁边的侧车属于用户文件，不自动删）。</summary>
    public static void CleanExpired(int days)
    {
        if (days < 1)
            return;
        try
        {
            if (!Directory.Exists(InkDir))
            {
                ConsoleLog.Write("自动删除墨迹数据", "跳过: 墨迹目录不存在");
                return;
            }
            var stopwatch = Stopwatch.StartNew();
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(days);
            int scanned = 0, deleted = 0;
            foreach (var file in Directory.GetFiles(InkDir).Where(f =>
                         f.EndsWith(SidecarSuffix, StringComparison.OrdinalIgnoreCase)
                         || f.EndsWith(LegacySuffix, StringComparison.OrdinalIgnoreCase)))
            {
                scanned++;
                if (File.GetLastWriteTimeUtc(file) >= cutoff)
                    continue;
                try
                {
                    File.Delete(file);
                    if (file.EndsWith(LegacySuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var suffix in new[] { "-wal", "-shm" })
                        {
                            string side = file + suffix;
                            if (File.Exists(side))
                                File.Delete(side);
                        }
                    }
                    deleted++;
                    ConsoleLog.Write("自动删除墨迹数据", $"删除: {Path.GetFileName(file)}");
                }
                catch { /* 单文件被占用/无权限：跳过 */ }
            }
            stopwatch.Stop();
            ConsoleLog.Write("自动删除墨迹数据",
                $"清理完成: 保留={days}天, 扫描={scanned}, 删除={deleted}, 耗时={stopwatch.ElapsedMilliseconds}ms");
        }
        catch (Exception ex)
        {
            ConsoleLog.Write("自动删除墨迹数据", $"清理异常: {ex}");
            App.Log("InkStore.CleanExpired", ex);
        }
    }

    /// <summary>停止后台写入并把最后一版落盘。之后拒收新写入。可重复调用。</summary>
    public void Flush()
    {
        if (_closed)
            return;
        _closed = true;
        try
        {
            _cts.Cancel();
            try { _writer?.Wait(1500); } catch { /* 超时也继续强制写一次 */ }
        }
        catch (Exception ex)
        {
            App.Log("InkStore.FlushWait", ex);
        }
        WriteNow(force: true);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Flush();
        _cts.Dispose();
    }

    // ══════════════════════════ 路径 / 哈希 ══════════════════════════

    /// <summary>侧车路径：与文档同目录、同名 + .uink（讲义.pdf → 讲义.pdf.uink）。
    /// 加完整文件名是为了不和"另存为 UInk"导出的 .uink 撞名——侧车永远不会覆盖用户的导出文件。</summary>
    public static string SidecarPathFor(string documentPath)
    {
        string full;
        try { full = Path.GetFullPath(documentPath); }
        catch { full = documentPath; }
        string dir = Path.GetDirectoryName(full) ?? ".";
        string name = Path.GetFileName(full);
        if (string.IsNullOrWhiteSpace(name))
            name = "document";
        return Path.Combine(dir, name + SidecarSuffix);
    }

    /// <summary>目录是否可写（探针文件：能建能删才算）。PDF 放在只读共享盘时用来决定回退。</summary>
    private static bool CanWriteTo(string path)
    {
        try
        {
            string dir = Path.GetDirectoryName(path) ?? ".";
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".stp-write-test-" + Guid.NewGuid().ToString("N")[..8]);
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>数据目录回退文件名：{安全名}.{hash}.uink。</summary>
    private static string MakeStem(string pdfPath, string hash)
    {
        var name = Path.GetFileNameWithoutExtension(pdfPath);
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        if (name.Length > 100)
            name = name[..100].TrimEnd('.', ' ');
        if (name.Length == 0)
            name = "document";
        return name + "." + hash;
    }

    /// <summary>在目录里找内容哈希匹配的侧车（文档改名/复制后仍能认回墨迹）。
    /// 只读文件头几十 KB，不解析整份文件；同目录通常只有一两个侧车。</summary>
    private static string? FindSidecarByHash(string directory, string hash, string exclude)
    {
        try
        {
            if (!Directory.Exists(directory))
                return null;
            foreach (var file in Directory.GetFiles(directory, "*" + SidecarSuffix))
            {
                if (string.Equals(file, exclude, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    int length = (int)Math.Min(fs.Length, 64 * 1024);
                    var head = new byte[length];
                    int read = 0;
                    while (read < length)
                    {
                        int n = fs.Read(head, read, length - read);
                        if (n <= 0)
                            break;
                        read += n;
                    }
                    if (UInkSidecarCodec.TryReadMeta(head, out var meta, out _)
                        && meta.HasSidecarMark
                        && string.Equals(meta.PdfHash, hash, StringComparison.OrdinalIgnoreCase))
                        return file;
                }
                catch
                {
                    // 单个文件读不了就跳过
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("InkStore.FindSidecarByHash", ex);
        }
        return null;
    }

    /// <summary>在数据目录里找旧版 .db（按文件名末段 = 内容哈希）。</summary>
    private static string? FindLegacyDb(string hash)
    {
        try
        {
            foreach (var file in Directory.GetFiles(InkDir, "*" + LegacySuffix))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                int dot = name.LastIndexOf('.');
                if (dot >= 0 && string.Equals(name[(dot + 1)..], hash, StringComparison.OrdinalIgnoreCase))
                    return file;
            }
        }
        catch (Exception ex)
        {
            App.Log("InkStore.FindLegacyDb", ex);
        }
        return null;
    }

    // 文件指纹缓存：同一路径 + 大小 + 修改时间没变就不再整文件重算 XXH3。
    private static readonly object HashCacheLock = new();
    private static Dictionary<string, (long Size, long Ticks, string Hash)>? _hashCache;
    private static readonly string HashCachePath = Path.Combine(AppDataPaths.DataDirectory, "Ink", "hash-cache.json");

    /// <summary>PDF 文件内容的 XXH3-64 校验码（小写 hex，16 字符）。必须在非 UI 线程调用（大文件流式读）。</summary>
    public static string ComputePdfHash(string path)
    {
        long size = -1;
        long ticks = -1;
        try
        {
            var info = new FileInfo(path);
            size = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch { /* 取不到文件信息就老老实实算 */ }

        if (size >= 0)
        {
            lock (HashCacheLock)
            {
                if (_hashCache is null)
                    _hashCache = LoadHashCache();
                if (_hashCache.TryGetValue(path, out var cached)
                    && cached.Size == size && cached.Ticks == ticks)
                    return cached.Hash;
            }
        }

        string hash = ComputePdfHashCore(path);
        if (size >= 0)
        {
            lock (HashCacheLock)
            {
                _hashCache ??= new Dictionary<string, (long Size, long Ticks, string Hash)>(StringComparer.OrdinalIgnoreCase);
                _hashCache[path] = (size, ticks, hash);
                SaveHashCache(_hashCache);
            }
        }
        return hash;
    }

    private static string ComputePdfHashCore(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        var algo = new XxHash3();
        var buffer = new byte[1 << 16];
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
            algo.Append(buffer.AsSpan(0, read));
        return algo.GetCurrentHashAsUInt64().ToString("x16");
    }

    private static Dictionary<string, (long Size, long Ticks, string Hash)> LoadHashCache()
    {
        try
        {
            if (File.Exists(HashCachePath))
            {
                var json = File.ReadAllText(HashCachePath);
                var list = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(json);
                if (list is { Count: > 0 })
                {
                    var map = new Dictionary<string, (long, long, string)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (key, value) in list)
                    {
                        if (value.Length == 3
                            && long.TryParse(value[0], out var size)
                            && long.TryParse(value[1], out var ticks))
                            map[key] = (size, ticks, value[2]);
                    }
                    return map;
                }
            }
        }
        catch { /* 缓存文件坏了就重建 */ }
        return new Dictionary<string, (long, long, string)>(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveHashCache(Dictionary<string, (long Size, long Ticks, string Hash)> map)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HashCachePath)!);
            var list = new Dictionary<string, string[]>(map.Count);
            foreach (var (key, value) in map)
                list[key] = new[] { value.Size.ToString(), value.Ticks.ToString(), value.Hash };
            File.WriteAllText(HashCachePath, System.Text.Json.JsonSerializer.Serialize(list));
        }
        catch { /* 缓存写不进去不影响打开 */ }
    }

    // ══════════════════════════ ISF 序列化 ══════════════════════════

    /// <summary>StrokeCollection → ISF 字节。<b>必须在 UI 线程调用</b>（Stroke 为 DependencyObject）。</summary>
    public static byte[] Serialize(StrokeCollection strokes)
    {
        using var ms = new MemoryStream();
        strokes.Save(ms);
        return ms.ToArray();
    }

    /// <summary>ISF 字节 → StrokeCollection。<b>必须在 UI 线程调用</b>。</summary>
    public static StrokeCollection Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        return new StrokeCollection(ms);
    }
}