using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;

namespace SchoolPdf.Services
{
    /// <summary>
    /// 笔速橡皮引擎（照 Inkeys 的「笔速粗细」实现）。
    ///
    /// 为什么不用 WPF 自带的点擦：InkCanvas 在落笔时就把 EraserShape 缓存进擦除笔，中途改形状不会生效，
    /// 于是擦头在整个手势里恒为落笔时的尺寸——这正是「笔速橡皮没有正常变大」的根因。
    /// 这里改成自己在 Preview 阶段接管：按速度算直径，直接对 StrokeCollection 调 Erase，
    /// 每一帧用的都是当前直径，视觉效果与 Inkeys 一致（慢细快粗、渐变不跳）。
    ///
    /// 笔画增删仍落在画布原有的 StrokesChanged 上，所以撤销/重做、标脏、侧车保存都不受影响；
    /// 抬手时再调用宿主给的 flush，把面积擦批处理（ReplacedStroke/AddedStroke）落账。
    /// </summary>
    public sealed class SpeedEraserEngine
    {
        private readonly InkCanvas _canvas;
        private readonly Func<bool> _isActive;
        private readonly Func<double> _baseDiameter;
        private readonly Func<double> _coordinateScale;
        private readonly Action _flush;
        private readonly Action<double>? _onDiameterChanged;

        // ── 触摸（手指/红外触控笔在希沃等一体机上多上报为 TabletDeviceType.Touch）支持 ──
        // beta.9 曾整体排除 Touch 以避让手掌擦/双指手势，结果触屏上机速橡皮完全不生效。
        // 现在仅在宿主确认「单指、非手掌、无双指手势守卫」时接管；手掌/多指一律交还原触摸管线，
        // 进行中的笔速会话用 Cancel 中止且不提前提交，保证宿主的双指回滚/抬手批处理仍然有效。
        private readonly bool _enableTouch;
        private readonly Func<TouchEventArgs, bool>? _isPalmTouch;
        private readonly Func<bool>? _touchBlocked;
        private int _touchCount;
        private bool _lastTouchPalm;

        private readonly Dictionary<int, (Point Last, double Speed, long Ms)> _points = new();
        private double _size;
        private bool _dragging;
        private double _reportedSize;
        private long _reportedTickMs;

        /// <param name="canvas">目标画布。</param>
        /// <param name="isActive">当前是否该由笔速橡皮接管（开关打开 + 橡皮工具 + 面积擦模式）。</param>
        /// <param name="baseDiameter">基准直径（屏幕 DIP，用户设置的橡皮大小）。</param>
        /// <param name="coordinateScale">画布坐标 → 屏幕 DIP 的缩放（PDF 页面按 DisplayScale，画板为 1）。</param>
        /// <param name="flush">手势结束时把擦除批处理落账（可空）。</param>
        /// <param name="onDiameterChanged">直径变化回调（节流后触发，可空）。</param>
        /// <param name="enableTouch">是否接管触摸设备（画板 true；PDF 页因有滚动/多指分发暂保持 false）。</param>
        /// <param name="isPalmTouch">触摸落点是否为手掌大面积擦除（仅 enableTouch 时使用，可空）。</param>
        /// <param name="touchBlocked">当前触摸是否被双指手势等守卫阻断（仅 enableTouch 时使用，可空）。</param>
        public SpeedEraserEngine(
            InkCanvas canvas,
            Func<bool> isActive,
            Func<double> baseDiameter,
            Func<double> coordinateScale,
            Action flush,
            Action<double>? onDiameterChanged = null,
            bool enableTouch = false,
            Func<TouchEventArgs, bool>? isPalmTouch = null,
            Func<bool>? touchBlocked = null)
        {
            _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
            _isActive = isActive;
            _baseDiameter = baseDiameter;
            _coordinateScale = coordinateScale;
            _flush = flush;
            _onDiameterChanged = onDiameterChanged;
            _enableTouch = enableTouch;
            _isPalmTouch = isPalmTouch;
            _touchBlocked = touchBlocked;

            _canvas.PreviewStylusDown += OnStylusDown;
            _canvas.PreviewStylusMove += OnStylusMove;
            _canvas.PreviewStylusUp += OnStylusUp;
            _canvas.PreviewMouseDown += OnMouseDown;
            _canvas.PreviewMouseMove += OnMouseMove;
            _canvas.PreviewMouseUp += OnMouseUp;

            if (_enableTouch)
            {
                // 只计数/判手掌，不设 Handled：Board 既有的手掌擦、双指停墨与抬手提交必须照常运行。
                _canvas.PreviewTouchDown += OnTouchDown;
                _canvas.PreviewTouchUp += OnTouchUp;
            }
        }

