using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using iNKORE.UI.WPF.Modern.Controls;
using SchoolPdf.Services;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

public partial class MainWindow
{
    private ClassIslandBridgeService? _classIslandBridge;
    private bool _classIslandAutoSaveRunning;

    /// <summary>启动 ClassIsland 本地联动桥（127.0.0.1:17890）：接收课表/时间、上下课事件与自动化命令。
    /// 是否监听、是否同步课表/命令由设置页「联动设置」里的开关决定。</summary>
    private void InitClassIslandBridge()
    {
        if (_classIslandBridge != null)
            return;
        _classIslandBridge = new ClassIslandBridgeService(Dispatcher);
        _classIslandBridge.ScheduleUpdated += () => SettingsView.RefreshClassIslandStatus();
        _classIslandBridge.ClassStarted += OnClassIslandClassStarted;
        _classIslandBridge.ClassEnded += OnClassIslandClassEnded;
        _classIslandBridge.CommandReceived += OnClassIslandCommand;
        SettingsView.ClassIslandSettingsChanged += ApplyClassIslandSettings;
        ApplyClassIslandSettings();
    }

    /// <summary>把设置页里的联动开关推给本地联动桥（总开关控制监听启停）并刷新状态显示。</summary>
    private void ApplyClassIslandSettings()
    {
        var s = _viewModel.Settings;
        _classIslandBridge?.ApplySettings(s.ClassIslandEnabled, s.ClassIslandSyncSchedule, s.ClassIslandAllowAutomation);
        SettingsView.RefreshClassIslandStatus();
    }

    private void OnClassIslandClassStarted()
    {
        try
        {
            var s = _viewModel.Settings;
            if (!s.ClassIslandEnabled)
                return;
            if (s.ClassIslandCloseSettingsOnClassStart && _viewModel.IsSettingsVisible)
                _viewModel.IsSettingsVisible = false;
            if (s.ClassIslandAutoOpenBoardOnClassStart && !_isBoardMode)
                SetBoardMode(true);
            if (s.ClassIslandAutoPenOnClassStart)
                ApplyAutomationTool("pen");
        }
        catch (Exception ex)
        {
            App.Log("ClassIsland.ClassStart", ex);
        }
    }

    private async void OnClassIslandClassEnded()
    {
        await HandleClassIslandClassEndedAsync();
    }

    /// <summary>ClassIsland 下课信号：按设置分别执行「退出板中板 / 保存墨迹到原 PDF / 关闭应用」，
    /// 保存与关闭互相独立，可只保存不关闭，也可只关闭不保存。</summary>
    private async Task HandleClassIslandClassEndedAsync()
    {
        if (_classIslandAutoSaveRunning)
            return;
        var s = _viewModel.Settings;
        if (!s.ClassIslandEnabled)
            return;
        bool doSave = s.ClassIslandAutoSaveOnClassEnd;
        bool doClose = s.ClassIslandAutoCloseOnClassEnd;
        bool doExitBoard = s.ClassIslandExitBoardOnClassEnd;
        ConsoleLog.Write("ClassIsland", $"收到下课信号: 总开关={s.ClassIslandEnabled}, 自动保存={doSave}, 自动关闭={doClose}, 退出板中板={doExitBoard}, 有PDF={_viewModel.HasPdf}, 运行中={_classIslandAutoSaveRunning}");
        if (!doSave && !doClose && !doExitBoard)
            return;

        _classIslandAutoSaveRunning = true;
        var caption = FindOpeningCaption();
        string? prevCaption = caption?.Text;
        try
        {
            if (doExitBoard && _isBoardMode)
                SetBoardMode(false);

            if (doSave && _viewModel.HasPdf)
            {
                caption = FindOpeningCaption();
                prevCaption = caption?.Text;
                if (caption != null)
                    caption.Text = SavingCaption;
                ApplySavingTitle();
                PrepareInkForSave();
                int savedPages = await _viewModel.SaveAnnotationsToOriginalPdfAsync();
                ConsoleLog.Write("ClassIsland", $"下课自动保存完成: 保存页数={savedPages}, 将关闭={doClose}");
                try { SettingsService.Save(_viewModel.Settings); } catch { }
                if (doClose)
                {
                    ShowFloatingTip($"ClassIsland 下课：已将 {savedPages} 页墨迹保存到原 PDF，应用即将关闭", InfoBarSeverity.Success);
                    await Task.Delay(300);
                }
                else
                {
                    ShowFloatingTip($"ClassIsland 下课：已将 {savedPages} 页墨迹保存到原 PDF", InfoBarSeverity.Success);
                }
            }

            if (doClose)
            {
                if (!doSave || !_viewModel.HasPdf)
                    await Task.Delay(100);
                Close();
            }
        }
        catch (Exception ex)
        {
            App.Log("ClassIsland.AutoSaveClose", ex);
            ConsoleLog.Write("ClassIsland", $"下课自动保存异常: {ex.GetType().Name}: {ex.Message}");
            ShowFloatingTip("ClassIsland 下课自动保存失败，应用未关闭。请查看错误日志。", InfoBarSeverity.Error);
        }
        finally
        {
            _classIslandAutoSaveRunning = false;
            if (caption != null)
                caption.Text = prevCaption ?? OpeningCaption;
            RestoreTitleBinding();
        }
    }

