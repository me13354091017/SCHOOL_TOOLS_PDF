#nullable disable warnings

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using iNKORE.UI.WPF.Modern.Controls.Helpers;
using iNKORE.UI.WPF.Modern.Controls.Primitives;

namespace SchoolPdf
{
    /// <summary>主窗口全屏切换（PDF 工具栏按钮与 F11 共用）。
    /// 保留 iNKORE 现代窗口样式，只暂时折叠模板里的 TitleBarControl、把 WindowChrome 去掉标题栏/边框，
    /// 再把窗口铺满当前显示器（含任务栏区域），退出时原样恢复。</summary>
    public partial class MainWindow
    {
        private bool _isFullScreen;
        private WindowState _fullScreenRestoreState = WindowState.Maximized;
        private WindowStyle _fullScreenSavedWindowStyle;
        private ResizeMode _fullScreenSavedResizeMode;
        private WindowChrome _fullScreenSavedChrome;
        private readonly List<TitleBarControl> _fullScreenHiddenTitleBars = new();

        internal bool IsFullScreen => _isFullScreen;

        private void BtnFullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_viewModel.IsPptWorkspaceVisible)
            {
                if (e.Key == Key.Escape)
                {
                    if (_pptPreviewOpen)
                    {
                        HidePptPreview();
                        e.Handled = true;
                        return;
                    }
                    if (_pptPresentationMode)
                    {
                        ExitPptPresentationMode();
                        e.Handled = true;
                        return;
                    }
                }
                if (e.Key == Key.F5)
                {
                    EnterPptPresentationMode();
                    e.Handled = true;
                    return;
                }
            }
            if (e.Key == Key.F11)
            {
                ToggleFullscreen();
                e.Handled = true;
                return;
            }
            if (_viewModel.IsPptWorkspaceVisible && HandlePptNavigationKey(e.Key))
            {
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
                _fullScreenSavedWindowStyle = WindowStyle;
                _fullScreenSavedResizeMode = ResizeMode;
                _fullScreenSavedChrome = WindowChrome.GetWindowChrome(this)?.Clone() as WindowChrome;

                _fullScreenHiddenTitleBars.Clear();
                foreach (var titleBar in FindFullscreenTitleBars(this))
                {
                    if (titleBar.Visibility == Visibility.Visible)
                    {
                        titleBar.Visibility = Visibility.Collapsed;
                        _fullScreenHiddenTitleBars.Add(titleBar);
                    }
                }

                WindowChrome.SetWindowChrome(this, new WindowChrome
                {
                    CaptionHeight = 0,
                    ResizeBorderThickness = new Thickness(0),
                    GlassFrameThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(0),
                    UseAeroCaptionButtons = false,
                    NonClientFrameEdges = NonClientFrameEdges.None
                });
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                if (WindowState == WindowState.Maximized)
                    WindowState = WindowState.Normal;

                // 用当前显示器整块物理区域换算成 DIP 后铺满（WindowStyle=None 的 Maxmized 有时仍被工作区裁掉任务栏）
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                IntPtr monitor = hwnd != IntPtr.Zero ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) : IntPtr.Zero;
                var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                var source = PresentationSource.FromVisual(this);
                if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) && source?.CompositionTarget != null)
                {
                    Matrix fromDevice = source.CompositionTarget.TransformFromDevice;
                    Point tl = fromDevice.Transform(new Point(info.rcMonitor.Left, info.rcMonitor.Top));
                    Point br = fromDevice.Transform(new Point(info.rcMonitor.Right, info.rcMonitor.Bottom));
                    Left = tl.X;
                    Top = tl.Y;
                    Width = Math.Max(1, br.X - tl.X);
                    Height = Math.Max(1, br.Y - tl.Y);
                }
                else
                {
                    WindowState = WindowState.Maximized;
                }
                _isFullScreen = true;
            }
            catch (Exception ex)
            {
                App.Log("Fullscreen.Enter", ex);
                try { RestoreFullscreenChrome(applyState: true); }
                catch (Exception restoreEx) { App.Log("Fullscreen.EnterRestore", restoreEx); }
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
                RestoreFullscreenChrome(applyState: true);
            }
            catch (Exception ex)
            {
                App.Log("Fullscreen.Exit", ex);
            }
            _isFullScreen = false;
            UpdateFullscreenUi();
        }

        private void RestoreFullscreenChrome(bool applyState)
        {
            foreach (var titleBar in _fullScreenHiddenTitleBars)
            {
                if (titleBar != null)
                    titleBar.Visibility = Visibility.Visible;
            }
            _fullScreenHiddenTitleBars.Clear();

            WindowStyle = _fullScreenSavedWindowStyle;
            ResizeMode = _fullScreenSavedResizeMode;
            WindowChrome.SetWindowChrome(this, _fullScreenSavedChrome);
            if (WindowHelper.GetUseModernWindowStyle(this))
                WindowHelper.UpdateWindowChrome(this);
            if (applyState)
                WindowState = _fullScreenRestoreState;
        }

        private static IEnumerable<TitleBarControl> FindFullscreenTitleBars(DependencyObject root)
        {
            if (root == null)
                yield break;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is TitleBarControl match)
                    yield return match;
                foreach (var descendant in FindFullscreenTitleBars(child))
                    yield return descendant;
            }
        }

        private void UpdateFullscreenUi()
        {
            if (FullScreenIcon != null)
                FullScreenIcon.Icon = _isFullScreen
                    ? FluentIcons.Common.Icon.FullScreenMinimize
                    : FluentIcons.Common.Icon.FullScreenMaximize;
            if (BtnFullScreen != null)
                BtnFullScreen.ToolTip = _isFullScreen ? "退出全屏（F11）" : "全屏（F11）";
        }

        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    }
}
