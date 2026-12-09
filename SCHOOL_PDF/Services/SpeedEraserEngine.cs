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

        private readonly Dictionary<int, (Point Last, double Speed)> _points = new();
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
        public SpeedEraserEngine(
            InkCanvas canvas,
            Func<bool> isActive,
            Func<double> baseDiameter,
            Func<double> coordinateScale,
            Action flush,
            Action<double>? onDiameterChanged = null)
        {
            _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
            _isActive = isActive;
            _baseDiameter = baseDiameter;
            _coordinateScale = coordinateScale;
            _flush = flush;
            _onDiameterChanged = onDiameterChanged;

            _canvas.PreviewStylusDown += OnStylusDown;
            _canvas.PreviewStylusMove += OnStylusMove;
            _canvas.PreviewStylusUp += OnStylusUp;
            _canvas.PreviewMouseDown += OnMouseDown;
            _canvas.PreviewMouseMove += OnMouseMove;
            _canvas.PreviewMouseUp += OnMouseUp;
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
        }

        private double Scale => Math.Max(0.05, _coordinateScale());

        private void OnStylusDown(object? sender, StylusEventArgs e)
        {
            if (!_isActive())
                return;
            // 手指触摸不走笔速橡皮（多指书写/缩放手势要留给 InkCanvas）
            if (e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Touch)
                return;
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

        private void Begin(Point pos, int pointerId)
        {
            _points.Clear();
            _dragging = true;
            // 起手按用户设置的橡皮大小（不小于 Inkeys 的最小 25 DIP），之后随速度变化
            _size = Math.Max(25.0, Math.Max(1.0, _baseDiameter()) * Scale);
            _points[pointerId] = (pos, 0);
            EraseAt(pos);
        }

        private void Move(Point pos, int pointerId)
        {
            if (!_isActive())
            {
                End();
                return;
            }

            double scale = Scale;
            double speed = 0;
            if (_points.TryGetValue(pointerId, out var state))
            {
                double dx = (pos.X - state.Last.X) * scale;
                double dy = (pos.Y - state.Last.Y) * scale;
                speed = (state.Speed + Math.Sqrt(dx * dx + dy * dy)) / 2;   // Inkeys：新旧速度各占一半
            }
            _points[pointerId] = (pos, speed);

            // Inkeys 鼠标/手写笔公式：d ≤ 30 时 2.33d + 2.33，d > 30 时 d + 30，上限 200，下限 25
            double target = speed <= 30
                ? Math.Max(25.0, speed * 2.33 + 2.33)
                : Math.Min(200.0, speed + 30.0);

            if (_size < target)
                _size += Math.Max(0.1, (target - _size) / 50);
            else if (_size > target)
                _size += Math.Min(-0.1, (target - _size) / 50);

            EraseAt(pos);
            ReportSize();
        }

        private void End()
        {
            _dragging = false;
            _points.Clear();
            try { if (_canvas.IsStylusCaptured) _canvas.ReleaseStylusCapture(); } catch { }
            _flush?.Invoke();
            // 手势结束必须回调 0：宿主据此把"笔速擦头"覆盖清回用户设置的粗细下限。
            // 少这一下，最后一帧的速度直径会一直占着光标宽度，滑块怎么拖都被它顶掉、
            // 下一笔也一直顶着实心大擦头 —— 表现就是"橡皮大小调不动、笔速橡皮像没开"。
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
