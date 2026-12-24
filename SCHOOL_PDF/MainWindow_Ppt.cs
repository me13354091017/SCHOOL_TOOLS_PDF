using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using SchoolPdf.Controls;
using SchoolPdf.Models;
using SchoolPdf.Services;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

/// <summary>测试功能：PPT 放映工作区。支持逐页渲染、对象动画、内嵌视频播放及底部浮动批注栏批注。</summary>
public partial class MainWindow
{
    private bool _pptFeatureInitialized;
    private string? _pptPath;
    private int _pptSlideIndex = -1;
    private CancellationTokenSource? _pptLoadCts;
    private bool _pptClosing;
    private string? _pptMediaTempDirectory;
    private bool _pptMediaErrorShown;

    private readonly DispatcherTimer _pptAnimTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly Stopwatch _pptAnimWatch = new();
    private PptxSlideScene? _pptScene;
    private readonly List<PptLayerVisual> _pptLayerVisuals = new();
    private readonly List<PptMediaVisual> _pptMediaVisuals = new();
    private readonly Dictionary<int, PptLayerState> _pptStepBefore = new();
    private int _pptStepIndex = -1;
    private bool _pptStepPlaying;
    private double _pptStepElapsedMs;

    // 触摸屏放映手势：单指单击/滑动翻页（手指负责导航，触控笔继续在批注层书写）。
    private readonly HashSet<int> _pptTouchIds = new();
    private bool _pptTouchGestureActive;
    private bool _pptTouchGestureCancelled;
    private int _pptTouchPrimaryId = -1;
    private Point _pptTouchStart;
    private Point _pptTouchLast;
    private long _pptTouchStartMs;
    private bool _pptTouchInkSuppressed;
    private BindingBase? _pptTouchInkSavedBinding;
    private bool _pptStylusGestureActive;

    // PPT 全屏放映模式（风格对齐黑板全屏：盖住应用顶栏、整窗铺满黑底、隐藏 PPT 顶栏；
    // 浮动批注栏固定底部居中并出现「退出全屏」按钮）。
    private bool _pptPresentationMode;
    private bool _pptPresentationWasFullscreen;
    private bool _pptPresentationOwnsFullscreen;
    private bool _pptPreviewOpen;

    private sealed class PptLayerVisual
    {
        public PptxAnimationLayer Layer = null!;
        public Image Element = null!;
        public PptLayerState State = new();
        public bool HasEntrance;
    }

    private sealed class PptLayerState
    {
        public bool Visible = true;
        public double Opacity = 1;
        public double ScaleX = 1;
        public double ScaleY = 1;
        public double Rotation;
        public double OffsetX;
        public double OffsetY;
        public double ClipProgress = 1;
        public string ClipDirection = "left";

        public PptLayerState Clone() => new()
        {
            Visible = Visible,
            Opacity = Opacity,
            ScaleX = ScaleX,
            ScaleY = ScaleY,
            Rotation = Rotation,
            OffsetX = OffsetX,
            OffsetY = OffsetY,
            ClipProgress = ClipProgress,
            ClipDirection = ClipDirection
        };
    }

    private sealed class PptMediaVisual
    {
        public PptxMediaLayer Layer = null!;
        public MediaPlayer Player = null!;
        public VideoSurface Surface = null!;
        public Image Poster = null!;
        public FrameworkElement Container = null!;
        public bool Opened;
        public bool Playing;
        public bool Ended;
        public bool Closed;
        public bool OpenFailed;
        public bool StartRequested;
        public bool HasPlayableMedia => !string.IsNullOrEmpty(Layer.MediaPath);
    }

    private void InitializePptFeature()
    {
        if (_pptFeatureInitialized)
            return;
        _pptFeatureInitialized = true;

        _viewModel.PptWorkspaceCloseRequested += ClosePptWorkspace;
        InkBar.PptExitFullscreenRequested += (_, _) => ExitPptPresentationMode();
        _pptAnimTimer.Tick += PptAnimTimer_Tick;
        PptWorkspace.AddHandler(UIElement.PreviewTouchDownEvent,
            new EventHandler<TouchEventArgs>(PptWorkspace_PreviewTouchDown), true);
        // Move/Up 挂冒泡（handledEventsToo）：触摸被 InkCanvas 捕获后事件沿捕获元素向上冒泡，
        // 祖先的 Preview 阶段在捕获态可能不再完整走一遍；冒泡阶段一定能回到工作区。
        PptWorkspace.AddHandler(UIElement.TouchMoveEvent,
            new EventHandler<TouchEventArgs>(PptWorkspace_PreviewTouchMove), true);
        PptWorkspace.AddHandler(UIElement.TouchUpEvent,
            new EventHandler<TouchEventArgs>(PptWorkspace_PreviewTouchUp), true);
        // 非鼠标（笔/橡皮/选择）模式下 InkCanvas 处于命中态，手指触摸还会提升为触控笔事件；
        // 在隧道阶段先拦触摸来源的 Stylus 事件，确保翻页手势抢在 InkCanvas 收墨/捕获之前成立。
        PptWorkspace.AddHandler(UIElement.PreviewStylusDownEvent,
            new StylusDownEventHandler(PptWorkspace_PreviewStylusDown), true);
        PptWorkspace.AddHandler(UIElement.PreviewStylusMoveEvent,
            new StylusEventHandler(PptWorkspace_PreviewStylusMove), true);
        PptWorkspace.AddHandler(UIElement.PreviewStylusUpEvent,
            new StylusEventHandler(PptWorkspace_PreviewStylusUp), true);
        PptAnnotationHost.SizeChanged += (_, _) => UpdatePptAnnotationScale();
        PptWorkspace.SizeChanged += (_, _) => UpdatePptAnnotationScale();
        UpdatePptNavigationUi();
        UpdatePptMediaUi();
    }

    private void OpenPpt_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开 PPT 放映",
            Filter = "PowerPoint 演示文稿 (*.pptx;*.pptm)|*.pptx;*.pptm|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        // PPT 与 PDF/视频工作区互斥：先走正常关闭流程，再打开 PPT。
        if (_viewModel.HasPdf)
            _viewModel.GoHomeCommand.Execute(null);
        else
        {
            if (_viewModel.IsVideoWorkspaceVisible)
                CloseVideoWorkspace();
            if (_viewModel.IsPptWorkspaceVisible)
                ClosePptWorkspace();
        }

