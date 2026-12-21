using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using SchoolPdf.ViewModels;

namespace SchoolPdf.Models;

/// <summary>单页 PDF：矢量页内容 + 尺寸。宽高独立保存，便于后续叠加批注画布。</summary>
public sealed class PageModel : ViewModelBase
{
    public int PageIndex { get; init; }

    /// <summary>该页墨迹批注（叠加层 StrokeCollection，直接绑定页面 InkCanvas）。</summary>
    public StrokeCollection Strokes { get; } = new();

    /// <summary>从 UInk 导入的七种基础图形（只读叠加层，不参与 InkCanvas 的 Stroke 编辑）。</summary>
    public ObservableCollection<UInkShape> Shapes { get; } = new();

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
        if (snapshot is null)
            return;
        foreach (var stroke in snapshot.Strokes)
            Strokes.Add(CloneStroke(stroke));
        foreach (var shape in snapshot.Shapes)
            Shapes.Add(shape.Clone());
    }

    public static Stroke CloneStroke(Stroke stroke)
        => new(stroke.StylusPoints.Clone(), stroke.DrawingAttributes.Clone());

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

    public static PageInkSnapshot Capture(IEnumerable<Stroke> strokes, IEnumerable<UInkShape> shapes)
    {
        var snapshot = new PageInkSnapshot();
        foreach (var stroke in strokes)
            snapshot.Strokes.Add(PageModel.CloneStroke(stroke));
        foreach (var shape in shapes)
            snapshot.Shapes.Add(shape.Clone());
        return snapshot;
    }

    public void Scale(double sx, double sy)
    {
        if (sx <= 0 || sy <= 0)
            return;
        for (int i = 0; i < Strokes.Count; i++)
        {
            var stroke = Strokes[i];
            var da = stroke.DrawingAttributes.Clone();
            da.Width = Math.Max(0.4, da.Width * (sx + sy) / 2);
            da.Height = Math.Max(0.4, da.Height * (sx + sy) / 2);
            var points = new StylusPointCollection(stroke.StylusPoints.Count);
            foreach (var point in stroke.StylusPoints)
                points.Add(new StylusPoint(point.X * sx, point.Y * sy, point.PressureFactor));
            Strokes[i] = new Stroke(points, da);
        }
        for (int i = 0; i < Shapes.Count; i++)
        {
            var shape = Shapes[i].Clone();
            shape.Scale(sx, sy);
            Shapes[i] = shape;
        }
    }
}
