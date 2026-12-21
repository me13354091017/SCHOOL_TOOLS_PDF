using System.Collections.Specialized;
using System.Windows;
using System.Windows.Media;
using SchoolPdf.Models;

namespace SchoolPdf.Controls;

/// <summary>UInk 背景与 Media 叠加层：位于 PDF 页面之上、InkCanvas 之下，不拦截鼠标/触摸。</summary>
public sealed class UInkBackdropLayer : FrameworkElement
{
    public static readonly DependencyProperty BackgroundModelProperty = DependencyProperty.Register(
        nameof(BackgroundModel), typeof(UInkBackground), typeof(UInkBackdropLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MediaItemsProperty = DependencyProperty.Register(
        nameof(MediaItems), typeof(System.Collections.IEnumerable), typeof(UInkBackdropLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnMediaChanged));

    public UInkBackground? BackgroundModel
    {
        get => (UInkBackground?)GetValue(BackgroundModelProperty);
        set => SetValue(BackgroundModelProperty, value);
    }

    public System.Collections.IEnumerable? MediaItems
    {
        get => (System.Collections.IEnumerable?)GetValue(MediaItemsProperty);
        set => SetValue(MediaItemsProperty, value);
    }

    private static void OnMediaChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UInkBackdropLayer layer) return;
        if (e.OldValue is INotifyCollectionChanged oldNotify)
            oldNotify.CollectionChanged -= layer.OnCollectionChanged;
        if (e.NewValue is INotifyCollectionChanged newNotify)
            newNotify.CollectionChanged += layer.OnCollectionChanged;
        layer.InvalidateVisual();
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        BackgroundModel?.Draw(dc, w, h);
        if (MediaItems is not null)
        {
            foreach (var item in MediaItems)
            {
                if (item is UInkMedia media)
                    media.Draw(dc);
            }
        }
    }
}