using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace SchoolPdf.Controls;

/// <summary>激光笔轨迹层（整窗铺满、不拦输入）。
/// 外观照智绘教 Inkeys3 Draw3 的发光激光笔（开源，Alan-CRL/Inkeys3-Draw3，README 注明激光笔为粒子发光轨迹）：
/// 96 DPI 下实体直径 5px、白芯约 1.67px、实心外套再向外固定扩散 5px 的柔光（颜色与直径可由墨迹菜单调）；
/// 抬笔后整条轨迹保持 3 秒（laserHoldDurationSeconds 默认 3.0），再 0.8 秒淡出；
/// 笔尖按 6~90 粒/秒发射粒子，粒子从笔尖法线 ±25° 飞出、寿命 0.55~0.75 秒、半径 0.28~1.4 DIP。
/// 只画光，不落墨、不进撤销栈、不写 PDF。</summary>
public sealed class LaserPointerOverlay : FrameworkElement
{
    // ── Inkeys 基准（96 DPI 基准，DIP 与 96 DPI 像素 1:1）；实物直径可由墨迹菜单「粗细」缩放 ──
    private const double BaseSolidDiameter = 5.0;  // 默认实心外套直径（粗细 5）
    private const double BaseCoreDiameter = 1.67;  // 默认白色笔芯直径
    private const double BaseGlowSpread = 5.0;     // 默认外套向外固定扩散的柔光宽度
    private const double BaseTipGlowRadius = 7.5;  // 默认笔尖光晕外径 = 2.5 + 5

    private const double HoldSeconds = 3.0;       // 抬笔后保持（Inkeys 默认 3.0s）
    private const double FadeSeconds = 0.8;       // 保持结束后的淡出时长
    private const int MaxPointsPerTrail = 900;    // 单条轨迹采样上限（防长按累积几何）
    private const int MaxParticles = 160;         // 粒子上限（WPF 软件绘制，超量丢最旧）

    /// <summary>默认激光色（Inkeys 红）。</summary>
    public static readonly Color DefaultLaserColor = Color.FromRgb(0xFF, 0x2E, 0x40);
    private static readonly Color CoreWhite = Color.FromRgb(0xFF, 0xFF, 0xFF);

    private Color _laserColor = DefaultLaserColor;
    private double _solidDiameter = BaseSolidDiameter;
    private double _coreDiameter = BaseCoreDiameter;
    private double _glowSpread = BaseGlowSpread;
    private double _tipGlowRadius = BaseTipGlowRadius;

    private sealed class Trail
    {
        public readonly List<Point> Points = new();
        public readonly List<double> Times = new();   // 秒
        public double EndSeconds = -1;                // 抬笔时刻（<0 = 还在写）
    }

    private struct Particle
    {
        public double X, Y, Vx, Vy;
        public double BornSeconds, LifeSeconds, Radius, Brightness;
    }

    private readonly List<Trail> _trails = new();
    private readonly List<Particle> _particles = new();
    private readonly Random _random = new(20261130);

    private Pen _glowOuterPen = null!;   // 最外层柔光
    private Pen _glowInnerPen = null!;   // 贴身柔光
    private Pen _solidPen = null!;       // 彩色实心外套
    private Pen _corePen = null!;        // 白色笔芯
    private Brush _tipGlowBrush = null!;
    private Brush _tipSolidBrush = null!;
    private Brush _tipCoreBrush = null!;

    // 粒子画笔表：[亮度档][尺寸档][透明度档]，全部冻结，逐帧只换索引不新建对象
    private readonly Brush[,,] _particleBrushes = new Brush[4, 4, 5];

    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _hoverIdleTimer;   // 悬停光点静止一会儿就收掉，避免"写完停在那里留一颗红点"
    private Trail? _current;
    private bool _active;
    private Point? _hover;
    private bool _hoverDirty;
    private double _emitCarry;            // 粒子发射小数余量
    private double _lastFrameSeconds = -1;

    public LaserPointerOverlay()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = false;

        RebuildBrushes();

