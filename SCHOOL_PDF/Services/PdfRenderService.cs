using System.IO;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SchoolPdf.Models;

namespace SchoolPdf.Services;

/// <summary>页面渲染尺寸。</summary>
public readonly record struct PageSize(int Width, int Height);

/// <summary>页面渲染类型：清晰页（不入缓存）/ base 页（进 LRU）/ 远景草稿页。</summary>
public enum PageRenderKind
{
    Hi,
    Base,
    Draft,
}

public sealed record PdfInkOverlay(int PageIndex, int Width, int Height, byte[] Pixels);

/// <summary>缩略图墨迹快照（请求入队时在 UI 线程取引用数组快照——微秒级，本次请求只读，后台安全绘制）。</summary>
public sealed record ThumbnailInk(Stroke[] Strokes, UInkShape[] Shapes, double CoordW, double CoordH);

/// <summary>基于直接 PDFium 的位图渲染服务（引擎抄自 KillerPDF：PdfiumInterop 栅格化 +
/// 后台线程 BitmapSource.Create+Freeze 烘焙 DPI；缩略图走 PdfiumInterop 渲染 + 冻结位图）。
/// 位图按“烘焙 DPI”固定到 DIP 显示尺寸，多余像素用于缩放清晰度。
/// 内存策略（借鉴 KillerPDF）：hi-res（随缩放）不入缓存，只存活于可见页；base（≤2048 宽）进 LRU 供回扫/缩小。
/// 页面位图与缩略图均为后台线程创建的冻结位图（RenderPageAsync / RenderThumbnailAsync），
/// UI 线程只做赋值——高负载书写时页面渲染不占用 UI 帧。</summary>
public sealed class PdfRenderService : IDisposable
{
    /// <summary>base 渲染结果缓存上限（页，base ≤2048 宽）。8 页 ≈ 190MB，覆盖 1~2 屏回扫复用，
    /// 兼顾滚动常驻内存峰值。</summary>
    private const int MaxCachedBasePages = 8;

    /// <summary>缩略图渲染结果缓存上限（页）。</summary>
    private const int MaxCachedThumbnails = 96;

    /// <summary>缩略图的逻辑显示宽度（DIP）：与 MainViewModel.ThumbnailWidth 保持一致。
    /// 渲染时会按 DPI 缩放放大像素（140 DIP 在 150% 屏上是 210px），位图的 DPI 元数据必须
    /// 按这个逻辑宽度烘焙——否则 Image(Stretch=None) 会按像素当 DIP 绘制，天然尺寸大出
    /// 1.5 倍，超出槽位的部分直接被裁掉（缩略图“显示不全”）。</summary>
    private const int ThumbnailLogicalWidth = 140;

    /// <summary>base 渲染缓存字节上限（对齐 KillerPDF 每标签 160MB）：页尺寸大或高 DPI 时，
    /// 仅靠 8 页的页数上限不控总量，叠加字节预算后按“距离刚渲染页最远”淘汰。</summary>
    private const long MaxCachedBaseBytes = 160L << 20;

    private IntPtr _doc;   // FPDF 文档句柄：OpenDocument 打开，服务生命周期内复用；所有访问持 PdfiumLock
    private PdfiumInterop.MappedDocument? _mappedDocument;   // 内存映射读取状态：与 _doc 同寿命
    private int _pageCount;
    private string? _documentPath;
    private string? _documentPassword;

    private readonly Dictionary<long, ImageSource> _baseCache = new();
    private readonly List<long> _baseLruOrder = new();
    private long _baseCacheBytes;   // base 缓存位图像素字节合计（_baseCacheLock 保护）
    private readonly Dictionary<long, ImageSource> _thumbCache = new();
    private readonly List<long> _thumbLruOrder = new();
    private readonly object _pageSizeLock = new();
    private readonly Dictionary<int, (double W, double H)> _pageSizeCache = new(); // 页原生尺寸缓存（省重复 LoadPage）
    private readonly object _thumbCacheLock = new();          // 后台缩略图渲染与 UI 清理共用
    private readonly object _baseCacheLock = new();           // base 缓存改由后台线程渲染，读/写/LRU 全部加锁
    // 页面渲染并发：按核数自适应（2~3 路）。渲染本身受 PdfiumLock 串行化，但排队、位图构造、
    // 像素旋转都在名额外并行，8 核机器给它 3 个名额比死写 2 个更快出图。
    private static readonly int PageRenderConcurrency =
        Math.Clamp(Environment.ProcessorCount / 2, 2, 3);

    /// <summary>页面渲染优先级队列：可见页/当前页升级（0）先于缓冲区（1），二者都先于后台预热/预取（3）。
    /// 替代旧的任务池 FIFO 信号量——刚滚到新区域或保存重开时，视口页的高清请求不再排在几十张远景草稿后面。</summary>
    private readonly object _pageQueueLock = new();
    private readonly PriorityQueue<PageRenderJob, long> _pageQueue = new();
    private readonly SemaphoreSlim _pageQueueSignal = new(0);
    private bool _pageWorkersStarted;
    private long _pageJobSequence;
    private int _pageRenderEpoch;

    private sealed class PageRenderJob
    {
        public PageRenderJob(int pageIndex, int renderWidth, int baseWidth, int baseHeight, int rotation,
            PageRenderKind kind, int priority, long sequence, int epoch, CancellationToken token,
            TaskCompletionSource<ImageSource> tcs)
        {
            PageIndex = pageIndex;
            RenderWidth = renderWidth;
            BaseWidth = baseWidth;
            BaseHeight = baseHeight;
            Rotation = rotation;
            Kind = kind;
            Priority = priority;
            Sequence = sequence;
            Epoch = epoch;
            Token = token;
            Tcs = tcs;
        }

        public int PageIndex { get; }
        public int RenderWidth { get; }
        public int BaseWidth { get; }
        public int BaseHeight { get; }
        public int Rotation { get; }
        public PageRenderKind Kind { get; }
        public int Priority { get; }
        public long Sequence { get; }
        public int Epoch { get; }
        public CancellationToken Token { get; }
        public TaskCompletionSource<ImageSource> Tcs { get; }
        public CancellationTokenRegistration Registration { get; set; }
    }

    /// <summary>缩略图优先级队列：可见区（当前滑动区域）先于缓冲区，缓冲区按到可见区距离由近及远。
    /// 替代原信号量 FIFO——快速滚动时过期请求不再挡在新可见区域前面。</summary>
    private const long ThumbPriorityBufferBase = 1_000_000;   // 缓冲区优先级基数（大于任何可见区优先级）

