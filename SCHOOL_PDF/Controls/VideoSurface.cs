using System;
using System.Windows;
using System.Windows.Media;

namespace SchoolPdf.Controls;

/// <summary>视频画面承载控件：用 MediaPlayer + DrawingContext.DrawVideo 等比绘制当前帧，
/// 与截图导出共用同一 MediaPlayer，避免 MediaElement 黑帧/布局限制。</summary>
public sealed class VideoSurface : FrameworkElement
{
    private MediaPlayer? _player;

    public MediaPlayer? Player
    {
        get => _player;
        set
        {
            if (ReferenceEquals(_player, value))
                return;
            _player = value;
            InvalidateVisual();
        }
    }

    public void Refresh() => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawRectangle(Brushes.Black, null, bounds);
        var player = _player;
        if (player == null || player.NaturalVideoWidth <= 0 || player.NaturalVideoHeight <= 0)
            return;
        double vw = player.NaturalVideoWidth;
        double vh = player.NaturalVideoHeight;
        double scale = Math.Min(ActualWidth / vw, ActualHeight / vh);
        if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale))
            return;
        double w = vw * scale;
        double h = vh * scale;
        var rect = new Rect((ActualWidth - w) / 2, (ActualHeight - h) / 2, w, h);
        dc.DrawVideo(player, rect);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }
}
