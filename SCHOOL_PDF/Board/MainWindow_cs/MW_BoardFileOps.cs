using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SchoolPdf.Services;

namespace SchoolPdf.Board
{
    /// <summary>画板右下角三按钮（对齐希沃白板）：保存 / 打开文件 / 窗口化。
    /// 保存把当前白板页写成 UInk 1.1（.uink，外部 Inkeys 可直接打开），打开文件只做一件事——把图片（格式不限）插到黑板上（同步 ICA 的「插入图片到黑板」）。</summary>
    public partial class BoardView
    {
        private bool _boardWindowed;
        private bool _miniToolBarOn;

        /// <summary>当前是否为窗口化板中板的精简底栏模式（全屏纯黑板=false）。</summary>
        internal bool IsMiniToolBarMode => _miniToolBarOn;

        /// <summary>窗口化/全屏底栏模式切换后触发；MainWindow 据此决定 PDF 浮动栏是否浮到画板之上。</summary>
        internal event Action<bool>? MiniToolBarModeChanged;
        private VerticalAlignment _savedCenterAlign;
        private Thickness _savedCenterMargin;
        private System.Windows.Media.Effects.DropShadowEffect? _windowShadow;

        /// <summary>退出/收起画板时还原铺满状态，下次进入不会残留浮窗尺寸。</summary>
        internal void ResetBoardWindowMode()
        {
            if (!_boardWindowed)
                return;
            ApplyMiniToolBarMode(false);
            Width = double.NaN;
            Height = double.NaN;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            Margin = new Thickness(0);
            Panel.SetZIndex(this, 50);
            // 这里仍是黑板模式，黑板底色保持可见；真正退出由 ExitBoard 在滑出动画结束后折叠，
            // 提前 Collapsed 会让退出滑出过程透出 PDF。
            SetBoardWindowShadow(false);
            _boardWindowed = false;
            UpdateToggleWindowChrome(false);
        }

        /// <summary>保存当前白板页为 .uink（UInk 1.1）。</summary>
        private void BtnBoardSaveUInk_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new SaveFileDialog
                {
                    Title = "保存白板",
                    Filter = "UInk 1.1 (*.uink)|*.uink",
                    DefaultExt = ".uink",
                    AddExtension = true,
                    FileName = $"画板-{DateTime.Now:yyyyMMdd-HHmm}-第{CurrentWhiteboardIndex}页.uink"
                };
                if (dialog.ShowDialog() != true)
                    return;

                double w = Math.Max(1, inkCanvas.ActualWidth);
                double h = Math.Max(1, inkCanvas.ActualHeight);
                var strokes = new System.Windows.Ink.StrokeCollection();
                foreach (var stroke in inkCanvas.Strokes)
                    strokes.Add(stroke.Clone());

