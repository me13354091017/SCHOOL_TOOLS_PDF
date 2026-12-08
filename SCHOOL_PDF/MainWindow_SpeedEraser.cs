using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Ink;
using SchoolPdf.Controls;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

/// <summary>笔速橡皮（照 Inkeys 的「笔速粗细」）：擦除直径随移动速度变化——慢速擦得细、快速擦得粗。
/// Inkeys 原式（速度 = 相邻两次移动的屏幕像素距离，做一次 EMA 平滑）：
///   鼠标/手写笔：d ≤ 30 → max(25, 2.33d + 2.33)；d &gt; 30 → min(200, d + 30)
/// 直径本身每秒再向目标收敛 1/50（最小步长 0.1），所以擦头是"渐渐变粗/变细"，不会一跳一跳。
/// 实现在 Preview 阶段改 InkCanvas.EraserShape，先于 InkCanvas 自己的擦除命中，因此每一段擦除用的都是当前直径。</summary>
public partial class MainWindow
{
    private readonly Dictionary<PageInkCanvas, (Point Last, double Speed)> _speedEraserState = new();

    /// <summary>光标重建节流：直径变化不足 4 DIP 且未超过 200ms 就不重建 HICON（位图生成有成本）。</summary>
    private double _speedCursorSize;
    private long _speedCursorTickMs;

    private void HookSpeedEraser(PageInkCanvas canvas)
    {
        canvas.PreviewStylusMove -= PageCanvas_SpeedEraserStylusMove;
        canvas.PreviewStylusMove += PageCanvas_SpeedEraserStylusMove;
        canvas.PreviewMouseMove -= PageCanvas_SpeedEraserMouseMove;
        canvas.PreviewMouseMove += PageCanvas_SpeedEraserMouseMove;
    }

    private void PageCanvas_SpeedEraserStylusMove(object sender, StylusEventArgs e)
    {
        if (sender is PageInkCanvas canvas)
            UpdateSpeedEraser(canvas, e.GetPosition(canvas));
    }

    private void PageCanvas_SpeedEraserMouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null)
            return;   // 数位笔/触摸走 stylus 通道，鼠标事件只是它的提升副本，重复采样会把速度算小
        if (sender is PageInkCanvas canvas)
            UpdateSpeedEraser(canvas, e.GetPosition(canvas));
    }

    /// <summary>按当前位置刷新笔速橡皮直径：页面坐标 → 屏幕 DIP 算速度（Inkeys 同口径），
    /// 再换算回页面坐标写 EraserShape，并节流刷新光标。</summary>
    private void UpdateSpeedEraser(PageInkCanvas canvas, Point pos)
    {
        if (_viewModel.InkTool.ActiveTool != InkToolMode.Eraser || !_viewModel.InkTool.IsSpeedEraser)
            return;

        double scale = Math.Max(0.05, _viewModel.DisplayScale);
        double speed = 0;
        if (_speedEraserState.TryGetValue(canvas, out var state))
        {
            double dx = (pos.X - state.Last.X) * scale;
            double dy = (pos.Y - state.Last.Y) * scale;
            double d = Math.Sqrt(dx * dx + dy * dy);
            speed = (state.Speed + d) / 2;   // Inkeys：新旧速度各占一半
        }
        _speedEraserState[canvas] = (pos, speed);

        double target = speed <= 30 ? Math.Max(25.0, speed * 2.33 + 2.33) : Math.Min(200.0, speed + 30.0);
        double current = _viewModel.InkTool.SpeedEraserScreenSize;
        if (current <= 0)
            current = _viewModel.InkTool.EraserSize;
        if (current < target)
            current += Math.Max(0.1, (target - current) / 50);
        else if (current > target)
            current += Math.Min(-0.1, (target - current) / 50);
        _viewModel.InkTool.SpeedEraserScreenSize = current;

        double page = current / scale;
        canvas.EraserShape = new EllipseStylusShape(page, page);

        long now = Environment.TickCount64;
        if (Math.Abs(current - _speedCursorSize) >= 4 || now - _speedCursorTickMs >= 200)
        {
            _speedCursorSize = current;
            _speedCursorTickMs = now;
            UpdateInkCursor();
        }
    }

    /// <summary>进入橡皮（或切开关）时重置速度状态：下一次移动从当前基准直径起算，避免沿用上一笔的高速大圆。</summary>
    private void ResetSpeedEraserState()
    {
        _speedEraserState.Clear();
        _speedCursorSize = 0;
        _speedCursorTickMs = 0;
    }
}
