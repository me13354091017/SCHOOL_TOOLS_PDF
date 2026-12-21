using System.Collections.Generic;
using System.Windows;
using System.Windows.Ink;

namespace SchoolPdf.Models;

public sealed class UInkDeviceInfo
{
    public string Guid { get; set; } = "";
    public int DeviceType { get; set; } // 0 Display, 1 Window
    public string? Name { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public string? ParentDeviceGuid { get; set; }
    public int ZIndex { get; set; }
    public double ScaleFactor { get; set; } = 1.0;
}

public sealed class UInkWorkspaceInfo
{
    public string Guid { get; set; } = "";
    public int WorkspaceType { get; set; } // 0 Screen, 1 Board, 2 PPT, 3-127 -> treat Board, 128+ private
    public string? Name { get; set; }
    public string? HostId { get; set; }
    public int CurrentPageIndex { get; set; }
    public string? ParentWorkspaceGuid { get; set; }
}

/// <summary>某个 Workspace/Page/Device 的一张已解析画布（用于完整级多设备/嵌套合成检查与实际叠加）。</summary>
public sealed class UInkSurface
{
    public string Kind { get; set; } = "Primary"; // Primary / Secondary / WindowOverlay
    public string WorkspaceGuid { get; set; } = "";
    public string WorkspaceName { get; set; } = "";
    public string DeviceGuid { get; set; } = "";
    public string PageGuid { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public int ZIndex { get; set; }
    public int LayerCount { get; set; }
    public double[]? Transform { get; set; } // 叠加到父表面时的平移/变换（父设备坐标）
    public Rect? ClipRect { get; set; }     // 父设备坐标中的裁剪窗口
    public UInkBackground Background { get; set; } = new();
    public List<Stroke> Strokes { get; set; } = new();
    public List<UInkShape> Shapes { get; set; } = new();
    public List<UInkMedia> MediaItems { get; set; } = new();
}

public sealed class UInkFullComposition
{
    public string PrimaryWorkspaceGuid { get; set; } = "";
    public string PrimaryDeviceGuid { get; set; } = "";
    public List<UInkDeviceInfo> Devices { get; set; } = new();
    public List<UInkWorkspaceInfo> Workspaces { get; set; } = new();
    public List<UInkSurface> Surfaces { get; set; } = new();
}

/// <summary>标准级对象层：同一对象多个部件共享 id/undoId，按整体撤回与编辑。</summary>
public sealed class UInkObjectGroup
{
    public string Id { get; set; } = "";
    public long Revision { get; set; } = 1;
    public string? Preset { get; set; } = "";
    public int PartCount { get; set; }
    public double[]? Transform { get; set; }
    public Dictionary<string, object?>? Construction { get; set; }
    public Dictionary<string, object?>? Style { get; set; }
    public int Aux { get; set; }
    public List<UInkShape> Parts { get; set; } = new();
    public UInkShape? Root { get; set; }
}