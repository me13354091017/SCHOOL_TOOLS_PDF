using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Ink;
using SchoolPdf.Controls;
using SchoolPdf.Services;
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
        public readonly List<(double X, double Y)> Points = new();   // 兜底提交用（控制器没落笔时自己建一笔）
    }

    private bool IsTouchInkActive
        => _viewModel.InkTool.IsMultiFingerInk
           && _viewModel.InkTool.ActiveTool == InkToolMode.Pen
           && _viewModel.InkTool.ShapeDrawMode == 0;

    private void PdfMultiTouchInk_Down(object? sender, TouchEventArgs e)
    {
        if (!IsTouchInkActive)
            return;
        if (InkToolBar.Current?.IsBarDragging == true)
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
        var session = new TouchInkSession { Canvas = canvas, SyntheticId = syntheticId };
        session.Points.Add((point.X, point.Y));
        _touchInkSessions[touchId] = session;
        canvas.Controller.BeginStroke(syntheticId, -1);
        canvas.Controller.AppendSamples(syntheticId, BuildTouchPoints(point));
        e.Handled = true;
    }

    private void PdfMultiTouchInk_Move(object? sender, TouchEventArgs e)
    {
        if (_touchInkSessions.Count == 0)
            return;
        // 另一根手指开始拖浮动栏：立即中断在绘笔迹，避免拖栏的同时继续往页面写字
        if (InkToolBar.Current?.IsBarDragging == true)
        {
            AbortTouchInkSessions();
            return;
        }
        if (!_touchInkSessions.TryGetValue(e.TouchDevice.Id, out var session))
            return;
        var touchPoint = e.TouchDevice.GetTouchPoint(session.Canvas);
        session.Points.Add((touchPoint.Position.X, touchPoint.Position.Y));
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
        session.Points.Add((touchPoint.Position.X, touchPoint.Position.Y));
        int strokesBefore = session.Canvas.Strokes.Count;
        try
        {
            session.Canvas.Controller.AppendSamples(
                session.SyntheticId, BuildTouchPoints(touchPoint.Position));
            session.Canvas.Controller.MarkStrokeUp(session.SyntheticId);
            session.Canvas.Controller.OnDeviceUpProcessed(session.SyntheticId, -1);
        }
        catch (Exception ex)
        {
            ConsoleLog.Write("多指书写", $"控制器收笔异常：{ex.Message}");
            session.Canvas.Controller.AbortStroke(session.SyntheticId);
        }
        // 兜底：控制器没把这一笔交上来（会话异常/被提前收掉）时，用自己的采样直接落笔，
        // 保证「写完手一抬墨迹就没了 / 存不进去」不会发生。
        if (session.Canvas.Strokes.Count == strokesBefore)
        {
            var fallback = BuildStroke(session);
            if (fallback is not null)
            {
                fallback.AddPropertyData(TimePressureController.SelfDrawnDeviceGuid, session.SyntheticId);
                CommitSelfDrawnStroke(session.Canvas, fallback, session.SyntheticId);
                ConsoleLog.Write("多指书写", $"兜底提交：点数={session.Points.Count}");
            }
        }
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

    /// <summary>兜底笔画：触摸采样 → Stroke（等宽 0.5，与画板多指书写一致）。</summary>
    private static Stroke? BuildStroke(TouchInkSession session)
    {
        if (session.Points.Count == 0)
            return null;
        var points = new StylusPointCollection(session.Points.Count);
        foreach (var (x, y) in session.Points)
            points.Add(new StylusPoint(x, y, 0.5f));
        return new Stroke(points)
        {
            DrawingAttributes = session.Canvas.DefaultDrawingAttributes.Clone()
        };
    }

    /// <summary>触摸写字用的单点集合：一次触摸 Move 会触发几十次，每次 new 一个集合等于凭空制造垃圾。
    /// AppendSamples 内部会把点拷走，所以这里可以复用同一块，只在写入前清空。</summary>
    private StylusPointCollection? _touchPointBuffer;

    private StylusPointCollection BuildTouchPoints(Point point)
    {
        // 触摸没有真实压力：固定 0.5，笔迹等宽（与画板多指书写一致）
        var points = _touchPointBuffer ??= new StylusPointCollection(1);
        points.Clear();
        points.Add(new StylusPoint(point.X, point.Y, 0.5f));
        return points;
    }
}
