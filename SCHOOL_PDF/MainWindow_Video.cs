using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SchoolPdf.Models;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

/// <summary>测试功能：视频播放、当前画面截图与批注（复用底部 PDF 浮动批注栏及页面墨迹管线）。</summary>
public partial class MainWindow
{
    private readonly MediaPlayer _videoPlayer = new() { ScrubbingEnabled = true, Volume = 0.8 };
    private readonly DispatcherTimer _videoTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private bool _videoFeatureInitialized;
    private string? _videoPath;
    private bool _videoIsPlaying;
    private bool _videoPendingPlay;
    private bool _videoUpdatingSeek;
    private bool _videoIsAnnotating;
    private bool _videoClosing;
    private int _videoScreenshotIndex = -1;

    /// <summary>构造期初始化视频播放器事件、播放/音量控件与截图批注视图尺寸监听。</summary>
    private void InitializeVideoFeature()
    {
        if (_videoFeatureInitialized)
            return;
        _videoFeatureInitialized = true;

        _videoPlayer.MediaOpened += VideoPlayer_MediaOpened;
        _videoPlayer.MediaEnded += VideoPlayer_MediaEnded;
        _videoPlayer.MediaFailed += VideoPlayer_MediaFailed;
        VideoSurface.Player = _videoPlayer;

        _videoTimer.Tick += VideoTimer_Tick;
        _videoVolumeSliderReady = true;
        _videoPlayer.Volume = Math.Clamp(VideoVolumeSlider.Value / 100.0, 0, 1);

        _viewModel.VideoWorkspaceCloseRequested += CloseVideoWorkspace;

        VideoAnnotationViewbox.SizeChanged += (_, _) => UpdateVideoAnnotationScale();
        VideoAnnotationHost.SizeChanged += (_, _) => UpdateVideoAnnotationScale();
        VideoWorkspace.SizeChanged += (_, _) => UpdateVideoAnnotationScale();

        UpdateVideoPlayUi();
        UpdateVideoScreenshotUi();
    }

    private bool _videoVolumeSliderReady;

    private void OpenVideo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开视频",
            Filter = "视频文件 (*.mp4;*.wmv;*.avi;*.mkv;*.mov;*.webm;*.m4v)|*.mp4;*.wmv;*.avi;*.mkv;*.mov;*.webm;*.m4v|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        // 视频与 PDF 工作区互斥：若当前有 PDF，先走正常关闭流程（保存/释放），再打开视频。
        if (_viewModel.HasPdf)
            _viewModel.GoHomeCommand.Execute(null);
        else if (_viewModel.IsVideoWorkspaceVisible)
            CloseVideoWorkspace();

