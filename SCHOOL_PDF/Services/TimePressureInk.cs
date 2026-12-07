using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Input.StylusPlugIns;
using System.Windows.Media;
using System.Windows.Threading;

namespace SchoolPdf.Services;

/// <summary>时间笔锋的一个采样点（笔线程写入、UI 线程读取，两者都须持有控制器锁）。</summary>
internal struct TimePressureSample
{
    public double X;   // 页面坐标（与 Stroke 同一空间，外层整层 ScaleTransform 负责屏幕缩放）
    public double Y;
    public double T;   // 相对落笔时刻的毫秒数
    public double P;   // 硬件压力（鼠标/触摸恒 0.5）
    public double V;   // ICC CE 实时软笔压力（速度混合硬件压力，0.08~1）
}

/// <summary>一欧元滤波（One Euro Filter）：ICC CE 实时软笔用它平滑压力，低速时稳、快速时跟手不滞后。
/// 参数与 ICC CE 一致（MinCutoff=1、Beta=0.02、DCutoff=1）。</summary>
internal sealed class OneEuroFilter
{
    private readonly double _minCutoff;
    private readonly double _beta;
    private readonly double _dCutoff;
    private double _xHat, _dxHat, _lastRaw;
    private bool _hasLastRaw, _hasX, _hasDx;

    public OneEuroFilter(double minCutoff, double beta, double dCutoff)
    {
        _minCutoff = minCutoff;
        _beta = beta;
        _dCutoff = dCutoff;
    }

    public double Filter(double value, double dtSeconds)
    {
        double dt = Math.Max(1e-4, dtSeconds);
        double rawDx = _hasLastRaw ? (value - _lastRaw) / dt : 0.0;
        _lastRaw = value;
        _hasLastRaw = true;

        double aD = Alpha(_dCutoff, dt);
        _dxHat = _hasDx ? _dxHat + aD * (rawDx - _dxHat) : rawDx;
        _hasDx = true;

        double cutoff = _minCutoff + _beta * Math.Abs(_dxHat);
        double a = Alpha(cutoff, dt);
        _xHat = _hasX ? _xHat + a * (value - _xHat) : value;
        _hasX = true;
        return _xHat;
    }

    private static double Alpha(double cutoff, double dt)
    {
        double tau = 1.0 / (2.0 * Math.PI * Math.Max(1e-6, cutoff));
        return 1.0 / (1.0 + tau / dt);
    }
}

/// <summary>时间笔锋输入插件：在笔线程按包采集「坐标 + 时间戳 + 硬件压力」写入控制器带锁缓冲。
/// 按 stylus 设备 id 路由到各自会话——多设备（手掌/第二触点/多指）互不串样。
/// 采集设备由控制器判定：时间笔锋/硬笔屏蔽（主设备）或多指自绘（全部设备）。
/// 触摸提升到 Stylus 时，同一批里会周期性夹带已处理过的帧内历史点，由 AppendSamples 逐点判重拒绝。</summary>
internal sealed class TimePressurePlugIn : StylusPlugIn
{
    private readonly TimePressureController _controller;
    private readonly Dictionary<int, int> _active = new();   // 落笔中的全部设备（含未采集）→ tabletDeviceId

    public TimePressurePlugIn(TimePressureController controller) => _controller = controller;

    protected override void OnStylusDown(RawStylusInput rawStylusInput)
    {
        int id = rawStylusInput.StylusDeviceId;
        if (_active.ContainsKey(id))
        {
            // 同一设备号再次落笔 = 上一次的抬笔事件丢失（会话僵死、叠加层湿墨常驻）：
            // 先丢弃旧会话再开新笔，避免旧湿墨跟着粗细/颜色变化且无法撤销。
            _controller.AbortStroke(id);
            _active.Remove(id);
        }
        _active[id] = rawStylusInput.TabletDeviceId;
        // 未接收集的设备（多指书写关闭时的第二触点/手掌）只登记、不采集——绝不写入他人会话
        if (!_controller.ShouldCollect(id, rawStylusInput.TabletDeviceId))
            return;
        _controller.BeginStroke(id, rawStylusInput.TabletDeviceId);
        _controller.AppendSamples(id, rawStylusInput.GetStylusPoints());
    }

    protected override void OnStylusMove(RawStylusInput rawStylusInput)
    {
        int id = rawStylusInput.StylusDeviceId;
        if (!_active.ContainsKey(id) || !_controller.HasSession(id))
            return;   // 只处理本设备自己的会话
        _controller.AppendSamples(id, rawStylusInput.GetStylusPoints());
    }

    protected override void OnStylusUp(RawStylusInput rawStylusInput)
    {
        int id = rawStylusInput.StylusDeviceId;
        if (!_active.TryGetValue(id, out int tabletId))
            return;
        if (_controller.HasSession(id))
        {
            _controller.AppendSamples(id, rawStylusInput.GetStylusPoints());
            _controller.MarkStrokeUp(id);   // 记录真实抬笔时刻（定格时间基准），必须在 NotifyWhenProcessed 之前
        }
        // 抬笔后在 UI 线程补最后一帧 / 提交自绘笔画（未采集设备也要通知，用于清主设备标记）
        rawStylusInput.NotifyWhenProcessed(new DeviceUpInfo(id, tabletId));
    }

    protected override void OnStylusUpProcessed(object? callbackData, bool targetVerified)
    {
        if (callbackData is not DeviceUpInfo info)
            return;
        _active.Remove(info.DeviceId);
        _controller.OnDeviceUpProcessed(info.DeviceId, info.TabletDeviceId);
    }

    private sealed record DeviceUpInfo(int DeviceId, int TabletDeviceId);
}

/// <summary>时间笔锋叠加层：承载「已定型段」（追加式，每段只画一次）与「生长段」（每帧重绘）两层视觉。
/// 每个 stylus 设备一组独立视觉层（多指/手掌互不覆盖）；不参与命中测试以免挡住墨迹交互。</summary>
public sealed class TimePressureOverlay : FrameworkElement
{
    private readonly ContainerVisual _root = new();
    private readonly Dictionary<int, SessionLayer> _layers = new();

    /// <summary>单个设备的视觉层：容器 + 生长视觉 + 已定型视觉列表（生长层永远在同类已定型段之上）。</summary>
    internal sealed class SessionLayer
    {
        internal readonly ContainerVisual Root = new();
        internal readonly DrawingVisual Growing = new();
        internal readonly List<DrawingVisual> Committed = new();
    }

