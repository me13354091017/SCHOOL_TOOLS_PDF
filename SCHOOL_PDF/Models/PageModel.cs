using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using SchoolPdf.ViewModels;
using SchoolPdf.Services;

namespace SchoolPdf.Models;

/// <summary>单页 PDF：矢量页内容 + 尺寸。宽高独立保存，便于后续叠加批注画布。</summary>
public sealed class PageModel : ViewModelBase
{
    public int PageIndex { get; init; }

    /// <summary>视频截图批注页（不属于 PDF 页面集合，不参与侧车/缩略图标脏）。</summary>
    public bool IsVideoScreenshot { get; init; }

    /// <summary>PPT 放映批注页（临时会话页，不参与 PDF 侧车/缩略图标脏）。</summary>
    public bool IsPptSlide { get; init; }

    /// <summary>PPT 幻灯片场景（背景 + 动画图层 + 视频层）；普通页面为 null。</summary>
    public PptxSlideScene? PptScene { get; init; }

    /// <summary>该页墨迹批注（叠加层 StrokeCollection，直接绑定页面 InkCanvas）。</summary>
    public StrokeCollection Strokes { get; } = new();

    /// <summary>从 UInk 导入的七种基础图形（只读叠加层，不参与 InkCanvas 的 Stroke 编辑）。</summary>
    public ObservableCollection<UInkShape> Shapes { get; } = new();

    /// <summary>UInk 完整级背景（底色 + 点阵/网格图案）。未设置时保持透明，露出底层 PDF。</summary>
    public UInkBackground Background { get; set; } = new();

    /// <summary>UInk 标准/完整级 Media（图片、SVG、PDF 页、音频、视频）。</summary>
    public ObservableCollection<UInkMedia> MediaItems { get; } = new();

    /// <summary>标准级对象层分组（对象 id、revision、preset/construction/style/aux、全部部件）。</summary>
    public List<UInkObjectGroup> ObjectGroups { get; } = new();

    /// <summary>被 renderOnlyWhenLatest 隐藏的原稿（撤回最新修正后可恢复，完整保存时保留）。</summary>
    public List<UInkStroke> UInkHiddenStrokes { get; } = new();
    public List<UInkShape> UInkHiddenShapes { get; } = new();

    /// <summary>完整级多设备/嵌套 Workspace 合成信息（页面仍可常规显示主表面）。</summary>
    public UInkFullComposition? UInkComposition { get; set; }

    // ---- 标准级 Workspace / PPT / 页序元数据 ----
    public int UInkWorkspaceType { get; set; } = 1; // 0 屏幕批注, 1 白板, 2 PPT, 3-127 按白板, 128+ 私有
    public string? UInkWorkspaceHostId { get; set; }
    public int UInkWorkspaceCurrentPageIndex { get; set; }
    public string? UInkWorkspaceGuid { get; set; }
    public string? UInkDeviceGuid { get; set; }
    private int _uInkPageState;
    public int UInkPageState                 // 1 Retained（不放入正常页序）
    {
        get => _uInkPageState;
        set
        {
            if (SetField(ref _uInkPageState, value))
                OnPropertyChanged(nameof(UInkIsRetained));
        }
    }
    public int UInkPageKind { get; set; }       // 1 EndScreen
    public int UInkBinding { get; set; }        // 0 SlideId, 1 PageIndex
    public string? UInkSlideId { get; set; }
    public bool UInkSlideBound { get; set; } = true;
    private string? _uInkSlideWarning;
    public string? UInkSlideWarning
    {
        get => _uInkSlideWarning;
        set => SetField(ref _uInkSlideWarning, value);
    }
    public int UInkPageNumber { get; set; }
    public double UInkViewportX { get; set; }
    public double UInkViewportY { get; set; }
    public double UInkViewportScale { get; set; } = 1.0;
    public bool UInkIsRetained => UInkPageState == 1;
    public bool UInkIsEndScreen => UInkPageKind == 1;

    /// <summary>UInk 源文件中该页的 pageGuid（完整保存回同一逻辑文件时用于保留页面 GUID）。</summary>
    public string? UInkPageGuid { get; set; }

    /// <summary>打开 Inkeys 附加级 UInk 时，按撤回组保存的各阶段可见画面（供逐组撤回 Clear / Erase 使用）。
    /// 普通文档为空；导入完成后由 MainWindow 消费为撤销历史。</summary>
    public List<PageInkSnapshot> UInkUndoSnapshots { get; } = new();

    /// <summary>把页面当前墨迹与图形恢复为指定快照（撤销/重做 Clear、Erase 时调用）。</summary>
    public void RestoreInkSnapshot(PageInkSnapshot? snapshot)
    {
        Strokes.Clear();
        Shapes.Clear();
        MediaItems.Clear();
        if (snapshot is null)
            return;
        foreach (var stroke in snapshot.Strokes)
            Strokes.Add(CloneStroke(stroke));
        foreach (var shape in snapshot.Shapes)
            Shapes.Add(shape.Clone());
        foreach (var media in snapshot.MediaItems)
            MediaItems.Add(media.Clone());
    }

