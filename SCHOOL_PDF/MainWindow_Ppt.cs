using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SchoolPdf.Models;
using SchoolPdf.Services;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

/// <summary>测试功能：PPT 放映工作区。打开 .pptx 后逐页渲染为幻灯片位图，复用底部 PDF 浮动批注栏逐页批注。</summary>
public partial class MainWindow
{
    private bool _pptFeatureInitialized;
    private string? _pptPath;
    private int _pptSlideIndex = -1;
    private CancellationTokenSource? _pptLoadCts;
    private bool _pptClosing;

    private void InitializePptFeature()
    {
        if (_pptFeatureInitialized)
            return;
        _pptFeatureInitialized = true;

        _viewModel.PptWorkspaceCloseRequested += ClosePptWorkspace;
        PptAnnotationHost.SizeChanged += (_, _) => UpdatePptAnnotationScale();
        PptWorkspace.SizeChanged += (_, _) => UpdatePptAnnotationScale();
        UpdatePptNavigationUi();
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
        PptTitleText.Text = Path.GetFileName(path);
        PptLoadingPanel.Visibility = Visibility.Visible;
        PptLoadingText.Text = "正在渲染 PPT…";
        PptSlideHost.Visibility = Visibility.Collapsed;
        PptEmptyHint.Visibility = Visibility.Collapsed;
        _viewModel.EnterPptWorkspace(Path.GetFileName(path));
        UpdatePptNavigationUi();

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
                return;

            for (int i = 0; i < doc.Slides.Count; i++)
            {
                var bmp = doc.Slides[i];
                var page = new PageModel
                {
                    PageIndex = i,
                    IsPptSlide = true,
                    ContentWidth = bmp.PixelWidth,
                    ContentHeight = bmp.PixelHeight,
                    Width = bmp.PixelWidth,
                    Height = bmp.PixelHeight,
                    Image = bmp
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
        => StepPptSlide(1);

    private void StepPptSlide(int delta)
    {
        if (_viewModel.PptSlides.Count == 0 || _pptSlideIndex < 0)
            return;
        int next = Math.Clamp(_pptSlideIndex + delta, 0, _viewModel.PptSlides.Count - 1);
        if (next != _pptSlideIndex)
            SelectPptSlide(next);
    }

    /// <summary>PPT 工作区键盘翻页：方向键/PageUp/PageDown/空格/Home/End。</summary>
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
                StepPptSlide(1);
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

    private void SelectPptSlide(int index)
    {
        if (index < 0 || index >= _viewModel.PptSlides.Count)
            return;
        ClearPdfSelection();
        _pptSlideIndex = index;
        var page = _viewModel.PptSlides[index];
        _viewModel.CurrentPptSlide = page;
        PptInkCanvas.DataContext = page;
        _viewModel.InkTool.ClearHistory();
        PptSlideHost.Visibility = Visibility.Visible;
        PptEmptyHint.Visibility = Visibility.Collapsed;
        PptLoadingPanel.Visibility = Visibility.Collapsed;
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

    private void UpdatePptNavigationUi()
    {
        if (!_pptFeatureInitialized)
            return;
        int count = _viewModel.PptSlides.Count;
        bool hasCurrent = _pptSlideIndex >= 0 && _pptSlideIndex < count;
        PptPageCounterText.Text = hasCurrent ? $"{_pptSlideIndex + 1}/{count}" : "0/0";
        PptPrevButton.IsEnabled = hasCurrent && _pptSlideIndex > 0;
        PptNextButton.IsEnabled = hasCurrent && _pptSlideIndex < count - 1;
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

    /// <summary>关闭 PPT 放映工作区：取消在途渲染、释放幻灯片位图与批注画布跟踪。</summary>
    private void ClosePptWorkspace()
    {
        if (!_pptFeatureInitialized)
            return;
        bool hadWorkspace = _viewModel.IsPptWorkspaceVisible || _pptPath != null || _viewModel.PptSlides.Count > 0;
        _pptClosing = true;
        try
        {
            try { _pptLoadCts?.Cancel(); } catch { }
            _pptLoadCts?.Dispose();
            _pptLoadCts = null;
            _pptPath = null;
            _pptSlideIndex = -1;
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
        }
        finally
        {
            _pptClosing = false;
        }
    }
}