    public TimePressureOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;   // 湿墨裁剪到本页：InkCanvas 自身 ClipToBounds=true 会裁干墨，叠加层若不裁，越界湿墨会盖到相邻页面（松手后随清空消失，形成"跨画布又消失"的假象）
        AddVisualChild(_root);
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => _root;

    /// <summary>跟随宿主铺满页面（默认 MeasureOverride 返回 0，会让 Auto 尺寸的宿主量不出高度）。</summary>
    protected override Size MeasureOverride(Size availableSize)
        => new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
               double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

    /// <summary>为设备建立（或重建）视觉层：同 id 的旧层先移除，避免残留。</summary>
    internal SessionLayer AddSessionLayer(int deviceId)
    {
        RemoveSessionLayer(deviceId);
        var layer = new SessionLayer();
        layer.Root.Children.Add(layer.Growing);
        _root.Children.Add(layer.Root);
        _layers[deviceId] = layer;
        return layer;
    }

    /// <summary>移除设备的视觉层（原地清空，不增删其他层）。</summary>
    internal void RemoveSessionLayer(int deviceId)
    {
        if (!_layers.Remove(deviceId, out var layer))
            return;
        _root.Children.Remove(layer.Root);
        ClearLayer(layer);
    }

    /// <summary>追加一个用于承载「已定型段」的视觉（插在生长层之下，保证生长段永远在最上）。</summary>
    internal DrawingVisual AddCommittedVisual(SessionLayer layer)
    {
        var visual = new DrawingVisual();
        layer.Root.Children.Insert(layer.Root.Children.Count - 1, visual);
        layer.Committed.Add(visual);
        return visual;
    }

    /// <summary>打开该设备生长层的绘制上下文（每帧调用会清空并重绘生长段）。</summary>
    internal DrawingContext OpenGrowing(SessionLayer layer) => layer.Growing.RenderOpen();

    /// <summary>清空全部设备的内容（原地清空，不增删视觉树，避免布局抖动）。</summary>
    public void Clear()
    {
        foreach (var deviceId in new List<int>(_layers.Keys))
            RemoveSessionLayer(deviceId);
    }

    private static void ClearLayer(SessionLayer layer)
    {
        foreach (var visual in layer.Committed)
        {
            layer.Root.Children.Remove(visual);
            visual.RenderOpen().Close();
        }
        layer.Committed.Clear();
        layer.Growing.RenderOpen().Close();
    }
}

/// <summary>时间笔锋的自定义动态渲染器：武装状态下不调用 base（屏蔽 InkCanvas 默认湿墨，改由叠加层按时间生长绘制）。
/// 未武装时原样放行。</summary>
internal sealed class TimePressureDynamicRenderer : DynamicRenderer
{
    private readonly TimePressureController _controller;

    public TimePressureDynamicRenderer(TimePressureController controller) => _controller = controller;

    protected override void OnDraw(DrawingContext drawingContext, StylusPointCollection stylusPoints, Geometry geometry, Brush fillBrush)
    {
        // 浮动栏防穿透：本笔起点落在栏体上时整笔不落湿墨（宿主在 PreviewStylusDown 里置位）
        if (_controller.CollectArmed || _controller.ShieldArmed || _controller.BarBlockPending)
            return;
        base.OnDraw(drawingContext, stylusPoints, geometry, fillBrush);
    }
}

/// <summary>时间笔锋控制器（每个画布一个）：按 stylus 设备分会话——采集点在笔线程写入、
/// UI 线程按帧渲染生长动画、抬笔时把各点定格压力写回 Stroke 或自建 Stroke 交宿主入集合。</summary>
public sealed class TimePressureController
{
    private const double TipWidthPx = 0;      // 实验：起始/末端最低宽度 = 精确 0（原 0.1；用户实测对比收笔末端形态）
    private const int CommitOverlap = 1;      // 提交段向前重叠的点数：折线几何逐段确定，重叠区两次绘制完全重合，1 点即可保证段间路径连续
    private const int CommitBatchPoints = 64; // 攒批提交阈值：成熟点攒够该数量才追加一个 committed 视觉（长笔画视觉数 ≈ 总点数/64，而非 ≈ 帧数）

    /// <summary>自绘笔画标记：宿主据此外键从 Stroke 取回 stylus 设备 id（供定格/清场）。</summary>
    public static readonly Guid SelfDrawnDeviceGuid = new("7B0A7E4C-6B2A-4E1F-9E0C-3B1F2C5A8D41");

    /// <summary>墨迹点长满时长（ms）：由设置「时间笔锋墨迹点长满时间」驱动（MainWindow 同步），数字越大笔锋越明显。</summary>
    public double GrowMs { get; set; } = 50.0;

    private readonly InkCanvas _canvas;
    private readonly TimePressureOverlay _overlay = new();
    private readonly object _sync = new();
    private readonly Dictionary<int, DeviceSession> _sessions = new();
    private readonly HashSet<int> _downDevices = new();   // 当前落笔中的设备（含未采集），用于认主
    private readonly Dictionary<int, bool> _stylusTablets = new();   // tabletDeviceId → 是否数位笔（缓存）

    private int _primaryDeviceId = -1;        // InkCanvas 原生收墨的那支（首个落笔设备）
    private long _sessionToken;               // 会话令牌自增（锁内）
    private volatile bool _barBlockPending;   // 本笔起点落在浮动栏上：整笔不落墨（防栏上点击穿透到页面）
    private volatile bool _collectArmed;      // 时间笔锋（主设备）武装
    private volatile bool _shieldArmed;       // 硬笔 0/1 屏蔽压感（主设备）武装
    private volatile bool _selfDrawAllDevices;// 全部设备由叠加层自绘（多指书写/多触摸）
    private bool _renderingHooked;            // 仅笔画进行中订阅 CompositionTarget.Rendering

    /// <summary>单设备会话（笔线程采集、UI 线程渲染，状态改动均持锁）。</summary>
    private sealed class DeviceSession
    {
        public int DeviceId;
        public int TabletDeviceId;
        public readonly List<TimePressureSample> Samples = new();
        public readonly Stopwatch Clock = new();
        public double UpElapsedMs;      // 0 = 未收到抬笔
        public double LastBatchEndMs;
        public int CommittedBoundary;   // 已提交（冻结进 committed 层）的采样下标（不含）
        public TimePressureOverlay.SessionLayer? Layer;
        public readonly HashSet<(double X, double Y, float P)> Received = new();   // 已接受的输入点（判重用）
        public double LastSampleElapsedMs;   // 最近一次收点时刻（僵死判定用：有它才说明会话仍在收点）
        public double SmoothedRateHz = 90;   // 采样率指数平滑（ICC CE：0.85/0.15），用于速度归一分母
        public bool SawPressureVariation;    // 本笔出现过真实硬件压感（否则纯速度软笔）
        public readonly OneEuroFilter FilterPressure = new(1f, 0.02f, 1f);   // ICC CE 同款压力平滑
        public bool InProgress;
        public bool Frozen;             // 停止收点（保留已采样本）：双指手势保留墨迹时由宿主置位
        public bool Translucent;   // 半透明笔（荧光笔）：不做分批提交，避免接缝处重复绘制导致 alpha 叠加圆点
        public long Token;   // 会话令牌：延迟清理只在令牌仍匹配时生效，防误杀同设备的下一笔
    }

