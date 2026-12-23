using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media.Imaging;

namespace SchoolPdf.Services;

/// <summary>PPTX 放映文档：每页基础位图及可播放的动画/视频场景。</summary>
public sealed class PptxSlideshowDocument
{
    public int SlideWidth { get; init; }
    public int SlideHeight { get; init; }
    public IReadOnlyList<BitmapSource> Slides { get; init; } = Array.Empty<BitmapSource>();
    public IReadOnlyList<PptxSlideScene> SlideScenes { get; init; } = Array.Empty<PptxSlideScene>();
    public string? MediaTempDirectory { get; init; }
}

/// <summary>单页放映场景：静态背景 + 动画分层 + 内嵌/链接视频层。</summary>
public sealed class PptxSlideScene
{
    public BitmapSource Background { get; init; } = null!;
    public IReadOnlyList<PptxAnimationLayer> Layers { get; init; } = Array.Empty<PptxAnimationLayer>();
    public IReadOnlyList<PptxAnimationStep> Steps { get; init; } = Array.Empty<PptxAnimationStep>();
    public IReadOnlyList<PptxMediaLayer> MediaLayers { get; init; } = Array.Empty<PptxMediaLayer>();
    public bool HasAnimation => Steps.Count > 0;
    public bool HasMedia => MediaLayers.Count > 0;
}

/// <summary>动画对象图层：已裁剪到对象可见范围的透明位图，坐标为幻灯片像素坐标。</summary>
public sealed class PptxAnimationLayer
{
    public int ShapeId { get; init; }
    /// <summary>图层位图在幻灯片上的放置区域（裁剪后的矩形）。</summary>
    public Rect Bounds { get; init; }
    /// <summary>对象中心（旋转/缩放围绕该点，避免裁剪偏移导致旋转中心错误）。</summary>
    public double CenterX { get; init; }
    public double CenterY { get; init; }
    public BitmapSource Image { get; init; } = null!;
}

/// <summary>视频图层：保留原始比例显示，播放器从本地提取路径打开。</summary>
public sealed class PptxMediaLayer
{
    public int ShapeId { get; init; }
    public Rect Bounds { get; init; }
    public BitmapSource? Poster { get; init; }
    public string? MediaPath { get; init; }
    public bool AutoPlay { get; init; } = true;
    public bool Loop { get; init; }
}

public enum PptxAnimationKind
{
    Appear,
    Fade,
    Wipe,
    Fly,
    Zoom,
    Spin,
    Scale,
    Pulse,
    Transparency,
    MotionPath,
    Disappear
}

/// <summary>单个对象动画效果。坐标系统一为幻灯片宽高归一化坐标（0~1）。</summary>
public sealed class PptxAnimationEffect
{
    public int ShapeId { get; set; }
    public PptxAnimationKind Kind { get; set; }
    public bool IsEntrance { get; set; }
    public bool IsExit { get; set; }
    public int DelayMs { get; set; }
    public int DurationMs { get; set; } = 500;
    public bool AutoReverse { get; set; }
    public double RepeatCount { get; set; } = 1;

    /// <summary>Wipe 方向：left/right/up/down。</summary>
    public string Direction { get; set; } = "left";

    /// <summary>Fly 相对幻灯片宽高的归一化位移；入场上一个偏移量，退场目标偏移量。</summary>
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }

    /// <summary>绝对位置关键帧（ppt_x/ppt_y），为幻灯片归一化坐标。</summary>
    public bool HasAbsolutePosition { get; set; }
    public double StartAbsX { get; set; }
    public double StartAbsY { get; set; }
    public double EndAbsX { get; set; }
    public double EndAbsY { get; set; }

    public double ScaleFrom { get; set; } = 1;
    public double ScaleTo { get; set; } = 1;
    public double RotationFrom { get; set; }
    public double RotationTo { get; set; }
    public double OpacityFrom { get; set; } = 1;
    public double OpacityTo { get; set; } = 1;

    /// <summary>MotionPath 路径点（相对起点的幻灯片归一化偏移）。</summary>
    public IReadOnlyList<Point> PathPoints { get; set; } = Array.Empty<Point>();
}

/// <summary>一个点击触发（或自动开始）的动画步骤，步骤内可包含多个对象/多个延迟效果。</summary>
public sealed class PptxAnimationStep
{
    public bool TriggerOnClick { get; init; }
    public IReadOnlyList<PptxAnimationEffect> Effects { get; init; } = Array.Empty<PptxAnimationEffect>();
    public int DurationMs
    {
        get
        {
            int max = 0;
            foreach (var e in Effects)
            {
                int repeat = e.RepeatCount > 1 && e.RepeatCount < 1000 ? Math.Min(20, (int)Math.Ceiling(e.RepeatCount)) : 1;
                int end = Math.Max(0, e.DelayMs) + Math.Max(1, e.DurationMs) * repeat;
                if (end > max)
                    max = end;
            }
            return Math.Max(1, max);
        }
    }
}