    private readonly object _thumbQueueLock = new();
    private readonly PriorityQueue<(int Page, int Width, int Rotation, ThumbnailInk? Ink, int InkVer), long> _thumbQueue = new();
    private readonly Dictionary<long, TaskCompletionSource<ImageSource?>> _thumbInflight = new(); // 排队/渲染中的去重（键=(页,旋转)）
    private readonly SemaphoreSlim _thumbQueueSignal = new(0);
    private int _thumbFocusFirst = -1, _thumbFocusLast = -1;   // 当前可见区（滑动区域）
    private int _thumbWantStart = -1, _thumbWantEnd = -1;      // 期望范围（可见区±缓冲），超出丢弃
    private bool _thumbWorkersStarted;
    private int _cacheGeneration;   // 缓存代数：ClearCache/ClearBaseCache 时递增，丢弃在途渲染的过期写入

    /// <summary>墨迹提供者：按页返回墨迹快照（无墨迹返回 null 走纯 PDF 快路径）。由 MainViewModel 挂接。</summary>
    public Func<int, ThumbnailInk?>? ThumbnailInkProvider { get; set; }

    /// <summary>页→缩略图墨迹版本号：墨迹变更失效时 +1，旧快照渲染结果据此挡在缓存外（_thumbQueueLock 保护）。</summary>
    private readonly Dictionary<int, int> _thumbInkVersions = new();

    public int PageCount => _pageCount;
    public string? DocumentPath => _documentPath;
    public string? DocumentPassword => _documentPassword;

    /// <summary>取当前 PDF 的完整字节，供 .uink 内嵌。优先直接读原文件（最快、字节最原样）；
    /// 原文件读不到时退回 PDFium 的 SaveAsCopy（保存的是当前文档状态，不含本程序的墨迹层）。</summary>
    public byte[] ExtractDocumentBytes()
    {
        string path = _documentPath ?? throw new InvalidOperationException("没有打开的 PDF 文件。");
        try
        {
            return File.ReadAllBytes(path);
        }
        catch
        {
            lock (PdfiumInterop.PdfiumLock)
            {
                if (_doc == IntPtr.Zero)
                    throw new InvalidOperationException("PDF 已关闭，无法读取内嵌数据。");
                using var buffer = new MemoryStream();
                if (!PdfiumInterop.SaveAsCopy(_doc, buffer))
                    throw new InvalidOperationException("PDFium 无法导出当前 PDF。");
                return buffer.ToArray();
            }
        }
    }

    public void OpenDocument(string path, string? password = null)
    {
        CloseDocument();
        // 确保 PDFium 已初始化（Docnet 懒初始化原生库）。
        try { _ = Docnet.Core.DocLib.Instance; } catch { }
        // 优先内存映射：PDFium 按块读取（只占系统页缓存），200MB+ 的文档不再整份进内存；
        // 映射不可用（导出缺失 / 文件被占用）时自动回退整份加载，行为与旧版一致。
        IntPtr doc = PdfiumInterop.FPDF_LoadMappedDocument(path, password, out var mapped);
        string mode = "内存映射";
        if (doc == IntPtr.Zero)
        {
            try { mapped?.Dispose(); } catch { /* 已释放 */ }
            mapped = null;
            mode = "整份加载";
            doc = PdfiumInterop.FPDF_LoadDocument(path, password);
        }

        lock (PdfiumInterop.PdfiumLock)
        {
            if (doc == IntPtr.Zero)
            {
                int error = PdfiumInterop.FPDF_GetLastError();
                try { mapped?.Dispose(); } catch { /* 已释放 */ }
                if (error == 4)   // FPDF_ERR_PASSWORD：需要密码或密码错误
                    throw new PasswordRequiredException();
                throw new InvalidOperationException("PDFium 无法打开文档（返回空句柄）");
            }
            _doc = doc;
            _mappedDocument = mapped;
            _pageCount = PdfiumInterop.FPDF_GetPageCount(doc);
            _documentPath = Path.GetFullPath(path);
            _documentPassword = password;
        }
        ConsoleLog.Write("PDF打开", $"文档句柄已建立（{mode}）：页数={_pageCount}");
    }

