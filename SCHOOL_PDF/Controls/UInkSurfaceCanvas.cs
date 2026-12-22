using System;
using System.Collections;
using System.Windows;
using System.Windows.Media;
using SchoolPdf.Models;

namespace SchoolPdf.Controls;

/// <summary>通用 UInk 场景预览：按场景坐标缩放绘制背景、Media、笔迹与图形，供副屏表面与保留页独立预览。</summary>
public class UInkSceneCanvas : FrameworkElement
{
    public static readonly DependencyProperty SceneWidthProperty = DependencyProperty.Register(
        nameof(SceneWidth), typeof(double), typeof(UInkSceneCanvas),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SceneHeightProperty = DependencyProperty.Register(
        nameof(SceneHeight), typeof(double), typeof(UInkSceneCanvas),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BackgroundModelProperty = DependencyProperty.Register(
        nameof(BackgroundModel), typeof(UInkBackground), typeof(UInkSceneCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokesProperty = DependencyProperty.Register(
        nameof(Strokes), typeof(IEnumerable), typeof(UInkSceneCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShapesProperty = DependencyProperty.Register(
        nameof(Shapes), typeof(IEnumerable), typeof(UInkSceneCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MediaItemsProperty = DependencyProperty.Register(
        nameof(MediaItems), typeof(IEnumerable), typeof(UInkSceneCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double SceneWidth
    {
        get => (double)GetValue(SceneWidthProperty);
        set => SetValue(SceneWidthProperty, value);
    }

    public double SceneHeight
    {
        get => (double)GetValue(SceneHeightProperty);
        set => SetValue(SceneHeightProperty, value);
    }

    public UInkBackground? BackgroundModel
    {
        get => (UInkBackground?)GetValue(BackgroundModelProperty);
        set => SetValue(BackgroundModelProperty, value);
    }

    public IEnumerable? Strokes
    {
        get => (IEnumerable?)GetValue(StrokesProperty);
        set => SetValue(StrokesProperty, value);
    }

    public IEnumerable? Shapes
    {
        get => (IEnumerable?)GetValue(ShapesProperty);
        set => SetValue(ShapesProperty, value);
    }

    public IEnumerable? MediaItems
    {
        get => (IEnumerable?)GetValue(MediaItemsProperty);
        set => SetValue(MediaItemsProperty, value);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double sceneW = SceneWidth > 1e-6 ? SceneWidth : 1;
        double sceneH = SceneHeight > 1e-6 ? SceneHeight : 1;
        double aw = ActualWidth, ah = ActualHeight;
        if (aw <= 0 || ah <= 0)
            return;
        double scale = Math.Min(aw / sceneW, ah / sceneH);
        if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale))
            return;
        double ox = (aw - sceneW * scale) / 2;
        double oy = (ah - sceneH * scale) / 2;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, ox, oy));
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, sceneW, sceneH)));
        try
        {
            BackgroundModel?.Draw(dc, sceneW, sceneH);
            if (MediaItems is not null)
            {
                foreach (var item in MediaItems)
                {
                    if (item is UInkMedia media && !media.IsAudio && !media.IsVideo)
                    {
                        try { media.Draw(dc); } catch { }
                    }
                }
            }
            if (Strokes is not null)
            {
                foreach (var item in Strokes)
                {
                    if (item is System.Windows.Ink.Stroke stroke)
                    {
                        try { stroke.Draw(dc); } catch { }
                    }
                }
            }
            if (Shapes is not null)
            {
                foreach (var item in Shapes)
                {
                    if (item is UInkShape shape)
                    {
                        try { shape.Draw(dc); } catch { }
                    }
                }
            }
        }
        finally
        {
            dc.Pop();
            dc.Pop();
        }
    }
}

/// <summary>UInk 完整级多 Device 副屏独立表面预览（按设备画布自身尺寸等比缩放）。</summary>
public sealed class UInkSurfaceCanvas : UInkSceneCanvas
{
    public static readonly DependencyProperty SurfaceProperty = DependencyProperty.Register(
        nameof(Surface), typeof(UInkSurface), typeof(UInkSurfaceCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSurfaceChanged));

    public UInkSurface? Surface
    {
        get => (UInkSurface?)GetValue(SurfaceProperty);
        set => SetValue(SurfaceProperty, value);
    }

    private static void OnSurfaceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not UInkSurfaceCanvas canvas) return;
        canvas.ApplySurface();
    }

    private void ApplySurface()
    {
        var surface = Surface;
        if (surface is null)
        {
            BackgroundModel = null;
            Strokes = null;
            Shapes = null;
            MediaItems = null;
            return;
        }
        BackgroundModel = surface.Background;
        Strokes = surface.Strokes;
        Shapes = surface.Shapes;
        MediaItems = surface.MediaItems;
        SceneWidth = surface.Width > 1e-6 ? surface.Width : 1920;
        SceneHeight = surface.Height > 1e-6 ? surface.Height : 1080;
        InvalidateVisual();
    }
}
