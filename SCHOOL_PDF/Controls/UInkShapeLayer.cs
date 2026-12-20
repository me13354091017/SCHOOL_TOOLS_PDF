using System;
using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using SchoolPdf.Models;

namespace SchoolPdf.Controls;

/// <summary>UInk 导入图形的只读叠加层：与 PageInkCanvas / 白板画布同坐标、同尺寸，不改动 InkCanvas 的
/// Strokes/编辑/时间机逻辑；只在 OnRender 中按规范绘制七种基础 Shape（含旋转、单色填充）。</summary>
public sealed class UInkShapeLayer : FrameworkElement
{
    public static readonly DependencyProperty ShapesProperty = DependencyProperty.Register(
        nameof(Shapes), typeof(IEnumerable), typeof(UInkShapeLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnShapesChanged));

    public IEnumerable? Shapes
    {
        get => (IEnumerable?)GetValue(ShapesProperty);
        set => SetValue(ShapesProperty, value);
    }

    private static void OnShapesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var layer = (UInkShapeLayer)d;
        if (e.OldValue is INotifyCollectionChanged oldNotify)
            oldNotify.CollectionChanged -= layer.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged newNotify)
            newNotify.CollectionChanged += layer.OnCollectionChanged;
        layer.InvalidateVisual();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (Shapes is null)
            return;
        foreach (var item in Shapes)
        {
            if (item is UInkShape shape)
            {
                try { shape.Draw(dc); }
                catch { /* 单个坏图形不影响整页其余内容 */ }
            }
        }
    }
}
