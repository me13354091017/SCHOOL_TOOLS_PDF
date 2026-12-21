using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using SchoolPdf.Services;
using SchoolPdf.ViewModels;

namespace SchoolPdf.Controls;

/// <summary>墨迹栏 0.1.23 增量：激光笔、UInk 导入导出、误迹查杀（DDB）、智能擦开关、文件菜单。
/// 与主文件同 partial：只碰新控件，不改原有工具切换逻辑。</summary>
public partial class InkToolBar
{
    private bool _extrasInited;
    private bool _laserHooked;
    private bool _laserModeSubscribed;
    private Window? _laserWindow;
    private bool _moreOutsideHooked;
    private long _lastStylusTick;
    /// <summary>激光模式下已接管的手指（触屏）：单指画光，双指让位给捏合缩放。</summary>
    private readonly System.Collections.Generic.HashSet<int> _laserTouchIds = new();

    /// <summary>构造器调用：文件菜单定位/动画/关闭回调。</summary>
    private void InitExtras()
    {
        if (_extrasInited)
            return;
        _extrasInited = true;

        MorePalette.PlacementTarget = BtnMore;   // 之前没设，Custom 放置会落到整个控件原点，菜单被顶飞
        MorePalette.CustomPopupPlacementCallback =
            (popupSize, targetSize, offset) => new[]
            {
                new CustomPopupPlacement(
                    new Point(targetSize.Width / 2 - popupSize.Width / 2, -popupSize.Height - 8),
                    PopupPrimaryAxis.Vertical)
            };
        MorePalette.Opened += (_, _) =>
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                new Action(() => PopupFlyAnimator.FlyIn(MorePalette, MorePaletteRoot)));
        MorePalette.Closed += (_, _) =>
        {
            UnhookMoreOutsideClose();
            UpdateBoardToolState(Vm?.InkTool.ActiveTool switch
            {
                InkToolMode.Pen => "pen",
                InkToolMode.Eraser => "eraser",
                InkToolMode.Select => "select",
                InkToolMode.Laser => "laser",
                _ => "mouse"
            });
        };
    }

    /// <summary>Loaded 调用：激光层状态与窗口级取点挂接。
    /// 只在激光模式开启期间订阅窗口级笔/鼠标事件——平时书写不经过激光处理器，笔迹延迟更低。</summary>
    private void InitLaserHost()
    {
        LaserLayer.IsActive = Vm?.InkTool.IsLaserOn ?? false;
        if (Vm is { } vm0)
            LaserLayer.SetStyle(vm0.InkTool.LaserColor, vm0.InkTool.LaserWidth);
        if (!_laserModeSubscribed && Vm is { } vm)
        {
            _laserModeSubscribed = true;
            vm.InkTool.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(InkToolViewModel.IsLaserOn))
                {
                    LaserLayer.IsActive = vm.InkTool.IsLaserOn;
                    ApplyLaserHooks(LaserLayer.IsActive);
                }
                else if (e.PropertyName is nameof(InkToolViewModel.LaserWidth)
                         or nameof(InkToolViewModel.LaserColorIndex)
                         or nameof(InkToolViewModel.LaserColor))
                {
                    LaserLayer.SetStyle(vm.InkTool.LaserColor, vm.InkTool.LaserWidth);
                }
            };
        }
        if (Window.GetWindow(this) is { } window && _laserWindow != window)
        {
            _laserWindow = window;
            Unloaded += (_, _) => DetachLaserHost(window);
        }
        ApplyLaserHooks(LaserLayer.IsActive);
    }

    /// <summary>按需挂/摘窗口级激光取点处理器（幂等）。</summary>
    private void ApplyLaserHooks(bool active)
    {
        if (_laserWindow is not { } window)
            return;
        if (active && !_laserHooked)
        {
            window.PreviewMouseDown += LaserWindowMouseDown;
            window.PreviewMouseMove += LaserWindowMouseMove;
            window.PreviewMouseUp += LaserWindowMouseUp;
            window.MouseLeave += LaserWindowMouseLeave;
            window.PreviewStylusDown += LaserWindowStylusDown;
            window.PreviewStylusMove += LaserWindowStylusMove;
            window.PreviewStylusUp += LaserWindowStylusUp;
            window.PreviewTouchDown += LaserWindowTouchDown;
            window.PreviewTouchMove += LaserWindowTouchMove;
            window.PreviewTouchUp += LaserWindowTouchUp;
            _laserHooked = true;
        }
        else if (!active && _laserHooked)
        {
            UnhookLaserWindow(window);
        }
    }

    private void UnhookLaserWindow(Window window)
    {
        window.PreviewMouseDown -= LaserWindowMouseDown;
        window.PreviewMouseMove -= LaserWindowMouseMove;
        window.PreviewMouseUp -= LaserWindowMouseUp;
        window.MouseLeave -= LaserWindowMouseLeave;
        window.PreviewStylusDown -= LaserWindowStylusDown;
        window.PreviewStylusMove -= LaserWindowStylusMove;
        window.PreviewStylusUp -= LaserWindowStylusUp;
        window.PreviewTouchDown -= LaserWindowTouchDown;
        window.PreviewTouchMove -= LaserWindowTouchMove;
        window.PreviewTouchUp -= LaserWindowTouchUp;
        _laserTouchIds.Clear();
        _laserHooked = false;
    }

    private void DetachLaserHost(Window window)
    {
        if (_laserHooked)
            UnhookLaserWindow(window);
        if (_laserWindow == window)
            _laserWindow = null;
        LaserLayer.IsActive = false;
    }

    // ────────── 激光笔（只画轨迹，不落墨）──────────

    private bool LaserInterceptable(Point pointInLayer)
    {
        if (Vm?.InkTool.IsLaserOn != true)
            return false;
        // 拖动浮动栏期间不出光：笔正按在拖动块上移动，不能同时给页面画激光
        if (_barDragging)
            return false;
        // 栏体与右侧独立拖动块都算输入区；以前只判栏体，拖右侧九点块会在页面上漏出激光
        return !IsPointInBarInputRegion(LaserLayer, pointInLayer);
    }

    private void LaserWindowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null)   // 笔/触摸会另走 Stylus 通道，避免双份
            return;
        if (Environment.TickCount64 - _lastStylusTick < 140)
            return;
        var point = e.GetPosition(LaserLayer);
        if (!LaserInterceptable(point))
            return;
        LaserLayer.Begin(point);
    }

    private void LaserWindowMouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || Vm?.InkTool.IsLaserOn != true)
            return;
        var point = e.GetPosition(LaserLayer);
        // 没按：只让笔尖光点跟着走（Inkeys 的 LaserDot 悬停光点）；按住：延伸轨迹
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            // 触屏/笔抬笔后 WPF 会补发鼠标移动，不能把它当成悬停，否则原地留一颗光点
            if (Environment.TickCount64 - _lastStylusTick < 400)
            {
                LaserLayer.Hover(null);
                return;
            }
            LaserLayer.Hover(LaserInterceptable(point) ? point : null);
            return;
        }
        if (Environment.TickCount64 - _lastStylusTick < 140)
            return;
        if (!LaserLayer.IsDrawing)
        {
            LaserLayer.Hover(null);
            return;
        }
        LaserLayer.Extend(point);
    }

    private void LaserWindowMouseLeave(object sender, MouseEventArgs e) => LaserLayer.Hover(null);

    private void LaserWindowMouseUp(object sender, MouseButtonEventArgs e) => LaserLayer.End();

    private void LaserWindowStylusDown(object sender, StylusEventArgs e)
    {
        _lastStylusTick = Environment.TickCount64;
        LaserLayer.Hover(null);
        var point = e.GetPosition(LaserLayer);
        if (!LaserInterceptable(point))
            return;
        LaserLayer.Begin(point);
    }

    private void LaserWindowStylusMove(object sender, StylusEventArgs e)
    {
        _lastStylusTick = Environment.TickCount64;
        if (Vm?.InkTool.IsLaserOn != true)
            return;
        var point = e.GetPosition(LaserLayer);
        if (!LaserLayer.IsDrawing)
        {
            LaserLayer.Hover(LaserInterceptable(point) ? point : null);
            return;
        }
        LaserLayer.Extend(point);
    }

    private void LaserWindowStylusUp(object sender, StylusEventArgs e)
    {
        _lastStylusTick = Environment.TickCount64;
        LaserLayer.End();
    }

    // 触屏：笔/鼠标走 Stylus/Mouse，手指走 Touch（0.1.37 只挂了笔/鼠标，手指既不出光也拦不住页面）。
    // 页面跟手的根因在 MainWindow.IsPdfGestureAllowed：激光不算墨迹模式 → 单指手势被放行。
    private void LaserWindowTouchDown(object? sender, TouchEventArgs e)
    {
        if (Vm?.InkTool.IsLaserOn != true)
            return;
        _lastStylusTick = Environment.TickCount64;
        LaserLayer.Hover(null);
        _laserTouchIds.Add(e.TouchDevice.Id);
        if (_laserTouchIds.Count > 1)
        {
            // 第二指落下：撤销当前光轨，让位给双指缩放/平移
            LaserLayer.Clear();
            return;
        }
        var point = e.TouchDevice.GetTouchPoint(LaserLayer).Position;
        if (!LaserInterceptable(point))
        {
            _laserTouchIds.Remove(e.TouchDevice.Id);
            return;
        }
        // 不置 Handled：页面不跟手由 MainWindow.IsPdfGestureAllowed 门控（激光下单指禁手势），
        // 保留第二指给 ScrollViewer，双指捏合缩放仍可用
        LaserLayer.Begin(point);
    }

    private void LaserWindowTouchMove(object? sender, TouchEventArgs e)
    {
        if (Vm?.InkTool.IsLaserOn != true || !_laserTouchIds.Contains(e.TouchDevice.Id))
            return;
        _lastStylusTick = Environment.TickCount64;
        if (_laserTouchIds.Count > 1)
            return;
        if (!LaserLayer.IsDrawing)
            return;
        LaserLayer.Extend(e.TouchDevice.GetTouchPoint(LaserLayer).Position);
    }

    private void LaserWindowTouchUp(object? sender, TouchEventArgs e)
    {
        if (!_laserTouchIds.Remove(e.TouchDevice.Id))
            return;
        if (_laserTouchIds.Count == 0)
            LaserLayer.End();
    }

    /// <summary>激光按钮：进入/退出激光模式（再点一次回到浏览，不弹任何菜单）。</summary>
    private void LaserIcon_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        if (vm.InkTool.ActiveTool == InkToolMode.Laser)
        {
            vm.InkTool.SetActiveTool(InkToolMode.None);
            LaserLayer.IsActive = false;
            ApplyLaserHooks(false);
            LaserLayer.Clear();
            UpdateBoardToolState("mouse");
            return;
        }
        vm.InkTool.SetActiveTool(InkToolMode.Laser);
        LaserLayer.IsActive = true;
        ApplyLaserHooks(true);
        UpdateBoardToolState("laser");
    }

    // ────────── 文件菜单（UInk 导入导出 + 误迹查杀）──────────

    private void MoreIcon_Click(object sender, RoutedEventArgs e)
    {
        if (MorePalette.IsOpen)
        {
            CloseMorePalette();
            return;
        }
        try   // 菜单行数变多后固定 430 在小屏会被裁；按按钮到屏幕上/下的距离临时给个上限
        {
            var screenPoint = BtnMore.PointToScreen(new Point(0, 0));
            double above = screenPoint.Y - 24;
            double below = SystemParameters.VirtualScreenHeight - screenPoint.Y - 56;
            MorePaletteScroll.MaxHeight = Math.Clamp(Math.Max(above, below) - 16, 200, 460);
        }
        catch { MorePaletteScroll.MaxHeight = 430; }
        PopupFlyAnimator.EnsureMeasured(MorePaletteRoot);
        MorePaletteRoot.RenderTransform = new TranslateTransform(0, MorePaletteRoot.ActualHeight);
        MorePaletteRoot.RenderTransformOrigin = new Point(0.5, 1);
        MorePalette.IsOpen = true;
        UpdateBoardToolState("more");
        HookMoreOutsideClose();
    }

    private void CloseMorePalette()
    {
        PopupFlyAnimator.FlyOut(MorePalette, MorePaletteRoot);
        UpdateBoardToolState(Vm?.InkTool.ActiveTool switch
        {
            InkToolMode.Pen => "pen",
            InkToolMode.Eraser => "eraser",
            InkToolMode.Select => "select",
            InkToolMode.Laser => "laser",
            _ => "mouse"
        });
    }

    private void HookMoreOutsideClose()
    {
        if (_moreOutsideHooked)
            return;
        if (Window.GetWindow(this) is not { } window)
            return;
        _moreOutsideHooked = true;
        window.AddHandler(UIElement.PreviewMouseDownEvent, (MouseButtonEventHandler)MoreOutsideDown, true);
        window.AddHandler(UIElement.PreviewTouchDownEvent,
            (EventHandler<TouchEventArgs>)MoreOutsideTouch, true);
    }

    private void UnhookMoreOutsideClose()
    {
        if (!_moreOutsideHooked)
            return;
        if (Window.GetWindow(this) is { } window)
        {
            window.RemoveHandler(UIElement.PreviewMouseDownEvent, (MouseButtonEventHandler)MoreOutsideDown);
            window.RemoveHandler(UIElement.PreviewTouchDownEvent,
                (EventHandler<TouchEventArgs>)MoreOutsideTouch);
        }
        _moreOutsideHooked = false;
    }

    private void MoreOutsideDown(object sender, MouseButtonEventArgs e)
    {
        if (!MorePalette.IsOpen)
            return;
        if (IsDescendantOf(e.OriginalSource as DependencyObject, MorePaletteRoot)
            || IsDescendantOf(e.OriginalSource as DependencyObject, BtnMore))
            return;
        CloseMorePalette();
        if (e.StylusDevice != null)
            e.Handled = true;   // 只收菜单，别让这笔继续落到页面
    }

    private void MoreOutsideTouch(object? sender, TouchEventArgs e)
    {
        if (!MorePalette.IsOpen)
            return;
        if (IsDescendantOf(e.OriginalSource as DependencyObject, MorePaletteRoot)
            || IsDescendantOf(e.OriginalSource as DependencyObject, BtnMore))
            return;
        CloseMorePalette();
        e.Handled = true;
    }

    private void MoreRow_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Border row)
            row.Background = new SolidColorBrush(ThemeService.IsDark
                ? Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x0F, 0x00, 0x00, 0x00));
    }

    private void MoreRow_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Border row)
            row.Background = Brushes.Transparent;
    }

    /// <summary>导出 UInk：整份 PDF + 墨迹写成一个 .uink。</summary>
    private async void MoreRowExport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CloseMorePalette();
        if (Vm is not { } vm || vm.Pages.Count == 0)
        {
            ShowHint("还没打开 PDF。", "导出 UInk");
            return;
        }
        int strokeCount = 0;
        int shapeCount = 0;
        foreach (var page in vm.Pages)
        {
            strokeCount += page.Strokes.Count;
            shapeCount += page.Shapes.Count;
        }
        var dialog = new SaveFileDialog
        {
            Filter = UInkSerializer.SaveFilter,
            FilterIndex = 1,
            Title = "导出 UInk 墨迹",
            DefaultExt = UInkSerializer.FileExtension,
            FileName = vm.SuggestUInkFileName()
        };
        if (dialog.ShowDialog() == true)
        {
            if (vm.RequiresUInkOverwriteConfirmation(dialog.FileName) && !ConfirmUInkOverwrite(vm, dialog.FileName))
                return;
            try
            {
                int formatVersion = UInkSerializer.VersionFromFilterIndex(dialog.FilterIndex);
                await vm.SaveUInkPackageAsync(dialog.FileName, formatVersion);
                string shapePart = shapeCount > 0 ? $"、{shapeCount} 个图形" : "";
                ShowHint($"已导出整个 PDF + {strokeCount} 笔墨迹{shapePart}（{UInkSerializer.VersionLabel(formatVersion)}）。", "导出 UInk");
            }
            catch (Exception ex)
            {
                ShowHint("导出失败：" + ex.Message, "导出 UInk");
            }
        }
    }

    /// <summary>打开 UInk：按文件里的画布尺寸建一份空白 PDF，再把墨迹灌进去，当作白板继续写。</summary>
    private async void MoreRowOpenUInk_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CloseMorePalette();
        if (Vm is not { } vm)
            return;
        var dialog = new OpenFileDialog
        {
            Filter = "UInk 墨迹 (*.uink)|*.uink|所有文件 (*.*)|*.*",
            Title = "打开 UInk"
        };
        if (dialog.ShowDialog() != true)
            return;
        await vm.OpenUInkFile(dialog.FileName);
    }

    /// <summary>导入 UInk：按页号把墨迹写回本文档（同页原有墨迹被替换）。</summary>
    private void MoreRowImport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CloseMorePalette();
        if (Vm is not { } vm || vm.Pages.Count == 0)
        {
            ShowHint("先打开 PDF，再导入墨迹。", "导入 UInk");
            return;
        }
        var dialog = new OpenFileDialog
        {
            Filter = "UInk 墨迹 (*.uink)|*.uink|JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            Title = "导入 UInk 墨迹"
        };
        if (dialog.ShowDialog() != true)
            return;
        byte[] data;
        try
        {
            data = File.ReadAllBytes(dialog.FileName);
        }
        catch (Exception ex)
        {
            ShowHint("读不出这个文件：" + ex.Message, "导入 UInk");
            return;
        }
        if (!UInkSerializer.TryInspect(data, out var sourceInfo, out var inspectError))
        {
            ShowHint("导入失败：" + inspectError, "导入 UInk");
            return;
        }
        var result = UInkSerializer.Apply(data, vm.Pages);
        if (result.Ok)
        {
            // 与「打开 UInk」同规则：UInk 坐标属于来源画布，导入到本文档时按每页来源宽高缩放到 PDF 页面尺寸。
            for (int i = 0; i < vm.Pages.Count && i < result.PageCount; i++)
            {
                var page = vm.Pages[i];
                if (page.ContentWidth <= 0 || page.ContentHeight <= 0)
                    continue;
                int sourceW = sourceInfo.PageWidths.Count > i ? sourceInfo.PageWidths[i] : sourceInfo.Width;
                int sourceH = sourceInfo.PageHeights.Count > i ? sourceInfo.PageHeights[i] : sourceInfo.Height;
                double sx = sourceW > 0 ? page.ContentWidth / (double)sourceW : 1;
                double sy = sourceH > 0 ? page.ContentHeight / (double)sourceH : 1;
                if (Math.Abs(sx - 1) < 0.001 && Math.Abs(sy - 1) < 0.001)
                    continue;
                MainViewModel.ScalePageStrokes(page, sx, sy);
            }
            foreach (var page in vm.Pages)
                page.UInkUndoSnapshots.Clear();
            // 导入到 PDF 时不改动当前 UInk 源身份，但回退内容在后续导出时仍提示另存。
            if (result.NeedsSaveAs)
                vm.MarkImportedFallbackNeedsSaveAs();
            vm.NotifyPagesInkReplaced();
        }
        ShowHint(result.Ok
            ? $"导入完成：{result.PageCount} 页、{result.StrokeCount} 笔墨迹、{result.ShapeCount} 个图形（{UInkSerializer.ReadLevelText}）{result.Note}"
            : "导入失败：" + result.Error, "导入 UInk");
    }

    /// <summary>误迹查杀（DDB）：只删极小孤立墨点，正常笔画一律不动。</summary>
    private void MoreRowClean_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CloseMorePalette();
        if (Vm is not { } vm || vm.Pages.Count == 0)
        {
            ShowHint("先打开 PDF，再查杀误迹。", "误迹查杀");
            return;
        }
        int removed = 0;
        foreach (var page in vm.Pages)
            removed += InkMisstrokeCleaner.CleanPage(page.Strokes);
        ShowHint(removed > 0
            ? $"查杀完成：清掉 {removed} 处误迹墨点。"
            : "很干净，没找到误迹墨点。", "误迹查杀");
    }

    /// <summary>智能擦开关（面积擦页签）：写 VM → 同步页面画布静态开关 → 持久化。</summary>
    private void ToggleSwitchSmartErase_Toggled(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.InkTool.IsSmartEraser = ToggleSwitchSmartErase.IsOn;
        PageInkCanvas.SmartEraseEnabled = vm.InkTool.IsSmartEraser;
    }

    // ────────── 另存为（PDF / Word / UInk）──────────

    private async void MoreRowSavePdf_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CloseMorePalette();
        if (Vm is not { } vm || vm.Pages.Count == 0)
        {
            ShowHint("先打开 PDF，再另存。", "另存为 PDF");
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "PDF 文件 (*.pdf)|*.pdf",
            Title = "另存为 PDF（含批注）",
            DefaultExt = ".pdf",
            FileName = vm.PdfName + "-批注.pdf"
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            int pages = await vm.SaveAnnotatedCopyAsync(dialog.FileName);
            ShowHint(pages == 0
                ? "当前没有批注，已原样另存。"
                : $"已另存为 PDF：{pages} 页批注已烘进新文件。", "另存为 PDF");
        }
        catch (Exception ex)
        {
            App.Log("另存为 PDF", ex);
            ShowHint("另存失败：" + ex.Message, "另存为 PDF");
        }
    }

    private async void MoreRowSaveWord_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CloseMorePalette();
        if (Vm is not { } vm || vm.Pages.Count == 0)
        {
            ShowHint("先打开 PDF，再另存为 Word。", "另存为 Word");
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "Word 文档 (*.docx)|*.docx",
            Title = "另存为 Word",
            DefaultExt = ".docx",
            FileName = vm.PdfName + ".docx"
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            int pages = await vm.ExportWordAsync(dialog.FileName);
            ShowHint($"已另存为 Word：{pages} 页（带批注，150dpi 图片）。", "另存为 Word");
        }
        catch (Exception ex)
        {
            App.Log("另存为 Word", ex);
            ShowHint("另存失败：" + ex.Message, "另存为 Word");
        }
    }

    private async void MoreRowSaveUink_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CloseMorePalette();
        if (Vm is not { } vm || vm.Pages.Count == 0)
        {
            ShowHint("先打开 PDF，再另存 UInk。", "另存为 UInk");
            return;
        }
        int strokeCount = 0;
        int shapeCount = 0;
        foreach (var page in vm.Pages)
        {
            strokeCount += page.Strokes.Count;
            shapeCount += page.Shapes.Count;
        }
        var dialog = new SaveFileDialog
        {
            Filter = UInkSerializer.SaveFilter,
            FilterIndex = 1,
            Title = "另存为 UInk 墨迹",
            DefaultExt = UInkSerializer.FileExtension,
            FileName = vm.SuggestUInkFileName()
        };
        if (dialog.ShowDialog() != true)
            return;
        if (vm.RequiresUInkOverwriteConfirmation(dialog.FileName) && !ConfirmUInkOverwrite(vm, dialog.FileName))
            return;
        try
        {
            int formatVersion = UInkSerializer.VersionFromFilterIndex(dialog.FilterIndex);
            await vm.SaveUInkPackageAsync(dialog.FileName, formatVersion);
            string shapePart = shapeCount > 0 ? $"、{shapeCount} 个图形" : "";
            ShowHint($"已另存整个 PDF + {strokeCount} 笔墨迹{shapePart}（{UInkSerializer.VersionLabel(formatVersion)}）。", "另存为 UInk");
        }
        catch (Exception ex)
        {
            ShowHint("另存失败：" + ex.Message, "另存为 UInk");
        }
    }

    private bool ConfirmUInkOverwrite(MainViewModel vm, string targetPath)
    {
        if (!vm.RequiresUInkOverwriteConfirmation(targetPath))
            return true;
        if (Window.GetWindow(this) is { } owner)
        {
            return MessageBox.Show(owner,
                "当前 UInk 含有未知内容或回退显示的内容，直接覆盖源文件可能丢失这些内容。\n\n建议另存为新文件。仍要覆盖源文件吗？",
                "覆盖确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        return MessageBox.Show(
            "当前 UInk 含有未知内容或回退显示的内容，直接覆盖源文件可能丢失这些内容。\n\n建议另存为新文件。仍要覆盖源文件吗？",
            "覆盖确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    }

    /// <summary>轻提示（浮动栏没有状态栏，用消息框统一出面）。</summary>
    private void ShowHint(string message, string title)
    {
        if (Window.GetWindow(this) is { } owner)
            MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        else
            MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