    public static Stroke CloneStroke(Stroke stroke)
    {
        if (stroke is UInkStroke rich)
            return rich.CloneRich();
        return new Stroke(stroke.StylusPoints.Clone(), stroke.DrawingAttributes.Clone());
    }

    public static Stroke ScaleStroke(Stroke stroke, double sx, double sy)
    {
        if (stroke is UInkStroke rich)
        {
            var ink = rich.Ink.Clone();
            ink.Scale(sx, sy);
            return new UInkStroke(ink);
        }
        var da = stroke.DrawingAttributes.Clone();
        da.Width = Math.Max(0.4, da.Width * (sx + sy) / 2);
        da.Height = Math.Max(0.4, da.Height * (sx + sy) / 2);
        var points = new StylusPointCollection(stroke.StylusPoints.Count);
        foreach (var point in stroke.StylusPoints)
            points.Add(new StylusPoint(point.X * sx, point.Y * sy, point.PressureFactor));
        return new Stroke(points, da);
    }

    private int _contentWidth;

    /// <summary>未旋转内容宽（位图与墨迹坐标系尺寸；旋转只改显示槽位，不改内容坐标系）。</summary>
    public int ContentWidth
    {
        get => _contentWidth;
        set => SetField(ref _contentWidth, value);
    }

    private int _contentHeight;

    /// <summary>未旋转内容高（等比例随宽度变化）。</summary>
    public int ContentHeight
    {
        get => _contentHeight;
        set => SetField(ref _contentHeight, value);
    }

    private int _rotation;

    /// <summary>页面显示旋转角（0/90/180/270，顺时针）；仅影响显示，墨迹坐标不变。</summary>
    public int Rotation
    {
        get => _rotation;
        set => SetField(ref _rotation, value);
    }

    private int _width;

    /// <summary>显示槽位宽（旋转后包围盒：90/270 时为内容高，否则同内容宽，可写以复用容器避免重建白帧）。</summary>
    public int Width
    {
        get => _width;
        set => SetField(ref _width, value);
    }

    private int _height;

    /// <summary>显示槽位高（旋转后包围盒：90/270 时为内容宽，否则同内容高）。</summary>
    public int Height
    {
        get => _height;
        set => SetField(ref _height, value);
    }

    private ImageSource? _image;

    public ImageSource? Image
    {
        get => _image;
        set => SetField(ref _image, value);
    }

    private bool _isBlockLoaded;

    /// <summary>页面块（墨迹层）是否已实例化：块级懒加载只在视口附近的页建 InkCanvas，
    /// 打开几百页的大文档时不必一次建几百个画布，滚到附近再补建，滚远再释放。</summary>
    public bool IsBlockLoaded
    {
        get => _isBlockLoaded;
        set => SetField(ref _isBlockLoaded, value);
    }

    private bool _isMotionDraft;

    /// <summary>滚动/缩放手势进行中：XAML 据此给页面容器挂低分辨率 BitmapCache（模糊但快），
    /// 静止后撤掉缓存恢复高清。只影响显示缓存，不动 Image 位图本身。</summary>
    public bool IsMotionDraft
    {
        get => _isMotionDraft;
        set => SetField(ref _isMotionDraft, value);
    }
}


/// <summary>一页墨迹的只读快照（笔画 + UInk 图形），用于 Inkeys Clear / Erase 的逐组撤回。</summary>
public sealed class PageInkSnapshot
{
    public List<Stroke> Strokes { get; } = new();
    public List<UInkShape> Shapes { get; } = new();
    public List<UInkMedia> MediaItems { get; } = new();

    public static PageInkSnapshot Capture(IEnumerable<Stroke> strokes, IEnumerable<UInkShape> shapes,
        IEnumerable<UInkMedia>? media = null)
    {
        var snapshot = new PageInkSnapshot();
        foreach (var stroke in strokes)
            snapshot.Strokes.Add(PageModel.CloneStroke(stroke));
        foreach (var shape in shapes)
            snapshot.Shapes.Add(shape.Clone());
        if (media is not null)
            foreach (var m in media)
                snapshot.MediaItems.Add(m.Clone());
        return snapshot;
    }

    public void Scale(double sx, double sy)
    {
        if (sx <= 0 || sy <= 0)
            return;
        for (int i = 0; i < Strokes.Count; i++)
            Strokes[i] = PageModel.ScaleStroke(Strokes[i], sx, sy);
        for (int i = 0; i < Shapes.Count; i++)
        {
            var shape = Shapes[i].Clone();
            shape.Scale(sx, sy);
            Shapes[i] = shape;
        }
        for (int i = 0; i < MediaItems.Count; i++)
        {
            var media = MediaItems[i].Clone();
            media.Scale(sx, sy);
            MediaItems[i] = media;
        }
    }
}