        // 用渲染帧驱动（跟屏幕刷新同拍，比固定 20ms 定时器更跟手）；
        // 仅在激光激活/有轨迹时挂帧回调与定时器，空闲时完全解绑，避免常驻 60Hz 回调占用 CPU。
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => { if (_active) InvalidateVisual(); };
        _hoverIdleTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(700) };
        _hoverIdleTimer.Tick += (_, _) =>
        {
            _hoverIdleTimer.Stop();
            if (_hover is null)
                return;
            _hover = null;
            _hoverDirty = true;
            InvalidateVisual();
        };
    }

    /// <summary>激光外观：颜色 + 实心直径（DIP，默认 5，随墨迹菜单「粗细」变化）。</summary>
    public void SetStyle(Color color, double solidDiameter)
    {
        double d = Math.Clamp(solidDiameter, 1.0, 40.0);
        if (_laserColor == color && Math.Abs(_solidDiameter - d) < 0.01)
            return;
        _laserColor = color;
        _solidDiameter = d;
        _coreDiameter = BaseCoreDiameter * d / BaseSolidDiameter;
        _glowSpread = BaseGlowSpread * d / BaseSolidDiameter;
        _tipGlowRadius = BaseTipGlowRadius * d / BaseSolidDiameter;
        RebuildBrushes();
        InvalidateVisual();
    }

    private void RebuildBrushes()
    {
        _glowOuterPen = MakePen(Color.FromArgb(0x1A, _laserColor.R, _laserColor.G, _laserColor.B), _solidDiameter + _glowSpread * 2);
        _glowInnerPen = MakePen(Color.FromArgb(0x3A, _laserColor.R, _laserColor.G, _laserColor.B), _solidDiameter + _glowSpread);
        _solidPen = MakePen(Color.FromArgb(0xF0, _laserColor.R, _laserColor.G, _laserColor.B), _solidDiameter);
        _corePen = MakePen(Color.FromArgb(0xF5, CoreWhite.R, CoreWhite.G, CoreWhite.B), _coreDiameter);

        _tipGlowBrush = MakeTipBrush(0x66, _laserColor);
        _tipSolidBrush = MakeTipBrush(0xF0, _laserColor);
        _tipCoreBrush = MakeTipBrush(0xF8, CoreWhite);

        BuildParticleBrushes();
    }

    private static Pen MakePen(Color color, double width)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        var pen = new Pen(brush, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    /// <summary>笔尖/粒子用的径向渐变圆：中心实、边缘透明，一笔画出光点与光晕。</summary>
    private static Brush MakeTipBrush(byte alpha, Color core)
    {
        var brush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, core.R, core.G, core.B), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(alpha * 0.55), core.R, core.G, core.B), 0.45));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, core.R, core.G, core.B), 1.0));
        brush.Freeze();
        return brush;
    }

    private void BuildParticleBrushes()
    {
        for (int b = 0; b < 4; b++)
        {
            double brightness = 0.42 + b * (1.0 - 0.42) / 3.0;
            // 亮度越高越接近白，暗小粒子偏纯红（Inkeys 核心白混合上限 0.82）
            double whiteMix = 0.82 * brightness;
            var color = Color.FromRgb(
                (byte)(_laserColor.R + (CoreWhite.R - _laserColor.R) * whiteMix),
                (byte)(_laserColor.G + (CoreWhite.G - _laserColor.G) * whiteMix),
                (byte)(_laserColor.B + (CoreWhite.B - _laserColor.B) * whiteMix));
            for (int s = 0; s < 4; s++)
            {
                for (int a = 0; a < 5; a++)
                {
                    byte alpha = (byte)(255 * (0.25 + a * (0.75 / 4)));
                    var brush = new RadialGradientBrush
                    {
                        MappingMode = BrushMappingMode.RelativeToBoundingBox,
                        GradientOrigin = new Point(0.5, 0.5),
                        Center = new Point(0.5, 0.5),
                        RadiusX = 0.5,
                        RadiusY = 0.5,
                    };
                    brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, color.R, color.G, color.B), 0.0));
                    brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(alpha * 0.45), color.R, color.G, color.B), 0.5));
                    brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1.0));
                    brush.Freeze();
                    _particleBrushes[b, s, a] = brush;
                }
            }
        }
    }

    private static double NowSeconds() => Environment.TickCount64 / 1000.0;

    private bool _frameLoopHooked;

    /// <summary>按需挂/卸 CompositionTarget.Rendering 与兜底定时器：空闲时零帧回调。</summary>
    private void EnsureFrameLoop(bool on)
    {
        on = on && _active;
        if (on == _frameLoopHooked)
            return;
        _frameLoopHooked = on;
        if (on)
        {
            _lastFrameSeconds = -1;
            CompositionTarget.Rendering -= OnRendering;
            CompositionTarget.Rendering += OnRendering;
            _timer.Start();
        }
        else
        {
            CompositionTarget.Rendering -= OnRendering;
            _timer.Stop();
        }
    }

    private bool HasActiveVisuals()
    {
        return _active && (_hoverDirty || _hover.HasValue || _current != null || _trails.Count > 0 || _particles.Count > 0);
    }

    /// <summary>激光模式开关（关时清空轨迹并停表）。</summary>
    public bool IsActive
    {
        get => _active;
        set
        {
            if (_active == value)
                return;
            _active = value;
            if (!_active)
            {
                _hover = null;
                Clear();
                EnsureFrameLoop(false);
            }
            else
            {
                EnsureFrameLoop(true);
                InvalidateVisual();
            }
        }
    }

    /// <summary>鼠标/笔悬停位置：只画一个笔尖光点（Inkeys 的 LaserDot），不落轨迹。</summary>
    public void Hover(Point? point)
    {
        if (!_active)
            return;
        if (_hover.HasValue == point.HasValue &&
            (!point.HasValue || (Math.Abs(_hover!.Value.X - point.Value.X) < 0.3 && Math.Abs(_hover.Value.Y - point.Value.Y) < 0.3)))
            return;   // 位置没动不重绘（静止光点不占帧）
        _hover = point;
        _hoverDirty = true;
        EnsureFrameLoop(true);
        if (point.HasValue)
        {
            _hoverIdleTimer.Stop();
            _hoverIdleTimer.Start();
        }
        else
        {
            _hoverIdleTimer.Stop();
        }
    }

    public void Begin(Point point)
    {
        if (!_active)
            return;
        var trail = new Trail();
        trail.Points.Add(point);
        trail.Times.Add(NowSeconds());
        _trails.Add(trail);
        _current = trail;
        _emitCarry = 0;
        EnsureFrameLoop(true);
        InvalidateVisual();
    }

    public void Extend(Point point)
    {
        if (!_active || _current is null)
            return;
        var trail = _current;
        double now = NowSeconds();
        if (trail.Points.Count > 0)
        {
            Point last = trail.Points[^1];
            double dx = point.X - last.X;
            double dy = point.Y - last.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance < 1.6)   // 亚像素抖动不记点
                return;

            // 笔速（DIP/s）：粒子发射密度按它抬，静止时回落到每秒 6 粒的基线
            double dt = Math.Max(0.004, now - trail.Times[^1]);
            double speed = distance / dt;

            double rate = Math.Min(60.0, 6.0 + speed / 1.8);
            _emitCarry += rate * dt;
            EmitParticles(trail, distance, ref _emitCarry);
        }
        else
        {
            _emitCarry += 6.0 * 0.01;
            EmitParticles(trail, 0, ref _emitCarry);
        }

        trail.Points.Add(point);
        trail.Times.Add(now);
        if (trail.Points.Count > MaxPointsPerTrail)
        {
            trail.Points.RemoveAt(0);
            trail.Times.RemoveAt(0);
        }
        InvalidateVisual();
    }

    /// <summary>是否正在一条连续轨迹里（按下未抬）。</summary>
    public bool IsDrawing => _current is not null;

    public void End()
    {
        // 抬笔后不再显示笔尖光点（触屏/笔会被 WPF 补发鼠标事件，若不清理会在原地留一颗光斑）
        _hover = null;
        _hoverDirty = true;
        if (_current is not null)
        {
            // 点按（只有一个采样点）不留任何光斑：这种"点"没有轨迹可看，留着就是一颗红点
            if (_current.Points.Count <= 1)
                _trails.Remove(_current);
            else
                _current.EndSeconds = NowSeconds();
            _current = null;
        }
        InvalidateVisual();
    }

    public void Clear()
    {
        _trails.Clear();
        _particles.Clear();
        _current = null;
        _emitCarry = 0;
        InvalidateVisual();
    }

    /// <summary>按 Inkeys 的发射规则在笔尖生成粒子：沿最后一次移动的法线 ±25° 偏转，速度 18~40 DIP/s，
    /// 半径 0.28~1.4 DIP（pow(random,2) 偏向小粒），寿命 0.55~0.75 秒，射程与尺寸弱反向相关。</summary>
    private void EmitParticles(Trail trail, double distance, ref double carry)
    {
        if (trail.Points.Count == 0)
            return;

        int count = (int)carry;
        if (count <= 0)
            return;
        carry -= count;
        if (count > 60)   // 单帧预算截断，不积压
            count = 60;

        Point head = trail.Points[^1];
        // 切线：最后一段非退化线段；没有位移时（刚落下）不发射
        double tx = 1, ty = 0;
        if (trail.Points.Count >= 2)
        {
            Point prev = trail.Points[^2];
            double dx = head.X - prev.X, dy = head.Y - prev.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len > 0.001)
            {
                tx = dx / len;
                ty = dy / len;
            }
            else
            {
                return;
            }
        }
        else
        {
            return;
        }
        double nx = -ty, ny = tx;   // 法线

        for (int i = 0; i < count && _particles.Count < MaxParticles; i++)
        {
            double sizeRatio = Math.Pow(_random.NextDouble(), 2.0);
            double radius = 0.28 + sizeRatio * (1.4 - 0.28);
            double speed = 18 + (1 - sizeRatio) * 0.30 * 22 + _random.NextDouble() * 22 * 0.7;
            double angle = (_random.NextDouble() < 0.5 ? 0 : Math.PI) + (_random.NextDouble() * 2 - 1) * (Math.PI * 25 / 180);
            double cos = Math.Cos(angle), sin = Math.Sin(angle);
            double dx = nx * cos - ny * sin;
            double dy = nx * sin + ny * cos;
            double offset = _random.NextDouble() * 1.2;   // 出生点允许在白芯内偏移
            _particles.Add(new Particle
            {
                X = head.X + dx * offset,
                Y = head.Y + dy * offset,
                Vx = dx * speed,
                Vy = dy * speed,
                BornSeconds = NowSeconds(),
                LifeSeconds = 0.55 + _random.NextDouble() * 0.20,
                Radius = radius,
                Brightness = 0.42 + 0.72 * sizeRatio + (_random.NextDouble() - 0.5) * 0.1,
            });
        }
        if (_particles.Count > MaxParticles)
            _particles.RemoveRange(0, _particles.Count - MaxParticles);
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_active)
            return;
        double now = NowSeconds();
        double dt = _lastFrameSeconds < 0 ? 0 : Math.Min(0.08, now - _lastFrameSeconds);
        _lastFrameSeconds = now;

        bool work = _hoverDirty || _current is not null;
        int trailsBefore = _trails.Count;
        int particlesBefore = _particles.Count;
        if (UpdateParticles(now, dt))
            work = true;

        for (int i = _trails.Count - 1; i >= 0; i--)
        {
            var trail = _trails[i];
            double end = trail.EndSeconds < 0 ? now : trail.EndSeconds;
            double ageAfterEnd = now - end;
            if (ageAfterEnd > HoldSeconds + FadeSeconds)
                _trails.RemoveAt(i);        // 保持 + 淡出都结束：回收
            else if (ageAfterEnd > HoldSeconds)
                work = true;                // 正在淡出：逐帧重绘
        }

        // 有东西被回收就必须再画一帧，否则最后一帧（接近全亮）会一直糊在屏幕上 —— 激光残留的根因
        if (_trails.Count != trailsBefore || _particles.Count != particlesBefore)
            work = true;

        if (work)
        {
            _hoverDirty = false;
            InvalidateVisual();
        }
        if (!HasActiveVisuals())
            EnsureFrameLoop(false);   // 轨迹/粒子/悬停光点全部结束：立即卸掉帧回调与定时器
    }

    /// <summary>推进粒子并回收过期项；返回"是否还有活着的粒子"。</summary>
    private bool UpdateParticles(double now, double dt)
    {
        if (_particles.Count == 0)
            return false;

        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            double age = now - p.BornSeconds;
            if (age >= p.LifeSeconds || age > 3)
            {
                _particles.RemoveAt(i);
                continue;
            }
            double t = age / p.LifeSeconds;
            double slow = 1 - SmoothStep(t);       // 逐渐减速到停
            var moved = p;
            moved.X += p.Vx * slow * dt;
            moved.Y += p.Vy * slow * dt;
            _particles[i] = moved;
        }
        return _particles.Count > 0;
    }

    private static double SmoothStep(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_active)
            return;

        double now = NowSeconds();

        foreach (var trail in _trails)
        {
            double opacity = TrailOpacity(trail, now);
            if (opacity <= 0.004)
                continue;
            dc.PushOpacity(opacity);
            DrawTrail(dc, trail);
            dc.Pop();
        }

        DrawParticles(dc, now);

        // 笔尖光点：正在写 = 最新点；只是悬停 = 鼠标位置
        Point? tip = _current is { Points.Count: > 0 } c ? c.Points[^1] : _hover;
        if (tip is { } p)
            DrawTip(dc, p, 1.0);
    }

    private static double TrailOpacity(Trail trail, double now)
    {
        double end = trail.EndSeconds < 0 ? now : trail.EndSeconds;
        double ageAfterEnd = now - end;
        if (ageAfterEnd <= HoldSeconds)
            return 1.0;
        double k = 1.0 - (ageAfterEnd - HoldSeconds) / FadeSeconds;
        return Math.Clamp(k, 0, 1);
    }

    private void DrawTrail(DrawingContext dc, Trail trail)
    {
        int count = trail.Points.Count;
        if (count == 0)
            return;
        if (count == 1)
        {
            DrawTip(dc, trail.Points[0], 1.0);
            return;
        }

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(trail.Points[0], false, false);
            ctx.PolyLineTo(trail.Points.GetRange(1, count - 1), true, false);
        }
        geometry.Freeze();

        // 由外到内四层：柔光 → 贴身光 → 红色实心 → 白色笔芯（近似 Inkeys 的漫反射 + 外套 + 白芯）
        dc.DrawGeometry(null, _glowOuterPen, geometry);
        dc.DrawGeometry(null, _glowInnerPen, geometry);
        dc.DrawGeometry(null, _solidPen, geometry);
        dc.DrawGeometry(null, _corePen, geometry);
    }

    private void DrawParticles(DrawingContext dc, double now)
    {
        foreach (var p in _particles)
        {
            double age = now - p.BornSeconds;
            if (age < 0 || age >= p.LifeSeconds)
                continue;
            double t = age / p.LifeSeconds;
            double fade = 1 - SmoothStep(t);
            // 前 10% 保持出生半径，之后平滑缩到 20%
            double shrink = t < 0.1 ? 1.0 : 1.0 - 0.8 * SmoothStep((t - 0.1) / 0.9);
            double radius = Math.Max(0.25, p.Radius * shrink * 1.6 * (_solidDiameter / BaseSolidDiameter));   // 1.6 = 辉光外径倍率

            int b = Math.Clamp((int)((p.Brightness - 0.36) / 0.17), 0, 3);
            int s = Math.Clamp((int)((p.Radius - 0.28) / 0.28), 0, 3);
            int a = Math.Clamp((int)(Math.Pow(fade, 0.7) * 5 - 0.001), 0, 4);
            var brush = _particleBrushes[b, s, a];
            dc.DrawEllipse(brush, null, new Point(p.X, p.Y), radius, radius);
        }
    }

    private void DrawTip(DrawingContext dc, Point p, double strength)
    {
        if (strength <= 0)
            return;
        // 光晕（半径 7.5）+ 红色外套（2.5）+ 白芯（0.84）
        dc.DrawEllipse(_tipGlowBrush, null, p, _tipGlowRadius, _tipGlowRadius);
        dc.DrawEllipse(_tipSolidBrush, null, p, _solidDiameter / 2, _solidDiameter / 2);
        dc.DrawEllipse(_tipCoreBrush, null, p, _coreDiameter / 2, _coreDiameter / 2);
    }
}

