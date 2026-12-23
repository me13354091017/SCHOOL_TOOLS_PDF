using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SchoolPdf.Models;
using SchoolPdf.Services;
using SchoolPdf.Services.UInk;
using Microsoft.Win32;

namespace SchoolPdf.ViewModels;

/// <summary>文档打开时从墨迹库读出的待恢复数据（字节在后台块读，Stroke 反序列化由订阅方在 UI 线程做）。
/// Store 为 null 表示无库（新文档）：PageInks/BoardSlots/ViewState 为空，订阅方据此把画板重置为 1/1 空态。</summary>
public sealed record InkRestoreData(InkStoreService? Store, Dictionary<int, byte[]> PageInks,
    Dictionary<int, byte[]> BoardSlots, Dictionary<string, string> ViewState,
    Dictionary<int, List<UInkShape>>? PageShapes = null,
    Dictionary<int, List<UInkShape>>? BoardSlotShapes = null);

/// <summary>主视图模型：打开 PDF，按视口宽度渲染可见页（懒加载）。</summary>
public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private const int PageBufferSize = 2;              // 视口两侧的清晰 base 缓冲（±2 页）
    private const int PagePrefetchPages = 18;          // 视口前后预取页数（远景草稿精度）：打开后围绕所在页上下各 18 页
    private const int PagePrefetchPagesBigFile = 18;   // 超大文件同样按用户要求预取上下各 18 页（远景页为草稿宽度，内存可控）
    private const int DraftRenderWidth = 1024;         // 远景预取页草稿宽度：先占位不白屏，进入视口再升级
    private const int FullPreloadMaxPages = 100;       // ≤100 页且预算内才整份预热，更大一律窗口懒加载
    private const long LargeFileBytes = 200L * 1024 * 1024;   // 超过 200MB：分块读取 + 收窄预取 + 禁整份预热

    /// <summary>块级懒加载：视口外侧各预建几页的墨迹层（InkCanvas）。1 = 上下各一页，翻页不掉墨。</summary>
    private const int PageBlockPreload = 1;

    /// <summary>块级懒加载：超出视口 ±N 页的页块释放（回收 InkCanvas，只留等尺寸空占位）。</summary>
    private const int PageBlockRelease = 4;
    private const int PageVerticalMargin = 12;   // 页间距（对齐 KillerPDF：槽位底边 Margin 12px）
    private const int ThumbnailWidth = 140;
    private const int ThumbnailMargin = 10;
    private const int ThumbnailBufferSize = 4;
    private const int MaxRenderWidth = 4096;
    private const int MaxBaseWidth = 2048;   // KillerPDF 连续 base 预算
    private const int ScrollDebounceMs = 50;
    private const int ScrollIdleMs = 180;   // 滚动停止多久后恢复 HighQuality 重采样（比原来更快恢复清晰）
    private const double ScrollDraftThresholdPx = 24.0;   // 移动累计超过该距离才进入低清晰度拖动模式（小幅度移动不降清晰度）
    private const int ScrollAnchorGapMs = 180;            // 两次滚动间隔超过该值视为新一轮小移动，重新累计
    private const int SharpenDebounceMs = 200;  // 缩放停止后清晰延迟
    private const int ReleaseIdleMs = 1000;    // 无缩放/滚动空闲多久释放内存
    private const int OpenReadyPollMs = 100;      // 首屏就绪轮询间隔
    private const int OpenReadyTimeoutMs = 15000; // 就绪兜底时限：超时强制撤加载页（渲染失败不卡死）
    private const int OpenPreloadPollMs = 30;     // 打开预热轮询间隔（逐页推进进度）
    private const int OpenPreloadAhead = 3;       // 预热提前请求的页数（后台并行渲染）
    private const int OpenPreloadBudgetMs = 12000;        // 预热最多等多久：超大文档到点就放行，剩余页滚动时按需渲染
    private const long OpenPreloadBudgetBytes = 512L * 1024 * 1024;   // 预算内整份留存页位图（滚动不再闪白）
    private const int RebuildPageSliceMs = 8;     // 页面容器拆除/填充时间片：每片让帧一次，圆圈动画不冻结
    /// <summary>缩放倍率：每档固定 ×1.1，保证各倍率下滚轮手感一致。</summary>
    public const double ZoomStepFactor = 1.1;

    private readonly PdfRenderService _pdf = new();

    private int _viewportWidth = 800;
    private int _targetPageWidth = 760;
    private int _loadedStartIndex = -1;
    private int _loadedEndIndex = -1;
    private readonly HashSet<int> _pendingPageRenders = new();   // 页面渲染单飞去重（仅 UI 线程访问）
    private readonly Dictionary<int, CancellationTokenSource> _pageRenderCancels = new();   // 滚出缓冲即取消排队中的渲染
    private int _lastRequestFirst = -1;   // 最近一次 LoadPageImages 的可见范围与 needHi
    private int _lastRequestLast = -1;    // （完成回调据此重算该页当前期望宽度）
    private bool _lastRequestNeedHi;
    private int _thumbLoadedStartIndex = -1;
    private int _thumbLoadedEndIndex = -1;
    private int _firstVisiblePageIndex;
    private double _lastVerticalOffset;
    private double _lastViewportHeight;
    private double _dpiScale = 1.0;
    private DispatcherTimer? _scrollDebounceTimer;   // 滚动停止：只补 base，不清晰
    private DispatcherTimer? _sharpenTimer;          // 缩放停止：清晰当前页一次
    private DispatcherTimer? _releaseTimer;          // 空闲 1s：hi→base 释放内存
    private DispatcherTimer? _openReadyTimer;        // 打开预热轮询：逐页渲染并推进“已加载 k / N 页”
    private int _openReadyElapsedMs;                 // 已轮询时长（超时兜底）
    private int _openPreloadIndex;                   // 预热进度：下一张待确认就绪的页
    private int _openPreloadTotal;                   // 预热总页数（打开时的页数快照）
    private int _openPreloadKeep;                    // 超预算时保留最近多少页位图（0 = 不留，按常规滚动策略释放）
    private int _preloadPinnedCount;                 // 预算内整份留存的页数：这些页滚出缓冲区也不释放
    private int _openPreloadWindow;                  // 本次预热覆盖的页数（整份 = Pages.Count；大文档 = 目标页上下各 18 页窗口）
    private readonly List<int> _openPreloadOrder = new();   // 打开预热顺序：目标页优先，其后上下各 18 页
    private readonly HashSet<int> _openPreloadPageSet = new();   // 本次预热涉及的页索引（完成回调识别用）
    private int _openPreloadRangeStart;              // 预热覆盖的连续页范围（0-based，含）
    private int _openPreloadRangeEnd;                // 预热覆盖的连续页范围（0-based，含）
    private int _prefetchPages = PagePrefetchPages;   // 当前预取半径（超大文件收窄）
    private bool _isBigDocument;                      // ≥200MB：禁整份预热，走分块读取
    private int _lastCoreFirst = -1;                  // 最近一次 LoadPageImages 的"清晰区"范围（视口 ±2）
    private int _lastCoreLast = -1;
    private string _openProgressText = string.Empty; // 加载页文案（“已加载 12 / 30 页”）
    private bool _isPreloadingOpen;                  // 打开预热进行中：渲染完成直接落位，不受滚动窗口记账约束
    private readonly Dictionary<int, int> _preloadAttempts = new();   // 预热重试计数：坏页最多试 3 次，别刷屏也别卡住
    private bool _isRebuildingPages;                 // ReloadPages 进行中：Pages 与 _pageTopDips 处于不一致中间态，抑制滚动驱动处理
    private double _widthFit = 1.0;                  // 宽度适配系数：页面槽位固定，宽度变化只更新此系数（整层等比缩放）
    private readonly Dictionary<int, int> _pageRotations = new();   // 页索引 → 旋转角（0/90/180/270，仅非 0 记录；旋转只作用于当前页）
    private bool _zoomActive;                        // 缩放操作进行中（缩放引发的 ScrollChanged 不取消清晰）
    private bool _isZooming;                         // 缩放交互进行中：页面位图用 Linear 插值保证帧率
    private bool _isScrolling;                       // 滚动交互进行中（含惯性）：页面位图同样走 Linear 插值
    private DispatcherTimer? _scrollIdleTimer;       // 滚动停止 180ms：恢复 HighQuality
    private bool _hasScrollAnchor;                   // 本轮滚动累计起点是否有效
    private double _scrollAnchorHorizontal;          // 本轮滚动累计起点（水平）
    private double _scrollAnchorVertical;            // 本轮滚动累计起点（垂直）
    private long _scrollAnchorTick;                  // 上次滚动时刻（Environment.TickCount64）
    private int _motionDraftLo = -1;                 // 当前挂移动草稿缓存的连续页范围（只给视口附近挂，避免全文档建缓存卡顿）
    private int _motionDraftHi = -1;                 // 同上
    private int _highlightedThumbIndex = -1;         // 当前缩略图高亮索引（增量更新，避免每次遍历全部缩略图）
    private readonly HashSet<int> _loadedBlockPages = new();   // 已实例化墨迹层的页（避免每帧遍历全部 Pages）
    private int _lastRangeFirst = -1;                // 上次可见范围（检测"有页退出视口"）
    private int _lastRangeLast = -1;
    private double[] _pageTopDips = Array.Empty<double>();   // 页面顶部 DIP 前缀和（未缩放，供二分找可见页）
    private double[] _thumbTopDips = Array.Empty<double>();  // 缩略图顶部 DIP 前缀和（供二分找可见缩略图）
    private double _thumbItemChrome = ThumbnailMargin;       // 每项图片外的布局高度（ExtentHeight 实测；ThumbnailMargin 作布局未就绪时的回退）

    public ObservableCollection<PageModel> Pages { get; } = new();
    public ObservableCollection<ThumbnailModel> Thumbnails { get; } = new();

    /// <summary>当前页的完整级多 Device 副屏表面（full-layers-devices D2 等），在右侧副屏栏独立显示。</summary>
    public ObservableCollection<UInkSurface> SecondarySurfaces { get; } = new();
    public bool HasSecondarySurfaces => SecondarySurfaces.Count > 0;

    /// <summary>标准级 PPT 保留页（pageState=1）：不进入正常页序，在主界面“保留页”栏单独预览。</summary>
    public ObservableCollection<PageModel> RetainedPages { get; } = new();
    public bool HasRetainedPages => RetainedPages.Count > 0;

    /// <summary>刷新当前页的多设备副屏与全文档保留页预览。</summary>
    private void RefreshUInkAuxiliaryViews()
    {
        SecondarySurfaces.Clear();
        if (_firstVisiblePageIndex >= 0 && _firstVisiblePageIndex < Pages.Count
            && Pages[_firstVisiblePageIndex].UInkComposition is { } comp)
        {
            foreach (var surface in comp.Surfaces)
                if (surface.Kind == "Secondary")
                    SecondarySurfaces.Add(surface);
        }
        OnPropertyChanged(nameof(HasSecondarySurfaces));

        var retained = Pages.Where(p => p.UInkIsRetained).ToList();
        if (!RetainedPages.SequenceEqual(retained))
        {
            RetainedPages.Clear();
            foreach (var page in retained)
                RetainedPages.Add(page);
        }
        OnPropertyChanged(nameof(HasRetainedPages));
    }

    /// <summary>打印窗口按页取原始 PDF 尺寸与高分辨率位图；只读，不转移所有权。</summary>
    internal PdfRenderService PdfRender => _pdf;

    /// <summary>墨迹批注工具状态 + 全局撤销栈（GetPageStrokes 由构造器注入）。</summary>
    public InkToolViewModel InkTool { get; } = new();

    public ICommand OpenPdfCommand { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand GoToPreviousPageCommand { get; }
    public ICommand GoToNextPageCommand { get; }
    public ICommand GoHomeCommand { get; }
    public ICommand OpenSettingsCommand { get; }
    public ICommand CloseSettingsCommand { get; }

    /// <summary>应用设置（加载自用户数据目录 Settings.json，由设置面板绑定修改）。</summary>
    public AppSettings Settings { get; }

    /// <summary>当前打开的 PDF 完整路径（无文档时为 null）。供“上次关闭位置”记忆使用。</summary>
    public string? DocumentPath => _pdf.DocumentPath;

    private bool _hasPdf;

    public bool HasPdf
    {
        get => _hasPdf;
        private set
        {
            if (SetField(ref _hasPdf, value))
            {
                OnPropertyChanged(nameof(IsToolbarVisible));
                OnPropertyChanged(nameof(IsInkBarVisible));
                OnPropertyChanged(nameof(InkDisplayScale));
                OnPropertyChanged(nameof(WindowTitle));
            }
        }
    }

    /// <summary>顶部工具栏是否可见（有 PDF、不在打开加载中；设置页打开时不硬切隐藏，由不透明覆盖层
    /// 盖住工具栏，与画板飞入一致；加载页为纯云母，白色顶栏在此期间必须隐藏）。</summary>
    public bool IsToolbarVisible => HasPdf && !IsOpeningPdf;

    private string _pdfName = string.Empty;

    /// <summary>当前文档来自的 .uink 源文件（用于完整保存保留 GUID、另存为新逻辑文件换 Header.guid）。</summary>
    public string? CurrentUInkSourcePath { get; private set; }
    /// <summary>当前 UInk 文档含有回退/未知/损坏内容：覆盖源文件前必须明确确认，默认另存。</summary>
    public bool CurrentUInkNeedsSaveAs { get; private set; }
    private UInkSerializer.UInkFileIdentity? _currentUInkIdentity;

    /// <summary>非模态提示（外部 UInk 含回退/损坏内容时由主窗口用浮动提示显示，不阻塞打开）。</summary>
    public event Action<string>? UInkNotice;

    /// <summary>当前 PDF 文件名（不含扩展名），用于窗口标题；无文档时为空。</summary>
    public string PdfName
    {
        get => _pdfName;
        private set
        {
            if (SetField(ref _pdfName, value))
                OnPropertyChanged(nameof(WindowTitle));
        }
    }

    /// <summary>窗口标题（按状态动态，当前页面在前、应用名在后）：正在打开 &gt; 应用设置 &gt; PDF 名 &gt; 欢迎。</summary>
    public string WindowTitle =>
        IsOpeningPdf ? "正在打开 - SCHOOL_TOOLS_PDF"
        : IsSettingsVisible ? "应用设置 - SCHOOL_TOOLS_PDF"
        : IsPptWorkspaceVisible ? $"{PptFileName} - SCHOOL_TOOLS_PDF"
        : IsVideoWorkspaceVisible ? $"{VideoFileName} - SCHOOL_TOOLS_PDF"
        : HasPdf ? $"{PdfName} - SCHOOL_TOOLS_PDF"
        : "欢迎 - SCHOOL_TOOLS_PDF";

    // ══ 测试功能：视频播放与截图批注 ══

    /// <summary>设置里的“视频播放”开关（测试功能）；切换即保存。</summary>
    public bool IsVideoPlaybackEnabled
    {
        get => Settings.IsVideoPlaybackEnabled;
        set
        {
            if (Settings.IsVideoPlaybackEnabled == value)
                return;
            Settings.IsVideoPlaybackEnabled = value;
            SettingsService.Save(Settings);
            OnPropertyChanged();
        }
    }

    private bool _isVideoWorkspaceVisible;
    /// <summary>视频播放工作区是否显示（与 PDF 内容互斥）。</summary>
    public bool IsVideoWorkspaceVisible
    {
        get => _isVideoWorkspaceVisible;
        set
        {
            if (SetField(ref _isVideoWorkspaceVisible, value))
            {
                OnPropertyChanged(nameof(IsInkBarVisible));
                OnPropertyChanged(nameof(InkDisplayScale));
                OnPropertyChanged(nameof(WindowTitle));
            }
        }
    }

    private string _videoFileName = string.Empty;
    public string VideoFileName
    {
        get => _videoFileName;
        private set
        {
            if (SetField(ref _videoFileName, value))
                OnPropertyChanged(nameof(WindowTitle));
        }
    }

    /// <summary>浮动批注栏是否显示：打开 PDF、视频工作区（含截图批注）或 PPT 放映工作区时保留。</summary>
    public bool IsInkBarVisible => HasPdf || IsVideoWorkspaceVisible || IsPptWorkspaceVisible;

    /// <summary>视频画面截取的待批注页集合（仅当前会话，不写侧车）。</summary>
    public ObservableCollection<PageModel> VideoScreenshots { get; } = new();

    private PageModel? _currentVideoScreenshot;
    public PageModel? CurrentVideoScreenshot
    {
        get => _currentVideoScreenshot;
        set
        {
            if (SetField(ref _currentVideoScreenshot, value))
                OnPropertyChanged(nameof(HasVideoScreenshot));
        }
    }
    public bool HasVideoScreenshot => CurrentVideoScreenshot != null;

    /// <summary>视频工作区需要释放播放器和截图资源（回到主页/打开 PDF/更换视频前触发）。</summary>
    public event Action? VideoWorkspaceCloseRequested;

    private double _videoAnnotationScale = 1.0;
    /// <summary>视频截图批注层的显示缩放（由 Viewbox 实际比例计算）。</summary>
    public double VideoAnnotationScale
    {
        get => _videoAnnotationScale;
        set
        {
            if (SetField(ref _videoAnnotationScale, value))
                OnPropertyChanged(nameof(InkDisplayScale));
        }
    }

    /// <summary>当前墨迹面实际显示缩放：PDF 用页面缩放，视频截图/PPT 放映批注用 LayoutTransform 缩放。</summary>
    public double InkDisplayScale => IsPptWorkspaceVisible ? PptAnnotationScale : IsVideoWorkspaceVisible ? VideoAnnotationScale : DisplayScale;

    public void EnterVideoWorkspace(string fileName)
    {
        IsSettingsVisible = false;
        VideoFileName = fileName;
        IsVideoWorkspaceVisible = true;
    }

    public void ExitVideoWorkspace()
    {
        VideoScreenshots.Clear();
        CurrentVideoScreenshot = null;
        IsVideoWorkspaceVisible = false;
        VideoFileName = string.Empty;
        VideoAnnotationScale = 1.0;
    }

    // ══ 测试功能：PPT 放映与批注 ══

    /// <summary>设置里的“PPT 放映”开关（测试功能）；切换即保存。</summary>
    public bool IsPptPlaybackEnabled
    {
        get => Settings.IsPptPlaybackEnabled;
        set
        {
            if (Settings.IsPptPlaybackEnabled == value)
                return;
            Settings.IsPptPlaybackEnabled = value;
            SettingsService.Save(Settings);
            OnPropertyChanged();
        }
    }

    private bool _isPptWorkspaceVisible;
    /// <summary>PPT 放映工作区是否显示（与 PDF/视频内容互斥）。</summary>
    public bool IsPptWorkspaceVisible
    {
        get => _isPptWorkspaceVisible;
        set
        {
            if (SetField(ref _isPptWorkspaceVisible, value))
            {
                OnPropertyChanged(nameof(IsInkBarVisible));
                OnPropertyChanged(nameof(InkDisplayScale));
                OnPropertyChanged(nameof(WindowTitle));
            }
        }
    }

    private string _pptFileName = string.Empty;
    public string PptFileName
    {
        get => _pptFileName;
        private set
        {
            if (SetField(ref _pptFileName, value))
                OnPropertyChanged(nameof(WindowTitle));
        }
    }

    /// <summary>PPT 放映各页（每页一张幻灯片位图 + 独立墨迹批注；仅当前会话，不写侧车）。</summary>
    public ObservableCollection<PageModel> PptSlides { get; } = new();

    private PageModel? _currentPptSlide;
    public PageModel? CurrentPptSlide
    {
        get => _currentPptSlide;
        set
        {
            if (SetField(ref _currentPptSlide, value))
                OnPropertyChanged(nameof(HasPptSlide));
        }
    }
    public bool HasPptSlide => CurrentPptSlide != null;

    /// <summary>PPT 工作区需要释放幻灯片位图与批注画布跟踪（回到主页/打开 PDF/更换文件前触发）。</summary>
    public event Action? PptWorkspaceCloseRequested;

    private double _pptAnnotationScale = 1.0;
    /// <summary>PPT 放映批注层的显示缩放（LayoutTransform 实际比例）。</summary>
    public double PptAnnotationScale
    {
        get => _pptAnnotationScale;
        set
        {
            if (SetField(ref _pptAnnotationScale, value))
                OnPropertyChanged(nameof(InkDisplayScale));
        }
    }

    public void EnterPptWorkspace(string fileName)
    {
        IsSettingsVisible = false;
        PptFileName = fileName;
        IsPptWorkspaceVisible = true;
    }

    public void ExitPptWorkspace()
    {
        PptSlides.Clear();
        CurrentPptSlide = null;
        IsPptWorkspaceVisible = false;
        PptFileName = string.Empty;
        PptAnnotationScale = 1.0;
    }

    private bool _isOpenOpeningPdf;

    /// <summary>打开 PDF 进行中（全屏加载页显隐）。</summary>
    public bool IsOpeningPdf
    {
        get => _isOpenOpeningPdf;
        set
        {
            if (SetField(ref _isOpenOpeningPdf, value))
            {
                OnPropertyChanged(nameof(WindowTitle));
                OnPropertyChanged(nameof(IsToolbarVisible));
            }
        }
    }

    /// <summary>加载页进度文案：为空时显示“正在打开”，预热阶段是“已加载 k / N 页”。</summary>
    public string OpenProgressText
    {
        get => string.IsNullOrEmpty(_openProgressText) ? "正在打开" : _openProgressText;
        private set => SetField(ref _openProgressText, value);
    }

    /// <summary>后台预热是否仍在进行（加载页已撤但剩余页还在预热）；冒烟自检用来等待整份预热收尾。</summary>
    public bool IsPreloadingOpen => _isPreloadingOpen;

    public int TotalPages => Pages.Count;

    /// <summary>正常页序页数：排除标准级 PPT 保留页。</summary>
    public int NormalPageCount => Pages.Count(p => !p.UInkIsRetained);

    /// <summary>当前页在正常页序中的 1-based 页码（排除保留页）。</summary>
    public int CurrentNormalPage
    {
        get
        {
            if (_firstVisiblePageIndex < 0 || _firstVisiblePageIndex >= Pages.Count)
                return 1;
            int n = 0;
            for (int i = 0; i <= _firstVisiblePageIndex && i < Pages.Count; i++)
                if (!Pages[i].UInkIsRetained) n++;
            return Math.Max(1, n);
        }
    }

    /// <summary>当前可见首页（1-based），滚动/跳页后更新。</summary>
    public int CurrentPage => _firstVisiblePageIndex + 1;

    /// <summary>页码输入框文本（常驻输入框，双向绑定）。</summary>
    private string _pageNumberText = "1";

    public string PageNumberText
    {
        get => _pageNumberText;
        set => SetField(ref _pageNumberText, value);
    }

    private bool _isThumbnailPanelVisible;

    /// <summary>缩略图侧栏是否展开。</summary>
    public bool IsThumbnailPanelVisible
    {
        get => _isThumbnailPanelVisible;
        set => SetField(ref _isThumbnailPanelVisible, value);
    }

    private bool _isSettingsVisible;

    /// <summary>设置覆盖层是否显示（切换时通知窗口标题）。</summary>
    public bool IsSettingsVisible
    {
        get => _isSettingsVisible;
        set
        {
            if (SetField(ref _isSettingsVisible, value))
            {
                OnPropertyChanged(nameof(WindowTitle));
            }
        }
    }

    /// <summary>跳页滚动回调（1-based），由 MainWindow 注入实际滚动实现。</summary>
    public Action<int>? RequestScrollToPage { get; set; }

    /// <summary>滚动到指定垂直偏移（布局坐标），由 MainWindow 注入实际滚动实现（宽度变化保持页内位置用）。</summary>
    public Action<double>? RequestScrollToOffset { get; set; }

    /// <summary>恢复文档显示滚动位置（offset + 页码回退），由 MainWindow 注入（Loaded 时机调用，内部 UpdateLayout）。</summary>
    public Action<double, int>? RequestRestoreScroll { get; set; }

    /// <summary>浮动通知回调（消息 + 严重级别），由 MainWindow 注入 ShowFloatingTip。</summary>
    public Action<string, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity>? ShowTip { get; set; }

    // ══ 墨迹持久化（D8：VM 只发事件，flush/恢复实现在 MainWindow）══
    /// <summary>当前文档的墨迹库（仅 UI 线程读写；打开后台块返回后赋值，关闭时随 DocumentClosing 置 null）。</summary>
    public InkStoreService? InkStore { get; set; }

    /// <summary>文档打开代际：每次打开/回主页自增；后台侧车晚到时按它校验，换文档后丢弃不串数据。</summary>
    private int _openGeneration;
    private TaskCompletionSource<bool>? _openFirstScreenSignal;   // 首屏就绪信号：侧车哈希/尺寸全量扫描都等首屏后再跑

    /// <summary>最近一次打开流程的“墨迹/侧车恢复”任务（首屏 PDF 先显示，侧车在后台继续恢复）。</summary>
    private Task _sidecarRestoreTask = Task.CompletedTask;
    internal Task SidecarRestoreTask => _sidecarRestoreTask;

    /// <summary>保存到原 PDF 后重开时要原样保留的菜单/显示状态（颜色、粗细、页签、缩放、滚动位置……）。</summary>
    private Dictionary<string, string>? _preserveViewStateOnNextOpen;

    /// <summary>由 MainWindow 注入：取当前 view_state 全量表（保存重开时保留画笔颜色等状态用；须 UI 线程调用）。</summary>
    public Func<Dictionary<string, string>>? BuildViewStateSnapshot { get; set; }

    /// <summary>批注已烘焙进 PDF 文件（此时页模型/侧车里的旧矢量墨迹应清掉，重开只显示烘焙结果）。</summary>
    public event Action? DocumentBaked;

    private static readonly Dictionary<string, string> EmptyViewState = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>文档即将关闭/切换（GoHome 最开头与 OpenPdf 选定新文件后触发）：订阅方 flush 旧库。</summary>
    public event Action? DocumentClosing;

    /// <summary>文档打开完成（ReloadPages 之后触发）：订阅方恢复 PDF 页墨迹与画板（分帧执行，await 完成 = 墨迹全部就位）。</summary>
    public event Func<InkRestoreData, Task>? DocumentOpened;

    /// <summary>导入 UInk 替换了当前 PDF 页的墨迹/图形：订阅方把全部页标脏并刷新缩略图/落盘，避免旧侧车残留。</summary>
    public event Action? PagesInkReplaced;

    /// <summary>通知订阅方当前页墨迹/图形已被整体替换（导入 UInk 后调用）。</summary>
    public void NotifyPagesInkReplaced() => PagesInkReplaced?.Invoke();

    /// <summary>立即停止墨迹持久化（关闭"自动保存"开关时调用）：flush 当前库并置空（完全停用，E1）。</summary>
    public void StopInkPersistence()
    {
        DocumentClosing?.Invoke();
        InkStore = null;
    }

    private double _zoomLevel = 1.0;

    /// <summary>页面缩放级别（0.05x ~ 5x）。缩放过程中仅由 ScaleTransform 即时缩放（禁止清晰渲染），
    /// 停止 50ms 后清晰当前页一次，1s 无操作后释放 hi 内存。</summary>
    public double ZoomLevel
    {
        get => _zoomLevel;
        set
        {
            if (SetField(ref _zoomLevel, Math.Clamp(value, 0.05, 5.0)))
            {
                OnPropertyChanged(nameof(DisplayScale));
                ScheduleSharpen();
            }
        }
    }

    /// <summary>缩放交互进行中：页面位图用低质量插值（Linear）保证帧率，停止后恢复 HighQuality。</summary>
    public bool IsZooming
    {
        get => _isZooming;
        set
        {
            if (SetField(ref _isZooming, value))
            {
                OnPropertyChanged(nameof(IsInteracting));
                UpdateMotionDraft();
            }
        }
    }

    /// <summary>滚动交互进行中（含惯性滚动）：期间页面位图同样走 Linear 插值，停下 260ms 复原。
    /// 3000~4000 px 宽的整页位图在每帧用 HighQuality 重采样，是长文档滚动掉帧的主要来源。</summary>
    public bool IsScrolling
    {
        get => _isScrolling;
        private set
        {
            if (SetField(ref _isScrolling, value))
            {
                OnPropertyChanged(nameof(IsInteracting));
                UpdateMotionDraft();
            }
        }
    }

    /// <summary>缩放或滚动任一进行中：XAML 据此在 HighQuality / Linear 之间切换位图重采样质量。</summary>
    public bool IsInteracting => _isZooming || _isScrolling;

    /// <summary>移动期间降低显示清晰度：只给视口上下各 2 页挂低分辨率 BitmapCache（原有实现遍历整份文档，
    /// 几百页文档每次拖动开始/结束都要改数百个绑定并创建缓存，是拖动卡顿与反应慢的主因）。
    /// XAML 据此挂/撤缓存，移动时流畅，静止后恢复高清。</summary>
    private void UpdateMotionDraft()
    {
        if (!IsInteracting || !HasPdf || Pages.Count == 0)
        {
            ClearMotionDraftRange();
            return;
        }
        int first = 0, last = 0;
        if (_lastViewportHeight > 0)
            (first, last) = GetVisiblePageRange(_lastVerticalOffset, _lastViewportHeight);
        int lo = Math.Max(0, Math.Min(first, Pages.Count - 1) - 2);
        int hi = Math.Min(Pages.Count - 1, Math.Max(last, 0) + 2);
        ApplyMotionDraftRange(lo, hi);
    }

    private void ApplyMotionDraftRange(int lo, int hi)
    {
        if (lo == _motionDraftLo && hi == _motionDraftHi)
            return;
        if (_motionDraftLo >= 0)
        {
            int oldHi = Math.Min(_motionDraftHi, Pages.Count - 1);
            for (int i = _motionDraftLo; i <= oldHi; i++)
            {
                if ((i < lo || i > hi) && Pages[i].IsMotionDraft)
                    Pages[i].IsMotionDraft = false;
            }
        }
        for (int i = lo; i <= hi; i++)
        {
            bool was = _motionDraftLo >= 0 && i >= _motionDraftLo && i <= _motionDraftHi;
            if (!was && !Pages[i].IsMotionDraft)
                Pages[i].IsMotionDraft = true;
        }
        _motionDraftLo = lo;
        _motionDraftHi = hi;
    }

    private void ClearMotionDraftRange()
    {
        if (_motionDraftLo >= 0 && Pages.Count > 0)
        {
            int hi = Math.Min(_motionDraftHi, Pages.Count - 1);
            for (int i = _motionDraftLo; i <= hi; i++)
            {
                if (Pages[i].IsMotionDraft)
                    Pages[i].IsMotionDraft = false;
            }
        }
        _motionDraftLo = _motionDraftHi = -1;
    }

    /// <summary>滚动活动打点：真实拖动（累计位移越过阈值）才进入低清晰度模式，并刷新 180ms 空闲计时。</summary>
    private void MarkScrollActivity()
    {
        if (!_isScrolling)
            IsScrolling = true;
        RefreshScrollIdle();
    }

    private void RefreshScrollIdle()
    {
        _scrollIdleTimer ??= CreateScrollIdleTimer();
        _scrollIdleTimer.Stop();
        _scrollIdleTimer.Start();
    }

    /// <summary>ScrollChanged 上报：累计位移超过 ScrollDraftThresholdPx 才触发降清晰度，小幅度移动不模糊；
    /// 越过阈值的那一帧立即生效，不额外等待，保证拖动响应的及时性。</summary>
    public void NotifyViewportMotion(double horizontalOffset, double verticalOffset)
    {
        if (!HasPdf)
            return;
        // 缩放补偿/打开恢复/换页定位产生的 ScrollChanged 不算拖动；清空起点，避免后续小移动误累计。
        if (_zoomActive || IsOpeningPdf)
        {
            _hasScrollAnchor = false;
            return;
        }
        long now = Environment.TickCount64;
        if (!_hasScrollAnchor || now - _scrollAnchorTick > ScrollAnchorGapMs)
        {
            _hasScrollAnchor = true;
            _scrollAnchorHorizontal = horizontalOffset;
            _scrollAnchorVertical = verticalOffset;
        }
        _scrollAnchorTick = now;
        double dx = horizontalOffset - _scrollAnchorHorizontal;
        double dy = verticalOffset - _scrollAnchorVertical;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        if (_isScrolling)
            RefreshScrollIdle();
        else if (distance >= ScrollDraftThresholdPx)
            MarkScrollActivity();
    }

    private DispatcherTimer CreateScrollIdleTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ScrollIdleMs) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _hasScrollAnchor = false;
            _scrollAnchorTick = 0;
            IsScrolling = false;
        };
        return timer;
    }

    /// <summary>实际显示比例 = 用户缩放 × 宽度适配（KillerPDF 槽位固定 + 整层等比缩放）。
    /// 页面尺寸固定不重建，宽度变化只改 _widthFit → 无占位闪动。</summary>
    public double DisplayScale => _zoomLevel * _widthFit;

    /// <summary>高 DPI 缩放系数（由 MainWindow 注入），用于决定渲染分辨率。</summary>
    public double DpiScale
    {
        get => _dpiScale;
        set => SetField(ref _dpiScale, value);
    }

    /// <summary>渲染宽度：随 DisplayScale 与 DPI 增大（缩小不降级），上限 MaxRenderWidth。</summary>
    private int GetRenderWidth(int pageWidth) =>
        Math.Min(MaxRenderWidth, (int)Math.Round(pageWidth * _dpiScale * Math.Max(1.0, DisplayScale)));

    /// <summary>base 渲染宽度：不随缩放，上限 MaxBaseWidth（供回扫/缩小时快速显示并进 LRU）。</summary>
    private int GetBaseWidth(int pageWidth) =>
        Math.Min(MaxBaseWidth, (int)Math.Round(pageWidth * _dpiScale));

    /// <summary>滚动停止去抖：只补缺失页的模糊 base，不渲染清晰位图（滚动不清晰）。</summary>
    /// <summary>块级懒加载：只让视口附近页实例化墨迹层（InkCanvas），远处页回到空占位。
    /// 打开几百页文档时不必一次建几百个画布；滚到附近补建、滚远释放，滚动与切换页几乎零等待。</summary>
    private void UpdateLoadedBlocks(int first, int last)
    {
        if (!HasPdf || Pages.Count == 0 || first < 0)
            return;

        int keepLo = Math.Max(0, first - PageBlockPreload);
        int keepHi = Math.Min(Pages.Count - 1, last + PageBlockPreload);
        for (int i = keepLo; i <= keepHi; i++)
        {
            if (!Pages[i].IsBlockLoaded)
            {
                Pages[i].IsBlockLoaded = true;      // 触发模板切换 → 建 InkCanvas（绑定同一份 Strokes）
                _loadedBlockPages.Add(i);
            }
        }

        int releaseLo = Math.Max(0, first - PageBlockRelease);
        int releaseHi = Math.Min(Pages.Count - 1, last + PageBlockRelease);
        if (_loadedBlockPages.Count > 0)
        {
            foreach (int i in _loadedBlockPages.ToArray())
            {
                if (i >= 0 && i < Pages.Count && (i < releaseLo || i > releaseHi))
                {
                    if (Pages[i].IsBlockLoaded)
                        Pages[i].IsBlockLoaded = false;     // 释放：墨水在 PageModel.Strokes 里，画布只是视图
                    _loadedBlockPages.Remove(i);
                }
            }
        }
    }

    private void ScheduleScrollRender(bool pageExited)
    {
        if (IsOpeningPdf)
            return;
        // 缩放引发的变化：滚动 debounce 与 1s 释放交给缩放路径（sharpen/release），此处不重复处理，
        // 避免缩放每 tick 重启计时器并叠加 base 补渲染。
        if (_zoomActive)
            return;
        // 真实用户滚动会取消待执行的清晰（缩放停止后的 sharpen 已由 OnSharpenTick 消费）。
        _sharpenTimer?.Stop();
        // 有页面退出视口才计 1s 释放；否则不重启（避免无谓释放/计时）。
        if (pageExited)
            RestartReleaseTimer();
        if (_scrollDebounceTimer == null)
        {
            _scrollDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ScrollDebounceMs) };
            _scrollDebounceTimer.Tick += OnScrollDebounceTick;
        }
        _scrollDebounceTimer.Stop();
        _scrollDebounceTimer.Start();
    }

    private void OnScrollDebounceTick(object? sender, EventArgs e)
    {
        _scrollDebounceTimer!.Stop();
        if (!HasPdf || Pages.Count == 0 || _lastViewportHeight <= 0)
            return;
        var (first, last) = GetVisiblePageRange(_lastVerticalOffset, _lastViewportHeight);
        // 滚动停止后：补缺失 base；视口内页面（含部分可见）处于放大状态且没有清晰位图的直接补 hi
        // （不再等成为"当前页"）；未放大时 needHi=false 自动走 base，零额外开销。
        LoadPageImages(first, last, needHiInViewport: true);
        UpdateLoadedBlocks(first, last);   // 滚动停下：补建视口附近页的墨迹层
        RestartReleaseTimer();   // 清晰后重新计 1s 空闲，避免立即释放
    }

    /// <summary>缩放停止后清晰当前页一次（缩放过程中只 ScaleTransform，禁止清晰渲染）。</summary>
    private void ScheduleSharpen()
    {
        IsZooming = true;        // 进入缩放交互：页面位图切 Linear 插值，保证每帧重采样流畅
        RestartReleaseTimer();   // 每次缩放重置 1s 空闲计时
        _zoomActive = true;      // 缩放进行中：由缩放引发的 ScrollChanged 不取消清晰
        _sharpenTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SharpenDebounceMs) };
        _sharpenTimer.Stop();
        _sharpenTimer.Tick -= OnSharpenTick;
        _sharpenTimer.Tick += OnSharpenTick;
        _sharpenTimer.Start();
    }

    private void OnSharpenTick(object? sender, EventArgs e)
    {
        _sharpenTimer!.Stop();
        _sharpenTimer.Tick -= OnSharpenTick;
        _zoomActive = false;   // 缩放已停止，后续滚动视为真实滚动
        IsZooming = false;     // 缩放停止：恢复 HighQuality，之后显示新 hi 位图即为清晰
        if (!HasPdf || Pages.Count == 0 || _lastViewportHeight <= 0)
            return;
        var (first, last) = GetVisiblePageRange(_lastVerticalOffset, _lastViewportHeight);
        LoadPageImages(first, last, needHiInViewport: true);   // 视口内页面直接清晰
        RestartReleaseTimer();                                // 清晰完成后再计 1s 空闲
    }

    /// <summary>重启 1s 空闲释放计时：无缩放/滚动后把 hi 换回 base，释放大图内存。</summary>
    private void RestartReleaseTimer()
    {
        if (_releaseTimer == null)
        {
            _releaseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ReleaseIdleMs) };
            _releaseTimer.Tick += OnReleaseTick;
        }
        _releaseTimer.Stop();
        _releaseTimer.Start();
    }

    private void OnReleaseTick(object? sender, EventArgs e)
    {
        _releaseTimer!.Stop();
        // 低优先级：等 UI 空闲再执行释放，避免阻塞渲染帧（WPF Dispatcher 支持该优先级）。
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(ReleaseVisibleHiToBase));
    }

    /// <summary>空闲释放：把可见页±缓冲中的 hi 位图换回 base（LRU 命中复用）。
    /// 视口内页面全部保留 hi 清晰（"进入视口就清晰"策略下 1s 空闲不清糊）；仅释放滚出视口的旧 hi 大图。</summary>
    private void ReleaseVisibleHiToBase()
    {
        if (!HasPdf || Pages.Count == 0)
            return;
        var (first, last) = GetVisiblePageRange(_lastVerticalOffset, _lastViewportHeight);
        int start = Math.Max(0, first - PageBufferSize);
        int end = Math.Min(Pages.Count - 1, last + PageBufferSize);
        for (int i = start; i <= end; i++)
        {
            if (i >= first && i <= last)
                continue;                              // 视口内全部保留 hi，不清糊
            var page = Pages[i];
            if (page.Image is not BitmapSource bmp)
                continue;
            int baseW = GetBaseWidth(page.Width);
            if (bmp.PixelWidth > baseW)                // 是 hi：换回 base 释放大图（后台渲染，完成回调回填）
                StartPageRender(i, wantHi: false);
        }
    }

    /// <summary>视口宽度变化：槽位固定（页面尺寸永不重建），只更新宽度适配系数 WidthFit，
    /// 由整层 LayoutTransform=DisplayScale 等比缩放（对齐 KillerPDF lite 宽度适配）。
    /// 同一内容按比例保持在视口内 → 无旧尺寸占位、无闪动；渲染由滚动去抖驱动。</summary>
    public int ViewportWidth
    {
        get => _viewportWidth;
        set
        {
            if (!SetField(ref _viewportWidth, value) || !HasPdf)
                return;
            double newFit = Math.Clamp((_viewportWidth - 40.0) / Math.Max(1, _targetPageWidth), 0.15, 5.0);
            if (Math.Abs(newFit - _widthFit) < 1e-6)
                return;
            double ratio = newFit / _widthFit;
            _widthFit = newFit;
            OnPropertyChanged(nameof(DisplayScale));
            // 整层等比缩放：同一内容保持在视口内（比例精确，无重建、无占位闪动）。
            if (_lastViewportHeight > 0 && Pages.Count > 0)
                RequestScrollToOffset?.Invoke(_lastVerticalOffset * ratio);
        }
    }

    public MainViewModel()
    {
        _pdf.ThumbnailInkProvider = GetThumbnailInk;   // 缩略图墨迹复合：渲染请求入队时采集该页笔画快照
        OpenPdfCommand = new RelayCommand(OpenPdf);
        ZoomInCommand = new RelayCommand(() => ZoomBy(ZoomStepFactor));
        ZoomOutCommand = new RelayCommand(() => ZoomBy(1.0 / ZoomStepFactor));
        GoToPreviousPageCommand = new RelayCommand(GoToPreviousPage);
        GoToNextPageCommand = new RelayCommand(GoToNextPage);
        GoHomeCommand = new RelayCommand(GoHome);
        OpenSettingsCommand = new RelayCommand(() => IsSettingsVisible = true);
        CloseSettingsCommand = new RelayCommand(() => IsSettingsVisible = false);
        Settings = SettingsService.Load();
        ApplyDefaultInkOptions();   // 「默认选项」作为启动初始值（打开文档后由 ApplyDocumentMenuState 按文档记忆覆盖）
        InkTool.IsStrokeEraser = Settings.EraserModeByStrokeSetting;   // 橡皮模式（面积擦/墨迹擦）恢复
        InkTool.IsSpeedEraser = false;                                  // 笔速橡皮已移除：强制关闭（兼容旧设置残留）
        Settings.SpeedEraserEnabled = false;
        // 恢复上次批注墨迹选项（LoadFromSettings：装入各类型记忆并按记忆页签类型装入活动值）
        InkTool.FitToCurve = Settings.IsFitToCurve;
        InkTool.IsUselightThemeColor = Settings.UseLightThemeColor;
        InkTool.LoadFromSettings(Settings);
    }

    /// <summary>另存为带批注的 PDF（不改原文件）。返回写入页数。</summary>
    internal async Task<int> SaveAnnotatedCopyAsync(string targetPath)
    {
        if (!HasPdf || Pages.Count == 0)
            return 0;
        var overlays = new List<PdfInkOverlay>();
        foreach (var page in Pages)
        {
            if (page.Strokes.Count == 0 && page.Shapes.Count == 0)
                continue;
            if (page.ContentWidth <= 0 || page.ContentHeight <= 0)
                throw new InvalidOperationException($"第 {page.PageIndex + 1} 页尚未准备好，暂时无法另存。");
            overlays.Add(PdfRenderService.RenderInkOverlay(page));
        }
        await Task.Run(() => _pdf.SaveDocumentAsWithInk(overlays, targetPath));
        return overlays.Count;
    }

    /// <summary>生成单文件 .uink：整份 PDF 的原始字节 + 全部页面墨迹一起打包。
    /// PDF 放进 Header Extension.extra，打开时优先还原原 PDF；旧版 .uink 仍按空白画布打开。</summary>
    internal async Task<byte[]> BuildUInkPackageAsync(int formatVersion = UInkSerializer.VersionIccCe,
        string? targetPath = null)
    {
        if (!HasPdf || Pages.Count == 0)
            throw new InvalidOperationException("还没有打开 PDF。");
        string pdfFileName = (string.IsNullOrWhiteSpace(PdfName) ? "document" : PdfName) + ".pdf";
        byte[] pdfBytes = await Task.Run(() => _pdf.ExtractDocumentBytes());
        bool looksPdf = false;
        int scan = Math.Min(1024, pdfBytes.Length - 5);
        for (int i = 0; i <= scan; i++)
        {
            if (pdfBytes[i] == (byte)'%' && pdfBytes[i + 1] == (byte)'P'
                && pdfBytes[i + 2] == (byte)'D' && pdfBytes[i + 3] == (byte)'F'
                && pdfBytes[i + 4] == (byte)'-')
            {
                looksPdf = true;
                break;
            }
        }
        if (!looksPdf)
            throw new InvalidOperationException("当前 PDF 数据不是有效的 PDF 文件，已取消保存。");
        var (identity, newLogicalFile) = ResolveUInkIdentityForTarget(targetPath);
        return UInkSerializer.Build(Pages, PdfName, pdfBytes, pdfFileName, _pdf.DocumentPassword, formatVersion,
            formatVersion >= UInkSerializer.Version11 ? Math.Max(1.0, DpiScale) : 1.0, identity, newLogicalFile);
    }

    private static bool SameFilePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>目标路径与当前 UInk 源相同且含回退内容时，覆盖前需要用户明确确认。</summary>
    internal bool RequiresUInkOverwriteConfirmation(string targetPath)
        => CurrentUInkNeedsSaveAs && SameFilePath(targetPath, CurrentUInkSourcePath);

    /// <summary>UInk 保存文件名的建议：含回退内容时默认加“-另存为”，避免覆盖源文件。</summary>
    internal string SuggestUInkFileName()
    {
        string baseName = string.IsNullOrWhiteSpace(PdfName) ? "墨迹" : PdfName.Trim();
        if (CurrentUInkNeedsSaveAs)
            baseName += "-另存为";
        foreach (char c in Path.GetInvalidFileNameChars())
            baseName = baseName.Replace(c, '_');
        return baseName + UInkSerializer.FileExtension;
    }

    /// <summary>
    /// 同一逻辑文件完整保存（目标路径 == 当前 UInk 源）：保留 Header/Device/Workspace/页面 GUID。
    /// 另存为其他路径：保留 Device/Workspace/页面 GUID，但生成新的 Header.guid。普通 PDF 首次导出：全部新生成。
    /// </summary>
    private (UInkSerializer.UInkFileIdentity? Identity, bool NewLogicalFile) ResolveUInkIdentityForTarget(string? targetPath)
    {
        if (!string.IsNullOrEmpty(CurrentUInkSourcePath) && _currentUInkIdentity is not null)
        {
            bool same = string.IsNullOrWhiteSpace(targetPath) || SameFilePath(targetPath, CurrentUInkSourcePath);
            if (same && !string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath)
                && UInkSerializer.TryReadIdentityFromFile(targetPath, out var existing, out _))
                return (existing, false);
            return (_currentUInkIdentity, !same);
        }
        return (null, false);
    }

    /// <summary>构建 → 写同目录唯一临时文件 → 回读完整校验 → 原子替换目标（SAVE-1）。</summary>
    internal async Task SaveUInkPackageAsync(string targetPath, int formatVersion)
    {
        var media = Pages.SelectMany(p => p.MediaItems).ToList();
        UInkExtraWriter.ExtraWritePlan extraPlan = await Task.Run(
            () => UInkExtraWriter.BuildPlan(targetPath, media));
        byte[] package = await BuildUInkPackageAsync(formatVersion, targetPath);
        await Task.Run(() =>
        {
            UInkExtraWriter.CommitWithExtra(targetPath, package, extraPlan, bytes =>
            {
                if (!UInkSerializer.TryValidateComplete(bytes, out string validateError))
                    throw new InvalidDataException("UInk 保存校验失败：" + validateError);
                if (!UInkSerializer.TryInspect(bytes, out _, out string inspectError))
                    throw new InvalidDataException("UInk 保存校验失败：" + inspectError);
            });
        });
        NotifyUInkSaved(targetPath, package);
    }

    /// <summary>导入含回退内容的 UInk 到当前文档后，后续保存/覆盖源 UInk 前仍提示另存。</summary>
    internal void MarkImportedFallbackNeedsSaveAs()
    {
        CurrentUInkNeedsSaveAs = true;
    }

    /// <summary>保存成功后记录当前 UInk 逻辑文件来源与身份，并清除回退状态。</summary>
    internal void NotifyUInkSaved(string targetPath, byte[] savedBytes)
    {
        if (UInkSerializer.TryReadIdentity(savedBytes, out var identity, out _))
            _currentUInkIdentity = identity;
        CurrentUInkSourcePath = Path.GetFullPath(targetPath);
        CurrentUInkNeedsSaveAs = false;
    }

    /// <summary>另存为 Word（每页含批注的图片写进 .docx）。返回导出页数。</summary>
    internal async Task<int> ExportWordAsync(string targetPath)
    {
        if (!HasPdf || Pages.Count == 0)
            return 0;
        return await DocxPageExporter.ExportAsync(Pages, _pdf, targetPath);
    }

    internal async Task<int> SaveAnnotationsToOriginalPdfAsync()
    {
        if (!HasPdf || Pages.Count == 0)
            return 0;

        string path = _pdf.DocumentPath ?? throw new InvalidOperationException("没有打开的 PDF 文件。");
        string? password = _pdf.DocumentPassword;

        // 先把"正在保存"的加载页顶起来再开始栅格化墨迹：之前是先整份渲染完才置位，
        // 几百页讲义时用户看着界面卡住、不知道在干嘛。置位后让出一帧，转圈先画出来。
        bool wasOpening = IsOpeningPdf;
        IsOpeningPdf = true;
        await Dispatcher.Yield(DispatcherPriority.Render);

        var overlays = new List<PdfInkOverlay>();
        try
        {
            int renderedSinceYield = 0;
            foreach (var page in Pages)
            {
                if (page.Strokes.Count == 0 && page.Shapes.Count == 0)
                    continue;
                if (page.ContentWidth <= 0 || page.ContentHeight <= 0)
                    throw new InvalidOperationException($"第 {page.PageIndex + 1} 页尚未准备好，暂时无法保存。");
                overlays.Add(PdfRenderService.RenderInkOverlay(page));
                // 每 4 页让出一帧：整份渲染仍在 UI 线程，但加载页动画和"正在保存"文案不会僵住
                if (++renderedSinceYield >= 4)
                {
                    renderedSinceYield = 0;
                    await Dispatcher.Yield(DispatcherPriority.Background);
                }
            }

            if (overlays.Count == 0)
            {
                IsOpeningPdf = wasOpening;
                return 0;
            }

            await Task.Run(() => _pdf.SaveDocumentWithInk(overlays));

            // 烘焙已写入 PDF：墨迹成了 PDF 页面内容，必须清掉内存笔迹与侧车里的旧页墨迹，
            // 否则重开时 PDF 烘焙层 + 侧车旧矢量笔画叠成双层（黑边/颜色发暗），还拖慢打开。
            // 保存前的菜单/显示状态（画笔颜色、粗细、页签、缩放位置等）快照保留给紧接着的重开。
            var keepState = BuildViewStateSnapshot?.Invoke();
            DocumentBaked?.Invoke();
            InkStore?.ClearAllPageInk();
            _preserveViewStateOnNextOpen = keepState;
            await OpenPdfFile(path, password);
            if (!HasPdf || _pdf.PageCount == 0)
                throw new InvalidOperationException("批注已写入文件，但重新载入 PDF 失败。");
            return overlays.Count;
        }
        finally
        {
            IsOpeningPdf = false;
        }
    }

    private async void OpenPdf()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "支持的文档 (*.pdf;*.uink)|*.pdf;*.uink|PDF 文件 (*.pdf)|*.pdf|UInk 墨迹 (*.uink)|*.uink",
            Title = "打开文档"
        };

        if (dialog.ShowDialog() != true) return;

        if (string.Equals(Path.GetExtension(dialog.FileName), ".uink", StringComparison.OrdinalIgnoreCase))
            await OpenUInkFile(dialog.FileName);
        else
            await OpenPdfFile(dialog.FileName);
    }

    /// <summary>打开 .uink：按 Header 里的页数与画布尺寸建空白 PDF，再把墨迹按页面比例灌进去。</summary>
    internal async Task OpenUInkFile(string path)
    {
        IsOpeningPdf = true;
        try
        {
            byte[] data = await Task.Run(() => File.ReadAllBytes(path));
            if (!UInkSerializer.TryInspect(data, out var info, out var inspectError))
            {
                IsOpeningPdf = false;
                await ShowOpenFailedDialog(path, inspectError);
                return;
            }

            var (pdf, reason) = await Task.Run(() =>
            {
                if (info.PdfBytes is { Length: > 0 })
                {
                    var embedded = UInkDocumentLoader.MaterializeEmbeddedPdf(path, info, out var embeddedWhy);
                    return (embedded, embeddedWhy);
                }
                var blank = UInkDocumentLoader.BuildBlankPdf(path, info, out var blankWhy);
                return (blank, blankWhy);
            });
            if (pdf is null)
            {
                IsOpeningPdf = false;
                await ShowOpenFailedDialog(path, reason ?? "无法为 UInk 建立画布。");
                return;
            }

            await OpenPdfFile(pdf, string.IsNullOrEmpty(info.PdfPassword) ? null : info.PdfPassword,
                Path.GetFileNameWithoutExtension(path) + "（UInk）", inkStorePath: null, disableSidecar: true);

            // 打开 .uink 时禁用侧车保存/恢复：始终以 .uink 文件内墨迹为准
            {
                var result = UInkSerializer.Apply(data, Pages, path);
                if (!result.Ok)
                {
                    await ShowOpenFailedDialog(path, result.Error);
                    return;
                }

                // UInk 的坐标是导出文档当时的页面像素，换成本文档的渲染宽度要按比例缩放。
                // 内嵌 PDF 的页面尺寸可能各不相同，优先用每页保存时记录的宽高。
                for (int i = 0; i < Pages.Count; i++)
                {
                    var page = Pages[i];
                    if (page.ContentWidth <= 0 || page.ContentHeight <= 0)
                        continue;
                    int sourceW = info.PageWidths.Count > i ? info.PageWidths[i] : info.Width;
                    int sourceH = info.PageHeights.Count > i ? info.PageHeights[i] : info.Height;
                    double sx = sourceW > 0 ? page.ContentWidth / (double)sourceW : 1;
                    double sy = sourceH > 0 ? page.ContentHeight / (double)sourceH : 1;
                    if (Math.Abs(sx - 1) < 0.001 && Math.Abs(sy - 1) < 0.001)
                        continue;
                    ScalePageStrokes(page, sx, sy);
                }
                InkTool.ImportPageUndoHistory(Pages);
                for (int ti = 0; ti < Thumbnails.Count && ti < Pages.Count; ti++)
                    Thumbnails[ti].IsRetained = Pages[ti].UInkIsRetained;
                RebuildPageTopDips();
                RebuildThumbTopDips();
                OnPropertyChanged(nameof(NormalPageCount));
                OnPropertyChanged(nameof(CurrentNormalPage));
                RefreshUInkAuxiliaryViews();
                CurrentUInkSourcePath = Path.GetFullPath(path);
                CurrentUInkNeedsSaveAs = info.RequiresSaveAs || result.NeedsSaveAs;
                _currentUInkIdentity = info.Identity;
                ConsoleLog.Write("UInk打开",
                    $"已载入 {result.PageCount} 页、{result.StrokeCount} 笔墨迹、{result.ShapeCount} 个图形{(info.PdfBytes is { Length: > 0 } ? "（含内嵌 PDF）" : "（空白画布）")}：{path}");
                int initialNormal = Math.Clamp(info.CurrentPageIndex, 0, Math.Max(0, TotalPages - 1));
                int initialIndex = GetNormalPageIndex(initialNormal);
                if (initialIndex != _firstVisiblePageIndex)
                {
                    _firstVisiblePageIndex = initialIndex;
                    OnPropertyChanged(nameof(CurrentPage));
                    UpdateThumbnailHighlight();
                    SyncPageNumberText();
                }
                GoToPage(initialIndex + 1);
                RefreshUInkAuxiliaryViews();
                if (!string.IsNullOrWhiteSpace(result.Note))
                    UInkNotice?.Invoke(result.Note);
            }
        }
        catch (Exception ex)
        {
            IsOpeningPdf = false;
            App.Log("OpenUInkFile", ex);
            await ShowOpenFailedDialog(path, ex.Message);
        }
    }

    /// <summary>把一页墨迹与图形按 sx/sy 缩放（UInk 跨文档导入时统一坐标）。</summary>
    internal static void ScalePageStrokes(Models.PageModel page, double sx, double sy)
    {
        if (page.Strokes.Count == 0 && page.Shapes.Count == 0 && page.MediaItems.Count == 0
            && page.UInkUndoSnapshots.Count == 0 && page.UInkHiddenStrokes.Count == 0
            && page.UInkHiddenShapes.Count == 0)
            return;
        foreach (var snapshot in page.UInkUndoSnapshots)
            snapshot.Scale(sx, sy);
        if (page.Strokes.Count > 0)
        {
            var scaled = new StrokeCollection();
            foreach (var stroke in page.Strokes)
            {
                if (stroke is Models.UInkStroke rich)
                {
                    var ink = rich.Ink.Clone();
                    ink.Scale(sx, sy);
                    scaled.Add(new Models.UInkStroke(ink));
                    continue;
                }
                var da = stroke.DrawingAttributes.Clone();
                da.Width = Math.Max(0.4, da.Width * (sx + sy) / 2);
                da.Height = Math.Max(0.4, da.Height * (sx + sy) / 2);
                var points = new StylusPointCollection(stroke.StylusPoints.Count);
                foreach (var point in stroke.StylusPoints)
                    points.Add(new StylusPoint(point.X * sx, point.Y * sy, point.PressureFactor));
                scaled.Add(new Stroke(points, da));
            }
            page.Strokes.Clear();
            foreach (var stroke in scaled)
                page.Strokes.Add(stroke);
        }
        if (page.UInkHiddenStrokes.Count > 0)
        {
            for (int i = 0; i < page.UInkHiddenStrokes.Count; i++)
            {
                var ink = page.UInkHiddenStrokes[i].Ink.Clone();
                ink.Scale(sx, sy);
                page.UInkHiddenStrokes[i] = new Models.UInkStroke(ink);
            }
        }
        if (page.Shapes.Count > 0)
        {
            var scaledShapes = new List<Models.UInkShape>(page.Shapes.Count);
            foreach (var shape in page.Shapes)
            {
                var copy = shape.Clone();
                copy.Scale(sx, sy);
                scaledShapes.Add(copy);
            }
            page.Shapes.Clear();
            foreach (var shape in scaledShapes)
                page.Shapes.Add(shape);
            foreach (var group in page.ObjectGroups)
            {
                group.Parts = page.Shapes.Where(s => s.ObjectGroupId == group.Id).ToList();
                if (group.Parts.Count > 0) group.Root = group.Parts[0];
            }
        }
        if (page.UInkHiddenShapes.Count > 0)
        {
            for (int i = 0; i < page.UInkHiddenShapes.Count; i++)
            {
                var copy = page.UInkHiddenShapes[i].Clone();
                copy.Scale(sx, sy);
                page.UInkHiddenShapes[i] = copy;
            }
        }
        if (page.MediaItems.Count > 0)
        {
            var scaledMedia = new List<Models.UInkMedia>(page.MediaItems.Count);
            foreach (var item in page.MediaItems)
            {
                var copy = item.Clone();
                copy.Scale(sx, sy);
                scaledMedia.Add(copy);
            }
            page.MediaItems.Clear();
            foreach (var item in scaledMedia)
                page.MediaItems.Add(item);
        }
    }

    /// <summary>打开指定路径的 PDF（对话框选择与启动参数带入共用）。</summary>
    internal async Task OpenPdfFile(string path, string? password = null, string? displayName = null,
        string? inkStorePath = null, bool disableSidecar = false)
    {
        // 普通 PDF 打开/重新载入会脱离原 UInk 逻辑文件；若来自 OpenUInkFile，调用方在其返回后会重新设置来源。
        CurrentUInkSourcePath = null;
        CurrentUInkNeedsSaveAs = false;
        _currentUInkIdentity = null;
        if (IsVideoWorkspaceVisible)
        {
            VideoWorkspaceCloseRequested?.Invoke();
            ExitVideoWorkspace();
        }
        if (IsPptWorkspaceVisible)
        {
            PptWorkspaceCloseRequested?.Invoke();
            ExitPptWorkspace();
        }
        IsOpeningPdf = true;   // 先显示加载页（不透明全屏，同时天然阻断再次点击）
        int generation = ++_openGeneration;
        // 保存后重开：本次打开沿用保存前的菜单/显示状态（不消费就作废，仅对紧接着的这一次打开有效）
        var keepState = _preserveViewStateOnNextOpen;
        _preserveViewStateOnNextOpen = null;
        string? storePathToOpen = null;
        // 打开前轻量定位上次关闭页：优先本机 LastPdfViews 缓存（不读大文件），没有则并行轻量读同目录侧车 view_state；
        // 这样首屏直接加载上次所在页，不再先加载第 1 页再跳过去。
        var fastViewState = keepState == null
            ? PdfViewMemoryService.TryLoadViewState(path)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Task<Dictionary<string, string>?>? quickSidecarTask = null;
        if (keepState == null && fastViewState.Count == 0 && Settings.IsAutoSaveInk && !disableSidecar)
            quickSidecarTask = Task.Run(() => InkStoreService.TryReadQuickViewState(path));
        IReadOnlyDictionary<string, string> initialViewState = keepState ?? fastViewState;
        var firstScreenSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _openFirstScreenSignal = firstScreenSignal;
        try
        {
            ConsoleLog.Write("PDF打开", $"开始: {path}");
            var stopwatch = Stopwatch.StartNew();

            // 切换文档：先 flush 旧库（首次打开 InkStore 为 null，处理器内自判），随后置空防串写
            DocumentClosing?.Invoke();
            InkStore = null;

            // 目标宽度依赖视口，先在 UI 线程算好再进后台
            _targetPageWidth = Math.Max(400, _viewportWidth - 40);
            int targetWidth = _targetPageWidth;
            // 文件体量决定打开策略：≥200MB 走分块读取（内存映射）+ 收窄预取 + 禁整份预热
            _isBigDocument = false;
            try { _isBigDocument = new FileInfo(path).Length >= LargeFileBytes; } catch { /* 取不到大小按普通文件处理 */ }
            _prefetchPages = _isBigDocument ? PagePrefetchPagesBigFile : PagePrefetchPages;
            // 关闭"自动保存"= 完全停用：不建库不恢复（E1）；打开 .uink 时也禁用侧车保存（避免在旁边生成/写入侧车）
            bool autoSave = Settings.IsAutoSaveInk && !disableSidecar;

            // 侧车（算内容哈希、定位/迁移、整份解析）不放在首屏关键路径上（借鉴 ViewPDF）：先只记路径，
            // 等首屏页位图就绪后再在后台打开侧车，避免大 PDF 首屏被整份哈希抢占磁盘/CPU。
            if (autoSave)
                storePathToOpen = inkStorePath ?? path;
            else
                ConsoleLog.Write("PDF打开", "墨迹恢复: 自动保存关闭，跳过哈希验证");

            // 阶段一：背景打开 PDF，首屏只读目标页附近的真实尺寸、其余页先按首页比例估算（后台扫描后回填）
            var (pageSizes, thumbSizes) = await Task.Run(() =>
            {
                _pdf.OpenDocument(path, password);
                return _pdf.GetPageSizesQuick(targetWidth, ThumbnailWidth);
            });

            if (keepState == null && fastViewState.Count == 0 && quickSidecarTask != null)
            {
                try
                {
                    var quick = await quickSidecarTask;
                    if (quick is { Count: > 0 })
                    {
                        fastViewState = quick;
                        initialViewState = quick;
                    }
                }
                catch { /* 快速定位失败按默认第 1 页打开，侧车恢复阶段仍会补上 */ }
            }

            int initialPage = 1;
            if (initialViewState.TryGetValue("pdf_page", out var pageStr)
                && int.TryParse(pageStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPage))
                initialPage = parsedPage;
            initialPage = Math.Clamp(initialPage, 1, Math.Max(1, pageSizes.Length));
            int initialPageIndex = initialPage - 1;

            // 回 UI 线程：先把 PDF 页面建出来显示（菜单先按保留/默认状态，侧车到达后再覆盖）
            // 注意：普通打开时 initialViewState 只含页码/缩放/偏移/旋转，不用于菜单记忆，避免把菜单重置成默认后不恢复。
            ApplyDocumentMenuState(keepState ?? EmptyViewState);
            PdfName = displayName ?? Path.GetFileNameWithoutExtension(path);
            HasPdf = true;
            _pageRotations.Clear();   // 旋转态必须先于 ReloadPages 生效（槽位尺寸按各页旋转角交换）
            foreach (var (index, rotation) in ParsePageRotations(initialViewState))
                _pageRotations[index] = rotation;
            await ReloadPages(pageSizes, thumbSizes, initialPageIndex);

            // 显示位置：保存重开/上次关闭位置优先；无记录时默认 1.0 / 第 1 页
            bool viewAppliedInPhase1 = initialViewState.Count > 0;
            if (initialViewState.TryGetValue("pdf_zoom", out var zoomStr)
                && double.TryParse(zoomStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var zoom))
                ZoomLevel = zoom;
            else
                ZoomLevel = 1.0;   // 无墨迹文档：缩放复位，防止继承上一个 PDF 的缩放

            _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (generation != _openGeneration || !HasPdf)
                {
                    IsOpeningPdf = false;   // 文档已不在：直接撤加载页，不留死等
                    return;
                }
                RestoreScrollFromViewState(initialViewState, initialPage);
                // 首屏可见页位图就位即撤加载页（不等墨迹/侧车）；含超时兜底
                stopwatch.Stop();
                ConsoleLog.Write("PDF打开",
                    $"PDF 首屏就绪: 页数={_pdf.PageCount}, 起始页={initialPage}, 耗时={stopwatch.ElapsedMilliseconds}ms（墨迹后台继续恢复）");
                BeginOpenPreload(initialPageIndex);
            }));

            // 阶段二：等首屏就绪→后台打开侧车→恢复菜单记忆 / 旋转 / 画板槽位 / 页墨迹
            var restoreTask = ContinueOpenSidecarAsync(generation, storePathToOpen, pageSizes,
                keepState ?? EmptyViewState, fastViewState, viewAppliedInPhase1);
            _sidecarRestoreTask = restoreTask;
            await restoreTask;
        }
        catch (PdfRenderService.PasswordRequiredException)
        {
            firstScreenSignal.TrySetResult(false);
            ConsoleLog.Write("PDF打开", "需要密码");
            await ShowPasswordDialog(path);   // 加载页保持打开，密码框盖在其上；撤页在弹窗放弃出口做
        }
        catch (Exception ex)
        {
            firstScreenSignal.TrySetResult(false);
            IsOpeningPdf = false;   // 失败路径撤加载页（成功路径由首屏就绪轮询撤），再弹错误框
            ConsoleLog.Write("PDF打开", $"打开失败: {ex}");
            App.Log("OpenPdfFile", ex);
            await ShowOpenFailedDialog(path, ex.Message);   // iuwm 弹窗替代系统 MessageBox
        }
    }

    /// <summary>阶段二：等侧车就绪后恢复菜单状态、逐页旋转、缩放/滚动位置、画板与页墨迹。
    /// 若期间已切换文档/回主页（代际不符）则丢弃侧车，不碰当前界面。</summary>
    private async Task ContinueOpenSidecarAsync(int generation, string? storePath,
        PageSize[] pageSizes, IReadOnlyDictionary<string, string> keepState,
        IReadOnlyDictionary<string, string> fastViewState, bool viewAppliedInPhase1)
    {
        InkStoreService? store = null;
        if (storePath != null)
        {
            var firstScreen = _openFirstScreenSignal;
            if (firstScreen != null)
            {
                try { await firstScreen.Task; } catch { }
            }
            if (generation != _openGeneration || !HasPdf)
                return;
            try
            {
                store = await Task.Run(() => InkStoreService.TryOpen(storePath));
            }
            catch (Exception ex)
            {
                App.Log("OpenPdfFile.Sidecar", ex);
            }
        }
        if (generation != _openGeneration || !HasPdf)
        {
            store?.Discard();
            return;
        }

        InkStore = store;   // InkStore 只在 UI 线程赋值/读取

        // 侧车头的画布尺寸/页数要跟文档对齐（新库第一次写时是全零，靠这里补齐；
        // 文档换页数也靠这里修正，避免外部 UInk 读取器按旧页数截断）
        if (store != null && pageSizes.Length > 0)
        {
            int maxW = 1, maxH = 1;
            foreach (var size in pageSizes)
            {
                maxW = Math.Max(maxW, size.Width);
                maxH = Math.Max(maxH, size.Height);
            }
            store.SetDocumentInfo(pageSizes.Length, maxW, maxH);
        }

        var pageInks = store?.LoadPages() ?? new Dictionary<int, byte[]>();
        var pageShapes = store?.LoadPageShapes() ?? new Dictionary<int, List<UInkShape>>();
        var boardSlots = store?.LoadBoardSlots() ?? new Dictionary<int, byte[]>();
        var boardSlotShapes = store?.LoadBoardSlotShapes() ?? new Dictionary<int, List<UInkShape>>();
        var viewState = store?.LoadViewState() ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 保存后重开：以保存前抓的状态为准（画笔颜色/粗细/页签等不被侧车旧值改回去）
        if (keepState.Count > 0)
        {
            var merged = new Dictionary<string, string>(viewState, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in keepState)
                merged[k] = v;
            viewState = merged;
        }
        else if (fastViewState.Count > 0)
        {
            // 首屏前已应用的显示位置（缓存/侧车快读）：并入侧车状态，保留最新页码/缩放/旋转，不覆盖菜单键
            var merged = new Dictionary<string, string>(viewState, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in fastViewState)
            {
                if (IsRestoredViewKey(k))
                    merged[k] = v;
            }
            viewState = merged;
        }

        ApplyDocumentMenuState(viewState);   // 菜单记忆回读（先复位代码默认，再按键覆盖）
        ApplyRestoredPageRotations(ParsePageRotations(viewState));

        if (!viewAppliedInPhase1)
        {
            if (viewState.TryGetValue("pdf_zoom", out var zoomStr)
                && double.TryParse(zoomStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var zoom))
                ZoomLevel = zoom;
            else
                ZoomLevel = 1.0;
            _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (generation != _openGeneration || !HasPdf)
                    return;
                RestoreScrollFromViewState(viewState);
            }));
        }

        // 恢复墨迹（订阅方分帧执行：PDF 页墨迹 + 画板槽位/页签；无侧车时以空数据触发，把画板重置为 1/1 防上一文档残留）
        if (DocumentOpened != null)
            await DocumentOpened(new InkRestoreData(store, pageInks, boardSlots, viewState, pageShapes, boardSlotShapes));

        if (generation == _openGeneration)
            ConsoleLog.Write("PDF打开",
                $"墨迹恢复完成: 页数={_pdf.PageCount}, 恢复墨迹页={pageInks.Count}, 画板槽={boardSlots.Count}, 视图键={viewState.Count}");
    }

    private static bool IsRestoredViewKey(string key) =>
        key.Equals("pdf_page", StringComparison.OrdinalIgnoreCase)
        || key.Equals("pdf_zoom", StringComparison.OrdinalIgnoreCase)
        || key.Equals("pdf_offset", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("pdf_rot_", StringComparison.OrdinalIgnoreCase);

    /// <summary>按 view_state 恢复缩放后的滚动位置（无偏移记录时回退到记录页码的页顶）。</summary>
    private void RestoreScrollFromViewState(IReadOnlyDictionary<string, string> viewState, int fallbackPage = 0)
    {
        double offset = 0;
        bool hasOffset = viewState.TryGetValue("pdf_offset", out var offStr)
                         && double.TryParse(offStr, NumberStyles.Float, CultureInfo.InvariantCulture, out offset);
        int page = fallbackPage > 0 ? fallbackPage : 1;
        if (viewState.TryGetValue("pdf_page", out var pageStr)
            && int.TryParse(pageStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPage))
            page = parsedPage;
        page = Math.Clamp(page, 1, Math.Max(1, TotalPages));
        if (hasOffset && RequestRestoreScroll != null)
            RequestRestoreScroll(offset, page);
        else if (RequestRestoreScroll != null)
            RequestRestoreScroll(0, page);   // 无偏移：RequestRestoreScroll 回退到页顶
        else
            GoToPage(page);
    }

    /// <summary>解析 view_state 里的逐页旋转键 pdf_rot_{0-based页索引}（忽略旧版全局 pdf_rotation）。</summary>
    private static Dictionary<int, int> ParsePageRotations(IReadOnlyDictionary<string, string> viewState)
    {
        var pageRotations = new Dictionary<int, int>();
        foreach (var (key, value) in viewState)
        {
            if (!key.StartsWith("pdf_rot_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!int.TryParse(key["pdf_rot_".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                continue;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var deg))
                continue;
            int rotation = NormalizeRotation(deg);
            if (index >= 0 && rotation != 0)
                pageRotations[index] = rotation;
        }
        return pageRotations;
    }

    /// <summary>侧车到达后补做逐页旋转（首屏显示时还没有 view_state，页面先按未旋转建出来）：
    /// 位图按新方向重渲染，槽位/缩略图/滚动前缀和同步刷新。</summary>
    private void ApplyRestoredPageRotations(IReadOnlyDictionary<int, int> rotations)
    {
        if (!HasPdf || Pages.Count == 0)
            return;
        bool changed = false;
        for (int i = 0; i < Pages.Count; i++)
        {
            int next = rotations.TryGetValue(i, out var deg) ? NormalizeRotation(deg) : 0;
            var page = Pages[i];
            bool thumbDiffers = i < Thumbnails.Count && Thumbnails[i].Rotation != next;
            if (page.Rotation == next && !thumbDiffers)
                continue;
            if (page.Rotation != next)
            {
                page.Rotation = next;
                ApplyPageRotation(page, next);
                page.Image = null;   // 方向变了：按新旋转角重新渲染
            }
            if (next == 0)
                _pageRotations.Remove(i);
            else
                _pageRotations[i] = next;
            if (i < Thumbnails.Count)
            {
                var thumb = Thumbnails[i];
                ApplyThumbnailRotation(thumb, next);
                thumb.Image = null;
                thumb.IsLoading = false;
            }
            changed = true;
        }
        if (!changed)
            return;
        RebuildPageTopDips();
        RebuildThumbTopDips();
        _thumbLoadedStartIndex = _thumbLoadedEndIndex = -1;   // 缩略图槽位尺寸变了：强制重载
        // 旋转改变槽位并清掉已渲染位图：若还在打开预热，从头补齐这些页
        if (_isPreloadingOpen)
        {
            _openPreloadIndex = 0;
            _preloadAttempts.Clear();
        }
        if (_lastViewportHeight > 0)
            UpdateVisiblePages(_lastVerticalOffset, _lastViewportHeight);
    }

    /// <summary>打开失败/密码路径：扔掉还在后台打开的侧车（不落盘、不占用文件）。</summary>
    private static void DiscardPendingStore(Task<InkStoreService?>? storeTask)
    {
        if (storeTask == null)
            return;
        storeTask.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
                t.Result?.Discard();
        }, TaskScheduler.Default);
    }

    /// <summary>PDF 打开失败的 iuwm 弹窗（替代系统 MessageBox）：确定=关闭，重试=同路径重开（再失败再次弹）。</summary>
    private async Task ShowOpenFailedDialog(string path, string message)
    {
        try
        {
            var dialog = new iNKORE.UI.WPF.Modern.Controls.ContentDialog
            {
                Title = "PDF 打开失败",
                Content = message,
                PrimaryButtonText = "确定",
                SecondaryButtonText = "重试",
                Owner = Application.Current.MainWindow,
            };
            // 主按钮用强调样式（与更新日志/渐近线弹窗一致）
            dialog.SetResourceReference(iNKORE.UI.WPF.Modern.Controls.ContentDialog.PrimaryButtonStyleProperty,
                iNKORE.UI.WPF.Modern.ThemeKeys.AccentButtonStyleKey);
            var result = await dialog.ShowAsync();
            if (result == iNKORE.UI.WPF.Modern.Controls.ContentDialogResult.Secondary)
                await OpenPdfFile(path);   // 重试：同路径重新打开，再次失败会再进 catch 再弹
        }
        catch (Exception ex)
        {
            App.Log("OpenPdfFile.Dialog", ex);   // 弹窗本身失败只记日志，不回退系统弹窗
        }
    }

    /// <summary>密码 PDF 输入弹窗（iuwm ContentDialog + 最简 PasswordBox）：检测到密码时加载页保持打开、密码框盖在其上。
    /// 打开=验证密码（错则弹窗不关+弹窗内红字提示，对则关闭+成功浮动通知并完成打开），关闭=放弃并撤加载页。</summary>
    private async Task ShowPasswordDialog(string path)
    {
        try
        {
            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            panel.Children.Add(new TextBlock { Text = "此 PDF 受密码保护，请输入打开密码：", Margin = new Thickness(0, 0, 0, 8) });
            var box = new PasswordBox { Width = 300 };   // 画廊最简用法，iuwm 主题接管样式
            panel.Children.Add(box);
            // 密码错误提示（弹窗内红字）：遮罩压住浮动通知，错误改在弹窗内部显示，初始隐藏
            var errorText = new TextBlock
            {
                Text = "密码不正确，请重新输入密码",
                Foreground = Brushes.Red,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
                Visibility = Visibility.Collapsed,
            };
            panel.Children.Add(errorText);

            var dialog = new iNKORE.UI.WPF.Modern.Controls.ContentDialog
            {
                Title = "输入密码",
                Content = panel,
                PrimaryButtonText = "打开",
                CloseButtonText = "关闭",
                Owner = Application.Current.MainWindow,
            };
            // 主按钮强调样式（与打开失败/更新日志弹窗一致）
            dialog.SetResourceReference(iNKORE.UI.WPF.Modern.Controls.ContentDialog.PrimaryButtonStyleProperty,
                iNKORE.UI.WPF.Modern.ThemeKeys.AccentButtonStyleKey);
            dialog.Opened += (_, _) => box.Focus();   // 弹出即聚焦密码框

            bool validatedOk = false;
            dialog.PrimaryButtonClick += async (_, e) =>
            {
                var deferral = e.GetDeferral();   // 异步验证期间弹窗保持打开
                errorText.Visibility = Visibility.Collapsed;   // 每次尝试先清掉上次错误提示
                try
                {
                    await Task.Run(() => _pdf.OpenDocument(path, box.Password));
                    validatedOk = true;
                }
                catch (PdfRenderService.PasswordRequiredException)
                {
                    e.Cancel = true;   // 密码不正确：不关闭弹窗
                    errorText.Visibility = Visibility.Visible;
                    box.Focus(); box.SelectAll();
                }
                catch (Exception)
                {
                    // 非密码问题（如文件损坏/被删）：放行关闭，交回 OpenPdfFile 的打开失败弹窗
                }
                deferral.Complete();
            };

            var result = await dialog.ShowAsync();
            if (result == iNKORE.UI.WPF.Modern.Controls.ContentDialogResult.Primary)
            {
                if (validatedOk)
                    ShowTip?.Invoke("密码正确，已成功打开 PDF",
                        iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Success);
                await OpenPdfFile(path, box.Password);   // 加载页全程保持 true，由重开的成功/失败路径接管撤页
            }
            else
                IsOpeningPdf = false;   // 「关闭」放弃：撤加载页（检测到密码后加载页一直开着，必须在此收）
        }
        catch (Exception ex)
        {
            IsOpeningPdf = false;   // 弹窗自身出错：兜底撤加载页，避免永久转圈
            App.Log("OpenPdfFile.PasswordDialog", ex);   // 弹窗本身失败只记日志
        }
    }

    /// <summary>把设置页「默认选项」写入运行期墨迹记忆字段（均 JsonIgnore，不入 Settings.json）。</summary>
    private void ApplyDefaultInkOptions()
    {
        Settings.InkType = Math.Clamp(Settings.DefaultPdfPenMode, 0, 2);
        Settings.PenColor = Settings.DefaultPdfPenColor;
        Settings.PenWidth = Math.Clamp(Settings.DefaultPdfPenWidth, 0.5, 20);
        Settings.HighlighterColor = Settings.DefaultPdfHighlighterColor;
        Settings.HighlighterWidth = Math.Clamp(Settings.DefaultPdfHighlighterWidth, 0.5, 20);
        Settings.InkAlpha = Math.Clamp(Settings.DefaultPdfHighlighterAlpha, 20, 240);
        Settings.UseLightThemeColor = Settings.DefaultPdfColorLightTheme;
        Settings.IsMultiFingerInkEnabled = Settings.DefaultPdfMultiFinger;
        Settings.EraserSizeSetting = Math.Clamp(Settings.DefaultPdfEraserSize, 1, 30);
        Settings.EraserModeByStrokeSetting = Settings.DefaultPdfEraserMode == 1;
        // 橡皮：与画板同款黑板擦尺寸（EraserSize=15+3.5x）；激光颜色/粗细照旧
        InkTool.IsCircleEraser = false;
        InkTool.EraserSize = InkToolViewModel.EraserSizeFromSlider(Settings.EraserSizeSetting);
        InkTool.LaserWidth = Math.Clamp(Settings.DefaultPdfLaserWidth, 0.5, 20);
        InkTool.SetLaserColor(Math.Clamp(Settings.DefaultPdfLaserColor, 0, 8));
    }

    /// <summary>文档打开时回读菜单记忆（per-PDF 墨迹库 view_state）：先把迁移字段重置为「默认选项」
    /// （防止继承上一个 PDF 的值，同 ZoomLevel 复位语义），再逐键覆盖，最后按构造函数同款顺序灌入 InkTool。
    /// 键缺失/解析失败保留默认值；无库文档（自动保存关闭）自然全走默认。</summary>
    private void ApplyDocumentMenuState(IReadOnlyDictionary<string, string> viewState)
    {
        ApplyDefaultInkOptions();

        if (viewState.TryGetValue("pdf_ink_type", out var s1)
            && int.TryParse(s1, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v1))
            Settings.InkType = Math.Clamp(v1, 0, 2);
        if (viewState.TryGetValue("pdf_pen_color", out var s2)
            && int.TryParse(s2, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v2))
            Settings.PenColor = v2;
        if (viewState.TryGetValue("pdf_pen_width", out var s3)
            && double.TryParse(s3, NumberStyles.Float, CultureInfo.InvariantCulture, out var v3))
            Settings.PenWidth = v3;
        if (viewState.TryGetValue("pdf_hl_color", out var s4)
            && int.TryParse(s4, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v4))
            Settings.HighlighterColor = v4;
        if (viewState.TryGetValue("pdf_hl_width", out var s5)
            && double.TryParse(s5, NumberStyles.Float, CultureInfo.InvariantCulture, out var v5))
            Settings.HighlighterWidth = v5;
        if (viewState.TryGetValue("pdf_ink_alpha", out var s6)
            && int.TryParse(s6, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v6))
            Settings.InkAlpha = v6;
        if (viewState.TryGetValue("pdf_palette_light", out var s7))
            Settings.UseLightThemeColor = s7 == "1";
        if (viewState.TryGetValue("pdf_multi_finger", out var s8))
            Settings.IsMultiFingerInkEnabled = s8 == "1";
        // 橡皮：粗细滑块（1-30，与画板同款）
        if (viewState.TryGetValue("pdf_eraser_size", out var s9)
            && int.TryParse(s9, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v9))
            Settings.EraserSizeSetting = Math.Clamp(v9, 1, 30);
        if (viewState.TryGetValue("pdf_eraser_bystroke", out var s10))
            Settings.EraserModeByStrokeSetting = s10 == "1";

        InkTool.IsCircleEraser = false;
        InkTool.EraserSize = InkToolViewModel.EraserSizeFromSlider(Settings.EraserSizeSetting);
        InkTool.IsStrokeEraser = Settings.EraserModeByStrokeSetting;   // 橡皮模式（面积擦/墨迹擦）
        InkTool.IsUselightThemeColor = Settings.UseLightThemeColor;
        InkTool.LoadFromSettings(Settings);   // 装入各类型记忆并按记忆页签装入活动值
    }

    /// <summary>打开预热：先渲染“上次关闭时所在的页面”，随后按上下各 18 页展开预取；
    /// 加载页上实时显示“已加载 k / N 页”，目标页就绪即撤加载页，其余页继续在后台预热。
    /// 预算内（≤100 页）整份留在内存；更大文档保留目标页上下各 18 页的预取窗口，更远页滚动时按需加载。</summary>
    private void BeginOpenPreload(int targetIndex)
    {
        _openReadyElapsedMs = 0;
        _openPreloadIndex = 0;
        _preloadAttempts.Clear();
        PlanPreload(targetIndex);
        _openPreloadTotal = _openPreloadWindow;

        if (_openPreloadTotal == 0)
        {
            _isPreloadingOpen = false;
            FinishOpenPreload();
            return;
        }

        _isPreloadingOpen = true;
        OpenProgressText = FormatPreloadProgress(0);
        _openReadyTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(OpenPreloadPollMs) };
        _openReadyTimer.Stop();
        _openReadyTimer.Interval = TimeSpan.FromMilliseconds(OpenPreloadPollMs);
        _openReadyTimer.Tick -= OnOpenPreloadTick;
        _openReadyTimer.Tick += OnOpenPreloadTick;
        _openReadyTimer.Start();
    }

    /// <summary>预热策略：先排目标页（上次关闭所在页），再上下交替排到半径 18 页；
    /// ≤100 页且内存预算内随后把其余页也预热（整份留存）；更大或 ≥200MB 只保留目标页上下 18 页窗口，
    /// 其余按视口 ±18 页懒加载，远景页降精度占位。</summary>
    private void PlanPreload(int targetIndex)
    {
        int count = Pages.Count;
        targetIndex = Math.Clamp(targetIndex, 0, Math.Max(0, count - 1));
        int radius = _prefetchPages;
        int rangeStart = Math.Max(0, targetIndex - radius);
        int rangeEnd = Math.Min(count - 1, targetIndex + radius);

        var order = new List<int>();
        if (count > 0)
        {
            order.Add(targetIndex);
            for (int d = 1; d <= radius; d++)
            {
                if (targetIndex - d >= 0) order.Add(targetIndex - d);
                if (targetIndex + d < count) order.Add(targetIndex + d);
            }
        }

        long estimate = EstimatePreloadBytes();
        bool full = count <= FullPreloadMaxPages
                    && estimate <= OpenPreloadBudgetBytes
                    && !_isBigDocument;

        if (full)
        {
            // 目标页及上下 18 页优先加载，其余页按离目标页由近到远随后补入。
            for (int d = radius + 1; order.Count < count; d++)
            {
                bool added = false;
                if (targetIndex - d >= 0) { order.Add(targetIndex - d); added = true; }
                if (targetIndex + d < count) { order.Add(targetIndex + d); added = true; }
                if (!added) break;
            }
            _preloadPinnedCount = count;   // 预算内：整份留存
            _openPreloadKeep = 0;
            _openPreloadWindow = count;
            _openPreloadRangeStart = 0;
            _openPreloadRangeEnd = count - 1;
            _lastCoreFirst = 0;
            _lastCoreLast = count - 1;
        }
        else
        {
            _preloadPinnedCount = 0;       // 大文档：滚出预取窗口就释放
            _openPreloadKeep = 0;
            _openPreloadWindow = order.Count;   // 目标页 + 上下各 18 页（最多 37 页）
            _openPreloadRangeStart = rangeStart;
            _openPreloadRangeEnd = rangeEnd;
            _lastCoreFirst = Math.Max(0, targetIndex - PageBufferSize);   // 只把目标页 ±2 渲染成 base
            _lastCoreLast = Math.Min(count - 1, targetIndex + PageBufferSize);
        }

        _openPreloadOrder.Clear();
        _openPreloadOrder.AddRange(order);
        _openPreloadPageSet.Clear();
        foreach (int index in order)
            _openPreloadPageSet.Add(index);

        ConsoleLog.Write("PDF打开",
            $"预热计划: 页={count}, 起始页={targetIndex + 1}, 估算={estimate / 1024 / 1024}MB, 整份预热={(full ? "是" : "否")}, " +
            $"预热窗口={_openPreloadWindow}, 预取半径=±{_prefetchPages}, 大文件={_isBigDocument}");
    }

    /// <summary>整份 base 位图的像素字节估算（按各页真实宽高）。</summary>
    private long EstimatePreloadBytes()
    {
        long estimate = 0;
        for (int i = 0; i < Pages.Count; i++)
        {
            var page = Pages[i];
            if (page.Width <= 0 || page.Height <= 0)
                continue;
            int w = GetBaseWidth(page.Width);
            if (w <= 0)
                continue;
            long h = Math.Max(1, (long)Math.Round((double)w * page.Height / page.Width));
            estimate += (long)w * h * 4;
        }
        return estimate;
    }

    /// <summary>加载页文案：整份预热报总数，大文档报目标页上下窗口进度。</summary>
    private string FormatPreloadProgress(int loaded) =>
        _openPreloadWindow < Pages.Count
            ? $"正在准备页面 {loaded} / {_openPreloadWindow}"
            : $"已加载 {loaded} / {_openPreloadWindow} 页";

    private void OnOpenPreloadTick(object? sender, EventArgs e)
    {
        try
        {
            if (!IsOpeningPdf && !_isPreloadingOpen)
            {
                _openReadyTimer?.Stop();   // 预热已结束（被别的路径提前收尾）：停轮询即可
                return;
            }
            if (!HasPdf || Pages.Count == 0 || _openPreloadTotal <= 0 || _openPreloadOrder.Count != _openPreloadTotal)
            {
                FinishOpenPreload();   // 文档被关掉/换掉：直接放行
                return;
            }

            // 提前几页一起请求：渲染在后台线程，轮询只负责确认“已就绪”的页
            int requestEnd = Math.Min(_openPreloadTotal, _openPreloadIndex + OpenPreloadAhead);
            for (int i = _openPreloadIndex; i < requestEnd; i++)
            {
                int pageIndex = _openPreloadOrder[i];
                if (pageIndex < 0 || pageIndex >= Pages.Count)
                    continue;
                if (Pages[pageIndex].Image != null || _pendingPageRenders.Contains(pageIndex))
                    continue;
                _preloadAttempts.TryGetValue(pageIndex, out int tries);
                if (tries >= 3)
                    continue;   // 这一页连续渲染失败：不再白渲染，进度直接跳过（坏页不拖死整个打开）
                _preloadAttempts[pageIndex] = tries + 1;
                StartPageRender(pageIndex, wantHi: false);
            }

            bool advanced = false;
            while (_openPreloadIndex < _openPreloadTotal)
            {
                int pageIndex = _openPreloadOrder[_openPreloadIndex];
                bool ready = pageIndex >= 0 && pageIndex < Pages.Count
                             && (Pages[pageIndex].Image != null || PreloadGaveUp(pageIndex));
                if (!ready)
                    break;
                _openPreloadIndex++;
                advanced = true;
                // 超预算：只留最近 keep 页，滚太远的照旧释放
                int release = _openPreloadIndex - 1 - _openPreloadKeep;
                if (_openPreloadKeep > 0 && release >= 0 && release < _openPreloadOrder.Count)
                {
                    int releasePage = _openPreloadOrder[release];
                    if (releasePage >= 0 && releasePage < Pages.Count)
                        Pages[releasePage].Image = null;
                }
            }

            if (advanced)
                OpenProgressText = FormatPreloadProgress(_openPreloadIndex);

            // 目标页（预热顺序第 1 项）位图就绪即撤加载页，剩余页继续在后台预热
            if (IsOpeningPdf && _openPreloadIndex >= 1)
                DismissOpenLoadingOverlay();

            if (_openPreloadIndex >= _openPreloadTotal)
            {
                FinishOpenPreload();
                return;
            }

            _openReadyElapsedMs += OpenPreloadPollMs;
            if (_openReadyElapsedMs >= OpenPreloadBudgetMs)
            {
                App.LogText($"OpenPreload: {OpenPreloadBudgetMs}ms 内只加载到 {_openPreloadIndex}/{_openPreloadTotal} 页，剩余页改滚动按需渲染");
                FinishOpenPreload();
            }
        }
        catch (Exception ex)
        {
            App.Log("OnOpenPreloadTick", ex);
            FinishOpenPreload();   // 预热异常不卡加载页
        }
    }

    /// <summary>该页预热已放弃（连续 3 次渲染失败）：按“已处理”跳过，不让故障页卡住打开进度。</summary>
    private bool PreloadGaveUp(int pageIndex) =>
        _preloadAttempts.TryGetValue(pageIndex, out int tries) && tries >= 3;

    /// <summary>撤加载页：只撤遮罩，不打断后台预热；同时放行侧车哈希与真实页尺寸的后台扫描。</summary>
    private void DismissOpenLoadingOverlay()
    {
        if (!IsOpeningPdf)
            return;
        IsOpeningPdf = false;
        _openFirstScreenSignal?.TrySetResult(true);
        _ = ScanActualPageSizesAsync(_openGeneration);
    }

    /// <summary>后台扫描全部页真实尺寸（首屏时其它页按首页比例估算），有差异再回填，防止混合横竖页尺寸错误。</summary>
    private async Task ScanActualPageSizesAsync(int generation)
    {
        try
        {
            int targetWidth = _targetPageWidth;
            var (actualPages, actualThumbs) = await Task.Run(() => _pdf.GetPageSizes(targetWidth, ThumbnailWidth));
            if (generation != _openGeneration || !HasPdf)
                return;
            if (Pages.Count != actualPages.Length || Thumbnails.Count != actualThumbs.Length)
                return;
            bool changed = false;
            for (int i = 0; i < actualPages.Length; i++)
            {
                var page = Pages[i];
                var ap = actualPages[i];
                if (page.ContentWidth != ap.Width || page.ContentHeight != ap.Height)
                {
                    page.ContentWidth = ap.Width;
                    page.ContentHeight = ap.Height;
                    ApplyPageRotation(page, page.Rotation);
                    page.Image = null;   // 槽位变了：按正确尺寸重渲染
                    changed = true;
                }
                var thumb = Thumbnails[i];
                var at = actualThumbs[i];
                if (thumb.NaturalWidth != at.Width || thumb.NaturalHeight != at.Height)
                {
                    thumb.NaturalWidth = at.Width;
                    thumb.NaturalHeight = at.Height;
                    ApplyThumbnailRotation(thumb, thumb.Rotation);
                    thumb.Image = null;
                    thumb.IsLoading = false;
                    changed = true;
                }
            }
            if (!changed)
                return;
            RebuildPageTopDips();
            RebuildThumbTopDips();
            _loadedStartIndex = _loadedEndIndex = -1;
            _thumbLoadedStartIndex = _thumbLoadedEndIndex = -1;
            // 真实尺寸回填会清掉尺寸变化的页位图：若打开预热还在跑，重置进度让缺失页重新补齐
            if (_isPreloadingOpen)
            {
                _openPreloadIndex = 0;
                _preloadAttempts.Clear();
            }
            if (_lastViewportHeight > 0)
                UpdateVisiblePages(_lastVerticalOffset, _lastViewportHeight);
        }
        catch (Exception ex)
        {
            App.Log("OpenPdfFile.ActualPageSizes", ex);
        }
    }

    /// <summary>收尾：停轮询、清文案、撤加载页，并把可见页交回常规渲染策略（放大补清晰位图）。</summary>
    private void FinishOpenPreload()
    {
        if (!_isPreloadingOpen && !IsOpeningPdf)
            return;   // 已收尾：避免重复撤页/重复 UpdateVisiblePages
        _openReadyTimer?.Stop();
        if (_openReadyTimer != null)
            _openReadyTimer.Tick -= OnOpenPreloadTick;
        _isPreloadingOpen = false;
        _openProgressText = string.Empty;
        OnPropertyChanged(nameof(OpenProgressText));
        DismissOpenLoadingOverlay();

        if (HasPdf && _lastViewportHeight > 0)
        {
            // 预热位图是直接塞进页模型的：记账范围设成"刚预热的这一段"，避免常规策略误判为未加载
            _loadedStartIndex = _openPreloadRangeStart;
            _loadedEndIndex = _openPreloadRangeEnd;
            UpdateVisiblePages(_lastVerticalOffset, _lastViewportHeight);
        }
    }

    /// <summary>回到主页：关闭当前文档并清空页面/缩略图，回到启动时的空态（打开 PDF 页）。</summary>
    private void GoHome()
    {
        _openGeneration++;   // 作废在途的侧车恢复（晚到时发现代际不符直接丢弃）
        _preserveViewStateOnNextOpen = null;
        VideoWorkspaceCloseRequested?.Invoke();
        ExitVideoWorkspace();
        PptWorkspaceCloseRequested?.Invoke();
        ExitPptWorkspace();
        // 最开头 flush 旧库（Pages/滚动数据此时仍完整），随后置空防串写
        DocumentClosing?.Invoke();
        InkStore = null;
        _scrollDebounceTimer?.Stop();
        _sharpenTimer?.Stop();
        _releaseTimer?.Stop();
        _pdf.CloseDocument();
        Pages.Clear();
        Thumbnails.Clear();
        SecondarySurfaces.Clear();
        RetainedPages.Clear();
        OnPropertyChanged(nameof(HasSecondarySurfaces));
        OnPropertyChanged(nameof(HasRetainedPages));
        _loadedBlockPages.Clear();
        _highlightedThumbIndex = -1;
        _motionDraftLo = _motionDraftHi = -1;
        _openPreloadOrder.Clear();
        _pageTopDips = Array.Empty<double>();
        _thumbTopDips = Array.Empty<double>();
        _loadedStartIndex = _loadedEndIndex = -1;
        _preloadPinnedCount = 0;
        _lastCoreFirst = _lastCoreLast = -1;
        _thumbLoadedStartIndex = _thumbLoadedEndIndex = -1;
        _firstVisiblePageIndex = 0;
        _pageRotations.Clear();   // 回到主页：逐页旋转态复位（下一文档按自身侧车 db 恢复）
        PageNumberText = "1";
        IsThumbnailPanelVisible = false;
        IsSettingsVisible = false;
        InkTool.ClearHistory();
        PdfName = string.Empty;
        HasPdf = false;   // 触发工具栏/空态按钮 Visibility 切换
        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(CurrentPage));
    }

    /// <summary>按当前视口宽度重建全部页面模型，并加载可见页（尺寸由后台线程预算好传入）。
    /// 容器拆除/填充按 8ms 时间片分批、批间让帧：非虚拟化 ItemsControl 的全量容器实现若集中在一个
    /// 布局帧会冻结 ProgressRing 动画——分批 = 每帧只实现一批，总成本不变只摊薄。</summary>
    private async Task ReloadPages(PageSize[] pageSizes, PageSize[] thumbSizes, int initialPageIndex)
    {
        _isRebuildingPages = true;   // 中间态抑制 UpdateVisiblePages（Pages 与 _pageTopDips 暂不一致）
        // 换文档：作废上一份文档的渲染取消源（在途任务回调里发现页模型已换会自行丢弃）
        foreach (var pendingCts in _pageRenderCancels.Values)
            pendingCts.Dispose();
        _pageRenderCancels.Clear();
        _pendingPageRenders.Clear();
        // 文档切换：停掉旧文档的防抖/清晰/释放计时器（原来只有 GoHome 停，直开新文档会残留）
        _scrollDebounceTimer?.Stop();
        _sharpenTimer?.Stop();
        _releaseTimer?.Stop();
        _scrollIdleTimer?.Stop();
        _zoomActive = false;
        _hasScrollAnchor = false;
        _scrollAnchorTick = 0;
        if (_isZooming) IsZooming = false;
        if (_isScrolling) IsScrolling = false;

        _pdf.ClearCache();
        _openReadyTimer?.Stop();   // 换文档：上一份的预热轮询作废
        _isPreloadingOpen = false;
        _lastCoreFirst = _lastCoreLast = -1;
        _preloadAttempts.Clear();
        _preloadPinnedCount = 0;   // 上一份的留存策略作废
        _openPreloadIndex = 0;
        _openPreloadTotal = 0;
        _loadedStartIndex = -1;
        _loadedEndIndex = -1;
        _thumbLoadedStartIndex = -1;
        _thumbLoadedEndIndex = -1;
        _loadedBlockPages.Clear();
        _motionDraftLo = _motionDraftHi = -1;
        _highlightedThumbIndex = -1;
        _openPreloadOrder.Clear();
        _openPreloadPageSet.Clear();
        _lastRangeFirst = _lastRangeLast = -1;
        _lastVerticalOffset = 0;
        initialPageIndex = Math.Clamp(initialPageIndex, 0, Math.Max(0, pageSizes.Length - 1));
        _firstVisiblePageIndex = initialPageIndex;
        _targetPageWidth = Math.Max(400, _viewportWidth - 40);
        _widthFit = 1.0;   // 新文档：宽度适配复位（页面尺寸固定，宽度变化只改此系数）

        var sw = Stopwatch.StartNew();
        long lastSlice = 0;

        // ① 分批拆除旧页容器：Clear 是一个 Reset 同步拆光（重开文档卡顿源）；逐个 Remove + 片间让帧。
        //    首次打开集合为空，循环体不执行。
        while (Pages.Count > 0)
        {
            Pages.RemoveAt(Pages.Count - 1);
            if (sw.ElapsedMilliseconds - lastSlice >= RebuildPageSliceMs)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);   // 让 Render 帧跑（布局+圆圈动画）
                lastSlice = sw.ElapsedMilliseconds;
            }
        }

        Thumbnails.Clear();   // 虚拟化面板，成本低，同步即可
        SecondarySurfaces.Clear();
        RetainedPages.Clear();
        OnPropertyChanged(nameof(HasSecondarySurfaces));
        OnPropertyChanged(nameof(HasRetainedPages));

        for (int i = 0; i < thumbSizes.Length; i++)
        {
            // NaturalWidth/Height 为未旋转尺寸；显示尺寸按该页旋转角推算（旋转后缩略图宽度仍为 ThumbnailWidth）
            int rotation = _pageRotations.TryGetValue(i, out var deg) ? deg : 0;
            var thumb = new ThumbnailModel
            {
                PageIndex = i,
                NaturalWidth = thumbSizes[i].Width,
                NaturalHeight = thumbSizes[i].Height,
                Rotation = rotation,
            };
            ApplyThumbnailRotation(thumb, rotation);
            Thumbnails.Add(thumb);
        }

        // 缩略图顶部 DIP 前缀和先建：页面分批期间缩略图侧状态保持完整一致（ThumbnailScrollViewer_ScrollChanged 安全）。
        RebuildThumbTopDips();

        // ② 分批填充新页容器：容器在布局帧内实现——批间让帧 = 每帧只实现一批（主修复）。
        for (int i = 0; i < pageSizes.Length; i++)
        {
            // 内容尺寸固定为未旋转尺寸（墨迹坐标系）；显示槽位 = 该页旋转后的包围盒（位图由 PDFium 原生旋转）
            int rotation = _pageRotations.TryGetValue(i, out var deg) ? deg : 0;
            var page = new PageModel
            {
                PageIndex = i,
                ContentWidth = pageSizes[i].Width,
                ContentHeight = pageSizes[i].Height,
                Rotation = rotation,
            };
            ApplyPageRotation(page, rotation);
            // 块级懒加载：打开时只给上次所在页附近建墨迹层，其余页留空占位（滚动/跳页时再补）
            page.IsBlockLoaded = Math.Abs(i - initialPageIndex) <= PageBlockPreload;
            if (page.IsBlockLoaded)
                _loadedBlockPages.Add(i);
            Pages.Add(page);
            if (sw.ElapsedMilliseconds - lastSlice >= RebuildPageSliceMs)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                lastSlice = sw.ElapsedMilliseconds;
            }
        }

        // 构建页面顶部 DIP 前缀和：可见页查找由 O(N) 遍历降为 O(logN) 二分（页面高度固定，缩放仅整体乘 ZoomLevel）。
        // 必须在 _isRebuildingPages=false 之前完成，保证守卫解除时状态已一致。
        RebuildPageTopDips();

        _isRebuildingPages = false;

        OnPropertyChanged(nameof(TotalPages));
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(NormalPageCount));
        OnPropertyChanged(nameof(CurrentNormalPage));
        SyncPageNumberText();

        InkTool.ClearHistory();   // 新文档：旧命令引用的 PageModel 已销毁，清空撤销/重做栈

        UpdateThumbnailHighlight();   // 初始高亮上次所在页
        UpdateMotionDraft();          // 新页模型同步当前移动清晰度状态（换文档时若仍在滚动/缩放态）

        // 首屏位图不在 ReloadPages 里抢跑：由 OpenPdfFile 完成滚动定位后调用 BeginOpenPreload(initialPageIndex)，
        // 优先渲染上次关闭页，再加载该页上下各 18 页。
    }

    /// <summary>滚动/内容位置变化时：实时更新当前页指示与缩略图高亮，位图渲染走去抖（滚动期间不刷新位图）。</summary>
    public void UpdateVisiblePages(double verticalOffset, double viewportHeight)
    {
        _lastVerticalOffset = verticalOffset;
        _lastViewportHeight = viewportHeight;

        if (_isRebuildingPages)   // 重建中间态：Pages 与 _pageTopDips 不一致，跳过本轮
            return;
        if (!HasPdf || Pages.Count == 0 || viewportHeight <= 0)
            return;

        var (first, last) = GetVisiblePageRange(verticalOffset, viewportHeight);
        bool pageExited = _lastRangeFirst >= 0 && (first != _lastRangeFirst || last != _lastRangeLast);
        _lastRangeFirst = first;
        _lastRangeLast = last;

        // 当前页 = 视口中占比最大的页（交界处哪页占得多算哪页）。
        int dominant = GetDominantPageIndex(first, last, verticalOffset, viewportHeight);
        if (dominant >= 0 && dominant != _firstVisiblePageIndex)
        {
            _firstVisiblePageIndex = dominant;
            OnPropertyChanged(nameof(CurrentPage));
            OnPropertyChanged(nameof(CurrentNormalPage));
            UpdateThumbnailHighlight();
            SyncPageNumberText();
            RefreshUInkAuxiliaryViews();
        }

        // 移动草稿缓存只覆盖视口附近页：滚动换页时增量换挂，避免新进入视口的页仍是高清而反复缓存重建。
        if (IsInteracting)
            UpdateMotionDraft();

        // 打开预热阶段由 BeginOpenPreload 按目标页上下 ±18 页统一调度，不走常规滚动加载。
        if (IsOpeningPdf)
            return;

        // 块级懒加载：滚动中不建画布（避免每帧搭 InkCanvas 卡手），停下后由 OnScrollDebounceTick 补
        if (!IsScrolling)
            UpdateLoadedBlocks(first, last);

        // 滚动停止后：补缺失 base；视口内页面（含部分可见）需要清晰的直接补 hi（不等成为当前页）。
        ScheduleScrollRender(pageExited);
    }

    /// <summary>把页码输入框文本同步为当前页。</summary>
    private void SyncPageNumberText()
    {
        string text = CurrentNormalPage.ToString();
        if (PageNumberText != text)
            PageNumberText = text;
    }

    /// <summary>更新缩略图当前页高亮。</summary>
    private void UpdateThumbnailHighlight()
    {
        int idx = _firstVisiblePageIndex;
        if (_highlightedThumbIndex == idx)
            return;
        if (_highlightedThumbIndex >= 0 && _highlightedThumbIndex < Thumbnails.Count)
            Thumbnails[_highlightedThumbIndex].IsCurrent = false;
        if (idx >= 0 && idx < Thumbnails.Count)
            Thumbnails[idx].IsCurrent = true;
        _highlightedThumbIndex = idx;
    }

    /// <summary>页面顶部/底部的缩放后坐标（前缀和 O(1)，整层等比）。</summary>
    private double ScaledPageTop(int i) => _pageTopDips[i] * DisplayScale;
    private double ScaledPageBottom(int i)
    {
        if (i < 0 || i >= Pages.Count) return _pageTopDips[Math.Min(Math.Max(i, 0), _pageTopDips.Length - 1)] * DisplayScale;
        double height = Pages[i].UInkIsRetained ? 0 : Pages[i].Height;
        return (_pageTopDips[i] + height) * DisplayScale;
    }

    private (int First, int Last) GetVisiblePageRange(double verticalOffset, double viewportHeight)
    {
        int n = Pages.Count;
        if (n == 0)
            return (-1, -1);

        var visibleTop = Math.Max(0, verticalOffset);
        var visibleBottom = visibleTop + viewportHeight;

        // 整层等比缩放（槽位固定）：页面布局 = (高度+间距)×DisplayScale，位置由前缀和 O(1) 得到；两个单调条件各一次二分（O(logN)）。
        double TopOf(int i) => ScaledPageTop(i);
        double BottomOf(int i) => ScaledPageBottom(i);

        int firstVisible = -1;
        int lo = 0, hi = n - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (BottomOf(mid) >= visibleTop) { firstVisible = mid; hi = mid - 1; }
            else lo = mid + 1;
        }

        int lastVisible = -1;
        lo = 0; hi = n - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (TopOf(mid) <= visibleBottom) { lastVisible = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        if (firstVisible == -1)
            firstVisible = n - 1;
        if (lastVisible == -1)
            lastVisible = firstVisible;
        while (firstVisible < n && Pages[firstVisible].UInkIsRetained) firstVisible++;
        while (lastVisible >= 0 && Pages[lastVisible].UInkIsRetained) lastVisible--;
        if (firstVisible >= n || lastVisible < 0)
        {
            // 全为保留页时返回空范围，由面板单独查看
            return (0, -1);
        }
        return (firstVisible, Math.Max(firstVisible, lastVisible));
    }

    /// <summary>当前页 = 与视口相交面积最大的页（交界处哪页占得多算哪页；平局取靠前者）。</summary>
    private int GetDominantPageIndex(int first, int last, double verticalOffset, double viewportHeight)
    {
        if (first < 0)
            return first;
        double visibleTop = Math.Max(0, verticalOffset);
        double visibleBottom = visibleTop + viewportHeight;
        int dominant = first;
        double best = -1;
        for (int i = first; i <= last; i++)
        {
            if (Pages[i].UInkIsRetained) continue;
            double inter = Math.Min(ScaledPageBottom(i), visibleBottom) - Math.Max(ScaledPageTop(i), visibleTop);
            if (inter > best)
            {
                best = inter;
                dominant = i;
            }
        }
        return dominant;
    }

    /// <summary>按固定倍率缩放（自动夹在 0.05x~5x）。返回是否发生实际变化（clamp 边界时为 false）。</summary>
    public bool ZoomBy(double factor)
    {
        double next = Math.Clamp(_zoomLevel * factor, 0.05, 5.0);
        if (Math.Abs(next - _zoomLevel) < 1e-9)
            return false;
        ZoomLevel = next;
        return true;
    }

    /// <summary>跳转到指定页（1-based，自动夹在 1~总页数）。滚动由 RequestScrollToPage 完成。</summary>
    public void GoToPage(int page)
    {
        if (!HasPdf || TotalPages == 0)
            return;
        int idx = Math.Clamp(page, 1, TotalPages) - 1;
        while (idx < Pages.Count && Pages[idx].UInkIsRetained) idx++;
        if (idx >= Pages.Count)
        {
            idx = Math.Clamp(page, 1, TotalPages) - 1;
            while (idx >= 0 && Pages[idx].UInkIsRetained) idx--;
            if (idx < 0) idx = 0;
        }
        _firstVisiblePageIndex = idx;
        OnPropertyChanged(nameof(CurrentPage));
        OnPropertyChanged(nameof(CurrentNormalPage));
        SyncPageNumberText();
        RefreshUInkAuxiliaryViews();
        RequestScrollToPage?.Invoke(idx + 1);
    }

    /// <summary>按正常页序（不包含 PPT 保留页）取得 0-based 实际页面索引。</summary>
    public int GetNormalPageIndex(int normalIndex)
    {
        if (normalIndex <= 0) return 0;
        int seen = -1;
        for (int i = 0; i < Pages.Count; i++)
        {
            if (Pages[i].UInkIsRetained) continue;
            seen++;
            if (seen == normalIndex) return i;
        }
        return Math.Max(0, Pages.Count - 1);
    }

    public void GoToPreviousPage()
    {
        int idx = Math.Min(CurrentPage - 2, Pages.Count - 1);
        while (idx >= 0 && Pages[idx].UInkIsRetained) idx--;
        if (idx >= 0) GoToPage(idx + 1);
    }

    public void GoToNextPage()
    {
        int idx = Math.Min(CurrentPage, Pages.Count - 1);
        while (idx < Pages.Count && Pages[idx].UInkIsRetained) idx++;
        if (idx < Pages.Count) GoToPage(idx + 1);
    }

    /// <summary>计算某页（0-based）顶部的垂直偏移，用于跳页滚动（前缀和 O(1)，整层等比）。</summary>
    public double GetPageVerticalOffset(int pageIndex)
    {
        int i = Math.Min(pageIndex, Pages.Count);
        return _pageTopDips[i] * DisplayScale;
    }

    /// <summary>旋转当前页（±90°，顺时针为正）：页面位图按新方向原生重渲染，显示槽位同步交换；
    /// 墨迹坐标系不变（墨迹层仅显示旋转，不改 ISF）。其他页方向与尺寸不受影响。</summary>
    public void RotateCurrentPage(int delta)
    {
        if (!HasPdf || Pages.Count == 0)
            return;
        int index = CurrentPage - 1;
        if (index < 0 || index >= Pages.Count)
            return;

        var page = Pages[index];
        int next = NormalizeRotation(page.Rotation + delta);
        if (next == page.Rotation)
            return;

        page.Rotation = next;
        ApplyPageRotation(page, next);
        page.Image = null;   // 方向变了：按新旋转角重新渲染（缓存按 (页,旋转) 区分，不误用旧方向）

        if (next == 0)
            _pageRotations.Remove(index);
        else
            _pageRotations[index] = next;

        RebuildPageTopDips();

        // 缩略图同步（仅该页；位图尺寸/方向变化 → 清位图，由调用方按新布局重载）
        if (index < Thumbnails.Count)
        {
            var thumb = Thumbnails[index];
            ApplyThumbnailRotation(thumb, next);
            thumb.Image = null;
            thumb.IsLoading = false;
            _thumbLoadedStartIndex = _thumbLoadedEndIndex = -1;   // 强制下一次 LoadThumbnails 重新加载（可见范围可能未变）
            RebuildThumbTopDips();
        }

        ConsoleLog.Write("PDF旋转",
            $"第{index + 1}页: 旋转={next}°, 槽位={page.Width}×{page.Height}, 内容={page.ContentWidth}×{page.ContentHeight}");
    }

    /// <summary>页面显示槽位 = 旋转后包围盒：90/270 时宽高交换，其余与内容尺寸相同。</summary>
    private static void ApplyPageRotation(PageModel page, int rotation)
    {
        bool swap = rotation is 90 or 270;
        page.Width = swap ? page.ContentHeight : page.ContentWidth;
        page.Height = swap ? page.ContentWidth : page.ContentHeight;
    }

    /// <summary>缩略图显示尺寸（位图由渲染层按旋转角原生旋转，尺寸即显示尺寸）：
    /// 旋转后显示宽度恒为 ThumbnailWidth（不撑破侧栏），高度按未旋转宽高比换算。</summary>
    private static void ApplyThumbnailRotation(ThumbnailModel thumb, int rotation)
    {
        thumb.Rotation = rotation;
        if (rotation is 90 or 270)
        {
            thumb.Width = ThumbnailWidth;
            thumb.Height = Math.Max(1, (int)Math.Round(
                ThumbnailWidth * (double)thumb.NaturalWidth / Math.Max(1, thumb.NaturalHeight)));
        }
        else
        {
            thumb.Width = thumb.NaturalWidth;
            thumb.Height = thumb.NaturalHeight;
        }
    }

    /// <summary>重建页面顶部 DIP 前缀和（页面高度 = 当前旋转下的显示槽位高）。</summary>
    private void RebuildPageTopDips()
    {
        _pageTopDips = new double[Pages.Count + 1];
        double acc = 0;
        for (int i = 0; i < Pages.Count; i++)
        {
            _pageTopDips[i] = acc;
            if (!Pages[i].UInkIsRetained)
                acc += Pages[i].Height + PageVerticalMargin;
        }
        _pageTopDips[Pages.Count] = acc;
    }

    /// <summary>重建缩略图顶部 DIP 前缀和（缩略图高度 = 当前旋转下的显示槽位高）。</summary>
    private void RebuildThumbTopDips()
    {
        _thumbTopDips = new double[Thumbnails.Count + 1];
        double acc = 0;
        for (int i = 0; i < Thumbnails.Count; i++)
        {
            _thumbTopDips[i] = acc;
            if (!Thumbnails[i].IsRetained)
                acc += Thumbnails[i].Height;
        }
        _thumbTopDips[Thumbnails.Count] = acc;
    }

    /// <summary>旋转角归一化：仅接受 0/90/180/270，其它值按 0 处理。</summary>
    private static int NormalizeRotation(int degrees)
    {
        int r = ((degrees % 360) + 360) % 360;
        return r is 0 or 90 or 180 or 270 ? r : 0;
    }

    /// <summary>提交页码：解析输入框内容并跳页（Enter/失焦时调用）。</summary>
    public void CommitPageNumber()
    {
        if (!HasPdf)
            return;
        if (int.TryParse(PageNumberText, out int page) && page >= 1 && page <= NormalPageCount)
            GoToPage(GetNormalPageIndex(page - 1) + 1);
        else
            SyncPageNumberText();   // 非法输入回填为当前页
    }

    /// <summary>根据缩略图滚动位置加载可见缩略图及前后缓冲页。extentHeight 用于实测每项图片外布局高度。</summary>
    public void UpdateVisibleThumbnails(double verticalOffset, double viewportHeight, double extentHeight)
    {
        if (!HasPdf || Thumbnails.Count == 0 || viewportHeight <= 0)
            return;

        // 实测每项图片外布局高度：总高度 = Σ(图高 + chrome) → chrome = (extent − Σ图高)/项数。
        // 模板改动/字体行高/IsCurrent 加粗边框都自动吸收；布局未就绪（extent 不足）时保留回退值。
        double sumImages = _thumbTopDips[_thumbTopDips.Length - 1];
        if (extentHeight > sumImages)
            _thumbItemChrome = (extentHeight - sumImages) / Thumbnails.Count;

        var (firstVisible, lastVisible) = GetVisibleThumbnailRange(verticalOffset, viewportHeight);
        LoadThumbnails(firstVisible, lastVisible);
    }

    private (int First, int Last) GetVisibleThumbnailRange(double verticalOffset, double viewportHeight)
    {
        int n = Thumbnails.Count;
        if (n == 0)
            return (-1, -1);

        var visibleTop = Math.Max(0, verticalOffset);
        var visibleBottom = visibleTop + viewportHeight;
        double m = _thumbItemChrome;

        // 缩略图布局高度 = Height + 实测 chrome，位置由前缀和 O(1) 得到；单调条件各一次二分（O(logN)）。
        double TopOf(int i) => _thumbTopDips[i] + i * m;
        double BottomOf(int i) => _thumbTopDips[i + 1] + (i + 1) * m;

        int firstVisible = -1;
        int lo = 0, hi = n - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (BottomOf(mid) >= visibleTop) { firstVisible = mid; hi = mid - 1; }
            else lo = mid + 1;
        }

        int lastVisible = -1;
        lo = 0; hi = n - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (TopOf(mid) <= visibleBottom) { lastVisible = mid; lo = mid + 1; }
            else hi = mid - 1;
        }

        if (firstVisible == -1)
            firstVisible = n - 1;
        if (lastVisible == -1)
            lastVisible = firstVisible;

        return (firstVisible, lastVisible);
    }

    private void LoadThumbnails(int firstVisibleIndex, int lastVisibleIndex)
    {
        if (Thumbnails.Count == 0)
            return;

        var startIndex = Math.Max(0, firstVisibleIndex - ThumbnailBufferSize);
        var endIndex = Math.Min(Thumbnails.Count - 1, lastVisibleIndex + ThumbnailBufferSize);

        // 焦点每次滚动都更新：即使缓冲区未变，也要让排队项按新可见区重排、丢弃滚出期望范围的过期请求
        //（必须在下面的早退之前——可见区在缓冲区内滑动时缓冲区间不变，但优先级要刷新）。
        _pdf.UpdateThumbnailFocus(firstVisibleIndex, lastVisibleIndex, startIndex, endIndex);

        if (startIndex == _thumbLoadedStartIndex && endIndex == _thumbLoadedEndIndex)
            return;

        // 释放已滚出缓冲区的缩略图。
        if (_thumbLoadedStartIndex >= 0 && _thumbLoadedEndIndex >= _thumbLoadedStartIndex)
        {
            for (int i = _thumbLoadedStartIndex; i <= _thumbLoadedEndIndex; i++)
            {
                if (i < startIndex || i > endIndex)
                    Thumbnails[i].Image = null;
            }
        }

        // 渲染缺失的缩略图：后台线程渲染（并发受限、独立 reader），完成后 Dispatcher 更新 UI——
        // 避免大 PDF 打开/快速滚动时逐张阻塞 UI 线程。
        for (int i = startIndex; i <= endIndex; i++)
            RequestThumbnail(i);

        _thumbLoadedStartIndex = startIndex;
        _thumbLoadedEndIndex = endIndex;
    }

    /// <summary>发起单页缩略图渲染（LoadThumbnails 与墨迹刷新共用）：非 force 时已有图/已在加载则跳过。
    /// 渲染宽度取该页旋转后的显示宽 × DPI 系数；完成后校验模型/方向/尺寸未变才回填。</summary>
    private void RequestThumbnail(int index, bool force = false)
    {
        var thumb = Thumbnails[index];
        if (!force && (thumb.Image != null || thumb.IsLoading))
            return;
        thumb.IsLoading = true;
        int rotation = thumb.Rotation;
        int logicalWidth = thumb.Width;   // 旋转后显示宽（DIP）；完成回调据此校验方向/尺寸未变
        int thumbW = (int)Math.Round(logicalWidth * Math.Max(1.0, _dpiScale));
        _pdf.RenderThumbnailAsync(index, thumbW, rotation).ContinueWith(t =>
        {
            var img = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
            Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                thumb.IsLoading = false;
                // ReloadPages 可能已重建集合 / 该页旋转角已变：仅当模型与方向都未变才回填。
                if (img != null && index < Thumbnails.Count && ReferenceEquals(Thumbnails[index], thumb)
                    && thumb.Rotation == rotation && thumb.Width == logicalWidth)
                    thumb.Image = img;
            }));
        });
    }

    /// <summary>缩略图墨迹提供者（UI 线程调用）：引用数组快照；无墨迹返回 null 走纯 PDF 快路径。</summary>
    private ThumbnailInk? GetThumbnailInk(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= Pages.Count)
            return null;
        var page = Pages[pageIndex];
        if (page.Strokes.Count == 0 && page.Shapes.Count == 0)
            return null;
        // 引用数组快照（非深拷贝）：UI 线程只复制引用，微秒级，滚动/刷新/恢复多页时不再顿挫。
        // 后台绘制期间原集合可继续书写/撤销；快照内某笔恰被并发修改（点编辑/属性改，概率极低）
        // 由渲染侧 try/catch 兜底返回 null，旧图仍显示，下次墨迹变更/滚动自愈。
        var snap = page.Strokes.ToArray();
        var shapeSnap = page.Shapes.ToArray();
        return new ThumbnailInk(snap, shapeSnap, page.ContentWidth, page.ContentHeight);
    }

    /// <summary>一页墨迹变更后刷新缩略图：失效该页缓存；已加载/加载中的缩略图立即重新渲染（含墨迹），
    /// 未加载的不动（后续滚动加载时自然带墨迹快照渲染）。</summary>
    public void RefreshThumbnailInk(int pageIndex)
    {
        if (!HasPdf || pageIndex < 0 || pageIndex >= Thumbnails.Count)
            return;
        _pdf.InvalidateThumbnailInk(pageIndex);
        var thumb = Thumbnails[pageIndex];
        bool inLoadedRange = _thumbLoadedStartIndex >= 0
            && pageIndex >= _thumbLoadedStartIndex && pageIndex <= _thumbLoadedEndIndex;
        if (!inLoadedRange && thumb.Image == null && !thumb.IsLoading)
            return;
        // 不清旧图：旧请求已被失效完成为 null（不会回填），新图就位后直接替换——期间旧图保留，无空白闪烁。
        // force 跳过守卫；若恰有新请求在途，RenderThumbnailAsync 的 inflight 去重共享同一任务，安全。
        RequestThumbnail(pageIndex, force: true);
    }

    private void LoadPageImages(int firstVisibleIndex, int lastVisibleIndex, bool needHiInViewport)
    {
        if (Pages.Count == 0)
            return;

        _lastRequestFirst = firstVisibleIndex;
        _lastRequestLast = lastVisibleIndex;
        _lastRequestNeedHi = needHiInViewport;

        // 两级窗口（借鉴 ViewPDF）：视口 ±2 页是"清晰区"（base，放大时 hi）；视口 ±15 页是"预取区"
        // （草稿宽度占位，翻页/滚动不白屏），更远的页滚出即释放。整份预热的文档不受此限，整份留存。
        int coreStart = Math.Max(0, firstVisibleIndex - PageBufferSize);
        int coreEnd = Math.Min(Pages.Count - 1, lastVisibleIndex + PageBufferSize);
        int startIndex = Math.Max(0, firstVisibleIndex - _prefetchPages);
        int endIndex = Math.Min(Pages.Count - 1, lastVisibleIndex + _prefetchPages);
        _lastCoreFirst = coreStart;
        _lastCoreLast = coreEnd;

        // 释放已滚出预取窗口的页面位图。
        if (_loadedStartIndex >= 0 && _loadedEndIndex >= _loadedStartIndex)
        {
            for (int i = _loadedStartIndex; i <= _loadedEndIndex; i++)
            {
                if (i < _preloadPinnedCount)
                    continue;   // 整份预热：预算内的页滚出窗口也不释放（回扫不再闪白）
                if (i < startIndex || i > endIndex)
                {
                    Pages[i].Image = null;
                    CancelPendingRender(i);   // 滚走的页：排队中/未开跑的渲染直接作废，别占着并发名额
                }
            }
        }

        // 渲染缺失页：清晰区要 base（放大时 hi），预取区只要草稿；已有更清晰的位图不降级。
        for (int i = startIndex; i <= endIndex; i++)
        {
            var page = Pages[i];
            bool inCore = i >= coreStart && i <= coreEnd;
            bool wantHi = needHiInViewport && inCore && i >= firstVisibleIndex && i <= lastVisibleIndex
                          && GetRenderWidth(page.Width) > GetBaseWidth(page.Width) * 1.05;
            int desired = ResolveRenderWidth(i, wantHi);
            if (page.Image is not BitmapSource current)
            {
                StartPageRender(i, wantHi);
            }
            else if (current.PixelWidth + 2 < desired)
            {
                // 远景草稿（1024）进入清晰区、或放大后需要更清晰：按当前期望重渲染
                StartPageRender(i, wantHi);
            }
        }

        _loadedStartIndex = startIndex;
        _loadedEndIndex = endIndex;
    }

    /// <summary>该页当前应有的渲染宽度：清晰区（视口 ±2）用 base、放大时用清晰宽；预取区只用草稿宽。</summary>
    private int ResolveRenderWidth(int index, bool wantHi)
    {
        var page = Pages[index];
        int baseW = GetBaseWidth(page.Width);
        bool inCore = _lastCoreFirst < 0 || (index >= _lastCoreFirst && index <= _lastCoreLast);
        if (!inCore)
            return Math.Min(baseW, DraftRenderWidth);   // 远景：降精度占位
        return wantHi ? GetRenderWidth(page.Width) : baseW;
    }

    /// <summary>作废某页排队中的渲染（页面滚出缓冲区时调用）。取消源在完成回调里统一释放。</summary>
    private void CancelPendingRender(int index)
    {
        if (_pageRenderCancels.TryGetValue(index, out var cts))
        {
            try { cts.Cancel(); }
            catch { /* 已取消/已释放：忽略 */ }
        }
    }

    /// <summary>发起一页的后台渲染（UI 线程调用）。单飞去重：同页在途渲染未完成时新请求由
    /// 完成回调的期望宽度重算兜底（尺寸过期自动按当前期望重发），此处直接跳过。</summary>
    private void StartPageRender(int index, bool wantHi)
    {
        if (index < 0 || index >= Pages.Count || _pendingPageRenders.Contains(index))
            return;
        var page = Pages[index];
        _pendingPageRenders.Add(index);
        int rotation = page.Rotation;   // 位图按该页旋转角原生渲染；完成回调校验方向未变
        double slotWidth = page.Width, slotHeight = page.Height;   // 完成回调校验槽位尺寸未变（真实页尺寸回填后重渲染）
        int width = ResolveRenderWidth(index, wantHi);
        int baseWidth = GetBaseWidth(page.Width);
        // 每页一个取消源：快速滚动时被跳过的页不再白渲染整张 ≈20MB 位图（PDFium 调用本身不可中断，
        // 取消点落在拿到并发名额之后、开跑之前）。
        var cts = new CancellationTokenSource();
        if (_pageRenderCancels.Remove(index, out var oldCts))
            oldCts.Dispose();
        _pageRenderCancels[index] = cts;
        // hi（超采样）不进 LRU；草稿图不进 LRU（同一页的 base 已是 LRU 键，混用会拿错尺寸）；其余走 base 缓存
        Task<ImageSource> task = wantHi && width >= GetRenderWidth(page.Width)
            ? _pdf.RenderPageAsync(index, width, page.Width, page.Height, rotation, cts.Token)
            : width < baseWidth
                ? _pdf.RenderPageDraftAsync(index, width, page.Width, page.Height, rotation, cts.Token)
                : _pdf.RenderPageBaseAsync(index, width, page.Width, page.Height, rotation, cts.Token);
        task.ContinueWith(t => Application.Current?.Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => CompletePageRender(index, page, rotation, slotWidth, slotHeight, t))));
    }

    /// <summary>后台渲染完成回填（UI 线程，Background 优先级——不与输入/湿墨抢帧）：
    /// 校验页模型仍有效、方向未变后按当前期望宽度决定：赋值 / 丢弃（尺寸过期且已滚出缓冲）/ 按当前期望重发。</summary>
    private void CompletePageRender(int index, PageModel page, int rotation, double slotWidth, double slotHeight, Task<ImageSource> task)
    {
        _pendingPageRenders.Remove(index);
        if (_pageRenderCancels.Remove(index, out var cts))
            cts.Dispose();
        if (index >= Pages.Count || !ReferenceEquals(Pages[index], page))
            return;   // 文档已重建，丢弃
        if (page.Rotation != rotation
            || Math.Abs(page.Width - slotWidth) > 0.01 || Math.Abs(page.Height - slotHeight) > 0.01)
        {
            StartPageRender(index, _lastRequestNeedHi && index >= _lastRequestFirst && index <= _lastRequestLast);   // 方向/槽位尺寸已变：按新尺寸重发
            return;
        }
        if (task.IsCanceled)
            return;   // 主动作废（已滚出缓冲），不算失败
        if (!task.IsCompletedSuccessfully)
        {
            App.Log($"RenderPage p{index}", task.Exception?.GetBaseException());
            return;   // 放弃本次，下一轮防抖会重试
        }
        if (task.Result is not BitmapSource bmp)
            return;

        if (_isPreloadingOpen && _openPreloadPageSet.Contains(index))
        {
            page.Image = bmp;   // 打开预热：与滚动窗口记账无关，位图直接落位（进度由轮询推进）
            return;
        }

        // 已滚出缓冲区（LoadPageImages 已置 Image=null）：丢弃。
        if (index < _loadedStartIndex || index > _loadedEndIndex)
            return;

        int baseW = GetBaseWidth(page.Width);
        int hiW = GetRenderWidth(page.Width);
        bool wantHi = _lastRequestNeedHi && index >= _lastRequestFirst && index <= _lastRequestLast
                      && hiW > baseW * 1.05;
        int desired = ResolveRenderWidth(index, wantHi);

        if (page.Image is BitmapSource current && current.PixelWidth + 2 >= desired)
            return;   // 已有够用的位图（含更清晰），不降级、防乒乓
        if (bmp.PixelWidth + 2 >= desired)
        {
            page.Image = bmp;
            return;
        }

        // 尺寸不够（远景草稿进入清晰区）：先顶上占位不白屏，再按当前期望升级。
        if (page.Image is not BitmapSource)
            page.Image = bmp;

        // 交付尺寸过期（缩放/预热升级在渲染期间变化）：按当前期望重新发起。
        StartPageRender(index, wantHi);
    }

    /// <summary>窗口最小化/隐藏时停渲染与释放定时器；恢复前台时不主动重渲染
    /// （位图已在位，WPF 自动重传纹理），仅重启 1s 空闲释放计时，避免恢复瞬间同步渲染闪烁。</summary>
    public void OnWindowVisibilityChanged(bool visible)
    {
        if (!visible)
        {
            _scrollDebounceTimer?.Stop();
            _sharpenTimer?.Stop();
            _releaseTimer?.Stop();
            _scrollIdleTimer?.Stop();
            IsScrolling = false;
            return;
        }

        RestartReleaseTimer();
    }

    public void Dispose()
    {
        _scrollDebounceTimer?.Stop();
        _sharpenTimer?.Stop();
        _releaseTimer?.Stop();
        _scrollIdleTimer?.Stop();
        _pdf.Dispose();
    }
}
