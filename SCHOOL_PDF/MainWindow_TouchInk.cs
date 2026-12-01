using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Ink;
using SchoolPdf.Controls;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

/// <summary>PDF 多指书写：直接吃 Touch 事件，每一根手指各起一条笔，全部交给页面控制器自绘。
/// WPF 的触摸只会提升为一路 stylus，靠 StylusPlugIn 最多画一根指头；多指必须自己按触点分发。
/// 仅在「多指书写开 + 画笔工具 + 非形状模式」时接管，其余情况原生命中管线/手势逻辑不动。</summary>
public partial class MainWindow
{
    private readonly Dictionary<int, TouchInkSession> _touchInkSessions = new();

    private sealed class TouchInkSession
    {
        public PageInkCanvas Canvas = null!;
        public int SyntheticId;
    }

    private bool IsTouchInkActive
        => _viewModel.InkTool.IsMultiFingerInk
           && _viewModel.InkTool.ActiveTool == InkToolMode.Pen
           && _viewModel.InkTool.ShapeDrawMode == 0;

    private void PdfMultiTouchInk_Down(object? sender, TouchEventArgs e)
    {
        if (!IsTouchInkActive)
            return;
        int touchId = e.TouchDevice.Id;
        if (_touchInkSessions.ContainsKey(touchId))
            return;
        var canvas = FindTouchInkCanvas(e.TouchDevice, out var point);
        if (canvas is null)
            return;
        // 落在浮动栏上的触摸不落墨（点按钮不该在页面深处留一个墨点）
        if (InkToolBar.Current is { } bar && bar.IsPointInBarInputRegion(canvas, point))
            return;

        int syntheticId = -100000 - touchId;
        _touchInkSessions[touchId] = new TouchInkSession { Canvas = canvas, SyntheticId = syntheticId };
        canvas.Controller.BeginStroke(syntheticId, -1);
        canvas.Controller.AppendSamples(syntheticId, BuildTouchPoints(point));
        e.Handled = true;
    }

    private void PdfMultiTouchInk_Move(object? sender, TouchEventArgs e)
    {
        if (_touchInkSessions.Count == 0)
            return;
        if (!_touchInkSessions.TryGetValue(e.TouchDevice.Id, out var session))
            return;
        var touchPoint = e.TouchDevice.GetTouchPoint(session.Canvas);
        session.Canvas.Controller.AppendSamples(
            session.SyntheticId, BuildTouchPoints(touchPoint.Position));
        e.Handled = true;
    }

    private void PdfMultiTouchInk_Up(object? sender, TouchEventArgs e)
    {
        if (_touchInkSessions.Count == 0)
            return;
        if (!_touchInkSessions.Remove(e.TouchDevice.Id, out var session))
            return;
        var touchPoint = e.TouchDevice.GetTouchPoint(session.Canvas);
        session.Canvas.Controller.AppendSamples(
            session.SyntheticId, BuildTouchPoints(touchPoint.Position));
        session.Canvas.Controller.MarkStrokeUp(session.SyntheticId);
        session.Canvas.Controller.OnDeviceUpProcessed(session.SyntheticId, -1);
        e.Handled = true;
    }

    /// <summary>模式/工具一变就不该再有在绘会话：直接中断，避免残留湿墨与下一笔粘连。</summary>
    private void AbortTouchInkSessions()
    {
        if (_touchInkSessions.Count == 0)
            return;
        foreach (var session in _touchInkSessions.Values)
        {
            try { session.Canvas.Controller.AbortStroke(session.SyntheticId); }
            catch { }
        }
        _touchInkSessions.Clear();
    }

    /// <summary>触点落在哪一页画布上（页面纵向堆叠，取第一个命中的），并回传页面坐标与压力。</summary>
    private PageInkCanvas? FindTouchInkCanvas(TouchDevice device, out Point point)
    {
        point = default;
        foreach (var canvas in _pageInkCanvases)
        {
            if (canvas is not PageInkCanvas pageCanvas || !pageCanvas.IsVisible || pageCanvas.ActualWidth <= 0)
                continue;
            var touchPoint = device.GetTouchPoint(pageCanvas);
            var p = touchPoint.Position;
            if (p.X < 0 || p.Y < 0 || p.X > pageCanvas.ActualWidth || p.Y > pageCanvas.ActualHeight)
                continue;
            point = p;
            return pageCanvas;
        }
        return null;
    }

    private static StylusPointCollection BuildTouchPoints(Point point)
    {
        // 触摸没有真实压力：固定 0.5，笔迹等宽（与画板多指书写一致）
        var points = new StylusPointCollection(1);
        points.Add(new StylusPoint(point.X, point.Y, 0.5f));
        return points;
    }
}
