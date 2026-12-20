using System.Collections.ObjectModel;
using System.Windows.Ink;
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