    /// <summary>ClassIsland 自动化行动入口。</summary>
    private void OnClassIslandCommand(string action, string? value)
    {
        try
        {
            var s = _viewModel.Settings;
            if (!s.ClassIslandEnabled || !s.ClassIslandAllowAutomation)
                return;
            var act = (action ?? "").Trim().ToLowerInvariant();
            if (act.StartsWith("tool:"))
            {
                ApplyAutomationTool(act.Substring("tool:".Length));
                return;
            }
            switch (act)
            {
                case "open-board":
                case "board-open":
                    if (!_isBoardMode) SetBoardMode(true);
                    break;
                case "close-board":
                case "board-close":
                    if (_isBoardMode) SetBoardMode(false);
                    break;
                case "toggle-board":
                    SetBoardMode(!_isBoardMode);
                    break;
                case "home":
                    _viewModel.GoHomeCommand.Execute(null);
                    break;
                case "save":
                    _ = SaveFromAutomationAsync(false);
                    break;
                case "save-close":
                    _ = SaveFromAutomationAsync(true);
                    break;
                case "open-pdf":
                    if (!string.IsNullOrWhiteSpace(value))
                        _ = OpenFileFromAutomationAsync(value!);
                    break;
                case "tool":
                case "set-tool":
                    ApplyAutomationTool(value);
                    break;
                case "board-prev":
                    Board.AutomationPrevPage();
                    break;
                case "board-next":
                    Board.AutomationNextPage();
                    break;
                case "board-add":
                    Board.AutomationAddPage();
                    break;
                case "board-preview":
                    Board.ShowBoardPagePreview();
                    break;
                case "clear-board-page":
                    if (_isBoardMode) Board.ClearCurrentBoardPageForAutomation();
                    break;
                case "undo":
                    if (_isBoardMode) Board.UndoFromFloatBar();
                    else _viewModel.InkTool.Undo();
                    break;
                case "redo":
                    if (_isBoardMode) Board.RedoFromFloatBar();
                    else _viewModel.InkTool.Redo();
                    break;
                case "toggle-settings":
                    _viewModel.IsSettingsVisible = !_viewModel.IsSettingsVisible;
                    break;
                case "exit":
                case "close-app":
                    Close();
                    break;
            }
        }
        catch (Exception ex)
        {
            App.Log("ClassIsland.Command", ex);
        }
    }

    private void ApplyAutomationTool(string? value)
    {
        var v = (value ?? "").Trim().ToLowerInvariant();
        InkToolMode mode = v switch
        {
            "pen" or "画笔" => InkToolMode.Pen,
            "eraser" or "橡皮" => InkToolMode.Eraser,
            "select" or "选择" => InkToolMode.Select,
            "laser" or "激光" or "激光笔" => InkToolMode.Laser,
            _ => InkToolMode.None
        };
        InkBar.SetToolExternal(mode);
        if (_isBoardMode)
            Board.ApplyFloatBarTool((int)mode);
    }

    private async Task OpenFileFromAutomationAsync(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;
            if (_isBoardMode)
                SetBoardMode(false);
            if (string.Equals(Path.GetExtension(path), ".uink", StringComparison.OrdinalIgnoreCase))
                await _viewModel.OpenUInkFile(path);
            else
                await _viewModel.OpenPdfFile(path);
        }
        catch (Exception ex)
        {
            App.Log("ClassIsland.OpenFile", ex);
        }
    }

    private async Task SaveFromAutomationAsync(bool closeAfter)
    {
        if (!_viewModel.HasPdf)
            return;
        var caption = FindOpeningCaption();
        string? prevCaption = caption?.Text;
        try
        {
            if (caption != null)
                caption.Text = SavingCaption;
            ApplySavingTitle();
            PrepareInkForSave();
            int savedPages = await _viewModel.SaveAnnotationsToOriginalPdfAsync();
            try { SettingsService.Save(_viewModel.Settings); } catch { }
            if (savedPages > 0)
                ShowFloatingTip($"已将 {savedPages} 页批注保存到原 PDF", InfoBarSeverity.Success);
            if (closeAfter)
            {
                await Task.Delay(200);
                Close();
            }
        }
        catch (Exception ex)
        {
            App.Log("ClassIsland.Save", ex);
            ShowFloatingTip("保存失败，原 PDF 未更改。请查看错误日志。", InfoBarSeverity.Error);
        }
        finally
        {
            if (caption != null)
                caption.Text = prevCaption ?? OpeningCaption;
            RestoreTitleBinding();
        }
    }
}