        OpenVideoFile(dialog.FileName);
    }

    private void OpenVideoFile(string path)
    {
        if (!File.Exists(path))
        {
            ShowFloatingTip("视频文件不存在：" + path, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
            return;
        }

        CloseVideoWorkspace();
        _videoPath = path;
        _videoPendingPlay = true;
        _videoIsPlaying = false;
        VideoTitleText.Text = Path.GetFileName(path);
        VideoEmptyHint.Text = "正在打开视频…";
        VideoEmptyHint.Visibility = Visibility.Visible;
        VideoCurrentTimeText.Text = "00:00";
        VideoDurationText.Text = "00:00";
        _videoUpdatingSeek = true;
        VideoSeekSlider.Maximum = 1;
        VideoSeekSlider.Value = 0;
        _videoUpdatingSeek = false;

        _viewModel.EnterVideoWorkspace(Path.GetFileName(path));
        SetVideoAnnotationMode(false);
        VideoSurface.Refresh();
        UpdateVideoPlayUi();
        UpdateVideoScreenshotUi();

        // 保留底部浮动批注栏：未选择工具时默认画笔，方便截图后直接写。
        if (_viewModel.InkTool.ActiveTool == InkToolMode.None)
            InkBar.SetToolExternal(InkToolMode.Pen);
        InkBar.RestoreMenuControlsFromVm();

        _videoTimer.Start();
        try
        {
            _videoPlayer.Open(new Uri(path, UriKind.Absolute));
        }
        catch (Exception ex)
        {
            App.Log("Video.Open", ex);
            _videoPendingPlay = false;
            VideoEmptyHint.Text = "无法打开视频：" + ex.Message;
            VideoEmptyHint.Visibility = Visibility.Visible;
            UpdateVideoPlayUi();
            ShowFloatingTip("打开视频失败：" + ex.Message, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
        }
    }

    private void VideoGoHome_Click(object sender, RoutedEventArgs e)
        => CloseVideoWorkspace();

    private void VideoPlayer_MediaOpened(object? sender, EventArgs e)
    {
        if (_videoClosing)
            return;
        VideoEmptyHint.Visibility = Visibility.Collapsed;
        if (_videoPlayer.NaturalDuration.HasTimeSpan)
        {
            double seconds = Math.Max(0.001, _videoPlayer.NaturalDuration.TimeSpan.TotalSeconds);
            _videoUpdatingSeek = true;
            VideoSeekSlider.Maximum = seconds;
            VideoSeekSlider.Value = 0;
            _videoUpdatingSeek = false;
            VideoDurationText.Text = FormatVideoTime(_videoPlayer.NaturalDuration.TimeSpan);
        }
        VideoSurface.Refresh();
        if (_videoPendingPlay)
        {
            _videoPendingPlay = false;
            StartVideoPlayback();
        }
        UpdateVideoPlayUi();
    }

    private void VideoPlayer_MediaEnded(object? sender, EventArgs e)
    {
        if (_videoClosing)
            return;
        _videoIsPlaying = false;
        _videoPendingPlay = false;
        UpdateVideoPlayUi();
        UpdateVideoPositionUi();
    }

    private void VideoPlayer_MediaFailed(object? sender, ExceptionEventArgs e)
    {
        if (_videoClosing)
            return;
        _videoPendingPlay = false;
        _videoIsPlaying = false;
        string message = e.ErrorException?.Message ?? "未知错误";
        VideoEmptyHint.Text = "视频播放失败：" + message;
        VideoEmptyHint.Visibility = Visibility.Visible;
        UpdateVideoPlayUi();
        ShowFloatingTip("视频播放失败：" + message, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
    }

    private void StartVideoPlayback()
    {
        if (_videoPath == null)
            return;
        _videoPlayer.Play();
        _videoIsPlaying = true;
        UpdateVideoPlayUi();
    }

    private void VideoPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_videoPath == null)
            return;
        if (_videoIsAnnotating)
            return;
        if (_videoIsPlaying)
        {
            _videoPlayer.Pause();
            _videoIsPlaying = false;
        }
        else
        {
            // 播放结束后再次点击从头播放
            if (_videoPlayer.NaturalDuration.HasTimeSpan
                && _videoPlayer.Position >= _videoPlayer.NaturalDuration.TimeSpan - TimeSpan.FromMilliseconds(200))
                _videoPlayer.Position = TimeSpan.Zero;
            StartVideoPlayback();
        }
        UpdateVideoPlayUi();
    }

    private void VideoTimer_Tick(object? sender, EventArgs e)
    {
        if (!_viewModel.IsVideoWorkspaceVisible || _videoPath == null)
            return;
        UpdateVideoPositionUi();
    }

    private void UpdateVideoPositionUi()
    {
        if (_videoUpdatingSeek)
            return;
        if (_videoPlayer.NaturalDuration.HasTimeSpan)
        {
            TimeSpan pos = _videoPlayer.Position;
            if (pos < TimeSpan.Zero)
                pos = TimeSpan.Zero;
            _videoUpdatingSeek = true;
            VideoSeekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, VideoSeekSlider.Maximum);
            _videoUpdatingSeek = false;
            VideoCurrentTimeText.Text = FormatVideoTime(pos);
        }
        else
        {
            VideoCurrentTimeText.Text = "00:00";
        }
    }

    private void UpdateVideoPlayUi()
    {
        if (!_videoFeatureInitialized)
            return;
        VideoPlayPauseButton.Content = _videoIsPlaying ? "暂停" : "播放";
        bool hasVideo = _videoPath != null && _videoPlayer.NaturalVideoWidth > 0 && _videoPlayer.NaturalVideoHeight > 0;
        VideoPlayPauseButton.IsEnabled = _videoPath != null && !_videoIsAnnotating;
        VideoCaptureButton.IsEnabled = hasVideo && !_videoIsAnnotating;
    }

    private void VideoSeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_videoFeatureInitialized || _videoUpdatingSeek)
            return;
        if (_videoPath == null || !_videoPlayer.NaturalDuration.HasTimeSpan)
            return;
        double seconds = Math.Clamp(e.NewValue, 0, Math.Max(0.001, _videoPlayer.NaturalDuration.TimeSpan.TotalSeconds));
        _videoPlayer.Position = TimeSpan.FromSeconds(seconds);
        VideoCurrentTimeText.Text = FormatVideoTime(TimeSpan.FromSeconds(seconds));
    }

    private void VideoVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_videoVolumeSliderReady)
            return;
        _videoPlayer.Volume = Math.Clamp(e.NewValue / 100.0, 0, 1);
    }

    private static string FormatVideoTime(TimeSpan t)
    {
        if (t < TimeSpan.Zero)
            t = TimeSpan.Zero;
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    // ══ 截图与批注 ══

    private async void VideoCapture_Click(object sender, RoutedEventArgs e)
    {
        string? capturePath = _videoPath;
        if (capturePath == null || _videoPlayer.NaturalVideoWidth <= 0 || _videoPlayer.NaturalVideoHeight <= 0)
        {
            ShowFloatingTip("请先打开并播放一个视频，再截取当前画面。", iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Warning);
            return;
        }
        if (_videoIsPlaying)
        {
            _videoPlayer.Pause();
            _videoIsPlaying = false;
            UpdateVideoPlayUi();
        }
        // 等待一帧让暂停后的画面稳定，再抓取当前帧。
        await Task.Delay(90);
        if (!_viewModel.IsVideoWorkspaceVisible || !string.Equals(_videoPath, capturePath, StringComparison.Ordinal))
            return;

        BitmapSource? frame = CaptureCurrentVideoFrame();
        if (frame == null)
        {
            ShowFloatingTip("截取视频画面失败。", iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
            return;
        }

        var page = new PageModel
        {
            PageIndex = -1,
            IsVideoScreenshot = true,
            ContentWidth = frame.PixelWidth,
            ContentHeight = frame.PixelHeight,
            Width = frame.PixelWidth,
            Height = frame.PixelHeight,
            Image = frame
        };
        _viewModel.VideoScreenshots.Add(page);
        _videoScreenshotIndex = _viewModel.VideoScreenshots.Count - 1;
        _viewModel.CurrentVideoScreenshot = page;
        _viewModel.InkTool.ClearHistory();
        ClearPdfSelection();
        SetVideoAnnotationMode(true);
        UpdateVideoScreenshotUi();
        _ = Dispatcher.BeginInvoke(new Action(UpdateVideoAnnotationScale), DispatcherPriority.Loaded);
    }

    /// <summary>把 MediaPlayer 当前暂停帧绘制到离屏 DrawingVisual 并栅格化为位图（最大长边 1920，控制内存）。</summary>
    private BitmapSource? CaptureCurrentVideoFrame()
    {
        try
        {
            int vw = _videoPlayer.NaturalVideoWidth;
            int vh = _videoPlayer.NaturalVideoHeight;
            if (vw <= 0 || vh <= 0)
                return null;
            const int maxLongEdge = 1920;
            double scale = Math.Min(1.0, maxLongEdge / (double)Math.Max(vw, vh));
            int w = Math.Max(1, (int)Math.Round(vw * scale));
            int h = Math.Max(1, (int)Math.Round(vh * scale));

            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, w, h));
                dc.DrawVideo(_videoPlayer, new Rect(0, 0, w, h));
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            App.Log("Video.CaptureFrame", ex);
            return null;
        }
    }

    private void SetVideoAnnotationMode(bool annotating)
    {
        _videoIsAnnotating = annotating;
        VideoPlayerHost.Visibility = annotating ? Visibility.Collapsed : Visibility.Visible;
        VideoAnnotationHost.Visibility = annotating ? Visibility.Visible : Visibility.Collapsed;
        VideoPlaybackControls.Visibility = annotating ? Visibility.Collapsed : Visibility.Visible;
        VideoAnnotationControls.Visibility = annotating ? Visibility.Visible : Visibility.Collapsed;
        VideoCaptureButton.Visibility = annotating ? Visibility.Collapsed : Visibility.Visible;
        VideoVolumePanel.Visibility = annotating ? Visibility.Collapsed : Visibility.Visible;
        VideoTitleText.Visibility = annotating ? Visibility.Collapsed : Visibility.Visible;

        if (annotating)
        {
            if (_viewModel.InkTool.ActiveTool == InkToolMode.None)
                InkBar.SetToolExternal(InkToolMode.Pen);
            InkBar.RestoreMenuControlsFromVm();
            Dispatcher.BeginInvoke(new Action(UpdateVideoAnnotationScale), DispatcherPriority.Loaded);
        }
        else
        {
            ClearPdfSelection();
            _viewModel.VideoAnnotationScale = 1.0;
            VideoSurface.Refresh();
        }
        UpdateVideoPlayUi();
        UpdateVideoScreenshotUi();
    }

    private void UpdateVideoAnnotationScale()
    {
        if (!_videoIsAnnotating || _viewModel.CurrentVideoScreenshot is not { } page)
            return;
        double width = page.ContentWidth;
        double height = page.ContentHeight;
        if (width <= 0 || height <= 0)
            return;
        double actualW = VideoAnnotationViewbox.ActualWidth;
        double actualH = VideoAnnotationViewbox.ActualHeight;
        if (actualW <= 0 || actualH <= 0)
        {
            actualW = VideoAnnotationHost.ActualWidth;
            actualH = VideoAnnotationHost.ActualHeight;
        }
        if (actualW <= 0 || actualH <= 0)
            return;
        double scale = Math.Min(actualW / width, actualH / height);
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0.01)
            scale = 1.0;
        scale = Math.Clamp(scale, 0.05, 4.0);
        if (Math.Abs(_viewModel.VideoAnnotationScale - scale) > 1e-4)
            _viewModel.VideoAnnotationScale = scale;
        SyncInkDisplayScale();
    }

    private void VideoBackToPlayer_Click(object sender, RoutedEventArgs e)
        => SetVideoAnnotationMode(false);

    private void VideoPrevScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_videoScreenshotIndex <= 0)
            return;
        SelectVideoScreenshot(_videoScreenshotIndex - 1);
    }

    private void VideoNextScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_videoScreenshotIndex < 0 || _videoScreenshotIndex >= _viewModel.VideoScreenshots.Count - 1)
            return;
        SelectVideoScreenshot(_videoScreenshotIndex + 1);
    }

    private void SelectVideoScreenshot(int index)
    {
        if (index < 0 || index >= _viewModel.VideoScreenshots.Count)
            return;
        ClearPdfSelection();
        _videoScreenshotIndex = index;
        _viewModel.CurrentVideoScreenshot = _viewModel.VideoScreenshots[index];
        _viewModel.InkTool.ClearHistory();
        UpdateVideoScreenshotUi();
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateVideoAnnotationScale();
            UpdateLayout();
            UpdateVideoAnnotationScale();
        }), DispatcherPriority.Loaded);
    }

    private void UpdateVideoScreenshotUi()
    {
        if (!_videoFeatureInitialized)
            return;
        int count = _viewModel.VideoScreenshots.Count;
        bool hasCurrent = _videoScreenshotIndex >= 0 && _videoScreenshotIndex < count && _viewModel.CurrentVideoScreenshot != null;
        VideoScreenshotCounterText.Text = hasCurrent
            ? $"截图 {_videoScreenshotIndex + 1}/{count}"
            : "截图 0/0";
        VideoPrevScreenshotButton.IsEnabled = _videoScreenshotIndex > 0;
        VideoNextScreenshotButton.IsEnabled = hasCurrent && _videoScreenshotIndex < count - 1;
        VideoSaveScreenshotButton.IsEnabled = hasCurrent;
    }

    private void VideoSaveScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.CurrentVideoScreenshot is not { } page)
            return;
        try
        {
            VideoInkCanvas.CommitPendingForSave();
            VideoAnnotationSurface.UpdateLayout();

            int width = Math.Max(1, page.ContentWidth);
            int height = Math.Max(1, page.ContentHeight);
            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(VideoAnnotationSurface);

            string baseName = _videoPath != null
                ? Path.GetFileNameWithoutExtension(_videoPath)
                : "视频截图";
            string initialDir = _videoPath != null ? Path.GetDirectoryName(_videoPath) ?? string.Empty : string.Empty;
            var dialog = new SaveFileDialog
            {
                Title = "保存批注截图",
                Filter = "PNG 图片 (*.png)|*.png",
                DefaultExt = ".png",
                FileName = $"{baseName}_截屏批注_{DateTime.Now:yyyyMMdd_HHmmss}.png",
                InitialDirectory = initialDir
            };
            if (dialog.ShowDialog(this) != true)
                return;

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using (FileStream fs = File.Create(dialog.FileName))
                encoder.Save(fs);
            ShowFloatingTip("已保存批注截图：" + Path.GetFileName(dialog.FileName), iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            App.Log("Video.SaveScreenshot", ex);
            ShowFloatingTip("保存批注截图失败：" + ex.Message, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
        }
    }

    /// <summary>关闭视频工作区：停止计时器、关闭 MediaPlayer、清理截图集合与批注画布跟踪。</summary>
    private void CloseVideoWorkspace()
    {
        if (!_videoFeatureInitialized)
            return;
        bool hadWorkspace = _viewModel.IsVideoWorkspaceVisible || _videoPath != null || _viewModel.VideoScreenshots.Count > 0;
        _videoClosing = true;
        try
        {
            _videoTimer.Stop();
            _videoPendingPlay = false;
            _videoIsPlaying = false;
            if (_videoPath != null)
            {
                try { _videoPlayer.Stop(); } catch { }
            }
            try { _videoPlayer.Close(); } catch { }
            _videoPath = null;
            VideoSurface.Refresh();
            VideoEmptyHint.Text = "选择视频文件开始播放";
            VideoEmptyHint.Visibility = Visibility.Visible;
            VideoTitleText.Text = string.Empty;
            VideoCurrentTimeText.Text = "00:00";
            VideoDurationText.Text = "00:00";
            _videoUpdatingSeek = true;
            VideoSeekSlider.Maximum = 1;
            VideoSeekSlider.Value = 0;
            _videoUpdatingSeek = false;
            _videoScreenshotIndex = -1;
            SetVideoAnnotationMode(false);
            if (hadWorkspace)
                ClearPdfSelection();
            _viewModel.ExitVideoWorkspace();
        }
        finally
        {
            _videoClosing = false;
        }
        UpdateVideoPlayUi();
        UpdateVideoScreenshotUi();
    }
}
