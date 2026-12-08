using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SchoolPdf.Services;

namespace SchoolPdf.Board
{
    /// <summary>画板右下角三按钮（对齐希沃白板）：保存 / 打开文件 / 窗口化。
    /// 保存把当前白板页写成 UInk 1.1（.uink，外部 Inkeys 可直接打开），打开文件把 PDF 交回主窗口。</summary>
    public partial class BoardView
    {
        private bool _boardWindowed;

        /// <summary>退出/收起画板时还原铺满状态，下次进入不会残留浮窗尺寸。</summary>
        internal void ResetBoardWindowMode()
        {
            if (!_boardWindowed)
                return;
            Width = double.NaN;
            Height = double.NaN;
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            Margin = new Thickness(0);
            Panel.SetZIndex(this, 50);
            if (GridBackgroundCover != null)
                GridBackgroundCover.Visibility = Visibility.Collapsed;
            Effect = null;
            _boardWindowed = false;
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

        /// <summary>打开文件：选 PDF 后交回主窗口（退出画板再打开）。</summary>
        private void BtnBoardOpenFile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dialog = new OpenFileDialog
                {
                    Title = "打开文件",
                    Filter = "PDF 文档 (*.pdf)|*.pdf|所有文件 (*.*)|*.*",
                    CheckFileExists = true
                };
                if (dialog.ShowDialog() != true)
                    return;
                PdfOpenRequested?.Invoke(dialog.FileName);
            }
            catch (Exception ex)
            {
                ShowNotificationAsync("打开失败：" + ex.Message);
            }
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
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 28,
                    ShadowDepth = 6,
                    Direction = 270,
                    Opacity = 0.45,
                    Color = System.Windows.Media.Colors.Black
                };
                _boardWindowed = true;
                ShowNotificationAsync("已切换到窗口化：画板浮在 PDF 上方");
            }
            else
            {
                Width = double.NaN;
                Height = double.NaN;
                HorizontalAlignment = HorizontalAlignment.Stretch;
                VerticalAlignment = VerticalAlignment.Stretch;
                Margin = new Thickness(0);
                Panel.SetZIndex(this, 50);
                if (GridBackgroundCover != null)
                    GridBackgroundCover.Visibility = Visibility.Collapsed;
                Effect = null;
                _boardWindowed = false;
                ShowNotificationAsync("已还原全屏画板");
            }
        }
    }
}