        /// <summary>当前擦头直径（屏幕 DIP）。</summary>
        public double ScreenDiameter => _size;

        /// <summary>切工具/切开关时清状态：下一笔从基准直径重新起算。</summary>
        public void Reset()
        {
            _points.Clear();
            _dragging = false;
            _size = 0;
            _reportedSize = 0;
            _reportedTickMs = 0;
            _touchCount = 0;
            _lastTouchPalm = false;
        }

        private double Scale => Math.Max(0.05, _coordinateScale());

        /// <summary>触摸笔速接管条件：触摸支持已开、当前仅一指、落点非手掌面积、宿主无手势守卫。
        /// PreviewTouchDown 先于提升的 PreviewStylusDown，故计数/手掌标记在此时已就绪。</summary>
        private bool TouchEligible()
            => _enableTouch
               && _touchCount <= 1
               && !_lastTouchPalm
               && (_touchBlocked?.Invoke() != true);

        private void OnTouchDown(object? sender, TouchEventArgs e)
        {
            _touchCount++;
            bool palm = _isPalmTouch?.Invoke(e) ?? false;
            _lastTouchPalm = _touchCount == 1 && palm;

            // 笔速会话进行中落下第二指、被识别为手掌、或宿主进入双指手势守卫：
            // 立即停掉笔速自擦且不 flush，已擦片段留给宿主的手势回滚/抬手批处理统一收口。
            if (_dragging && (_touchCount > 1 || palm || (_touchBlocked?.Invoke() ?? false)))
                Cancel();
        }

        private void OnTouchUp(object? sender, TouchEventArgs e)
        {
            _touchCount = Math.Max(0, _touchCount - 1);
            if (_touchCount == 0)
                _lastTouchPalm = false;
        }

        private void OnStylusDown(object? sender, StylusEventArgs e)
        {
            if (!_isActive())
                return;
            if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch && !TouchEligible())
                return;   // 手掌/多指/未启用触摸：不拦截，交给 Board 触摸管线与 WPF 内置擦除
            e.Handled = true;
            try { _canvas.CaptureStylus(); } catch { /* 某些设备不支持捕获，抬手仍会回画布 */ }
            Begin(e.GetPosition(_canvas), e.StylusDevice?.Id ?? 0);
        }

        private void OnStylusMove(object? sender, StylusEventArgs e)
        {
            if (!_dragging)
                return;
            e.Handled = true;
            Move(e.GetPosition(_canvas), e.StylusDevice?.Id ?? 0);
        }

        private void OnStylusUp(object? sender, StylusEventArgs e)
        {
            if (!_dragging)
                return;
            End();
        }

        private void OnMouseDown(object? sender, MouseButtonEventArgs e)
        {
            if (e.StylusDevice != null || !_isActive())
                return;
            e.Handled = true;
            _canvas.CaptureMouse();   // 拖到画布外也能收到移动/抬起，避免批处理悬空
            Begin(e.GetPosition(_canvas), -1);
        }

        private void OnMouseMove(object? sender, MouseEventArgs e)
        {
            if (!_dragging || e.StylusDevice != null)
                return;
            e.Handled = true;
            Move(e.GetPosition(_canvas), -1);
        }

        private void OnMouseUp(object? sender, MouseButtonEventArgs e)
        {
            if (!_dragging)
                return;
            if (_canvas.IsMouseCaptured)
                _canvas.ReleaseMouseCapture();
            End();
        }

        /// <summary>用户设置的基准擦头直径（屏幕 DIP）：PDF 侧 EraserSize 是页面坐标需乘整层缩放，画板为 1。</summary>
        private double BaseScreenDiameter() => Math.Max(1.0, _baseDiameter()) * Scale;

