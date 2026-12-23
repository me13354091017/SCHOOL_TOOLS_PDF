using System;
using System.Collections.Generic;
using System.Windows.Controls;
using System.Windows.Ink;
using SchoolPdf.Controls;
using SchoolPdf.Services;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

/// <summary>
/// 笔速橡皮（照 Inkeys 的「笔速粗细」）：擦除直径随移动速度变化——慢速擦得细、快速擦得粗。
/// Inkeys 原式（速度 = 相邻两次移动的屏幕像素距离，做一次 EMA 平滑）：
///   鼠标/手写笔：d ≤ 30 → max(25, 2.33d + 2.33)；d &gt; 30 → min(200, d + 30)
/// 直径本身每次向目标收敛 1/50（最小步长 0.1），所以擦头是「渐渐变粗/变细」，不会一跳一跳。
///
/// 擦除动作由 <see cref="SpeedEraserEngine"/> 在 Preview 阶段自己完成：
/// WPF 自带点擦在落笔时缓存 EraserShape，改形状不生效（上一版「没有正常变大」的根因）；
/// 自己调 StrokeCollection.Erase 才能每帧用新直径，且笔画增删照样落进原有的面积擦批处理。
/// </summary>
public partial class MainWindow
{
    private readonly Dictionary<PageInkCanvas, SpeedEraserEngine> _speedErasers = new();

    private void HookSpeedEraser(PageInkCanvas canvas)
    {
        if (_speedErasers.ContainsKey(canvas))
            return;

        var engine = new SpeedEraserEngine(
            canvas,
            () => _viewModel.InkTool.ActiveTool == InkToolMode.Eraser
                  && _viewModel.InkTool.IsSpeedEraser
                  && canvas.EditingMode == InkCanvasEditingMode.EraseByPoint,
            () => Math.Max(1.0, _viewModel.InkTool.EraserSize),
            () => Math.Max(0.05, _viewModel.InkDisplayScale),
            FlushEraserBatch,
            size =>
            {
                _viewModel.InkTool.SpeedEraserScreenSize = size;
                UpdateInkCursor();
            });
        _speedErasers[canvas] = engine;
    }

    /// <summary>进入橡皮（或切开关）时重置速度状态：下一次落笔从基准直径重新起算，避免沿用上一笔的高速大圆。</summary>
    private void ResetSpeedEraserState()
    {
        foreach (var engine in _speedErasers.Values)
            engine.Reset();
        _viewModel.InkTool.SpeedEraserScreenSize = 0;
    }
}
