#nullable disable warnings

using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Shell;
using iNKORE.UI.WPF.Modern.Controls.Helpers;

namespace SchoolPdf
{
    /// <summary>主窗口全屏切换（PDF 工具栏与板中板底栏「全屏」按钮共用，F11 亦可）。</summary>
    public partial class MainWindow
    {
        private bool _isFullScreen;
        private WindowState _fullScreenRestoreState = WindowState.Maximized;

        internal bool IsFullScreen => _isFullScreen;

        private void BtnFullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F11)
            {
                ToggleFullscreen();
                e.Handled = true;
            }
        }

        internal void ToggleFullscreen()
        {
            if (_isFullScreen)
                ExitFullscreen();
            else
                EnterFullscreen();
        }

        private void EnterFullscreen()
        {
            if (_isFullScreen)
                return;
            _fullScreenRestoreState = WindowState == WindowState.Normal
                ? WindowState.Normal
                : WindowState.Maximized;
            try
            {
                // iNKORE Modern 窗口的标题栏属于窗口模板内容，只改 WindowStyle 藏不掉；
                // 全屏时卸下现代样式与 WindowChrome，恢复标准无边框窗口铺满整屏（含任务栏）。
                WindowHelper.SetUseModernWindowStyle(this, false);
                WindowChrome.SetWindowChrome(this, null);
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Normal;
                WindowState = WindowState.Maximized;
                _isFullScreen = true;
            }
            catch (Exception ex)
            {
                App.Log("Fullscreen.Enter", ex);
                try
                {
                    WindowState = WindowState.Normal;
                    WindowStyle = WindowStyle.SingleBorderWindow;
                    ResizeMode = ResizeMode.CanResize;
                    WindowHelper.SetUseModernWindowStyle(this, true);
                    WindowState = _fullScreenRestoreState;
                }
                catch (Exception restoreEx)
                {
                    App.Log("Fullscreen.EnterRestore", restoreEx);
                }
                _isFullScreen = false;
            }
            UpdateFullscreenUi();
        }

        private void ExitFullscreen()
        {
            if (!_isFullScreen)
                return;
            try
            {
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                WindowHelper.SetUseModernWindowStyle(this, true);
                WindowState = _fullScreenRestoreState;
            }
            catch (Exception ex)
            {
                App.Log("Fullscreen.Exit", ex);
            }
            _isFullScreen = false;
            UpdateFullscreenUi();
        }

        private void UpdateFullscreenUi()
        {
            if (FullScreenIcon != null)
                FullScreenIcon.Icon = _isFullScreen
                    ? FluentIcons.Common.Icon.FullScreenMinimize
                    : FluentIcons.Common.Icon.FullScreenMaximize;
            if (BtnFullScreen != null)
                BtnFullScreen.ToolTip = _isFullScreen ? "退出全屏（F11）" : "全屏（F11）";
            Board?.UpdateFullScreenChrome(_isFullScreen);
        }
    }
}