        private void Begin(Point pos, int pointerId)
        {
            _points.Clear();
            _dragging = true;
            // 起手即用用户设置的橡皮大小，之后随移动速度在其上下平滑变化（滑块因此真正参与笔速尺寸）。
            _size = BaseScreenDiameter();
            _points[pointerId] = (pos, 0, Environment.TickCount64);
            EraseAt(pos);
        }

        private void Move(Point pos, int pointerId)
        {
            if (!_isActive())
            {
                End();
                return;
            }

            long now = Environment.TickCount64;
            double scale = Scale;
            double speed = 0;   // 屏幕 DIP / ms（按时间归一，避免高采样率触摸每帧位移小而测不出速度）
            long dt = 16;
            if (_points.TryGetValue(pointerId, out var state))
            {
                double dx = (pos.X - state.Last.X) * scale;
                double dy = (pos.Y - state.Last.Y) * scale;
                dt = Math.Max(1, now - state.Ms);
                double instant = Math.Sqrt(dx * dx + dy * dy) / dt;
                speed = state.Speed <= 0 ? instant : state.Speed * 0.55 + instant * 0.45;
            }
            _points[pointerId] = (pos, speed, now);

            // 目标直径以用户基准 b 为中心：慢 ≈0.55b（不小于 6 DIP），快 ≈2.35b（绝对上限 360 DIP）。
            // 速度区间 0.15~1.8 DIP/ms 覆盖书写到快速甩动；smoothstep 让快慢过渡不突兀。
            double b = BaseScreenDiameter();
            double minD = Math.Clamp(b * 0.55, 6.0, b);
            double maxD = Math.Min(360.0, Math.Max(b, b * 2.35));
            double t = Math.Clamp((speed - 0.15) / (1.8 - 0.15), 0.0, 1.0);
            t = t * t * (3 - 2 * t);
            double target = minD + (maxD - minD) * t;

            // 帧率无关的指数收敛（时间常数约 45ms）：既跟手又不会一帧跳变。
            double k = 1.0 - Math.Exp(-dt / 45.0);
            _size += (target - _size) * k;
            if (Math.Abs(target - _size) < 0.05)
                _size = target;

            EraseAt(pos);
            ReportSize();
        }

        private void End()
        {
            if (!_dragging)
                return;
            _dragging = false;
            _points.Clear();
            ReleaseCapture();
            _flush?.Invoke();
            ResetDiameter();
        }

        /// <summary>被手掌/双指手势打断时中止本笔：不 flush 擦除批处理（宿主负责手势回滚或抬手统一提交），
        /// 仅释放捕获并把笔速覆盖直径清零，避免大擦头残留顶掉用户滑块。</summary>
        public void Cancel()
        {
            if (!_dragging)
                return;
            _dragging = false;
            _points.Clear();
            ReleaseCapture();
            ResetDiameter();
        }

        private void ReleaseCapture()
        {
            try { if (_canvas.IsStylusCaptured) _canvas.ReleaseStylusCapture(); } catch { }
            try { if (_canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture(); } catch { }
        }

        private void ResetDiameter()
        {
            // 手势结束/取消必须回调 0：宿主据此把"笔速擦头"覆盖清回用户设置的粗细，
            // 否则最后一帧的速度直径会一直占着光标宽度，滑块怎么拖都被它顶掉。
            _size = 0;
            _reportedSize = 0;
            _onDiameterChanged?.Invoke(0);
        }

        private void EraseAt(Point pos)
        {
            try
            {
                var strokes = _canvas.Strokes;
                if (strokes.Count == 0)
                    return;
                // 与画板/PDF 的黑板擦同款 38:56 矩形（光标形状 = 擦除洞形状），随速度变宽
                double diameter = Math.Max(1.0, _size / Scale);
                strokes.Erase(new[] { pos }, new RectangleStylusShape(diameter, InkCircleCursor.EraserBoardHeight(diameter)));
            }
            catch (Exception ex)
            {
                App.Log("SpeedEraser.Erase", ex);
            }
        }

        private void ReportSize()
        {
            if (_onDiameterChanged == null)
                return;
            long now = Environment.TickCount64;
            if (Math.Abs(_size - _reportedSize) < 4 && now - _reportedTickMs < 200)
                return;
            _reportedSize = _size;
            _reportedTickMs = now;
            _onDiameterChanged(_size);
        }
    }
}
