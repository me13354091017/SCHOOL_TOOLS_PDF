using System;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using SchoolPdf.Services;

namespace SchoolPdf.Board
{
    /// <summary>画板右下角三按钮（对齐希沃白板）：保存 / 打开文件 / 窗口化。
    /// 保存把当前白板页写成 UInk 1.1（.uink，外部 Inkeys 可直接打开），打开文件把 PDF 交回主窗口。</summary>
    public partial class BoardView
    {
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

        /// <summary>窗口化：在最大化与普通窗口之间切换（按钮只做切换，具体样式由主窗口管）。</summary>
        private void BtnBoardToggleWindow_Click(object sender, RoutedEventArgs e)
        {
            var window = Window.GetWindow(this);
            if (window == null)
                return;
            bool toWindowed = window.WindowState == WindowState.Maximized;
            if (toWindowed)
            {
                // 从全屏还原时给一个不离谱的初始尺寸（用户手动调过的大小不覆盖）
                var area = SystemParameters.WorkArea;
                if (window.Width > area.Width * 0.98 || window.Width < 480)
                    window.Width = Math.Min(1280, area.Width * 0.82);
                if (window.Height > area.Height * 0.98 || window.Height < 360)
                    window.Height = Math.Min(820, area.Height * 0.82);
                window.WindowState = WindowState.Normal;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = Math.Max(0, (area.Width - window.Width) / 2);
                window.Top = Math.Max(0, (area.Height - window.Height) / 2);
            }
            else
            {
                window.WindowState = WindowState.Maximized;
            }
            ShowNotificationAsync(toWindowed ? "已切换到窗口化" : "已切换到最大化");
        }
    }
}