    public static PdfInkOverlay RenderInkOverlay(PageModel page)
    {
        double coordinateWidth = page.ContentWidth;
        double coordinateHeight = page.ContentHeight;
        if (coordinateWidth <= 0 || coordinateHeight <= 0)
            throw new InvalidOperationException($"第 {page.PageIndex + 1} 页尚无有效的墨迹坐标区域。");
        double pixelLimitScale = Math.Sqrt(16_777_216.0 / (coordinateWidth * coordinateHeight));

        // 墨迹层是位图：分辨率必须不低于“页面当前被栅格化的像素宽”，否则重载后页面一放大，
        // 墨迹就先糊掉（矢量笔画原本是锐的，对比之下非常明显）。
        // 取当前页面位图宽 ×1.25 的余量，下限固定 2 倍；上限读设置（1~4，默认 4），
        // 再受单页像素上限（约 4096×4096）与 8192 边长裁剪。
        double desiredScale = 2.0;
        if (page.Image is BitmapSource pageBitmap && pageBitmap.PixelWidth > 0 && coordinateWidth > 0)
            desiredScale = Math.Max(2.0, pageBitmap.PixelWidth / coordinateWidth * 1.25);
        double maxScale = 4.0;
        try
        {
            double configured = SettingsService.Load().InkExportQualityScale;
            if (configured > 0)
                maxScale = Math.Clamp(configured, 1.0, 4.0);
        }
        catch { /* 设置读取失败按默认 4 倍 */ }
        double scale = Math.Min(maxScale, Math.Min(desiredScale, Math.Min(pixelLimitScale,
            Math.Min(8192.0 / coordinateWidth, 8192.0 / coordinateHeight))));
        int width = Math.Max(1, (int)Math.Ceiling(coordinateWidth * scale));
        int height = Math.Max(1, (int)Math.Ceiling(coordinateHeight * scale));

        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(width / coordinateWidth, height / coordinateHeight));
            foreach (var stroke in page.Strokes)
                stroke.Draw(context);
            foreach (var shape in page.Shapes)
                shape.Draw(context);
            context.Pop();
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        int stride = checked(width * 4);
        byte[] pixels = GC.AllocateUninitializedArray<byte>(checked(stride * height));
        bitmap.CopyPixels(pixels, stride, 0);
        return new PdfInkOverlay(page.PageIndex, width, height, pixels);
    }

    /// <summary>按指定像素尺寸把某页墨迹烘成位图（Word 导出用；坐标按 ContentWidth/Height 等比缩放）。</summary>
    public static PdfInkOverlay RenderInkOverlayAt(PageModel page, int width, int height)
    {
        double coordinateWidth = page.ContentWidth > 0 ? page.ContentWidth : width;
        double coordinateHeight = page.ContentHeight > 0 ? page.ContentHeight : height;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.PushTransform(new ScaleTransform(width / coordinateWidth, height / coordinateHeight));
            foreach (var stroke in page.Strokes)
                stroke.Draw(context);
            foreach (var shape in page.Shapes)
                shape.Draw(context);
            context.Pop();
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        int stride = checked(width * 4);
        var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * height));
        bitmap.CopyPixels(pixels, stride, 0);
        return new PdfInkOverlay(page.PageIndex, width, height, pixels);
    }

    /// <summary>把带批注的当前文档另存到指定路径（不改原文件）。</summary>
    public void SaveDocumentAsWithInk(IReadOnlyList<PdfInkOverlay> overlays, string targetPath)
    {
        string sourcePath = _documentPath ?? throw new InvalidOperationException("没有打开的 PDF 文件。");
        string? password = _documentPassword;
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        IntPtr saveDocument = PdfiumInterop.FPDF_LoadDocument(sourcePath, password);
        if (saveDocument == IntPtr.Zero)
            throw new InvalidOperationException("无法重新打开原 PDF 以另存。");
        try
        {
            foreach (var overlay in overlays)
                PdfiumInterop.AddInkOverlay(saveDocument, overlay.PageIndex, overlay.Width, overlay.Height, overlay.Pixels);
            using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
            if (!PdfiumInterop.SaveAsCopy(saveDocument, output))
                throw new InvalidOperationException("PDFium 另存失败。");
        }
        finally
        {
            PdfiumInterop.FPDF_CloseDocument(saveDocument);
        }
    }

    /// <summary>把某页按目标像素尺寸栅格化成 BGRA 字节（不叠墨迹；Word 导出用）。</summary>
    public byte[]? RenderPagePixels(int pageIndex, int width, int height)
    {
        lock (PdfiumInterop.PdfiumLock)
        {
            if (_doc == IntPtr.Zero)
                return null;
            return PdfiumInterop.FPDF_RenderPage(_doc, pageIndex, width, height);
        }
    }

    public void SaveDocumentWithInk(IReadOnlyList<PdfInkOverlay> overlays)
    {
        string sourcePath = _documentPath ?? throw new InvalidOperationException("没有打开的 PDF 文件。");
        string? password = _documentPassword;
        int expectedPageCount = _pageCount;
        string tempDir = Path.GetDirectoryName(sourcePath)!;
        string tempPath = Path.Combine(tempDir,
            "." + Path.GetFileName(sourcePath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        string backupPath = tempPath + ".bak";
        IntPtr saveDocument = PdfiumInterop.FPDF_LoadDocument(sourcePath, password);
        if (saveDocument == IntPtr.Zero)
            throw new InvalidOperationException("无法重新打开原 PDF 以保存批注。");

        try
        {
            foreach (var overlay in overlays)
                PdfiumInterop.AddInkOverlay(saveDocument, overlay.PageIndex, overlay.Width, overlay.Height, overlay.Pixels);

            using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!PdfiumInterop.SaveAsCopy(saveDocument, output))
                    throw new InvalidOperationException("PDFium 保存批注失败，原文件未更改。");
            }
        }
        catch
        {
            try { File.Delete(tempPath); } catch { }
            throw;
        }
        finally
        {
            PdfiumInterop.FPDF_CloseDocument(saveDocument);
        }

        IntPtr verificationDocument = PdfiumInterop.FPDF_LoadDocument(tempPath, password);
        if (verificationDocument == IntPtr.Zero)
        {
            File.Delete(tempPath);
            throw new InvalidOperationException("保存结果无法重新打开，原文件未更改。");
        }

        int savedPageCount;
        try
        {
            savedPageCount = PdfiumInterop.FPDF_GetPageCount(verificationDocument);
            if (savedPageCount != expectedPageCount)
                throw new InvalidOperationException("保存结果页数校验失败，原文件未更改。");

            // 逐页试渲染是 O(页数) 的额外开销（每页都要 LoadPage + 解析内容流 + 栅格化），
            // 几百页的教材保存时白等数秒。页数已由 FPDF_GetPageCount 完整校验，
            // 这里只对首/中/末抽样试渲染（≤3 页，常数成本），足以发现保存结果结构损坏。
            int probeCount = Math.Min(savedPageCount, 3);
            for (int probe = 0; probe < probeCount; probe++)
            {
                int pageIndex = probe == 0
                    ? 0
                    : probe == probeCount - 1
                        ? savedPageCount - 1
                        : savedPageCount / 2;
                var (width, height) = PdfiumInterop.GetPageSize(verificationDocument, pageIndex);
                if (width <= 0 || height <= 0
                    || PdfiumInterop.FPDF_RenderPage(verificationDocument, pageIndex, 32, 32) == null)
                    throw new InvalidOperationException($"保存结果第 {pageIndex + 1} 页校验失败，原文件未更改。");
            }
        }
        catch
        {
            File.Delete(tempPath);
            throw;
        }
        finally
        {
            PdfiumInterop.FPDF_CloseDocument(verificationDocument);
        }

        CloseDocument();
        try
        {
            File.Replace(tempPath, sourcePath, backupPath);
            try
            {
                OpenDocument(sourcePath, password);
            }
            catch
            {
                CloseDocument();
                File.Replace(backupPath, sourcePath, null);
                OpenDocument(sourcePath, password);
                throw;
            }
        }
        catch
        {
            if (_doc == IntPtr.Zero && File.Exists(sourcePath))
                OpenDocument(sourcePath, password);
            try { File.Delete(tempPath); } catch { }
            throw;
        }

        try { File.Delete(backupPath); }
        catch (Exception ex) { App.Log("PDF保存.清理备份", ex); }
    }

    /// <summary>文档受密码保护（FPDF_ERR_PASSWORD=4）：需要密码或所输密码错误，弹密码框重试。</summary>
    internal sealed class PasswordRequiredException : Exception { }

    /// <summary>按目标宽度计算某页等比例缩放后的显示尺寸。</summary>
    public PageSize GetPageSize(int pageIndex, int targetWidth)
    {
        lock (PdfiumInterop.PdfiumLock)
        {
            var doc = _doc;
            if (doc == IntPtr.Zero)
                throw new InvalidOperationException("文档未打开");
            var (w, h) = GetPageSizeCachedLocked(doc, pageIndex);
            if (w <= 0 || h <= 0)
                return new PageSize(Math.Max(1, targetWidth), Math.Max(1, targetWidth));
            int renderWidth = Math.Max(1, targetWidth);
            int renderHeight = Math.Max(1, (int)Math.Round(h / w * renderWidth));
            return new PageSize(renderWidth, renderHeight);
        }
    }

    /// <summary>页原生尺寸（PDF pt，1/72 英寸），打印按它算纸张上的实际大小。
    /// 只读文档，不渲染；调用方不能持有 PdfiumLock。</summary>
    public (double WidthPoints, double HeightPoints) GetPageSizePoints(int pageIndex)
    {
        lock (PdfiumInterop.PdfiumLock)
        {
            var doc = _doc;
            if (doc == IntPtr.Zero)
                throw new InvalidOperationException("文档未打开");
            return GetPageSizeCachedLocked(doc, pageIndex);
        }
    }

    /// <summary>一次持锁批量取所有页的两种槽位尺寸（页面宽 / 缩略图宽）。
    /// 原打开流程分两圈、每页各拿一次 PdfiumLock；几百页文档光锁开销就是上千次。
    /// 尺寸走 FPDF_GetPageSizeByIndexF（不构造页面对象），这里只是把它收进一次锁内。</summary>
    public (PageSize[] PageSizes, PageSize[] ThumbSizes) GetPageSizes(int targetWidth, int thumbWidth)
    {
        lock (PdfiumInterop.PdfiumLock)
        {
            var doc = _doc;
            if (doc == IntPtr.Zero)
                throw new InvalidOperationException("文档未打开");
            int count = Math.Max(0, _pageCount);
            var pages = new PageSize[count];
            var thumbs = new PageSize[count];
            int pw = Math.Max(1, targetWidth);
            int tw = Math.Max(1, thumbWidth);
            for (int i = 0; i < count; i++)
            {
                var (w, h) = GetPageSizeCachedLocked(doc, i);
                if (w <= 0 || h <= 0)
                {
                    pages[i] = new PageSize(pw, pw);
                    thumbs[i] = new PageSize(tw, tw);
                    continue;
                }
                double ratio = h / w;
                pages[i] = new PageSize(pw, Math.Max(1, (int)Math.Round(ratio * pw)));
                thumbs[i] = new PageSize(tw, Math.Max(1, (int)Math.Round(ratio * tw)));
            }
            return (pages, thumbs);
        }
    }

    /// <summary>首屏快速尺寸：只读第 1 页真实尺寸，其余页先按第 1 页宽高比估算（借鉴 ViewPDF 首屏优化）。
    /// 真实逐页尺寸由后台扫描完成后通过 ApplyActualPageSizes 回填，避免几百页文档打开时逐页阻塞首屏。</summary>
    public (PageSize[] PageSizes, PageSize[] ThumbSizes) GetPageSizesQuick(int targetWidth, int thumbWidth)
    {
        lock (PdfiumInterop.PdfiumLock)
        {
            var doc = _doc;
            if (doc == IntPtr.Zero)
                throw new InvalidOperationException("文档未打开");
            int count = Math.Max(0, _pageCount);
            var pages = new PageSize[count];
            var thumbs = new PageSize[count];
            int pw = Math.Max(1, targetWidth);
            int tw = Math.Max(1, thumbWidth);
            if (count == 0)
                return (pages, thumbs);
            var first = GetPageSizeCachedLocked(doc, 0);
            double ratio = first.W > 0 && first.H > 0 ? first.H / first.W : 1.0;
            if (ratio <= 0 || double.IsNaN(ratio) || double.IsInfinity(ratio))
                ratio = 1.0;
            int pageH = Math.Max(1, (int)Math.Round(ratio * pw));
            int thumbH = Math.Max(1, (int)Math.Round(ratio * tw));
            for (int i = 0; i < count; i++)
            {
                pages[i] = new PageSize(pw, pageH);
                thumbs[i] = new PageSize(tw, thumbH);
            }
            return (pages, thumbs);
        }
    }

    /// <summary>页原生尺寸（pt）带缓存：打开文档逐页取尺寸、随后缩略图逐张渲染时都要 LoadPage，
    /// 缓存后同一页只解析一次（每页密度高的文档省上百次 LoadPage/ClosePage）。调用方须持 PdfiumLock。</summary>
    private (double W, double H) GetPageSizeCachedLocked(IntPtr doc, int pageIndex)
    {
        lock (_pageSizeLock)
        {
            if (_pageSizeCache.TryGetValue(pageIndex, out var cached))
                return cached;
        }
        var size = PdfiumInterop.GetPageSize(doc, pageIndex);
        if (size.W > 0 && size.H > 0)
        {
            lock (_pageSizeLock)
                _pageSizeCache[pageIndex] = size;
        }
        return size;
    }

    /// <summary>渲染某一页的 hi-res 位图（分辨率随缩放，最高 4096 宽）。不入缓存——
    /// 只存活于可见页±缓冲，滚出即释放（借鉴 KillerPDF：hi-res bitmaps never accumulate）。
    /// rotation = 顺时针旋转角（0/90/180/270），baseWidth/baseHeight 为旋转后的显示槽位尺寸。
    /// 同步渲染核心，仅供 <see cref="RenderPageAsync"/> 在后台线程调用。</summary>
    public ImageSource RenderPage(int pageIndex, int renderWidth, int baseWidth, int baseHeight, int rotation)
        => RenderAt(pageIndex, renderWidth, baseWidth, baseHeight, rotation);

    /// <summary>取某一页的 base 位图，LRU 缓存供回扫/缩小时快速显示。
    /// renderWidth = 实际栅格化像素宽（≤2048，不随缩放）；baseWidth/baseHeight = 显示 DIP 尺寸（= 旋转后槽位尺寸，
    /// 与 hi-res 路径同构，保证渲染框比例与烘焙 DPI 正确）。缓存键按 (页, 旋转) 区分。
    /// 同步渲染核心，仅供 <see cref="RenderPageBaseAsync"/> 在后台线程调用。</summary>
    public ImageSource RenderPageBase(int pageIndex, int renderWidth, int baseWidth, int baseHeight, int rotation)
    {
        long key = CacheKey(pageIndex, rotation);
        int generation = Volatile.Read(ref _cacheGeneration);
        lock (_baseCacheLock)
        {
            if (_baseCache.TryGetValue(key, out var cached))
            {
                Touch(_baseLruOrder, key);
                return cached;
            }
        }

        var image = RenderAt(pageIndex, renderWidth, baseWidth, baseHeight, rotation);
        lock (_baseCacheLock)
        {
            // 渲染期间缓存被清（换文档/视口宽度变化）→ 丢弃过期写入，避免旧尺寸/旧文档位图混入新缓存。
            if (generation == _cacheGeneration)
                CacheBaseLocked(key, image, pageIndex);
        }
        return image;
    }

    /// <summary>按优先级排队渲染页面位图：同一时刻最多 PageRenderConcurrency 页并行，
    /// 队列按 (优先级, 入队序号) 出队——视口页的高清升级永远优先于后台预热/预取草稿。
    /// token 取消时立即结束等待；已开始的原生 PDFium 渲染无法中断，但结果会按取消/代数丢弃。</summary>
    public Task<ImageSource> RenderPageQueuedAsync(int pageIndex, int renderWidth, int baseWidth, int baseHeight,
        int rotation, PageRenderKind kind, int priority, CancellationToken token = default)
    {
        if (token.IsCancellationRequested)
            return Task.FromCanceled<ImageSource>(token);

        var tcs = new TaskCompletionSource<ImageSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pageQueueLock)
        {
            long seq = ++_pageJobSequence;
            var job = new PageRenderJob(pageIndex, renderWidth, baseWidth, baseHeight, rotation,
                kind, priority, seq, Volatile.Read(ref _pageRenderEpoch), token, tcs);
            if (token.CanBeCanceled)
            {
                job.Registration = token.Register(static state =>
                {
                    var pending = (PageRenderJob)state!;
                    pending.Tcs.TrySetCanceled(pending.Token);
                }, job);
            }
            int clampedPriority = Math.Clamp(priority, 0, 255);
            long key = ((long)clampedPriority << 56) | (seq & 0x00FFFFFFFFFFFFFFL);
            _pageQueue.Enqueue(job, key);
            _pageQueueSignal.Release();
            EnsurePageRenderWorkers();
        }
        return tcs.Task;
    }

    private void EnsurePageRenderWorkers()
    {
        if (_pageWorkersStarted)
            return;
        _pageWorkersStarted = true;
        for (int i = 0; i < PageRenderConcurrency; i++)
            _ = Task.Run(PageRenderWorkerLoopAsync);
    }

    private async Task PageRenderWorkerLoopAsync()
    {
        while (true)
        {
            try
            {
                await _pageQueueSignal.WaitAsync().ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            PageRenderJob? job = null;
            lock (_pageQueueLock)
            {
                while (_pageQueue.TryDequeue(out var candidate, out _))
                {
                    if (candidate.Token.IsCancellationRequested
                        || candidate.Epoch != Volatile.Read(ref _pageRenderEpoch))
                    {
                        candidate.Tcs.TrySetCanceled();
                        candidate.Registration.Dispose();
                        continue;
                    }
                    job = candidate;
                    break;
                }
            }
            if (job == null)
                continue;

            try
            {
                bool docReady;
                lock (PdfiumInterop.PdfiumLock)
                    docReady = _doc != IntPtr.Zero;
                if (!docReady)
                {
                    job.Tcs.TrySetCanceled();
                    continue;
                }

                ImageSource image = job.Kind switch
                {
                    PageRenderKind.Base => RenderPageBase(job.PageIndex, job.RenderWidth, job.BaseWidth,
                        job.BaseHeight, job.Rotation),
                    PageRenderKind.Draft => RenderAt(job.PageIndex, job.RenderWidth, job.BaseWidth,
                        job.BaseHeight, job.Rotation),
                    _ => RenderPage(job.PageIndex, job.RenderWidth, job.BaseWidth, job.BaseHeight, job.Rotation),
                };

                if (job.Token.IsCancellationRequested
                    || job.Epoch != Volatile.Read(ref _pageRenderEpoch))
                    job.Tcs.TrySetCanceled();
                else
                    job.Tcs.TrySetResult(image);
            }
            catch (OperationCanceledException)
            {
                job.Tcs.TrySetCanceled();
            }
            catch (Exception ex)
            {
                job.Tcs.TrySetException(ex);
            }
            finally
            {
                job.Registration.Dispose();
            }
        }
    }

    private void CancelQueuedPageRenders()
    {
        var cancelled = new List<PageRenderJob>();
        lock (_pageQueueLock)
        {
            while (_pageQueue.TryDequeue(out var job, out _))
                cancelled.Add(job);
        }
        foreach (var job in cancelled)
        {
            job.Tcs.TrySetCanceled();
            job.Registration.Dispose();
        }
    }

    /// <summary>远景预取页的草稿渲染：低分辨率占位，不进 LRU 缓存
    /// （同一页的 base 已占用缓存键，混用会拿回错尺寸的位图）。</summary>
    public Task<ImageSource> RenderPageDraftAsync(int pageIndex, int renderWidth, int baseWidth, int baseHeight,
        int rotation, CancellationToken token = default)
        => RenderPageQueuedAsync(pageIndex, renderWidth, baseWidth, baseHeight, rotation,
            PageRenderKind.Draft, 2, token);

    /// <summary>后台渲染某一页的 hi-res 位图（按优先级排队；位图在后台线程创建并冻结）。
    /// token：PDFium 原生调用本身不可中断，取消点放在排队/开跑之前——已作废的请求不再白渲染整页 ≈20MB。</summary>
    public Task<ImageSource> RenderPageAsync(int pageIndex, int renderWidth, int baseWidth, int baseHeight,
        int rotation, CancellationToken token = default)
        => RenderPageQueuedAsync(pageIndex, renderWidth, baseWidth, baseHeight, rotation,
            PageRenderKind.Hi, 1, token);

    /// <summary>后台取某一页的 base 位图（按优先级排队；LRU 缓存线程安全；取消语义同上）。</summary>
    public Task<ImageSource> RenderPageBaseAsync(int pageIndex, int renderWidth, int baseWidth, int baseHeight,
        int rotation, CancellationToken token = default)
        => RenderPageQueuedAsync(pageIndex, renderWidth, baseWidth, baseHeight, rotation,
            PageRenderKind.Base, 1, token);

    /// <summary>后台渲染某一页的缩略图位图（并发上限 2，由 worker 环保证；PdfiumLock 保证与页面渲染互斥）。
    /// 请求进入优先级队列：可见区（当前滑动区域）优先，缓冲区按到可见区距离由近及远；
    /// 同页同旋转角在途请求去重。rotation = 顺时针旋转角，thumbWidth = 旋转后的显示宽。
    /// 完成后由调用方 Dispatcher 更新 UI。缩略图直接出冻结位图（跳过 PNG 编解码），后台线程安全。</summary>
    public Task<ImageSource?> RenderThumbnailAsync(int pageIndex, int thumbWidth, int rotation)
    {
        long key = CacheKey(pageIndex, rotation);
        lock (_thumbQueueLock)
        {
            if (_thumbInflight.TryGetValue(key, out var existing))
                return existing.Task;   // 去重：同页同旋转角不重复排队（命中不去快照）
            // 墨迹快照（UI 线程 ToArray 引用复制，微秒级）：在去重检查后采集，随请求入队
            var ink = ThumbnailInkProvider?.Invoke(pageIndex);
            int inkVer = _thumbInkVersions.GetValueOrDefault(pageIndex);
            var tcs = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _thumbInflight[key] = tcs;
            _thumbQueue.Enqueue((pageIndex, thumbWidth, rotation, ink, inkVer), ThumbPriority(pageIndex));
            _thumbQueueSignal.Release();
            StartThumbWorkersIfNeeded();
            return tcs.Task;
        }
    }

    /// <summary>更新缩略图焦点：可见区（优先区内）页码升序；缓冲区按到可见区最近边缘的距离由近及远。</summary>
    private long ThumbPriority(int page)
        => page >= _thumbFocusFirst && page <= _thumbFocusLast
            ? page - _thumbFocusFirst
            : ThumbPriorityBufferBase + Math.Min(Math.Abs(page - _thumbFocusFirst), Math.Abs(page - _thumbFocusLast));

    /// <summary>每次滚动更新可见区与期望范围（可见区±缓冲）。排队项按新焦点重排，
    /// 滚出期望范围的过期请求立即丢弃（完成为 null，调用方复位 IsLoading，滚回时重新请求）。
    /// 必须在 LoadThumbnails 的缓冲区早退之前调用——缓冲区不变但可见区内滑动时也要刷新优先级。</summary>
    public void UpdateThumbnailFocus(int focusFirst, int focusLast, int wantStart, int wantEnd)
    {
        lock (_thumbQueueLock)
        {
            if (focusFirst == _thumbFocusFirst && focusLast == _thumbFocusLast
                && wantStart == _thumbWantStart && wantEnd == _thumbWantEnd)
                return;
            _thumbFocusFirst = focusFirst;
            _thumbFocusLast = focusLast;
            _thumbWantStart = wantStart;
            _thumbWantEnd = wantEnd;

            // 队列很小（可见区+缓冲 ≈ 十几项），全量出队→重排/丢弃，开销可忽略。
            var keep = new List<((int Page, int Width, int Rotation, ThumbnailInk? Ink, int InkVer), long)>();
            while (_thumbQueue.TryDequeue(out var item, out _))
            {
                if (item.Page >= _thumbWantStart && item.Page <= _thumbWantEnd)
                    keep.Add((item, ThumbPriority(item.Page)));
                else if (_thumbInflight.Remove(CacheKey(item.Page, item.Rotation), out var dropped))
                    dropped.TrySetResult(null);
            }
            foreach (var (item, priority) in keep)
                _thumbQueue.Enqueue(item, priority);
        }
    }

    /// <summary>惰性启动 2 个常驻 worker（并发上限与原 _thumbLoadSem(2,2) 一致），只启动一次。</summary>
    private void StartThumbWorkersIfNeeded()
    {
        if (_thumbWorkersStarted)
            return;
        _thumbWorkersStarted = true;
        for (int i = 0; i < 2; i++)
            _ = Task.Run(ThumbWorkerLoopAsync);
    }

    /// <summary>缩略图渲染 worker：等信号→取队列中最高优先级且仍在期望范围内的项→渲染→完成。
    /// 空唤醒（过期项已被丢弃）直接继续等待；恒有信号数 ≥ 排队项数，不存在丢失唤醒。</summary>
    private async Task ThumbWorkerLoopAsync()
    {
        while (true)
        {
            try
            {
                await _thumbQueueSignal.WaitAsync().ConfigureAwait(false);
                (int Page, int Width, int Rotation, ThumbnailInk? Ink, int InkVer) item = default;
                TaskCompletionSource<ImageSource?>? tcs = null;
                lock (_thumbQueueLock)
                {
                    while (_thumbQueue.TryDequeue(out var x, out _))
                    {
                        if (x.Page < _thumbWantStart || x.Page > _thumbWantEnd)   // 出队时再校验，过期项丢弃
                        {
                            if (_thumbInflight.Remove(CacheKey(x.Page, x.Rotation), out var dropped))
                                dropped.TrySetResult(null);
                            continue;
                        }
                        item = x;
                        _thumbInflight.TryGetValue(CacheKey(x.Page, x.Rotation), out tcs);
                        break;
                    }
                }
                if (tcs == null)
                    continue;   // 空唤醒：继续等下一次

                ImageSource? img = null;
                try { img = RenderThumbnailCore(item.Page, item.Width, item.Rotation, item.Ink, item.InkVer); }
                catch (Exception ex) { App.Log($"RenderThumbnail p{item.Page}", ex); }

                lock (_thumbQueueLock)
                {
                    if (_thumbInflight.TryGetValue(CacheKey(item.Page, item.Rotation), out var cur) && ReferenceEquals(cur, tcs))
                        _thumbInflight.Remove(CacheKey(item.Page, item.Rotation));
                }
                tcs.TrySetResult(img);
            }
            catch (Exception ex)
            {
                App.Log("ThumbWorker", ex);
            }
        }
    }

    private ImageSource? RenderThumbnailCore(int pageIndex, int thumbWidth, int rotation, ThumbnailInk? ink, int inkVer)
    {
        try
        {
            long key = CacheKey(pageIndex, rotation);
            lock (_thumbCacheLock)
            {
                if (_thumbCache.TryGetValue(key, out var cached))
                {
                    Touch(_thumbLruOrder, key);
                    return cached;
                }
            }

            // 同一 FPDF 句柄：取原生比例 → 按未旋转内容尺寸栅格化 → 像素旋转，全程持 PdfiumLock。
            // 旋转 90/270 时未旋转内容像素高 = thumbWidth，旋转后显示宽 = thumbWidth。
            byte[]? raw;
            int contentPxW, contentPxH;
            lock (PdfiumInterop.PdfiumLock)
            {
                var doc = _doc;
                if (doc == IntPtr.Zero)
                    return null;
                var (w, h) = GetPageSizeCachedLocked(doc, pageIndex);
                if (w <= 0 || h <= 0)
                    return null;
                bool swap = rotation is 90 or 270;
                contentPxW = Math.Max(1, swap
                    ? (int)Math.Round(thumbWidth * w / h)
                    : thumbWidth);
                contentPxH = Math.Max(1, swap
                    ? thumbWidth
                    : (int)Math.Round(thumbWidth * h / w));
                raw = PdfiumInterop.FPDF_RenderPage(doc, pageIndex, contentPxW, contentPxH);
            }
            if (raw == null)
                return null;

            ImageSource? bmp;
            if (ink == null)
            {
                // 无墨迹：保持原路径（像素旋转 → 冻结位图），不做 PNG 编解码
                var (rotated, pxW, pxH) = BitmapHelpers.RotateBitmap(raw, contentPxW, contentPxH, rotation);
                bmp = CreateFrozenBitmap(rotated, pxW, pxH, ThumbnailLogicalWidth);
            }
            else
            {
                // 有墨迹：先出未旋转位图，再走页面墨迹复合管线（内部缩放墨迹 + 旋转输出）
                var unrotated = CreateFrozenBitmap(raw, contentPxW, contentPxH);
                if (unrotated == null)
                    return null;
                bmp = InkCompositionService.CompositePageWithInk(unrotated, ink.Strokes,
                    contentPxW, contentPxH, ink.CoordW, ink.CoordH, rotation, ink.Shapes);
            }
            if (bmp == null)
                return null;

            // 墨迹复合管线（RenderTargetBitmap）输出固定 96 DPI：同样按逻辑宽度重烘焙，
            // 否则带墨迹的缩略图在高 DPI 屏上仍会被槽位裁掉。
            if (bmp is BitmapSource source
                && Math.Abs(source.DpiX - 96.0 * source.PixelWidth / ThumbnailLogicalWidth) > 0.01)
                bmp = RebakeDpi(source, ThumbnailLogicalWidth);

            // 版本门槛 + 写缓存与 InvalidateThumbnailInk 同序嵌套（queueLock→cacheLock）：
            // 渲染期间该页墨迹已变更 → 结果过期，不入缓存、不回填。
            lock (_thumbQueueLock)
            {
                if (_thumbInkVersions.GetValueOrDefault(pageIndex) != inkVer)
                    return null;
                lock (_thumbCacheLock)
                {
                    _thumbCache[key] = bmp;
                    Cache(_thumbLruOrder, _thumbCache, key, MaxCachedThumbnails);
                }
            }
            return bmp;
        }
        catch (Exception ex)
        {
            App.Log($"RenderThumbnail p{pageIndex}", ex);
            return null;
        }
    }

    /// <summary>一页墨迹变更后失效其缩略图：版本号 +1、清该页 4 个旋转档缓存、
    /// 丢弃该页排队/在途旧请求（完成为 null，让刷新请求能立即重新入队）。</summary>
    public void InvalidateThumbnailInk(int pageIndex)
    {
        lock (_thumbQueueLock)
        {
            _thumbInkVersions[pageIndex] = _thumbInkVersions.GetValueOrDefault(pageIndex) + 1;

            // 剔除该页排队项（完成为 null）；其余项按当前焦点重排，开销同 UpdateThumbnailFocus
            var keep = new List<((int Page, int Width, int Rotation, ThumbnailInk? Ink, int InkVer), long)>();
            while (_thumbQueue.TryDequeue(out var item, out _))
            {
                if (item.Page == pageIndex)
                {
                    if (_thumbInflight.Remove(CacheKey(item.Page, item.Rotation), out var dropped))
                        dropped.TrySetResult(null);
                }
                else
                    keep.Add((item, ThumbPriority(item.Page)));
            }
            foreach (var (item, priority) in keep)
                _thumbQueue.Enqueue(item, priority);

            // 在途渲染：提前完成为 null（worker 随后的 TrySetResult 落在已完结 TCS 上无效果，版本门槛挡住缓存写入）
            for (int step = 0; step < 4; step++)
            {
                if (_thumbInflight.Remove(CacheKey(pageIndex, step * 90), out var inflight))
                    inflight.TrySetResult(null);
            }

            // 定向清该页 4 个旋转档缓存（与写缓存同序嵌套 queueLock→cacheLock，检查与清除不可拆开）
            lock (_thumbCacheLock)
            {
                for (int step = 0; step < 4; step++)
                {
                    long key = CacheKey(pageIndex, step * 90);
                    if (_thumbCache.Remove(key))
                        _thumbLruOrder.Remove(key);
                }
            }
        }
    }

    /// <summary>将一页栅格化并烘焙 DPI，使其自然 DIP 尺寸 = baseWidth×baseHeight（无缓存）。
    /// rotation = 顺时针旋转角：先按未旋转内容尺寸 0° 渲染，再在像素层旋转，方向与尺寸完全可控。</summary>
    private ImageSource RenderAt(int pageIndex, int renderWidth, int baseWidth, int baseHeight, int rotation)
    {
        bool swap = rotation is 90 or 270;
        double pxPerDip = (double)renderWidth / Math.Max(1, baseWidth);
        // 未旋转内容 DIP（槽位宽高在 90/270 时已交换）
        int contentDipW = swap ? baseHeight : baseWidth;
        int contentDipH = swap ? baseWidth : baseHeight;
        int contentPxW = Math.Max(1, (int)Math.Round(contentDipW * pxPerDip));
        int contentPxH = Math.Max(1, (int)Math.Round(contentDipH * pxPerDip));

        // 像素缓冲走复用池：顺序渲染之间共享一块备用缓冲，避免每页新分配 ≈20MB 的大对象堆垃圾。
        byte[] raw = PdfPixelBufferPool.Rent(checked(contentPxW * 4 * contentPxH));
        try
        {
            bool ok;
            lock (PdfiumInterop.PdfiumLock)
            {
                var doc = _doc;
                if (doc == IntPtr.Zero)
                    throw new InvalidOperationException("文档未打开");
                ok = PdfiumInterop.FPDF_RenderPageInto(doc, pageIndex, contentPxW, contentPxH, raw);
            }
            if (!ok)
                throw new InvalidOperationException($"PDFium 渲染失败 p{pageIndex}");

            // 像素级旋转：输出宽高 = 旋转后的槽位像素，方向由 rotation 决定（不依赖 PDFium rotate 语义）
            var (bytes, pxW, pxH) = BitmapHelpers.RotateBitmap(raw, contentPxW, contentPxH, rotation);

            // 烘焙 DPI：位图 (pxW×pxH) 像素固定显示在 (baseWidth×baseHeight) DIP 面积，
            // 缩放由 ScaleTransform 完成。BitmapSource.Create + Freeze：后台线程直接创建冻结位图
            // （与缩略图同款模式），不依赖 UI 线程，最小化/恢复也不会像 WriteableBitmap 那样因
            // BackBuffer surface 丢失而闪。
            var bmp = BitmapSource.Create(pxW, pxH,
                96.0 * pxW / Math.Max(1, baseWidth),
                96.0 * pxH / Math.Max(1, baseHeight),
                PixelFormats.Bgra32, null, bytes, pxW * 4);
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            // BitmapSource.Create 已把像素拷入 WPF 非托管，缓冲可立即归还复用
            PdfPixelBufferPool.Return(raw);
        }
    }

    /// <summary>BGRA 像素 → 冻结 BitmapSource（后台线程安全）。
    /// 旧实现走 GDI+ 编码 PNG 再 BitmapFrame 解码：一张缩略图 = 一次压缩 + 一次解压，
    /// 快速滚动/多页刷新时是缩略图管线的主要 CPU 开销（每张约 5~15ms）。
    /// 缩略图面板只缓存 96 张，直接保留位图的内存增量约 20~30MB（可接受），
    /// 换来 CPU 开销从“编解码”降到“一次像素拷贝”。
    /// logicalWidth &gt; 0 时按“栅格化像素宽 / 逻辑宽”烘焙 DPI（见 ThumbnailLogicalWidth）。</summary>
    private static BitmapSource? CreateFrozenBitmap(byte[] bgra, int width, int height, int logicalWidth = 0)
    {
        try
        {
            if (width <= 0 || height <= 0 || bgra.Length < checked(width * 4 * height))
                return null;
            double dpi = logicalWidth > 0 ? 96.0 * width / logicalWidth : 96.0;
            var bmp = BitmapSource.Create(width, height, dpi, dpi, PixelFormats.Bgra32, null, bgra, width * 4);
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            App.Log("CreateFrozenBitmap", ex);
            return null;
        }
    }

    /// <summary>把位图的 DPI 元数据重烘焙为“像素宽 / 逻辑宽”，像素内容不变（拷一次，
    /// 缩略图尺寸下开销可忽略）。DPI 正确后 Image(Stretch=None) 的天然尺寸 = 槽位 DIP。</summary>
    private static BitmapSource RebakeDpi(BitmapSource src, int logicalWidth)
    {
        try
        {
            if (src.Format != PixelFormats.Bgra32 && src.Format != PixelFormats.Pbgra32)
                return src;   // 只处理缩略图管线的 32bpp 输出
            double dpi = 96.0 * src.PixelWidth / Math.Max(1, logicalWidth);
            int stride = src.PixelWidth * 4;
            var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * src.PixelHeight));
            src.CopyPixels(pixels, stride, 0);
            var bmp = BitmapSource.Create(src.PixelWidth, src.PixelHeight, dpi, dpi, src.Format, null, pixels, stride);
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            App.Log("RebakeDpi", ex);
            return src;
        }
    }

    /// <summary>清空全部渲染缓存（重新打开文档时调用）。</summary>
    public void ClearCache()
    {
        Interlocked.Increment(ref _cacheGeneration);
        Interlocked.Increment(ref _pageRenderEpoch);
        CancelQueuedPageRenders();
        lock (_baseCacheLock)
        {
            _baseCache.Clear();
            _baseLruOrder.Clear();
            _baseCacheBytes = 0;
        }
        lock (_thumbCacheLock)
        {
            _thumbCache.Clear();
            _thumbLruOrder.Clear();
        }
    }

    /// <summary>只清缩略图缓存（页面旋转导致缩略图内容尺寸变化时调用；页面 base 缓存保留，避免无谓重渲染）。</summary>
    public void ClearThumbnailCache()
    {
        Interlocked.Increment(ref _cacheGeneration);
        lock (_thumbCacheLock)
        {
            _thumbCache.Clear();
            _thumbLruOrder.Clear();
        }
    }

    /// <summary>只清页面 base 缓存（视口宽度变化时页面位图尺寸失效），缩略图缓存保留——缩略图尺寸固定，无需重建。</summary>
    public void ClearBaseCache()
    {
        Interlocked.Increment(ref _cacheGeneration);
        Interlocked.Increment(ref _pageRenderEpoch);
        CancelQueuedPageRenders();
        lock (_baseCacheLock)
        {
            _baseCache.Clear();
            _baseLruOrder.Clear();
            _baseCacheBytes = 0;
        }
    }

    /// <summary>缓存键 = 页索引 × 4 + 旋转档位（0/90/180/270 → 0..3）：同一页不同旋转方向的位图互不覆盖。</summary>
    private static long CacheKey(int pageIndex, int rotation)
    {
        int step = ((rotation % 360) + 360) % 360 / 90;   // 0..3
        return (long)pageIndex * 4 + step;
    }

    /// <summary>近似 LRU：命中移到末尾；超限淘汰头部。</summary>
    private static void Touch(List<long> order, long key)
    {
        order.Remove(key);
        order.Add(key);
    }

    /// <summary>近似 LRU：写入项移到末尾；超页数上限时循环淘汰头部（原实现无条件 RemoveAt(0)，
    /// 列表永远只剩 1 项 → 上限判断永不成立，缓存实际无上限增长）。</summary>
    private static void Cache<TValue>(List<long> order, Dictionary<long, TValue> cache, long key, int max)
    {
        order.Remove(key);
        order.Add(key);
        while (order.Count > max)
        {
            cache.Remove(order[0]);
            order.RemoveAt(0);
        }
    }

    /// <summary>位图像素字节数（Bgra32 = 4 字节/像素；非 BitmapSource 返回 0）。</summary>
    private static long BitmapBytes(ImageSource src) =>
        src is BitmapSource b ? (long)b.PixelWidth * b.PixelHeight * 4 : 0;

    /// <summary>写入 base 缓存（调用方持 _baseCacheLock）：双上限（页数 8 / 字节 160MB），
    /// 超出时循环淘汰“页索引离刚渲染页最远”的项（对齐 KillerPDF：渲染围绕视口到达，
    /// 保留附近页比纯 LRU 更贴合滚动局部性）。至少保留刚写入的这一项。</summary>
    private void CacheBaseLocked(long key, ImageSource image, int pageIndex)
    {
        if (_baseCache.TryGetValue(key, out var old))
            _baseCacheBytes -= BitmapBytes(old);
        _baseCache[key] = image;
        _baseCacheBytes += BitmapBytes(image);
        Touch(_baseLruOrder, key);

        while (_baseCache.Count > 1
               && (_baseCache.Count > MaxCachedBasePages || _baseCacheBytes > MaxCachedBaseBytes))
        {
            long farthest = -1;
            long bestDistance = -1;
            foreach (var cachedKey in _baseCache.Keys)
            {
                if (cachedKey == key)
                    continue;
                long distance = Math.Abs(cachedKey / 4 - pageIndex);
                if (distance > bestDistance)
                {
                    bestDistance = distance;
                    farthest = cachedKey;
                }
            }
            if (farthest < 0)
                break;
            if (_baseCache.Remove(farthest, out var removed))
                _baseCacheBytes -= BitmapBytes(removed);
            _baseLruOrder.Remove(farthest);
        }
    }

    public void CloseDocument()
    {
        ClearCache();
        PdfPixelBufferPool.Trim();   // 文档关掉后备用像素块没人再用，立刻还给 GC
        lock (_pageSizeLock)
            _pageSizeCache.Clear();   // 页尺寸与文档绑定，换文档必须失效
        // 丢弃排队中的缩略图请求（换文档后旧请求不得混入），worker 无需停止：空队列时挂起。
        lock (_thumbQueueLock)
        {
            _thumbQueue.Clear();
            foreach (var tcs in _thumbInflight.Values)
                tcs.TrySetResult(null);
            _thumbInflight.Clear();
            _thumbFocusFirst = _thumbFocusLast = -1;
            _thumbWantStart = _thumbWantEnd = -1;
            _thumbInkVersions.Clear();
        }
        PdfiumInterop.MappedDocument? mapped;
        lock (PdfiumInterop.PdfiumLock)
        {
            var doc = _doc;
            _doc = IntPtr.Zero;
            mapped = _mappedDocument;
            _mappedDocument = null;
            if (doc != IntPtr.Zero)
                PdfiumInterop.FPDF_CloseDocument(doc);   // 先关文档，PDFium 才会停止回调
        }
        mapped?.Dispose();   // 映射与回调委托等文档关闭后再释放
        _pageCount = 0;
        _documentPath = null;
        _documentPassword = null;
    }

    public void Dispose() => CloseDocument();
}