        OpenPptFile(dialog.FileName);
    }

    private async void OpenPptFile(string path)
    {
        if (!File.Exists(path))
        {
            ShowFloatingTip("PPT 文件不存在：" + path, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
            return;
        }
        string ext = Path.GetExtension(path);
        if (!string.Equals(ext, ".pptx", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ext, ".pptm", StringComparison.OrdinalIgnoreCase))
        {
            ShowFloatingTip("暂不支持旧版 .ppt 或该文件格式，请在 PowerPoint/WPS 中另存为 .pptx 后再试。",
                iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Warning);
            return;
        }

        if (_viewModel.IsVideoWorkspaceVisible)
            CloseVideoWorkspace();
        if (_viewModel.IsPptWorkspaceVisible || _pptPath != null)
            ClosePptWorkspace();

        _pptLoadCts?.Cancel();
        _pptLoadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _pptLoadCts = cts;

        _pptPath = path;
        _pptSlideIndex = -1;
        _pptMediaErrorShown = false;
        PptTitleText.Text = Path.GetFileName(path);
        PptLoadingPanel.Visibility = Visibility.Visible;
        PptLoadingText.Text = "正在渲染 PPT…";
        PptSlideHost.Visibility = Visibility.Collapsed;
        PptEmptyHint.Visibility = Visibility.Collapsed;
        _viewModel.EnterPptWorkspace(Path.GetFileName(path));
        InkBar.ApplyPptMode(true, false);   // PPT 模式：浮动批注栏默认底部正中间
        UpdatePptNavigationUi();
        UpdatePptMediaUi();

        // 保留底部浮动批注栏：未选择工具时默认画笔，打开即可直接批注。
        if (_viewModel.InkTool.ActiveTool == InkToolMode.None)
            InkBar.SetToolExternal(InkToolMode.Pen);
        InkBar.RestoreMenuControlsFromVm();

        try
        {
            var doc = await PptxSlideshowRenderer.RenderAsync(path, 1600, (done, total) =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!cts.IsCancellationRequested && ReferenceEquals(_pptLoadCts, cts))
                        PptLoadingText.Text = total > 0 ? $"正在渲染 PPT… {done}/{total}" : "正在渲染 PPT…";
                }));
            }, cts.Token);

            if (cts.IsCancellationRequested || _pptClosing || !_viewModel.IsPptWorkspaceVisible
                || !string.Equals(_pptPath, path, StringComparison.OrdinalIgnoreCase))
            {
                PptxSlideshowRenderer.CleanupTempMedia(doc);
                return;
            }

            _pptMediaTempDirectory = doc.MediaTempDirectory;
            for (int i = 0; i < doc.Slides.Count; i++)
            {
                var bmp = doc.Slides[i];
                var scene = i < doc.SlideScenes.Count ? doc.SlideScenes[i] : null;
                var page = new PageModel
                {
                    PageIndex = i,
                    IsPptSlide = true,
                    ContentWidth = bmp.PixelWidth,
                    ContentHeight = bmp.PixelHeight,
                    Width = bmp.PixelWidth,
                    Height = bmp.PixelHeight,
                    Image = bmp,
                    PptScene = scene
                };
                _viewModel.PptSlides.Add(page);
                TrackStrokeCollection(page);
            }

            PptLoadingPanel.Visibility = Visibility.Collapsed;
            if (_viewModel.PptSlides.Count == 0)
            {
                PptEmptyHintText.Text = "该 PPT 中没有幻灯片";
                PptEmptyHint.Visibility = Visibility.Visible;
                UpdatePptNavigationUi();
                return;
            }
            SelectPptSlide(0);
        }
        catch (OperationCanceledException)
        {
            // 用户关闭/切换文件：静默忽略
        }
        catch (Exception ex)
        {
            App.Log("Ppt.Open", ex);
            if (!cts.IsCancellationRequested && _viewModel.IsPptWorkspaceVisible
                && string.Equals(_pptPath, path, StringComparison.OrdinalIgnoreCase))
            {
                PptLoadingPanel.Visibility = Visibility.Collapsed;
                PptSlideHost.Visibility = Visibility.Collapsed;
                PptEmptyHintText.Text = "PPT 渲染失败：" + ex.Message;
                PptEmptyHint.Visibility = Visibility.Visible;
                UpdatePptNavigationUi();
                ShowFloatingTip("打开 PPT 失败：" + ex.Message, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
            }
        }
    }

    private void PptGoHome_Click(object sender, RoutedEventArgs e)
        => ClosePptWorkspace();

    private void PptPrev_Click(object sender, RoutedEventArgs e)
        => StepPptSlide(-1);

    private void PptNext_Click(object sender, RoutedEventArgs e)
        => AdvancePptForward();

    // ══════════════════ 全屏放映（对齐黑板全屏样式） ══════════════════

    private void PptFullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_pptPresentationMode)
            ExitPptPresentationMode();
        else
            EnterPptPresentationMode();
    }

    private void EnterPptPresentationMode()
    {
        if (_pptPresentationMode || !_viewModel.IsPptWorkspaceVisible)
            return;
        if (_viewModel.PptSlides.Count == 0 || _pptSlideIndex < 0)
        {
            ShowFloatingTip("请先打开 PPT 文件并等待渲染完成。", iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Warning);
            return;
        }
        HidePptPreview();
        _pptPresentationMode = true;
        _pptPresentationWasFullscreen = IsFullScreen;
        EnterFullscreen();
        _pptPresentationOwnsFullscreen = !_pptPresentationWasFullscreen && IsFullScreen;

        // 与画板（BoardView）同为覆盖整个窗口的铺满层：跨 Row0+Row1 盖住应用顶栏，ZIndex 9 低于浮动批注栏(10)。
        Grid.SetRow(PptWorkspace, 0);
        Grid.SetRowSpan(PptWorkspace, 2);
        Panel.SetZIndex(PptWorkspace, 9);
        PptWorkspace.Background = Brushes.Black;
        PptTopBar.Visibility = Visibility.Collapsed;
        PptSlideBorder.Margin = new Thickness(0);
        PptSlideBorder.CornerRadius = new CornerRadius(0);
        PptSlideBorder.Background = Brushes.Black;
        if (PptFullscreenIcon != null)
            PptFullscreenIcon.Icon = FluentIcons.Common.Icon.FullScreenMinimize;
        InkBar.ApplyPptMode(true, true);

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_pptPresentationMode)
                return;
            UpdatePptAnnotationScale();
            PptAnnotationHost.UpdateLayout();
            UpdatePptAnnotationScale();
            SyncPageEditingModes();
        }), DispatcherPriority.Loaded);
    }

    private void ExitPptPresentationMode()
    {
        if (!_pptPresentationMode)
            return;
        _pptPresentationMode = false;
        HidePptPreview();

        Grid.SetRow(PptWorkspace, 1);
        Grid.SetRowSpan(PptWorkspace, 1);
        Panel.SetZIndex(PptWorkspace, 5);
        PptWorkspace.SetResourceReference(Panel.BackgroundProperty, "AppBackgroundBrush");
        PptTopBar.Visibility = Visibility.Visible;
        PptSlideBorder.Margin = new Thickness(16);
        PptSlideBorder.CornerRadius = new CornerRadius(8);
        PptSlideBorder.Background = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x11));
        if (PptFullscreenIcon != null)
            PptFullscreenIcon.Icon = FluentIcons.Common.Icon.FullScreenMaximize;
        InkBar.ApplyPptMode(_viewModel.IsPptWorkspaceVisible, false);

        bool exitWindowFullscreen = _pptPresentationOwnsFullscreen && !_pptPresentationWasFullscreen;
        _pptPresentationOwnsFullscreen = false;
        if (exitWindowFullscreen)
            ExitFullscreen();

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_viewModel.IsPptWorkspaceVisible)
                return;
            UpdatePptAnnotationScale();
            PptAnnotationHost.UpdateLayout();
            UpdatePptAnnotationScale();
            SyncPageEditingModes();
        }), DispatcherPriority.Loaded);
    }

    // ══════════════════ PPT 页码预览（右侧缩略图栏，对齐黑板页码预览） ══════════════════

    private void PptPageCounter_Click(object sender, RoutedEventArgs e) => TogglePptPreview();

    private void TogglePptPreview()
    {
        if (_pptPreviewOpen)
            HidePptPreview();
        else
            ShowPptPreview();
    }

    private void ShowPptPreview()
    {
        if (!_viewModel.IsPptWorkspaceVisible || _viewModel.PptSlides.Count == 0)
            return;
        _pptPreviewOpen = true;
        PptPreviewOverlay.Visibility = Visibility.Visible;
        RefreshPptPreview();
    }

    private void HidePptPreview()
    {
        if (!_pptPreviewOpen && PptPreviewOverlay.Visibility != Visibility.Visible)
            return;
        _pptPreviewOpen = false;
        PptPreviewOverlay.Visibility = Visibility.Collapsed;
    }

    private void PptPreviewClose_Click(object sender, RoutedEventArgs e) => HidePptPreview();

    private void PptPreviewOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        HidePptPreview();
        e.Handled = true;
    }

    private void PptPreviewPanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void RefreshPptPreview()
    {
        if (PptPreviewWrapPanel == null)
            return;
        PptPreviewWrapPanel.Children.Clear();
        int count = _viewModel.PptSlides.Count;
        PptPreviewTitle.Text = count > 0 && _pptSlideIndex >= 0
            ? $"PPT 预览 {_pptSlideIndex + 1}/{count}"
            : "PPT 预览";
        if (count == 0)
            return;

        var first = _viewModel.PptSlides[0];
        double ratio = first.ContentWidth > 0 ? first.ContentHeight / first.ContentWidth : 9.0 / 16.0;
        double thumbW = 176;
        double thumbH = Math.Clamp(Math.Round(thumbW * ratio), 60, 190);
        for (int i = 0; i < count; i++)
        {
            int target = i;
            bool isCurrent = i == _pptSlideIndex;
            var container = new Grid
            {
                Width = thumbW + 12,
                Height = thumbH + 42,
                Margin = new Thickness(0, 0, 0, 10)
            };
            var button = new Button
            {
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = isCurrent ? "当前页" : "点击切换到这一页",
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            var stack = new StackPanel();
            var thumbBorder = new Border
            {
                Width = thumbW,
                Height = thumbH,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Background = Brushes.Black,
                BorderThickness = new Thickness(isCurrent ? 2 : 1)
            };
            object borderKey = isCurrent
                ? iNKORE.UI.WPF.Modern.ThemeKeys.AccentFillColorDefaultBrushKey
                : "CardBorderBrush";
            thumbBorder.SetResourceReference(Border.BorderBrushProperty, borderKey);
            var slide = _viewModel.PptSlides[i];
            var image = new Image
            {
                Source = slide.Image,
                Stretch = Stretch.Uniform,
                IsHitTestVisible = false
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            thumbBorder.Child = image;
            stack.Children.Add(thumbBorder);
            var label = new TextBlock
            {
                Text = $"第 {i + 1} 页" + (isCurrent ? "（当前）" : ""),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
                FontSize = 11
            };
            object fgKey = isCurrent
                ? iNKORE.UI.WPF.Modern.ThemeKeys.AccentFillColorDefaultBrushKey
                : "SecondaryForegroundBrush";
            label.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
            stack.Children.Add(label);
            button.Content = stack;
            button.Click += (_, _) =>
            {
                HidePptPreview();
                if (target != _pptSlideIndex)
                    SelectPptSlide(target);
            };
            container.Children.Add(button);
            PptPreviewWrapPanel.Children.Add(container);
        }
    }

    private void StepPptSlide(int delta)
    {
        if (_viewModel.PptSlides.Count == 0 || _pptSlideIndex < 0)
            return;
        int next = Math.Clamp(_pptSlideIndex + delta, 0, _viewModel.PptSlides.Count - 1);
        if (next != _pptSlideIndex)
            SelectPptSlide(next);
    }

    // ══════════════════ 触摸屏翻页手势 ══════════════════

    /// <summary>非鼠标（画笔/橡皮/选择）模式下触摸交给 InkCanvas 正常书写，禁用触摸翻页手势。</summary>
    private bool IsPptTouchNavigationDisabled => _viewModel.InkTool.IsInkMode;

    /// <summary>手指落在底部翻页栏/顶部控制栏上的触摸不算翻页手势，交给按钮自身处理。</summary>
    private bool IsPptOverlayControlSource(DependencyObject? source)
    {
        var node = source;
        while (node != null)
        {
            if (ReferenceEquals(node, PptBottomNavBar) || ReferenceEquals(node, PptTopBar))
                return true;
            node = node is Visual visual ? VisualTreeHelper.GetParent(visual)
                 : node is FrameworkContentElement content ? content.Parent
                 : (node as FrameworkElement)?.Parent;
        }
        return false;
    }

    /// <summary>只有落在幻灯片显示区域内的手指触摸才作为放映手势；顶部按钮/底部翻页栏/浮动批注栏不拦截。</summary>
    private bool IsPptTouchNavigationArea(TouchEventArgs e)
        => IsPptTouchNavigationArea(e.GetTouchPoint(PptSlideHost).Position);

    private bool IsPptTouchNavigationArea(Point p)
    {
        if (!_viewModel.IsPptWorkspaceVisible || _viewModel.PptSlides.Count == 0 || _pptSlideIndex < 0)
            return false;
        if (PptSlideHost.Visibility != Visibility.Visible)
            return false;
        return p.X >= 0 && p.Y >= 0 && p.X <= PptSlideHost.ActualWidth && p.Y <= PptSlideHost.ActualHeight;
    }

    /// <summary>手指触摸导航期间暂时关闭 InkCanvas 原生收墨（摘绑定→None），避免单击/滑动页时误留墨点；触控笔不受影响。</summary>
    private void SuppressPptInkForTouchGesture()
    {
        if (_pptTouchInkSuppressed)
            return;
        _pptTouchInkSuppressed = true;
        var prop = InkCanvas.EditingModeProperty;
        var expression = BindingOperations.GetBindingExpression(PptInkCanvas, prop);
        _pptTouchInkSavedBinding = expression?.ParentBinding;
        if (_pptTouchInkSavedBinding != null)
            BindingOperations.ClearBinding(PptInkCanvas, prop);
        PptInkCanvas.EditingMode = InkCanvasEditingMode.None;
    }

    private void RestorePptInkAfterTouchGesture()
    {
        if (!_pptTouchInkSuppressed)
            return;
        _pptTouchInkSuppressed = false;
        var prop = InkCanvas.EditingModeProperty;
        if (_pptTouchInkSavedBinding != null)
        {
            BindingOperations.SetBinding(PptInkCanvas, prop, _pptTouchInkSavedBinding);
            _pptTouchInkSavedBinding = null;
        }
        else
        {
            PptInkCanvas.EditingMode = _viewModel.InkTool.EditingMode;
        }
        SyncPageEditingModes();
    }

    private void ResetPptTouchGesture()
    {
        _pptTouchIds.Clear();
        _pptTouchGestureActive = false;
        _pptTouchGestureCancelled = false;
        _pptTouchPrimaryId = -1;
        _pptStylusGestureActive = false;
        RestorePptInkAfterTouchGesture();
    }

    private void PptWorkspace_PreviewTouchDown(object? sender, TouchEventArgs e)
    {
        if (IsPptTouchNavigationDisabled)
        {
            // 非鼠标模式：不拦截、不抑制收墨，恢复手指/触控笔在批注层正常书写。
            if (_pptTouchGestureActive || _pptTouchInkSuppressed || _pptTouchIds.Count > 0)
                ResetPptTouchGesture();
            return;
        }
        if (IsPptOverlayControlSource(e.OriginalSource as DependencyObject))
            return;
        if (!IsPptTouchNavigationArea(e))
            return;
        if (_pptStylusGestureActive)
        {
            // 同一根手指已先由触控笔事件启动手势：吞掉重复的 Touch 事件，避免被当成第二指取消。
            e.Handled = true;
            return;
        }
        int id = e.TouchDevice.Id;
        if (!_pptTouchIds.Add(id))
        {
            // 抬指丢失导致同一触点重复落下：先清掉旧状态再按新触点处理。
            _pptTouchIds.Remove(id);
            _pptTouchIds.Add(id);
        }
        e.Handled = true;
        PptWorkspace.CaptureTouch(e.TouchDevice);
        if (_pptTouchGestureActive)
        {
            // 多指落下：取消本次翻页手势，避免缩放/误触连续翻页。
            _pptTouchGestureCancelled = true;
            return;
        }
        _pptTouchGestureActive = true;
        _pptTouchGestureCancelled = false;
        _pptTouchPrimaryId = id;
        _pptTouchStart = e.GetTouchPoint(PptWorkspace).Position;
        _pptTouchLast = _pptTouchStart;
        _pptTouchStartMs = Environment.TickCount64;
        SuppressPptInkForTouchGesture();
    }

    private void PptWorkspace_PreviewTouchMove(object? sender, TouchEventArgs e)
    {
        if (IsPptTouchNavigationDisabled)
            return;
        if (_pptStylusGestureActive)
        {
            e.Handled = true;
            return;
        }
        if (!_pptTouchIds.Contains(e.TouchDevice.Id))
            return;
        e.Handled = true;
        if (!_pptTouchGestureCancelled && e.TouchDevice.Id == _pptTouchPrimaryId)
            _pptTouchLast = e.GetTouchPoint(PptWorkspace).Position;
    }

    private void PptWorkspace_PreviewTouchUp(object? sender, TouchEventArgs e)
    {
        if (IsPptTouchNavigationDisabled)
        {
            if (_pptTouchGestureActive || _pptTouchInkSuppressed || _pptTouchIds.Count > 0)
                ResetPptTouchGesture();
            return;
        }
        if (_pptStylusGestureActive)
        {
            e.Handled = true;
            return;
        }
        int id = e.TouchDevice.Id;
        if (!_pptTouchIds.Remove(id))
            return;
        e.Handled = true;
        try { PptWorkspace.ReleaseTouchCapture(e.TouchDevice); } catch { }
        bool primary = id == _pptTouchPrimaryId;
        var end = e.GetTouchPoint(PptWorkspace).Position;
        if (_pptTouchIds.Count > 0)
        {
            // 还有手指未抬起：本次多指手势作废，等全部抬起后再恢复收墨。
            if (primary)
                _pptTouchGestureCancelled = true;
            return;
        }
        bool cancelled = _pptTouchGestureCancelled;
        long elapsed = Environment.TickCount64 - _pptTouchStartMs;
        _pptTouchGestureActive = false;
        _pptTouchGestureCancelled = false;
        _pptTouchPrimaryId = -1;
        RestorePptInkAfterTouchGesture();
        if (primary && !cancelled)
            ApplyPptNavigationGesture(end, elapsed);
    }

    // ── 非鼠标模式的触控笔提升路径：手指触碰 InkCanvas 时 WPF 会同步产生 TabletDeviceType.Touch 的 Stylus 事件。
    // 这里只拦 Touch 类型（真正的写字笔是 Pen/Stylus，仍交给 InkCanvas 批注）。

    private void PptWorkspace_PreviewStylusDown(object? sender, StylusDownEventArgs e)
    {
        if (e.StylusDevice?.TabletDevice?.Type != TabletDeviceType.Touch)
            return;
        if (IsPptTouchNavigationDisabled)
            return;         // 非鼠标模式交给 InkCanvas 收墨，不吞触摸提升的 Stylus 事件
        if (IsPptOverlayControlSource(e.OriginalSource as DependencyObject))
            return;
        if (!IsPptTouchNavigationArea(e.GetPosition(PptSlideHost)))
            return;
        e.Handled = true;   // 在 Preview 阶段吞掉，InkCanvas 不会收墨/捕获，后续 Move/Up 继续按手势处理
        if (_pptStylusGestureActive || _pptTouchGestureActive)
            return;         // 已由 Touch 事件启动同一触点手势，这里只负责阻断 InkCanvas
        _pptStylusGestureActive = true;
        _pptTouchGestureActive = true;
        _pptTouchGestureCancelled = false;
        _pptTouchPrimaryId = e.StylusDevice.Id;
        _pptTouchStart = e.GetPosition(PptWorkspace);
        _pptTouchLast = _pptTouchStart;
        _pptTouchStartMs = Environment.TickCount64;
        SuppressPptInkForTouchGesture();
    }

    private void PptWorkspace_PreviewStylusMove(object? sender, StylusEventArgs e)
    {
        if (e.StylusDevice?.TabletDevice?.Type != TabletDeviceType.Touch)
            return;
        if (IsPptTouchNavigationDisabled)
            return;
        if (!_pptStylusGestureActive && !_pptTouchGestureActive)
            return;
        e.Handled = true;   // 手势期间屏蔽 InkCanvas 的笔迹渲染
        if (!_pptTouchGestureCancelled && e.StylusDevice.Id == _pptTouchPrimaryId)
        {
            _pptTouchLast = e.GetPosition(PptWorkspace);
        }
    }

    private void PptWorkspace_PreviewStylusUp(object? sender, StylusEventArgs e)
    {
        if (e.StylusDevice?.TabletDevice?.Type != TabletDeviceType.Touch)
            return;
        if (IsPptTouchNavigationDisabled)
            return;
        if (!_pptStylusGestureActive)
        {
            if (_pptTouchGestureActive)
                e.Handled = true;   // Touch 启动的手势由 TouchUp 收尾
            return;
        }
        e.Handled = true;
        bool primary = e.StylusDevice.Id == _pptTouchPrimaryId;
        var end = e.GetPosition(PptWorkspace);
        long elapsed = Environment.TickCount64 - _pptTouchStartMs;
        _pptStylusGestureActive = false;
        _pptTouchGestureActive = false;
        _pptTouchGestureCancelled = false;
        _pptTouchPrimaryId = -1;
        RestorePptInkAfterTouchGesture();
        if (primary)
            ApplyPptNavigationGesture(end, elapsed);
    }

    /// <summary>按手势位移/时长判定：左滑下一页、右滑上一页、轻点前进；由 Touch 与 Stylus 两条输入路径共用。</summary>
    private void ApplyPptNavigationGesture(Point end, long elapsed)
    {
        if (IsPptTouchNavigationDisabled)
            return;
        if (!_viewModel.IsPptWorkspaceVisible || _viewModel.PptSlides.Count == 0 || _pptSlideIndex < 0)
            return;
        double dx = end.X - _pptTouchStart.X;
        double dy = end.Y - _pptTouchStart.Y;
        // 左右滑动：左滑下一页（先播放完本页点击动画），右滑上一页。
        const double swipeThreshold = 56;
        if (Math.Abs(dx) >= swipeThreshold && Math.Abs(dx) >= Math.Abs(dy) * 1.25)
        {
            if (dx < 0)
                AdvancePptForward();
            else
                StepPptSlide(-1);
            return;
        }
        // 单指轻点：翻到下一页/下一动画；移动过大或长按不触发。
        if (Math.Abs(dx) <= 22 && Math.Abs(dy) <= 22 && elapsed <= 700)
            AdvancePptForward();
    }

    /// <summary>PPT 工作区键盘翻页：方向键/PageUp/PageDown/空格/Home/End；先播放点击动画，动画播完再翻页。</summary>
    internal bool HandlePptNavigationKey(Key key)
    {
        if (!_viewModel.IsPptWorkspaceVisible || _viewModel.PptSlides.Count == 0)
            return false;
        switch (key)
        {
            case Key.Left:
            case Key.Up:
            case Key.PageUp:
            case Key.Back:
                StepPptSlide(-1);
                return true;
            case Key.Right:
            case Key.Down:
            case Key.PageDown:
            case Key.Space:
            case Key.Enter:
                AdvancePptForward();
                return true;
            case Key.Home:
                SelectPptSlide(0);
                return true;
            case Key.End:
                SelectPptSlide(_viewModel.PptSlides.Count - 1);
                return true;
        }
        return false;
    }

    private void AdvancePptForward()
    {
        if (!_viewModel.IsPptWorkspaceVisible || _viewModel.PptSlides.Count == 0 || _pptSlideIndex < 0)
            return;
        if (_pptScene != null && HasPendingPptAnimation())
        {
            if (_pptStepPlaying)
                CompletePptStepImmediately();
            if (TryStartNextPptStep(userTriggered: true))
                return;
        }
        StepPptSlide(1);
    }

    private void SelectPptSlide(int index)
    {
        if (index < 0 || index >= _viewModel.PptSlides.Count)
            return;
        ResetPptSlidePlayback();
        ClearPdfSelection();
        _pptSlideIndex = index;
        var page = _viewModel.PptSlides[index];
        _viewModel.CurrentPptSlide = page;
        PptInkCanvas.DataContext = page;
        _viewModel.InkTool.ClearHistory();
        PptSlideHost.Visibility = Visibility.Visible;
        PptEmptyHint.Visibility = Visibility.Collapsed;
        PptLoadingPanel.Visibility = Visibility.Collapsed;
        SetupPptSlidePlayback(page);
        UpdatePptNavigationUi();
        // 布局完成后按实际显示区域同步笔宽/橡皮/时间笔锋，并强制校准画布编辑模式与命中状态。
        SyncPageEditingModes();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdatePptAnnotationScale();
            PptAnnotationHost.UpdateLayout();
            UpdatePptAnnotationScale();
            SyncPageEditingModes();
        }), DispatcherPriority.Loaded);
    }

    // ══════════════════ 动画播放 ══════════════════

    private void SetupPptSlidePlayback(PageModel page)
    {
        var scene = page.PptScene;
        if (scene == null)
        {
            UpdatePptMediaUi();
            return;
        }
        _pptScene = scene;
        var entranceIds = new HashSet<int>();
        foreach (var step in scene.Steps)
        {
            foreach (var effect in step.Effects)
            {
                if (effect.IsEntrance)
                    entranceIds.Add(effect.ShapeId);
            }
        }

        foreach (var layer in scene.Layers)
        {
            var image = new Image
            {
                Source = layer.Image,
                Width = layer.Bounds.Width,
                Height = layer.Bounds.Height,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            Canvas.SetLeft(image, layer.Bounds.X);
            Canvas.SetTop(image, layer.Bounds.Y);
            var visual = new PptLayerVisual
            {
                Layer = layer,
                Element = image,
                HasEntrance = entranceIds.Contains(layer.ShapeId)
            };
            if (visual.HasEntrance)
            {
                visual.State = new PptLayerState
                {
                    Visible = false,
                    Opacity = 0,
                    ClipProgress = 0,
                    ClipDirection = "left"
                };
            }
            _pptLayerVisuals.Add(visual);
            PptAnimationLayer.Children.Add(image);
            ApplyPptLayerVisual(visual);
        }

        foreach (var media in scene.MediaLayers)
            CreatePptMediaVisual(media, page);

        _pptStepIndex = -1;
        _pptStepElapsedMs = 0;
        _pptStepPlaying = false;
        UpdatePptMediaUi();
        UpdatePptNavigationUi();
        TryStartNextPptStep(userTriggered: false);
    }

    private bool HasPendingPptAnimation()
    {
        if (_pptScene == null)
            return false;
        if (_pptStepPlaying)
            return true;
        return _pptStepIndex < _pptScene.Steps.Count - 1;
    }

    private bool TryStartNextPptStep(bool userTriggered)
    {
        if (_pptScene == null)
            return false;
        int next = _pptStepIndex + 1;
        while (next < _pptScene.Steps.Count)
        {
            var step = _pptScene.Steps[next];
            if (step.TriggerOnClick && !userTriggered)
                return false;
            StartPptStep(next, step);
            return true;
        }
        return false;
    }

    private void StartPptStep(int index, PptxAnimationStep step)
    {
        _pptStepIndex = index;
        _pptStepElapsedMs = 0;
        _pptStepPlaying = true;
        _pptStepBefore.Clear();
        foreach (var visual in _pptLayerVisuals)
            _pptStepBefore[visual.Layer.ShapeId] = visual.State.Clone();
        _pptAnimWatch.Restart();
        UpdatePptStepVisuals(step, 0);
        _pptAnimTimer.Start();
        UpdatePptNavigationUi();
    }

    private void PptAnimTimer_Tick(object? sender, EventArgs e)
    {
        if (!_pptStepPlaying || _pptScene == null || _pptStepIndex < 0 || _pptStepIndex >= _pptScene.Steps.Count)
        {
            _pptAnimTimer.Stop();
            return;
        }
        double dt = _pptAnimWatch.Elapsed.TotalMilliseconds;
        _pptAnimWatch.Restart();
        if (double.IsNaN(dt) || double.IsInfinity(dt) || dt < 0)
            dt = 0;
        // 窗口卡顿/后台切换时限制单帧步进，避免动画瞬间跳完
        dt = Math.Min(dt, 60);
        _pptStepElapsedMs += dt;
        var step = _pptScene.Steps[_pptStepIndex];
        UpdatePptStepVisuals(step, _pptStepElapsedMs);
        if (_pptStepElapsedMs >= step.DurationMs)
        {
            CompletePptStep(step);
            if (!TryStartNextPptStep(userTriggered: false))
                UpdatePptNavigationUi();
        }
    }

    private void UpdatePptStepVisuals(PptxAnimationStep step, double elapsedMs)
    {
        var states = ComputePptStepStates(step, elapsedMs);
        foreach (var visual in _pptLayerVisuals)
        {
            if (states.TryGetValue(visual.Layer.ShapeId, out var state))
            {
                visual.State = state;
                ApplyPptLayerVisual(visual);
            }
        }
    }

    private Dictionary<int, PptLayerState> ComputePptStepStates(PptxAnimationStep step, double elapsedMs)
    {
        var states = new Dictionary<int, PptLayerState>();
        foreach (var visual in _pptLayerVisuals)
        {
            if (_pptStepBefore.TryGetValue(visual.Layer.ShapeId, out var before))
                states[visual.Layer.ShapeId] = before.Clone();
            else
                states[visual.Layer.ShapeId] = visual.State.Clone();
        }
        int slideW = Math.Max(1, _viewModel.CurrentPptSlide?.ContentWidth ?? 1);
        int slideH = Math.Max(1, _viewModel.CurrentPptSlide?.ContentHeight ?? 1);
        foreach (var effect in step.Effects)
        {
            if (!states.TryGetValue(effect.ShapeId, out var state))
                continue;
            var before = _pptStepBefore.TryGetValue(effect.ShapeId, out var snap) ? snap : state;
            double local = elapsedMs - Math.Max(0, effect.DelayMs);
            if (local < 0)
                continue;
            double progress = effect.DurationMs <= 0 ? 1 : Math.Clamp(local / effect.DurationMs, 0, 1);
            double repeat = effect.RepeatCount > 1 ? Math.Min(20, effect.RepeatCount) : 1;
            if (repeat > 1)
                progress = (progress * repeat) % 1.0;
            var visual = _pptLayerVisuals.FirstOrDefault(v => v.Layer.ShapeId == effect.ShapeId);
            if (visual == null)
                continue;
            ApplyPptEffect(visual, state, before, effect, progress, slideW, slideH);
        }
        return states;
    }

    private void CompletePptStepImmediately()
    {
        if (!_pptStepPlaying || _pptScene == null || _pptStepIndex < 0 || _pptStepIndex >= _pptScene.Steps.Count)
            return;
        var step = _pptScene.Steps[_pptStepIndex];
        CompletePptStep(step);
    }

    private void CompletePptStep(PptxAnimationStep step)
    {
        var states = ComputePptStepStates(step, step.DurationMs);
        foreach (var visual in _pptLayerVisuals)
        {
            if (states.TryGetValue(visual.Layer.ShapeId, out var state))
            {
                visual.State = state;
                ApplyPptLayerVisual(visual);
            }
        }
        _pptStepPlaying = false;
        _pptAnimTimer.Stop();
        _pptAnimWatch.Reset();
        _pptStepElapsedMs = step.DurationMs;
        UpdatePptNavigationUi();
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static double Clamp01(double v) => Math.Clamp(double.IsNaN(v) ? 0 : v, 0, 1);

    private static void ApplyPptEffect(PptLayerVisual visual, PptLayerState state, PptLayerState before,
        PptxAnimationEffect effect, double progress, double slideW, double slideH)
    {
        double p = Clamp01(progress);
        if (effect.AutoReverse)
            p = p < 0.5 ? p * 2 : (1 - p) * 2;
        switch (effect.Kind)
        {
            case PptxAnimationKind.Appear:
                state.Visible = true;
                state.Opacity = 1;
                state.ClipProgress = 1;
                break;
            case PptxAnimationKind.Disappear:
                state.Visible = false;
                break;
            case PptxAnimationKind.Fade:
            {
                double from = Clamp01(effect.OpacityFrom);
                double to = Clamp01(effect.OpacityTo);
                if (Math.Abs(from - 1) < 0.001 && Math.Abs(to - 1) < 0.001)
                {
                    from = effect.IsExit ? 1 : 0;
                    to = effect.IsExit ? 0 : 1;
                }
                state.Opacity = Clamp01(Lerp(from, to, p));
                state.Visible = !(effect.IsExit && p >= 0.999);
                state.ClipProgress = 1;
                break;
            }
            case PptxAnimationKind.Wipe:
                state.Visible = !(effect.IsExit && p >= 0.999);
                state.Opacity = 1;
                state.ClipDirection = string.IsNullOrEmpty(effect.Direction) ? "left" : effect.Direction;
                state.ClipProgress = Clamp01(effect.IsExit ? 1 - p : p);
                break;
            case PptxAnimationKind.Fly:
            {
                state.Visible = !(effect.IsExit && p >= 0.999);
                state.Opacity = 1;
                state.ClipProgress = 1;
                double startX, startY, endX, endY;
                if (effect.HasAbsolutePosition)
                {
                    double baseX = visual.Layer.CenterX / Math.Max(1, slideW);
                    double baseY = visual.Layer.CenterY / Math.Max(1, slideH);
                    startX = (effect.StartAbsX - baseX) * slideW;
                    startY = (effect.StartAbsY - baseY) * slideH;
                    endX = (effect.EndAbsX - baseX) * slideW;
                    endY = (effect.EndAbsY - baseY) * slideH;
                }
                else
                {
                    startX = effect.OffsetX * slideW;
                    startY = effect.OffsetY * slideH;
                    endX = 0;
                    endY = 0;
                }
                if (effect.IsExit)
                {
                    state.OffsetX = before.OffsetX + Lerp(0, startX, p);
                    state.OffsetY = before.OffsetY + Lerp(0, startY, p);
                }
                else
                {
                    state.OffsetX = before.OffsetX + Lerp(startX, endX, p);
                    state.OffsetY = before.OffsetY + Lerp(startY, endY, p);
                }
                break;
            }
            case PptxAnimationKind.Zoom:
            {
                state.Visible = !(effect.IsExit && p >= 0.999);
                state.Opacity = 1;
                double from = effect.IsExit ? 1 : Math.Clamp(effect.ScaleFrom <= 0 ? 0.2 : effect.ScaleFrom, 0.01, 10);
                double to = effect.IsExit ? Math.Clamp(effect.ScaleTo <= 0 ? 0.1 : effect.ScaleTo, 0.01, 10) : 1;
                if (!effect.IsExit && Math.Abs(from - 1) < 0.001)
                    from = 0.2;
                if (effect.IsExit && Math.Abs(to - 1) < 0.001)
                    to = 0.1;
                double s = Lerp(from, to, p);
                state.ScaleX = before.ScaleX * s;
                state.ScaleY = before.ScaleY * s;
                break;
            }
            case PptxAnimationKind.Spin:
                state.Visible = true;
                state.Opacity = 1;
                state.Rotation = before.Rotation + Lerp(effect.RotationFrom, effect.RotationTo, p);
                break;
            case PptxAnimationKind.Scale:
            case PptxAnimationKind.Pulse:
            {
                state.Visible = true;
                state.Opacity = 1;
                double from = effect.Kind == PptxAnimationKind.Pulse ? 1 : Math.Clamp(effect.ScaleFrom <= 0 ? 1 : effect.ScaleFrom, 0.01, 10);
                double to = Math.Clamp(effect.ScaleTo <= 0 ? 1 : effect.ScaleTo, 0.01, 10);
                if (effect.IsExit)
                    from = 1;
                double s = Lerp(from, to, p);
                state.ScaleX = before.ScaleX * s;
                state.ScaleY = before.ScaleY * s;
                break;
            }
            case PptxAnimationKind.Transparency:
                state.Visible = true;
                state.Opacity = Clamp01(Lerp(Clamp01(effect.OpacityFrom), Clamp01(effect.OpacityTo), p));
                break;
            case PptxAnimationKind.MotionPath:
            {
                state.Visible = true;
                state.Opacity = 1;
                if (effect.PathPoints.Count > 0)
                {
                    var pt = SamplePptPath(effect.PathPoints, p);
                    state.OffsetX = before.OffsetX + pt.X * slideW;
                    state.OffsetY = before.OffsetY + pt.Y * slideH;
                }
                break;
            }
        }
    }

    private static Point SamplePptPath(IReadOnlyList<Point> points, double t)
    {
        if (points.Count == 0)
            return new Point(0, 0);
        if (points.Count == 1)
            return points[0];
        t = Clamp01(t);
        double total = 0;
        var lengths = new double[points.Count - 1];
        for (int i = 1; i < points.Count; i++)
        {
            double dx = points[i].X - points[i - 1].X;
            double dy = points[i].Y - points[i - 1].Y;
            lengths[i - 1] = Math.Sqrt(dx * dx + dy * dy);
            total += lengths[i - 1];
        }
        if (total <= 1e-9)
            return points[^1];
        double target = total * t;
        double acc = 0;
        for (int i = 0; i < lengths.Length; i++)
        {
            if (acc + lengths[i] >= target || i == lengths.Length - 1)
            {
                double local = lengths[i] <= 1e-9 ? 0 : (target - acc) / lengths[i];
                local = Clamp01(local);
                return new Point(
                    Lerp(points[i].X, points[i + 1].X, local),
                    Lerp(points[i].Y, points[i + 1].Y, local));
            }
            acc += lengths[i];
        }
        return points[^1];
    }

    private static void ApplyPptLayerVisual(PptLayerVisual visual)
    {
        var state = visual.State;
        var element = visual.Element;
        var layer = visual.Layer;
        bool visible = state.Visible && state.Opacity > 0.002 && state.ClipProgress > 0.002;
        element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
            return;
        element.Opacity = Clamp01(state.Opacity);
        double cx = layer.CenterX - layer.Bounds.X;
        double cy = layer.CenterY - layer.Bounds.Y;
        var matrix = Matrix.Identity;
        matrix.Translate(-cx, -cy);
        matrix.Scale(state.ScaleX, state.ScaleY);
        matrix.Rotate(state.Rotation);
        matrix.Translate(cx, cy);
        matrix.Translate(state.OffsetX, state.OffsetY);
        element.RenderTransform = new MatrixTransform(matrix);
        if (state.ClipProgress < 0.998)
        {
            double w = layer.Bounds.Width;
            double h = layer.Bounds.Height;
            double cp = Clamp01(state.ClipProgress);
            Rect clip = state.ClipDirection switch
            {
                "right" => new Rect(w * (1 - cp), 0, w * cp, h),
                "top" => new Rect(0, 0, w, h * cp),
                "bottom" => new Rect(0, h * (1 - cp), w, h * cp),
                _ => new Rect(0, 0, w * cp, h)
            };
            var geometry = new RectangleGeometry(clip);
            geometry.Freeze();
            element.Clip = geometry;
        }
        else
        {
            element.Clip = null;
        }
    }

    // ══════════════════ 视频播放 ══════════════════

    private void CreatePptMediaVisual(PptxMediaLayer media, PageModel page)
    {
        var bounds = media.Bounds;
        var container = new Grid
        {
            Width = Math.Max(1, bounds.Width),
            Height = Math.Max(1, bounds.Height),
            Background = Brushes.Black,
            ClipToBounds = true,
            IsHitTestVisible = false
        };
        var poster = new Image
        {
            Source = media.Poster,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(poster, BitmapScalingMode.HighQuality);
        if (media.Poster == null)
            poster.Visibility = Visibility.Collapsed;
        var surface = new VideoSurface
        {
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        container.Children.Add(poster);
        container.Children.Add(surface);
        Canvas.SetLeft(container, bounds.X);
        Canvas.SetTop(container, bounds.Y);
        PptAnimationLayer.Children.Add(container);

        var player = new MediaPlayer { ScrubbingEnabled = true, Volume = 0.8 };
        var visual = new PptMediaVisual
        {
            Layer = media,
            Player = player,
            Surface = surface,
            Poster = poster,
            Container = container,
            StartRequested = media.AutoPlay
        };
        surface.Player = player;
        _pptMediaVisuals.Add(visual);

        if (!visual.HasPlayableMedia)
            return;

        player.MediaOpened += (_, _) => PptMedia_Opened(visual);
        player.MediaEnded += (_, _) => PptMedia_Ended(visual);
        player.MediaFailed += (_, args) => PptMedia_Failed(visual, args);
        try
        {
            player.Open(new Uri(media.MediaPath!, UriKind.Absolute));
        }
        catch (Exception ex)
        {
            PptMedia_Failed(visual, null, ex);
        }
    }

    private void PptMedia_Opened(PptMediaVisual visual)
    {
        if (visual.Closed || !_pptMediaVisuals.Contains(visual))
            return;
        visual.Opened = true;
        if (visual.StartRequested)
        {
            visual.StartRequested = false;
            PlayPptMediaVisual(visual);
        }
        UpdatePptMediaUi();
    }

    private void PptMedia_Ended(PptMediaVisual visual)
    {
        if (visual.Closed || !_pptMediaVisuals.Contains(visual))
            return;
        visual.Playing = false;
        visual.Ended = true;
        if (visual.Layer.Loop)
        {
            try { visual.Player.Position = TimeSpan.Zero; } catch { }
            PlayPptMediaVisual(visual);
        }
        else
        {
            UpdatePptMediaUi();
        }
    }

    private void PptMedia_Failed(PptMediaVisual visual, ExceptionEventArgs? args, Exception? directError = null)
    {
        if (visual.Closed || !_pptMediaVisuals.Contains(visual))
            return;
        visual.Playing = false;
        visual.OpenFailed = true;
        visual.Surface.Visibility = Visibility.Collapsed;
        if (visual.Poster.Source != null)
            visual.Poster.Visibility = Visibility.Visible;
        UpdatePptMediaUi();
        if (!_pptMediaErrorShown)
        {
            _pptMediaErrorShown = true;
            string message = directError?.Message ?? args?.ErrorException?.Message ?? "未知错误";
            ShowFloatingTip("PPT 内视频播放失败：" + message,
                iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Warning);
        }
    }

    private void PlayPptMediaVisual(PptMediaVisual visual)
    {
        if (visual.Closed || !visual.HasPlayableMedia || visual.OpenFailed)
            return;
        if (!visual.Opened)
        {
            visual.StartRequested = true;
            return;
        }
        try
        {
            if (visual.Ended)
            {
                visual.Player.Position = TimeSpan.Zero;
                visual.Ended = false;
            }
            visual.Surface.Visibility = Visibility.Visible;
            visual.Poster.Visibility = Visibility.Collapsed;
            visual.Player.Play();
            visual.Playing = true;
        }
        catch (Exception ex)
        {
            App.Log("Ppt.Media.Play", ex);
            visual.Playing = false;
        }
        UpdatePptMediaUi();
    }

    private void PausePptMediaVisual(PptMediaVisual visual)
    {
        if (visual.Closed || !visual.Opened)
            return;
        try { visual.Player.Pause(); } catch { }
        visual.Playing = false;
    }

    private void PptMedia_Click(object sender, RoutedEventArgs e)
    {
        if (_pptMediaVisuals.Count == 0)
            return;
        bool anyPlaying = _pptMediaVisuals.Any(v => v.Playing);
        if (anyPlaying)
        {
            foreach (var visual in _pptMediaVisuals)
                PausePptMediaVisual(visual);
        }
        else
        {
            foreach (var visual in _pptMediaVisuals)
                PlayPptMediaVisual(visual);
        }
        UpdatePptMediaUi();
    }

    private void UpdatePptMediaUi()
    {
        if (!_pptFeatureInitialized)
            return;
        bool hasPlayable = _pptMediaVisuals.Any(v => v.HasPlayableMedia && !v.OpenFailed);
        bool anyPlaying = _pptMediaVisuals.Any(v => v.Playing);
        PptMediaButton.Visibility = hasPlayable ? Visibility.Visible : Visibility.Collapsed;
        if (hasPlayable)
        {
            PptMediaIcon.Icon = anyPlaying
                ? FluentIcons.Common.Icon.Pause
                : FluentIcons.Common.Icon.Play;
            PptMediaButton.ToolTip = anyPlaying ? "暂停视频" : "播放视频";
        }
        else
        {
            PptMediaButton.ToolTip = "播放/暂停视频";
        }
    }

    private void ResetPptSlidePlayback()
    {
        ResetPptTouchGesture();
        _pptAnimTimer.Stop();
        _pptAnimWatch.Reset();
        _pptStepPlaying = false;
        _pptStepIndex = -1;
        _pptStepElapsedMs = 0;
        _pptStepBefore.Clear();
        _pptScene = null;
        foreach (var media in _pptMediaVisuals)
        {
            media.Closed = true;
            media.Playing = false;
            try
            {
                media.Player.Stop();
                media.Player.Close();
            }
            catch { }
        }
        _pptMediaVisuals.Clear();
        _pptLayerVisuals.Clear();
        PptAnimationLayer.Children.Clear();
        UpdatePptMediaUi();
    }

    private void UpdatePptNavigationUi()
    {
        if (!_pptFeatureInitialized)
            return;
        int count = _viewModel.PptSlides.Count;
        bool hasCurrent = _pptSlideIndex >= 0 && _pptSlideIndex < count;
        bool pendingAnim = _pptScene != null
                           && (_pptStepPlaying || _pptStepIndex < _pptScene.Steps.Count - 1);
        PptPageCounterText.Text = hasCurrent ? $"{_pptSlideIndex + 1}/{count}" : "0/0";
        PptPrevButton.IsEnabled = hasCurrent && _pptSlideIndex > 0;
        PptNextButton.IsEnabled = hasCurrent && (_pptSlideIndex < count - 1 || pendingAnim);
        PptNextButton.ToolTip = pendingAnim ? "下一步动画" : "下一页";
        if (PptBottomPageText != null)
            PptBottomPageText.Text = hasCurrent ? $"{_pptSlideIndex + 1}/{count}" : "0/0";
        if (PptBottomPrevButton != null)
            PptBottomPrevButton.IsEnabled = hasCurrent && _pptSlideIndex > 0;
        if (PptBottomNextButton != null)
        {
            PptBottomNextButton.IsEnabled = hasCurrent && (_pptSlideIndex < count - 1 || pendingAnim);
            PptBottomNextButton.ToolTip = pendingAnim ? "下一步动画" : "下一页";
        }
        if (PptBottomNavBar != null)
            PptBottomNavBar.Visibility = hasCurrent ? Visibility.Visible : Visibility.Collapsed;
        if (PptFullscreenButton != null)
            PptFullscreenButton.IsEnabled = hasCurrent;
        if (_pptPreviewOpen)
            RefreshPptPreview();
    }

    /// <summary>按宿主实际大小计算并应用批注层 LayoutTransform 缩放；同时同步笔宽、橡皮、时间笔锋与墨迹纠正。</summary>
    private void UpdatePptAnnotationScale()
    {
        if (!_pptFeatureInitialized)
            return;
        double scale = 1.0;
        if (_viewModel.IsPptWorkspaceVisible && _viewModel.CurrentPptSlide is { } page
            && page.ContentWidth > 0 && page.ContentHeight > 0)
        {
            double hostW = PptAnnotationHost.ActualWidth;
            double hostH = PptAnnotationHost.ActualHeight;
            if (hostW <= 0 || hostH <= 0)
                return;
            scale = Math.Min(hostW / page.ContentWidth, hostH / page.ContentHeight);
            if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0.001)
                scale = 1.0;
            scale = Math.Clamp(scale, 0.02, 8.0);
            if (Math.Abs(PptAnnotationScaleTransform.ScaleX - scale) > 1e-6
                || Math.Abs(PptAnnotationScaleTransform.ScaleY - scale) > 1e-6)
            {
                PptAnnotationScaleTransform.ScaleX = scale;
                PptAnnotationScaleTransform.ScaleY = scale;
            }
        }
        if (Math.Abs(_viewModel.PptAnnotationScale - scale) > 1e-4)
            _viewModel.PptAnnotationScale = scale;
        SyncInkDisplayScale();
    }

    /// <summary>关闭 PPT 放映工作区：取消在途渲染、释放幻灯片位图、播放器与批注画布跟踪。</summary>
    private void ClosePptWorkspace()
    {
        if (!_pptFeatureInitialized)
            return;
        bool hadWorkspace = _viewModel.IsPptWorkspaceVisible || _pptPath != null || _viewModel.PptSlides.Count > 0;
        _pptClosing = true;
        try
        {
            ExitPptPresentationMode();
            HidePptPreview();
            InkBar.ApplyPptMode(false, false);
            try { _pptLoadCts?.Cancel(); } catch { }
            _pptLoadCts?.Dispose();
            _pptLoadCts = null;
            _pptPath = null;
            _pptSlideIndex = -1;
            ResetPptSlidePlayback();
            string? mediaDir = _pptMediaTempDirectory;
            _pptMediaTempDirectory = null;
            PptxSlideshowRenderer.CleanupTempMediaDirectory(mediaDir);
            try { PptInkCanvas.CommitPendingForSave(); } catch { }
            foreach (var slide in _viewModel.PptSlides)
                UntrackStrokeCollection(slide.Strokes);
            PptInkCanvas.DataContext = null;
            if (hadWorkspace)
                ClearPdfSelection();
            PptTitleText.Text = string.Empty;
            PptLoadingPanel.Visibility = Visibility.Collapsed;
            PptSlideHost.Visibility = Visibility.Collapsed;
            PptEmptyHintText.Text = "选择 PPTX 文件开始放映";
            PptEmptyHint.Visibility = Visibility.Visible;
            _viewModel.ExitPptWorkspace();
            UpdatePptNavigationUi();
            UpdatePptMediaUi();
        }
        finally
        {
            _pptClosing = false;
        }
    }
}