                byte[] bytes = UInkSerializer.BuildFromStrokes(
                    new[] { strokes }, w, h,
                    Path.GetFileNameWithoutExtension(dialog.FileName),
                    UInkSerializer.Version11,
                    1.0 /* 画板没有整层缩放，1.1 的设备像素即 DIP */);
                File.WriteAllBytes(dialog.FileName, bytes);
                ShowNotificationAsync($"已保存 {strokes.Count} 笔到 {Path.GetFileName(dialog.FileName)}");
            }
            catch (Exception ex)
            {
                ShowNotificationAsync("保存失败：" + ex.Message);
            }
        }

        /// <summary>打开文件：只插入图片到黑板（png/jpg/bmp/gif/tiff/webp 等格式不限，解码不了的文件会提示）。</summary>
        private void BtnBoardOpenFile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new OpenFileDialog
                {
                    Title = "插入图片到黑板",
                    Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.ico;*.webp;*.heic)|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.ico;*.webp;*.heic|所有文件 (*.*)|*.*",
                    CheckFileExists = true
                };
                if (dialog.ShowDialog() != true)
                    return;
                if (InsertImageIntoBoard(dialog.FileName))
                    ShowNotificationAsync($"已插入图片 {Path.GetFileName(dialog.FileName)}（按住可拖动）");
                else
                    ShowNotificationAsync("无法识别的图片格式：" + Path.GetFileName(dialog.FileName));
            }
            catch (Exception ex)
            {
                ShowNotificationAsync("插入图片失败：" + ex.Message);
            }
        }

        /// <summary>窗口化专属布局（希沃板中板同款）：工具条浮到画板上方，左下只留 收起/窗口化/保存，
        /// 右上只留 上一页/页码/加页；退出时恢复原样。</summary>
        private void ApplyMiniToolBarMode(bool on)
        {
            if (on == _miniToolBarOn)
                return;
            _miniToolBarOn = on;
            ApplyWindowedBarStyle(on);   // 底栏只留图标 + 底部拖动条（希沃窗口化同款）

            if (on)
            {
                _savedCenterAlign = ViewboxBlackboardCenterSide.VerticalAlignment;
                _savedCenterMargin = ViewboxBlackboardCenterSide.Margin;
                ViewboxBlackboardCenterSide.VerticalAlignment = VerticalAlignment.Top;
                ViewboxBlackboardCenterSide.Margin = new Thickness(0, 10, 0, 0);
                BtnBoardOpenFileHost.Visibility = Visibility.Collapsed;
                BtnBoardAddPageHost.Visibility = Visibility.Collapsed;
                BoardMiniTitle.Visibility = Visibility.Visible;
            }
            else
            {
                ViewboxBlackboardCenterSide.VerticalAlignment = _savedCenterAlign;
                ViewboxBlackboardCenterSide.Margin = _savedCenterMargin;
                BtnBoardOpenFileHost.Visibility = Visibility.Visible;
                BtnBoardAddPageHost.Visibility = Visibility.Visible;
                BoardMiniTitle.Visibility = Visibility.Collapsed;
            }

            // 注：不要在落笔/抬笔时切换 Effect——阴影已改挂不含墨迹的 GridBackgroundCover
            // （见 SetBoardWindowShadow），对 InkCanvas 实时渲染层无影响，也无需每笔摘挂。

            MiniToolBarModeChanged?.Invoke(on);
        }

        /// <summary>窗口化：把画板本身缩成一块浮窗压在 PDF 上（希沃白板同款观感），再点还原铺满。
        /// 不改变主窗口的 WindowState——讲课时 PDF 仍在下面，画板浮在上面。</summary>
        private void BtnBoardToggleWindow_Click(object sender, RoutedEventArgs e)
        {
            var host = Parent as FrameworkElement;
            if (host == null)
                return;

            if (!_boardWindowed)
            {
                double hostW = host.ActualWidth > 0 ? host.ActualWidth : ActualWidth;
                double hostH = host.ActualHeight > 0 ? host.ActualHeight : ActualHeight;
                double targetW = Math.Max(720, Math.Min(1280, hostW * 0.86));
                double targetH = Math.Max(480, Math.Min(860, hostH * 0.88));
                Width = Math.Min(targetW, Math.Max(480, hostW - 24));
                Height = Math.Min(targetH, Math.Max(320, hostH - 24));
                HorizontalAlignment = HorizontalAlignment.Center;
                VerticalAlignment = VerticalAlignment.Center;
                Margin = new Thickness(0, 0, 0, 56);   // 给底部工具条让位
                Panel.SetZIndex(this, 80);
                if (GridBackgroundCoverHolder != null)
                    GridBackgroundCoverHolder.Visibility = Visibility.Visible;
                if (GridBackgroundCover != null)
                {
                    GridBackgroundCover.Opacity = 1;
                    GridBackgroundCover.Visibility = Visibility.Visible;
                }
                _windowShadow = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 28,
                    ShadowDepth = 6,
                    Direction = 270,
                    Opacity = 0.45,
                    Color = System.Windows.Media.Colors.Black
                };
                _boardWindowed = true;
                ApplyMiniToolBarMode(true);
                SetBoardWindowShadow(true);
                UpdateToggleWindowChrome(true);
                ShowNotificationAsync("已切换到窗口化：画板浮在 PDF 上方，按住底部灰条可拖动");
            }
            else
            {
                ApplyMiniToolBarMode(false);
                Width = double.NaN;
                Height = double.NaN;
                HorizontalAlignment = HorizontalAlignment.Stretch;
                VerticalAlignment = VerticalAlignment.Stretch;
                Margin = new Thickness(0);
                RenderTransform = null;   // 清掉拖动/调角残留的变换
                _windowDragTransform = null;
                _resizing = false;
                _windowDragging = false;
                Panel.SetZIndex(this, 50);
                // 还原全屏：黑板底色必须恢复为不透明，否则 BoardView 透明露出下层 PDF，
                // 而透明画布仍拦截输入，表现为"背景没了、整个黑板卡死"。
                if (GridBackgroundCover != null)
                {
                    GridBackgroundCover.Opacity = 1;
                    GridBackgroundCover.Visibility = Visibility.Visible;
                }
                SetBoardWindowShadow(false);
                _boardWindowed = false;
                UpdateToggleWindowChrome(false);
                ShowNotificationAsync("已还原全屏画板");
            }
        }

        /// <summary>窗口化切换按钮的图标/文字/提示：浮窗态显示"放大"，全屏态显示"窗口化"。</summary>
        internal void UpdateToggleWindowChrome(bool windowed)
        {
            if (BoardToggleWindowIcon != null)
                BoardToggleWindowIcon.Icon = windowed
                    ? FluentIcons.Common.Icon.ArrowMaximize
                    : FluentIcons.Common.Icon.ArrowMinimize;
            if (BoardToggleWindowLabel != null)
                BoardToggleWindowLabel.Text = windowed ? "放大" : "窗口化";
            if (BtnBoardToggleWindow != null)
                BtnBoardToggleWindow.ToolTip = windowed
                    ? "放大还原为全屏黑板"
                    : "窗口化：把画板缩小浮在 PDF 上";
        }
    }
}