    public TimePressureController(InkCanvas canvas) => _canvas = canvas;

    public TimePressureOverlay Overlay => _overlay;

    public bool CollectArmed => _collectArmed;

    /// <summary>浮动栏防穿透标记：为真时实时渲染器不画湿墨（抬笔自动清除）。</summary>
    internal bool BarBlockPending => _barBlockPending;

    /// <summary>宿主判定本笔起点落在浮动栏上时调用：屏蔽这一笔的湿墨。</summary>
    internal void BlockStrokeForBar() => _barBlockPending = true;

    public bool ShieldArmed => _shieldArmed;

    /// <summary>全部设备都由叠加层绘制并自提交（多指书写/多触摸）；关闭时主设备仍走原生命中管线。</summary>
    public bool SelfDrawAllDevices
    {
        get => _selfDrawAllDevices;
        set
        {
            if (_selfDrawAllDevices == value)
                return;
            _selfDrawAllDevices = value;
            if (value)
                RefreshTabletTypes();   // 定格时按平板类型兜底匹配会话
            else
                AbortStroke();          // 切到橡皮/选择/形状：丢弃在绘会话与叠加层湿墨，防残留被提交
        }
    }

    /// <summary>预扫描平板类型（必须在 UI 线程）：定格兜底时区分数位笔与触摸设备。</summary>
    public void RefreshTabletTypes()
    {
        try
        {
            foreach (TabletDevice tablet in Tablet.TabletDevices)
            {
                lock (_sync)
                    _stylusTablets[tablet.Id] = tablet.Type == TabletDeviceType.Stylus;
            }
        }
        catch
        {
            // 平板服务不可用时保持既有缓存（未知按触摸处理）
        }
    }

    /// <summary>页面缩放（外层整层 ScaleTransform），用于把「屏幕针尖宽度」换算回页面坐标。</summary>
    public double DisplayScale { get; set; } = 1.0;

    /// <summary>「启用压感」开关：关闭时时间笔锋的封顶压力统一为 0.5（与既有归一语义一致）。</summary>
    public bool PressureEnabled { get; set; } = true;

    /// <summary>「荧光笔启用压力感应」开关：关闭（默认）时荧光笔湿墨封顶压力恒 0.5（等粗），开启时吃硬件压力。</summary>
    public bool HighlighterPressureEnabled { get; set; }

    /// <summary>ICC CE 实时软笔（速度笔锋）：湿墨与定格压力由「速度混合硬件压力」算出，不做时间生长。
    /// 由宿主按「实时软笔笔锋 + 软笔（压感）+ 画笔模式 + 非荧光笔 + 非形状手绘」武装。</summary>
    public bool SoftPenMode { get; set; }

    /// <summary>自绘笔画提交事件（UI 线程）：宿主 Add 到 Strokes 并走既有收笔处理（笔锋改写/墨迹纠正/撤销）。</summary>
    public event Action<Stroke, int>? StrokeReady;

    /// <summary>会话结束（UI 线程）：任何原因（正常抬笔/中断/超时补收笔）清场后触发，宿主据此移除同设备残留预览视觉。</summary>
    public event Action<int>? SessionEnded;

    /// <summary>由 UI 线程在「时间笔锋 + 画笔模式 + 非荧光笔」条件变化时同步；失去武装即中断全部会话。</summary>
    public void SetCollectArmed(bool armed)
    {
        if (_collectArmed == armed)
            return;
        _collectArmed = armed;
        if (!armed)
            AbortStroke();
    }

    /// <summary>屏蔽模式（0/1 笔锋 + 硬笔）：屏蔽默认湿墨、叠加层等宽自绘（无生长动画），
    /// 抬笔由 StrokeCollected 清场（干墨笔锋改写照常）；失去武装即中断全部会话。</summary>
    public void SetShieldArmed(bool armed)
    {
        if (_shieldArmed == armed)
            return;
        _shieldArmed = armed;
        if (!armed)
            AbortStroke();
    }

    /// <summary>中断全部会话（模式切换/画布卸载/第 2 指停墨等多入口调用）。</summary>
    public void AbortStroke()
    {
        List<int> ids;
        lock (_sync)
        {
            ids = new List<int>(_sessions.Keys);
            _primaryDeviceId = -1;
            _downDevices.Clear();
        }
        foreach (var id in ids)
            EndSession(id);
    }

    /// <summary>中断指定设备的会话（手掌擦除等：只丢弃该设备的湿墨，不影响其他手指）。</summary>
    public void AbortStroke(int deviceId) => EndSession(deviceId);

    /// <summary>停止全部会话继续收点，但保留已采样本与叠加层湿墨（供随后的收笔定格）。
    /// 双指手势中断笔画但保留这一笔时调用；与 <see cref="AbortStroke()"/> 的区别只在"不销毁会话"。</summary>
    public void FreezeCollectAll()
    {
        lock (_sync)
            foreach (var session in _sessions.Values)
                session.Frozen = true;
    }

    /// <summary>指定设备当前是否有在绘会话（画板宿主据此跳过 StrokeVisual 自绘）。</summary>
    public bool HasSession(int deviceId)
    {
        lock (_sync)
            return _sessions.TryGetValue(deviceId, out var session) && session.InProgress;
    }

    /// <summary>清掉指定设备的会话与视觉（幂等；宿主在收笔处理后调用）。</summary>
    public void EndStroke(int deviceId) => EndSession(deviceId);

