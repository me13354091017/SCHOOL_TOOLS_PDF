using System;
using System.Collections;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using SchoolPdf.Models;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Controls;

/// <summary>UInk 图形叠加层：绘制七种基础 Shape；完整/标准级对象层支持整体选择、拖动、删除，
/// 双击注册预设对象进入参数重建编辑。只在当前工具为“选择”且命中图形时拦截鼠标，空白处仍走 InkCanvas 套索。</summary>
public sealed class UInkShapeLayer : FrameworkElement
{
    public static readonly DependencyProperty ShapesProperty = DependencyProperty.Register(
        nameof(Shapes), typeof(IEnumerable), typeof(UInkShapeLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnShapesChanged));

    public static readonly DependencyProperty PageProperty = DependencyProperty.Register(
        nameof(Page), typeof(PageModel), typeof(UInkShapeLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnPageChanged));

    public static readonly DependencyProperty InteractionEnabledProperty = DependencyProperty.Register(
        nameof(InteractionEnabled), typeof(bool), typeof(UInkShapeLayer),
        new FrameworkPropertyMetadata(false, OnInteractionEnabledChanged));

    public IEnumerable? Shapes
    {
        get => (IEnumerable?)GetValue(ShapesProperty);
        set => SetValue(ShapesProperty, value);
    }