    /// <summary>仅在"该设备有会话、从未收到抬笔，且已经一段时间没有新采样"时结束。
    /// 捕获丢失（LostStylusCapture）在多触摸/切 EditingMode 时会瞬时触发，正在书写的会话仍有持续采样，
    /// 不能当成抬笔丢失杀掉，否则湿墨丢失、退回等宽预览（落笔即最终粗细）。</summary>
    public void AbortStrokeIfPending(int deviceId, double minIdleMs = 700)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session) || session.UpElapsedMs > 0)
                return;
            if (session.Clock.Elapsed.TotalMilliseconds - session.LastSampleElapsedMs < minIdleMs)
                return;   // 仍在收点：不是僵死会话
        }
        EndSession(deviceId);
    }

    // ───────────────────────────── 采集入口 ─────────────────────────────

    /// <summary>该设备是否归叠加层采集渲染。全部自绘模式（多指书写/多触摸，宿主已关原生命中管线）下所有设备都采集；
    /// 其余模式只采主设备（InkCanvas 原生收墨的那支）。</summary>
    internal bool ShouldCollect(int deviceId, int tabletDeviceId)
    {
        lock (_sync)
        {
            _downDevices.Add(deviceId);
            // 主设备 = 当前落笔中的第一支（InkCanvas 原生收墨的那支）。上一支已抬起则改认本支，
            // 保证连续快速落笔都能拿到"主设备"身份（不影响尚未定格的上一条笔画：定格按 id 取会话）。
            if (_primaryDeviceId == -1 || !_downDevices.Contains(_primaryDeviceId))
                _primaryDeviceId = deviceId;
            bool primary = deviceId == _primaryDeviceId;
            if (_selfDrawAllDevices)
                return true;
            if (_collectArmed || _shieldArmed)
                return primary;
            return false;
        }
    }

    internal void BeginStroke(int deviceId, int tabletDeviceId)
    {
        var session = new DeviceSession { DeviceId = deviceId, TabletDeviceId = tabletDeviceId, InProgress = true };
        lock (_sync)
        {
            session.Token = ++_sessionToken;
            _sessions[deviceId] = session;   // 同设备重复落笔：旧会话被替换（视觉层在 StartRendering 内重建）
            session.Clock.Restart();
        }
        OnUi(() => StartRendering(deviceId));
    }

    internal void AppendSamples(int deviceId, StylusPointCollection points)
    {
        if (points == null || points.Count == 0)
            return;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session) || !session.InProgress)
                return;
            if (session.Frozen)
                return;   // 已停收点（双指手势保留墨迹）：拒绝后续采样，已有样本留给收笔定格

            // 批内逐点分摊时间戳：输入管线会成批递交采样（收笔减速段/抬笔包常合并），
            // 若批内所有点共用同一时刻，点龄相同 → 定格压力相同 → 末端宽度平台收不到针尖。
            // 按批内累计空间距离比例分摊到 [上一批时刻, 本批时刻]：批内点距极不均匀
            // （急停密集、甩笔稀疏），按序号均分会让点龄与真实书写进度错位，
            // 宽度变化集中在错误位置 → 沿笔画出现无规律忽粗忽细。
            double tEnd = session.Clock.Elapsed.TotalMilliseconds;
            double tStart = session.LastBatchEndMs;
            if (tEnd <= tStart)
                tEnd = tStart + 0.01;   // 同批同刻兜底：保持每点时间戳严格递增

            // 批内点可能"最新在前"（触摸提升的批）：用几何连续性定起点，避免这一批被画成往回的一段。
            bool reverse = false;
            if (session.Samples.Count > 0 && points.Count >= 2)
            {
                var tail = session.Samples[^1];
                double dFirst = Dist(points[0].X, points[0].Y, tail.X, tail.Y);
                double dLast = Dist(points[points.Count - 1].X, points[points.Count - 1].Y, tail.X, tail.Y);
                reverse = dFirst > dLast;
            }

            var clean = new List<(double X, double Y, float P)>(points.Count);
            for (int bi = 0; bi < points.Count; bi++)
            {
                var point = points[reverse ? points.Count - 1 - bi : bi];
                var key = (point.X, point.Y, point.PressureFactor);
                if (!session.Received.Add(key))
                    continue;   // 已收过的帧内历史回放点：与原生 InkCanvas 一样拒绝；新点照收（含回放批里夹带的新点）
                clean.Add((point.X, point.Y, point.PressureFactor));
            }
            int n = clean.Count;
            if (n == 0)
                return;

            // 总距离（页面坐标欧氏距离；全批重合点时退回序号均分）
            double total = 0;
            for (int i = 1; i < n; i++)
            {
                double dx = clean[i].X - clean[i - 1].X;
                double dy = clean[i].Y - clean[i - 1].Y;
                total += Math.Sqrt(dx * dx + dy * dy);
            }
            bool byDistance = total > 1e-9;
            double cum = 0;
            double tPrev = tStart;
            for (int i = 0; i < n; i++)
            {
                if (i > 0)
                {
                    double dx = clean[i].X - clean[i - 1].X;
                    double dy = clean[i].Y - clean[i - 1].Y;
                    cum += Math.Sqrt(dx * dx + dy * dy);
                }
                double frac = byDistance ? cum / total : (double)(i + 1) / n;
                double t = tStart + (tEnd - tStart) * frac;
                if (t <= tPrev)
                    t = tPrev + 1e-3;   // 严格递增兜底（批内重合/等距点同刻）
                tPrev = t;
                double softPen = 0.5;
                if (SoftPenMode)
                {
                    if (session.Samples.Count > 0)
                    {
                        // ICC CE 实时软笔：dist/dt（换算到屏幕 DIP/秒）→ 宽度缩放 → 压力，与硬件压力按 mix 混合
                        var prev = session.Samples[^1];
                        double dx = clean[i].X - prev.X;
                        double dy = clean[i].Y - prev.Y;
                        double distPage = Math.Sqrt(dx * dx + dy * dy);
                        double dt = Math.Max(0.001, (t - prev.T) / 1000.0);
                        double speedScreen = distPage * Math.Max(0.05, DisplayScale) / dt;
                        session.SmoothedRateHz = session.SmoothedRateHz * 0.85 + (1.0 / dt) * 0.15;

                        double hw = clean[i].P;
                        if (double.IsNaN(hw) || hw <= 0)
                            hw = 0.5;
                        if (Math.Abs(hw - 0.5) > 0.02)
                            session.SawPressureVariation = true;
                        bool usePressure = PressureEnabled && session.SawPressureVariation;

                        double widthScale = Math.Clamp(1.15 - speedScreen / (1800.0 + session.SmoothedRateHz * 3.5), 0.45, 1.25);
                        double width = widthScale * (usePressure ? 0.25 + 0.75 * hw : 1.0);
                        double speedPressure = Math.Clamp((width - 0.42) / 1.16, 0.08, 1.0);
                        const double mix = 0.45;   // ICC CE 默认 VelocityBrushTipMix
                        double pressure = usePressure ? (1.0 - mix) * hw + mix * speedPressure : speedPressure;
                        pressure = Math.Clamp(pressure, 0.08, 1.0);
                        pressure = session.FilterPressure.Filter(pressure, dt);
                        softPen = Math.Clamp(pressure, 0.08, 1.0);
                    }
                    else
                    {
                        // 落笔第一点：速度视为 0，ICC CE 给「厚起笔」
                        softPen = 0.63;
                    }
                }
                session.Samples.Add(new TimePressureSample { X = clean[i].X, Y = clean[i].Y, T = t, P = clean[i].P, V = softPen });
            }
            // 记实际末点时刻（非 tEnd）：兜底超调时仍保证跨批严格单调；正常末点 frac=1 → tPrev==tEnd
            session.LastBatchEndMs = tPrev;
            session.LastSampleElapsedMs = tPrev;   // 僵死判定：仍在持续收点的会话不允许被捕获丢失误杀
        }
    }

    private static double Dist(double x1, double y1, double x2, double y2)
    {
        double dx = x1 - x2;
        double dy = y1 - y2;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>记录抬笔包到达时刻（笔线程 OnStylusUp 调用，紧跟真实物理抬笔）。
    /// 定格必须以该时刻为"现在"——若用 UI 线程 StrokeCollected 的执行时刻，
    /// 墨水管线延迟（30~100ms+）会灌大末点点龄，导致快速甩笔也定格成全宽圆点。</summary>
    internal void MarkStrokeUp(int deviceId)
    {
        lock (_sync)
        {
            if (_sessions.TryGetValue(deviceId, out var session) && session.InProgress)
                session.UpElapsedMs = session.Clock.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>抬笔处理（UI 线程，OnStylusUpProcessed 调用）：自绘设备提交笔画；主设备（原生收墨）只补最后一帧。</summary>
    internal void OnDeviceUpProcessed(int deviceId, int tabletDeviceId)
    {
        _barBlockPending = false;   // 一笔结束：撤掉浮动栏防穿透屏蔽
        if (SessionFullyInsideFloatingBar(deviceId))
        {
            // 整笔落在浮动栏上（点按钮时被广域投递的触摸/笔触点）：丢弃，避免"点按钮原地出墨点"
            lock (_sync)
                _downDevices.Remove(deviceId);
            EndSession(deviceId);
            return;
        }
        lock (_sync)
            _downDevices.Remove(deviceId);
        if (ShouldCommitOnUp(deviceId, tabletDeviceId))
        {
            CommitSelfDrawnStroke(deviceId);
            return;
        }
        RenderSession(deviceId, useUpTime: true);
        // 原生收墨设备：会话要留到随后的 StrokeCollected（case 3 的 FreezeFinalize 还要读采样），
        // 因此放到 Background 优先级清场——输入管线（含 StrokeCollected）优先级更高，必先执行。
        // 令牌校验：若期间同一设备已开始下一笔，不误杀新会话。
        long token;
        lock (_sync)
            token = _sessions.TryGetValue(deviceId, out var session) ? session.Token : -1;
        OnUi(() => _overlay.Dispatcher.BeginInvoke(
            DispatcherPriority.Background,
            new Action(() => EndSessionIfToken(deviceId, token))));
    }

    /// <summary>本设备整笔采样是否全部落在浮动栏矩形内（点按钮原地生成墨点的判定）。</summary>
    private bool SessionFullyInsideFloatingBar(int deviceId)
    {
        var bar = SchoolPdf.Controls.InkToolBar.Current;
        if (bar is null || !bar.IsBarInputRegionActive)
            return false;
        var rect = bar.BarRectIn(_canvas);
        if (rect.IsEmpty || rect.Width < 4 || rect.Height < 4)
            return false;
        rect.Inflate(2, 2);
        List<TimePressureSample> samples;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session) || session.Samples.Count == 0)
                return false;
            samples = new List<TimePressureSample>(session.Samples);
        }
        foreach (var sample in samples)
            if (!rect.Contains(sample.X, sample.Y))
                return false;
        return true;
    }

    /// <summary>延迟清场：仅当该设备的会话仍是当初那一个（令牌一致）时才结束。</summary>
    private void EndSessionIfToken(int deviceId, long token)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session) || session.Token != token)
                return;
        }
        EndSession(deviceId);
    }

    /// <summary>补收笔：把"一直没收到抬笔"的会话按最后一点时刻正常收笔，避免湿墨常驻（擦不到/选不中的僵尸笔）
    /// 或整笔丢失。宿主在"所有触点已抬起"时按 Background 调用（UI 线程）。</summary>
    public void FinalizeOrphanSessions()
    {
        List<int> orphans = new();
        lock (_sync)
        {
            foreach (var pair in _sessions)
            {
                if (pair.Value.UpElapsedMs <= 0)
                    orphans.Add(pair.Key);
            }
        }
        foreach (int deviceId in orphans)
            FinalizeOrphan(deviceId);
    }

    /// <summary>当前仍在绘的会话数（保存盘点用：>0 说明屏幕上的墨还没进 Strokes）。</summary>
    public int PendingSessionCount
    {
        get
        {
            lock (_sync)
                return _sessions.Count;
        }
    }

    /// <summary>保存前清场：把所有在绘会话按僵死路径补收笔（能提交就提交），再收掉剩余空会话，
    /// 保证「屏幕上看得见的墨」在保存前已经落进 Strokes。</summary>
    public void FinalizeAllForSave(bool forceCommit = true)
    {
        List<int> ids;
        lock (_sync)
            ids = new List<int>(_sessions.Keys);
        foreach (int deviceId in ids)
            FinalizeOrphan(deviceId, forceCommit);
        lock (_sync)
            ids = new List<int>(_sessions.Keys);
        foreach (int deviceId in ids)
            EndSession(deviceId);
    }

    /// <summary>单个僵死会话补收笔（UI 线程）。</summary>
    private void FinalizeOrphan(int deviceId, bool forceCommit = false)
    {
        int tabletDeviceId;
        int samples;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session))
                return;
            bool upReceived = session.UpElapsedMs > 0;
            double idle = session.Clock.Elapsed.TotalMilliseconds - session.LastSampleElapsedMs;
            // 刚落笔的新会话（采样极少且仍在收点）不是僵死会话：宿主"触点清零"后可能已经开始了下一笔
            if (!upReceived && session.Samples.Count < 3 && idle < 200)
                return;
            // 已经记录过抬笔时刻的会话保留原时刻（终态与正常收笔一致）；否则用最后一点时刻补一个
            if (!upReceived)
                session.UpElapsedMs = Math.Max(1.0, session.LastSampleElapsedMs);
            tabletDeviceId = session.TabletDeviceId;
            samples = session.Samples.Count;
        }
        ConsoleLog.Write("时间笔锋", $"丢失抬笔补收笔 dev={deviceId} 采样={samples}");
        // 保存前强制提交：不再依赖 ShouldCommitOnUp 的设备判定——会话还在就说明原生命中管线没提交，
        // 此时若按"主设备由原生提交"跳过，屏幕上看得见的湿墨就永远不会进 Strokes。
        if (forceCommit || ShouldCommitOnUp(deviceId, tabletDeviceId))
        {
            CommitSelfDrawnStroke(deviceId);
            return;
        }
        RenderSession(deviceId, useUpTime: true);
        EndSession(deviceId);
    }

    /// <summary>抬笔是否由控制器自建 Stroke 入集合：多触摸模式下全部设备（画笔模式固定 EditingMode=None，
    /// 原生命中管线关闭，所有设备都由叠加层自绘）都为真；其余模式仅副设备为真（主设备由 InkCanvas 原生提交）。</summary>
    internal bool ShouldCommitOnUp(int deviceId, int tabletDeviceId)
    {
        lock (_sync)
        {
            if (_selfDrawAllDevices)
                return true;
            return deviceId != _primaryDeviceId;
        }
    }

    /// <summary>数位笔平板判定（缓存）：多触摸模式下数位笔仍走原生命中管线，触摸设备才自绘提交。</summary>
    private bool IsStylusTablet(int tabletDeviceId)
    {
        lock (_sync)
        {
            if (_stylusTablets.TryGetValue(tabletDeviceId, out bool cached))
                return cached;
        }
        bool isStylus = false;
        try
        {
            foreach (TabletDevice tablet in Tablet.TabletDevices)
            {
                if (tablet.Id != tabletDeviceId)
                    continue;
                isStylus = tablet.Type == TabletDeviceType.Stylus;
                break;
            }
        }
        catch
        {
            // 平板服务不可用时按触摸处理（宁可自绘提交，也不丢墨）
        }
        lock (_sync)
            _stylusTablets[tabletDeviceId] = isStylus;
        return isStylus;
    }

    /// <summary>用会话采样自建 Stroke（原始压力）并交给宿主：宿主 Add 到 Strokes → StrokeCollected
    /// （InkStyle 3 在其中按设备定格）→ 再回到这里清场。</summary>
    private void CommitSelfDrawnStroke(int deviceId)
    {
        Stroke? stroke = null;
        lock (_sync)
        {
            // 原地点击（按下后不移动）：抬起点与落笔点坐标/压力相同，被判重拒收，会话只有 1 个采样点。
            // 单点笔画即圆点（与原生 InkCanvas 的点击结果一致），不能按"至少 2 点"丢弃，否则多指书写/多触摸模式点按不留墨迹。
            if (_sessions.TryGetValue(deviceId, out var session) && session.Samples.Count >= 1)
            {
                var points = new StylusPointCollection(session.Samples.Count);
                foreach (var sample in session.Samples)
                    points.Add(new StylusPoint(sample.X, sample.Y, (float)sample.P));
                stroke = new Stroke(points)
                {
                    DrawingAttributes = _canvas.DefaultDrawingAttributes.Clone()
                };
                // 自绘笔画按采样里的真实压力渲染：DA 是从画布克隆的，会继承宿主各处开关
                // （荧光笔/关闭笔锋+硬笔时为 true），那会让整笔等宽、真实压力白采。
                // 软笔（PressureEnabled）下显式关闭忽略压力；荧光笔的"等宽"语义仍由宿主开关决定。
                if (PressureEnabled && !stroke.DrawingAttributes.IsHighlighter)
                    stroke.DrawingAttributes.IgnorePressure = false;
                stroke.AddPropertyData(SelfDrawnDeviceGuid, deviceId);
            }
        }
        if (stroke == null)
        {
            EndSession(deviceId);
            return;
        }
        StrokeReady?.Invoke(stroke, deviceId);
        EndSession(deviceId);   // 幂等：style 3 已在 FreezeFinalize 内清过
    }

    // ───────────────────────────── UI 线程渲染 ─────────────────────────────

    private void OnUi(Action action)
    {
        var dispatcher = _overlay.Dispatcher;
        if (dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
    }

    private void StartRendering(int deviceId)
    {
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session))
                return;
            session.CommittedBoundary = 0;
            // 半透明笔（荧光笔）判定只能在 UI 线程读画布 DA；半透明笔不做分批提交（接缝重复会叠出深色圆点）
            session.Translucent = _canvas.DefaultDrawingAttributes.Color.A < 255;
            session.Layer = _overlay.AddSessionLayer(deviceId);   // 同 id 旧层由 AddSessionLayer 先移除
        }
        if (_renderingHooked)
            return;
        CompositionTarget.Rendering += OnFrame;
        _renderingHooked = true;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        int[] ids;
        List<int> stale = new();
        lock (_sync)
        {
            if (_sessions.Count == 0)
            {
                UnhookRendering();
                return;
            }
            ids = new int[_sessions.Count];
            _sessions.Keys.CopyTo(ids, 0);
            // 兜底：抬笔事件和宿主"触点清零"信号都丢失时，空闲 ≥10s 的会话按最后一点补收笔。
            // 阈值保守，避免把正常长按不动误判成僵死。
            foreach (var pair in _sessions)
            {
                double nowMs = pair.Value.Clock.Elapsed.TotalMilliseconds;
                if (pair.Value.UpElapsedMs > 0)
                {
                    // 已收到抬笔时刻、但 OnDeviceUpProcessed 迟迟没来（回调丢失）：湿墨会永远糊在叠加层上，
                    // 看着像写上了、其实不在 Strokes 里，保存时自然「没有待保存的批注」。
                    // 抬笔后 600ms 仍未清场就按僵死会话补收笔：能提交就提交，提交不了也要收掉。
                    if (nowMs - pair.Value.UpElapsedMs >= 600)
                        stale.Add(pair.Key);
                    continue;
                }
                if (nowMs - pair.Value.LastSampleElapsedMs >= 10000)
                    stale.Add(pair.Key);
            }
        }
        foreach (int id in ids)
            RenderSession(id, useUpTime: false);
        foreach (int id in stale)
            FinalizeOrphan(id);
    }

    /// <summary>渲染单设备会话：抬笔后（useUpTime）以抬笔时刻计算点龄，使湿墨终态与随后的干墨完全一致。</summary>
    private void RenderSession(int deviceId, bool useUpTime)
    {
        List<TimePressureSample> snapshot;
        int snapFrom;
        int localBoundary;
        double now;
        TimePressureOverlay.SessionLayer? layer;
        bool translucent;
        double growMs = GrowMs;
        lock (_sync)
        {
            if (!_sessions.TryGetValue(deviceId, out var session) || !session.InProgress)
                return;
            // 有限窗口快照：只取「已提交边界 - 重叠点」之后的未提交段——已提交段永不重算，
            // 锁内拷贝与随后的成熟扫描均为 O(窗口)（≈ CommitBatchPoints + 当帧新增），
            // 不再随整笔采样变长（持锁时间短 → 笔线程 AppendSamples 不再被 UI 线程长时间阻塞）。
            snapFrom = Math.Max(0, session.CommittedBoundary - CommitOverlap);
            snapshot = session.Samples.GetRange(snapFrom, session.Samples.Count - snapFrom);
            localBoundary = session.CommittedBoundary - snapFrom;
            // 定格/末帧以抬笔包时刻为基准（排除 UI 线程处理延迟）；书写中用活时钟
            now = useUpTime && session.UpElapsedMs > 0 ? session.UpElapsedMs : session.Clock.Elapsed.TotalMilliseconds;
            layer = session.Layer;
            translucent = session.Translucent;
        }

        int count = snapshot.Count;
        if (layer == null || count == 0)
            return;

        // 1) 已长满段（点龄 ≥ GrowMs）：窗口内局部下标从已提交边界起扫描（窗口之前的点必然已成熟/已提交）。
        // 攒够 CommitBatchPoints 才追加一个 committed 视觉——冻结式提交不变（已提交段永不重算），
        // 但长笔画的 DrawingVisual 数量从 ≈ 帧数 降为 ≈ 总点数/64。
        // 未提交的成熟点继续画在生长层：age ≥ GrowMs 时公式结果恒等于 cap，与提交后完全一致——攒批无视觉差异。
        int localMature = localBoundary;
        while (localMature < count && (now - snapshot[localMature].T) >= growMs)
            localMature++;
        int pending = localMature - localBoundary;   // 已成熟未提交的点数
        // 半透明笔永不提交：已定型段/生长段在接缝处会重复绘制同一个圆头端点，
        // 荧光笔 alpha 叠加后就是周期性深色圆点。整笔只留生长层，单一连续路径每帧重绘。
        bool flush = !translucent && (useUpTime ? pending >= 1 : pending >= CommitBatchPoints);
        int growingFrom;
        if (flush)
        {
            // 快照起点即「旧边界 - 重叠点」→ 提交段在窗口内恒为 [0, localMature-1]（含重叠点衔接）。
            var visual = _overlay.AddCommittedVisual(layer);
            using (var dc = visual.RenderOpen())
                DrawStroke(dc, snapshot, 0, localMature - 1, now, capOnly: true, snapFrom, growMs);
            lock (_sync)
            {
                if (_sessions.TryGetValue(deviceId, out var session) && session.InProgress)
                    session.CommittedBoundary = snapFrom + localMature;
            }
            growingFrom = Math.Max(0, localMature - CommitOverlap);
        }
        else
        {
            growingFrom = Math.Max(0, localBoundary - CommitOverlap);
        }

        // 2) 生长段（重叠点起到窗口末尾）：每帧按各点龄重算压力重绘
        if (count - 1 - growingFrom >= 1)
        {
            using var dc = _overlay.OpenGrowing(layer);
            DrawStroke(dc, snapshot, growingFrom, count - 1, now, capOnly: false, snapFrom, growMs);
        }
    }

    /// <summary>绘制一段湿墨。globalOffset = snapshot 首元素在整笔采样中的全局下标。</summary>
    private void DrawStroke(DrawingContext dc, List<TimePressureSample> snapshot, int from, int to,
        double now, bool capOnly, int globalOffset, double growMs)
    {
        if (to - from < 1)
            return;
        // 非时间笔锋（屏蔽模式/副设备自绘）：湿墨从落笔起即等宽封顶，无生长动画（生长是时间笔锋专属）
        bool instant = !_collectArmed || SoftPenMode;   // ICC CE 实时软笔：湿墨宽度即最终宽度，无 250ms 生长
        double tip = TipPressure();
        var points = new StylusPointCollection();
        for (int i = from; i <= to; i++)
        {
            var sample = snapshot[i];
            double cap = CapPressure(sample);
            double pressure = capOnly || instant
                ? cap
                : tip + (cap - tip) * Math.Min(1.0, Math.Max(0.0, (now - sample.T) / Math.Max(1.0, growMs)));
            points.Add(new StylusPoint(sample.X, sample.Y, (float)pressure));
        }
        new Stroke(points, WetAttributes()).Draw(dc);
    }

    // ───────────────────────────── 抬笔定格 ─────────────────────────────

    /// <summary>主设备重载：取主设备会话；画板多触摸模式下原生收墨的是数位笔（可能是副会话），
    /// 先按"数位笔平板 + 最近抬笔"选；都不匹配时退回主设备/唯一会话，仍无则不改写、保持原样。</summary>
    public void FreezeFinalize(Stroke stroke, bool pressureEnabled)
    {
        int deviceId = -1;
        lock (_sync)
        {
            if (_selfDrawAllDevices)
            {
                double latestUp = -1;
                foreach (var pair in _sessions)
                {
                    if (!_stylusTablets.TryGetValue(pair.Value.TabletDeviceId, out bool isStylus) || !isStylus)
                        continue;   // 触摸设备的笔画由叠加层自绘提交，不走这里
                    if (pair.Value.UpElapsedMs > latestUp)
                    {
                        latestUp = pair.Value.UpElapsedMs;
                        deviceId = pair.Key;
                    }
                }
            }
            if (deviceId == -1 && _primaryDeviceId != -1 && _sessions.ContainsKey(_primaryDeviceId))
            {
                deviceId = _primaryDeviceId;
            }
            else if (deviceId == -1 && _sessions.Count == 1)
            {
                foreach (int id in _sessions.Keys)
                    deviceId = id;
            }
            else if (deviceId == -1 && _sessions.Count > 1)
            {
                double latestUp = -1;
                foreach (var pair in _sessions)
                {
                    if (pair.Value.UpElapsedMs > latestUp)
                    {
                        latestUp = pair.Value.UpElapsedMs;
                        deviceId = pair.Key;
                    }
                }
            }
        }
        if (deviceId == -1)
            return;
        FreezeFinalize(deviceId, stroke, pressureEnabled);
    }

    /// <summary>抬笔定格：把每个墨迹点的最终压力写回 Stroke（供 StrokeCollected 的 case 3 调用）。
    /// 点龄 = 抬笔时刻 − 该点诞生时刻；点数与采样数不一致时按首尾时间线性插值映射，采样缺失时保持原样。</summary>
    public void FreezeFinalize(int deviceId, Stroke stroke, bool pressureEnabled)
    {
        List<TimePressureSample>? snapshot = null;
        double now = 0;
        double growMs = GrowMs;
        lock (_sync)
        {
            if (_sessions.TryGetValue(deviceId, out var session))
            {
                snapshot = new List<TimePressureSample>(session.Samples);
                // 以抬笔时刻为"现在"：StrokeCollected 在此先于冒泡 StylusUp 触发，此时可能还没有抬笔记录，
                // 退回"最后一次采样时刻"（最接近真实抬笔）；绝不能用活时钟——会把末点点龄灌大，
                // 快速甩笔会被定格成全宽圆点。
                now = session.UpElapsedMs > 0
                    ? session.UpElapsedMs
                    : session.LastSampleElapsedMs;
            }
        }

        var stylusPoints = stroke.StylusPoints;
        int count = stylusPoints.Count;
        // 未采到任何样本（例如武装状态晚于落笔生效）：不改写压力，保持原样，避免把整条笔画压成针尖细线
        if (snapshot is { Count: > 0 } && count > 0)
        {
            double tip = TipPressure();
            bool haveSamples = snapshot.Count >= 2;
            double span = haveSamples ? Math.Max(1e-6, snapshot[^1].T - snapshot[0].T) : 1e-6;
            double t0 = haveSamples ? snapshot[0].T : 0.0;

            var rebuilt = new StylusPointCollection();
            for (int i = 0; i < count; i++)
            {
                double birth;
                double hardware;
                if (snapshot.Count == count)
                {
                    birth = snapshot[i].T;
                    hardware = snapshot[i].P;
                }
                else if (haveSamples)
                {
                    double ratio = count == 1 ? 0.0 : (double)i / (count - 1);
                    birth = t0 + span * ratio;
                    hardware = snapshot[(int)Math.Round(ratio * (snapshot.Count - 1))].P;
                }
                else
                {
                    birth = 0.0;
                    hardware = 0.5;
                }

                if (SoftPenMode)
                {
                    // ICC CE 实时软笔：湿墨已经按 V 画过，定格原样写回，保证落笔即定、不随时间变粗
                    double v = snapshot.Count == count
                        ? snapshot[i].V
                        : snapshot[(int)Math.Round((count == 1 ? 0.0 : (double)i / (count - 1)) * (snapshot.Count - 1))].V;
                    if (double.IsNaN(v) || v <= 0)
                        v = 0.63;
                    rebuilt.Add(new StylusPoint(stylusPoints[i].X, stylusPoints[i].Y, (float)Math.Clamp(v, 0.08, 1.0)));
                    continue;
                }

                double cap = pressureEnabled ? hardware : 0.5;
                if (double.IsNaN(cap) || cap <= 0)
                    cap = 0.5;
                cap = Math.Max(cap, tip);

                double age = now - birth;
                double pressure = tip + (cap - tip) * Math.Min(1.0, Math.Max(0.0, age / Math.Max(1.0, growMs)));
                rebuilt.Add(new StylusPoint(stylusPoints[i].X, stylusPoints[i].Y, (float)pressure));
            }
            stroke.StylusPoints = rebuilt;
        }

        EndSession(deviceId);
    }

    private void EndSession(int deviceId)
    {
        TimePressureOverlay.SessionLayer? layer = null;
        bool empty;
        bool removed;
        lock (_sync)
        {
            if (_sessions.Remove(deviceId, out var session))
            {
                removed = true;
                layer = session.Layer;
                session.Layer = null;
                session.InProgress = false;
            }
            else
                removed = false;
            if (_primaryDeviceId == deviceId)
                _primaryDeviceId = -1;
            empty = _sessions.Count == 0;
        }
        if (layer != null)
            OnUi(() => _overlay.RemoveSessionLayer(deviceId));
        if (empty)
            OnUi(UnhookRendering);
        if (removed)
            OnUi(() => SessionEnded?.Invoke(deviceId));   // 宿主据此移除同设备残留的预览视觉（僵尸笔兜底）
    }

    private void UnhookRendering()
    {
        if (!_renderingHooked)
            return;
        CompositionTarget.Rendering -= OnFrame;
        _renderingHooked = false;
    }

    // ───────────────────────────── 压力换算 ─────────────────────────────

    /// <summary>起始针尖压力：把「0.1 屏幕 DIP」换算成页面坐标宽度，再折算为压力系数。</summary>
    private double TipPressure()
    {
        // 直接现读画布 DA：画板（Board）就地修改同一 DA 实例（颜色/粗细），按实例引用缓存会拿到旧值
        double pageWidth = Math.Max(0.01, _canvas.DefaultDrawingAttributes.Width);
        double tipPageWidth = TipWidthPx / DisplayScale;
        return 0.5 * tipPageWidth / pageWidth;
    }

    /// <summary>封顶压力 = 该点硬件压力（压感关闭、或荧光笔且压力感应开关关时统一 0.5），且不低于起始针尖。</summary>
    private double CapPressure(TimePressureSample sample)
    {
        if (SoftPenMode)
        {
            double v = sample.V;
            if (double.IsNaN(v) || v <= 0)
                v = 0.63;
            return Math.Clamp(v, 0.08, 1.0);
        }

        double tip = TipPressure();
        // 荧光笔默认无笔锋：粗细恒定不吃硬件压力（与 IgnorePressure 一致）；开关开启时与软笔同权吃压
        double cap = (_canvas.DefaultDrawingAttributes.IsHighlighter && !HighlighterPressureEnabled) || !PressureEnabled
            ? 0.5 : sample.P;
        if (double.IsNaN(cap) || cap <= 0)
            cap = 0.5;
        return Math.Max(cap, tip);
    }

    /// <summary>湿墨渲染用折线属性：每次从画布 DA 现克隆（颜色/粗细实时跟随，含画板的就地修改），
    /// 并强制 FitToCurve=false——WPF 的 FitToCurve 拟合依赖段首切线，分段拟合会得到互不重合的曲线
    /// （重叠区出现"平滑+原始"双线）；折线几何逐段确定，重叠区完全重合，且追加新点不改变已画部分。
    /// 平滑（用户「墨迹平滑」设置）由干墨在松手后呈现。</summary>
    private DrawingAttributes WetAttributes()
    {
        var wet = _canvas.DefaultDrawingAttributes.Clone();
        wet.FitToCurve = false;
        return wet;
    }
}