    public PageModel? Page
    {
        get => (PageModel?)GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    public bool InteractionEnabled
    {
        get => (bool)GetValue(InteractionEnabledProperty);
        set => SetValue(InteractionEnabledProperty, value);
    }

    public event Action<PageModel, UInkObjectGroup>? EditPresetRequested;
    public event Action<PageModel>? ObjectsChanged;

    private UInkShape? _hoverShape;
    private UInkShape? _selectedShape;
    private UInkObjectGroup? _selectedGroup;
    private bool _dragging;
    private Point _dragStart;
    private Point _dragLast;
    private bool _dragMoved;

    public UInkShapeLayer()
    {
        Focusable = true;
        FocusVisualStyle = null;
        SnapsToDevicePixels = true;
        MouseMove += OnLayerMouseMove;
        MouseLeftButtonDown += OnLayerMouseLeftButtonDown;
        MouseLeftButtonUp += OnLayerMouseLeftButtonUp;
        MouseLeave += (_, _) => { if (!_dragging && _hoverShape is not null) { _hoverShape = null; Cursor = Cursors.Arrow; InvalidateVisual(); } };
        KeyDown += OnLayerKeyDown;
        LostMouseCapture += (_, _) => EndDrag(commit: true);
    }

    private System.Collections.IEnumerable? EffectiveShapes => Page?.Shapes ?? Shapes;

    private static void OnShapesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var layer = (UInkShapeLayer)d;
        if (e.OldValue is INotifyCollectionChanged oldNotify)
            oldNotify.CollectionChanged -= layer.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged newNotify)
            newNotify.CollectionChanged += layer.OnCollectionChanged;
        layer.ValidateSelection();
        layer.InvalidateVisual();
    }

    private static void OnPageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var layer = (UInkShapeLayer)d;
        if (e.OldValue is PageModel oldPage)
            oldPage.Shapes.CollectionChanged -= layer.OnCollectionChanged;
        if (e.NewValue is PageModel newPage)
            newPage.Shapes.CollectionChanged += layer.OnCollectionChanged;
        layer._selectedShape = null;
        layer._selectedGroup = null;
        layer._hoverShape = null;
        layer.InvalidateVisual();
    }

    private static void OnInteractionEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UInkShapeLayer layer) return;
        if (!(bool)e.NewValue)
        {
            if (layer.IsMouseCaptured) layer.ReleaseMouseCapture();
            layer._dragging = false;
            layer._selectedShape = null;
            layer._selectedGroup = null;
            layer._hoverShape = null;
            layer.Cursor = Cursors.Arrow;
            layer.InvalidateVisual();
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        ValidateSelection();
        InvalidateVisual();
    }

    private void ValidateSelection()
    {
        var page = Page;
        if (page is null) return;
        if (_selectedShape is not null && !page.Shapes.Contains(_selectedShape))
        {
            if (_selectedGroup is not null)
            {
                var group = page.ObjectGroups.FirstOrDefault(g => g.Id == _selectedGroup.Id);
                _selectedGroup = group;
                _selectedShape = group?.Root ?? group?.Parts.FirstOrDefault();
            }
            else
            {
                _selectedShape = null;
            }
        }
        if (_selectedGroup is not null && !page.ObjectGroups.Contains(_selectedGroup))
        {
            _selectedGroup = null;
            _selectedShape = null;
        }
        if (_hoverShape is not null && !page.Shapes.Contains(_hoverShape))
            _hoverShape = null;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (EffectiveShapes is not null)
        {
            foreach (var item in EffectiveShapes)
            {
                if (item is UInkShape shape)
                {
                    try { shape.Draw(dc); }
                    catch { /* 单个坏图形不影响整页其余内容 */ }
                }
            }
        }
        if (!InteractionEnabled || Page is null)
            return;
        if (_hoverShape is not null && !ReferenceEquals(_hoverShape, _selectedShape))
            DrawHighlight(dc, _hoverShape, Color.FromArgb(120, 30, 136, 229), 1.5);
        if (_selectedShape is not null)
            DrawHighlight(dc, _selectedShape, Color.FromRgb(30, 136, 229), 2.2);
    }

    private void DrawHighlight(DrawingContext dc, UInkShape shape, Color color, double thickness)
    {
        var bounds = GetObjectBounds(shape);
        if (bounds.IsEmpty) return;
        bounds.Inflate(4, 4);
        var pen = new Pen(new SolidColorBrush(color), thickness)
        {
            DashStyle = new DashStyle(new double[] { 4, 3 }, 0)
        };
        if (pen.CanFreeze) pen.Freeze();
        dc.DrawRectangle(null, pen, bounds);
    }

    private Rect GetObjectBounds(UInkShape shape)
    {
        var group = Page is null ? null : UInkObjectEditor.FindGroup(Page, shape);
        var parts = group?.Parts.Count > 0 ? group.Parts : new System.Collections.Generic.List<UInkShape> { shape };
        Rect? union = null;
        foreach (var part in parts)
        {
            Rect b;
            try { b = part.BuildGeometry().Bounds; }
            catch { b = Rect.Empty; }
            if (b.IsEmpty) continue;
            union = union is Rect u ? Rect.Union(u, b) : b;
        }
        return union ?? Rect.Empty;
    }

    private UInkShape? FindHit(Point point)
    {
        if (Page is null || EffectiveShapes is null) return null;
        var candidates = Page.Shapes.Reverse().ToList();
        foreach (var shape in candidates)
        {
            if (HitTestShape(shape, point))
                return shape;
        }
        return null;
    }

    private static bool HitTestShape(UInkShape shape, Point p)
    {
        Geometry geometry;
        try { geometry = shape.BuildGeometry(); }
        catch { return false; }
        if (geometry is null || geometry == Geometry.Empty) return false;
        Rect b = geometry.Bounds;
        if (b.IsEmpty) return false;
        double tol = Math.Max(8.0, shape.StrokeWidth + 6.0);
        b.Inflate(tol, tol);
        if (!b.Contains(p)) return false;
        try
        {
            if (shape.IsClosed && shape.HasFill && geometry.FillContains(p))
                return true;
            if (shape.HasStroke)
            {
                double width = Math.Max(8.0, shape.StrokeWidth + 6.0);
                var pen = new Pen(Brushes.Black, width);
                if (geometry.StrokeContains(pen, p))
                    return true;
            }
            if (shape.IsPointBased)
                return geometry.StrokeContains(new Pen(Brushes.Black, WidthForHit(shape)), p);
        }
        catch { }
        return false;
    }

    private static double WidthForHit(UInkShape shape) => Math.Max(8.0, shape.StrokeWidth + 6.0);

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        if (!InteractionEnabled || Page is null)
            return null;
        return FindHit(hitTestParameters.HitPoint) is not null
            ? new PointHitTestResult(this, hitTestParameters.HitPoint)
            : null;
    }

    private void OnLayerMouseMove(object sender, MouseEventArgs e)
    {
        if (!InteractionEnabled || Page is null) return;
        var point = e.GetPosition(this);
        if (_dragging && _selectedShape is not null)
        {
            double dx = point.X - _dragLast.X;
            double dy = point.Y - _dragLast.Y;
            if (Math.Abs(dx) > 1e-9 || Math.Abs(dy) > 1e-9)
            {
                var group = _selectedGroup ?? UInkObjectEditor.FindGroup(Page, _selectedShape);
                if (group is not null)
                    UInkObjectEditor.TranslateGroup(group, dx, dy);
                else
                    _selectedShape.Translate(dx, dy);
                _dragLast = point;
                _dragMoved = _dragMoved || (point - _dragStart).LengthSquared > 0.01;
                InvalidateVisual();
            }
            e.Handled = true;
            return;
        }
        var hit = FindHit(point);
        if (!ReferenceEquals(hit, _hoverShape))
        {
            _hoverShape = hit;
            Cursor = hit is not null ? Cursors.SizeAll : Cursors.Arrow;
            InvalidateVisual();
        }
    }

    private void OnLayerMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!InteractionEnabled || Page is null) return;
        var hit = FindHit(e.GetPosition(this));
        if (hit is null) return;
        e.Handled = true;
        Focus();
        _selectedShape = hit;
        _selectedGroup = UInkObjectEditor.FindGroup(Page, hit);
        InvalidateVisual();
        if (e.ClickCount >= 2)
        {
            if (_selectedGroup is not null)
                EditPresetRequested?.Invoke(Page, _selectedGroup);
            return;
        }
        _dragging = true;
        _dragStart = _dragLast = e.GetPosition(this);
        _dragMoved = false;
        CaptureMouse();
    }

    private void OnLayerMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        EndDrag(commit: true);
        e.Handled = true;
    }

    private void EndDrag(bool commit)
    {
        if (!_dragging) return;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (commit && _dragMoved && _selectedShape is not null && Page is not null)
        {
            var group = _selectedGroup ?? UInkObjectEditor.FindGroup(Page, _selectedShape);
            if (group is not null)
                UInkObjectEditor.BumpRevision(group);
            ObjectsChanged?.Invoke(Page);
        }
    }

    private void OnLayerKeyDown(object sender, KeyEventArgs e)
    {
        if (!InteractionEnabled || Page is null || _selectedShape is null) return;
        if (e.Key is Key.Delete or Key.Back)
        {
            var page = Page;
            UInkObjectEditor.DeleteShapeOrGroup(page, _selectedShape);
            _selectedShape = null;
            _selectedGroup = null;
            _hoverShape = null;
            Cursor = Cursors.Arrow;
            ObjectsChanged?.Invoke(page);
            InvalidateVisual();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _selectedGroup is not null)
        {
            EditPresetRequested?.Invoke(Page, _selectedGroup);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _selectedShape = null;
            _selectedGroup = null;
            InvalidateVisual();
            e.Handled = true;
        }
    }
}
