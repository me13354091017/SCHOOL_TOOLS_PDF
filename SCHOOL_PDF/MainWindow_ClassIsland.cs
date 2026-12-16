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

    /// <summary>启动 ClassIsland 本地联动桥（127.0.0.1:17890）：接收课表/时间、下课自动保存信号与自动化命令。</summary>
    private void InitClassIslandBridge()
    {
        if (_classIslandBridge != null)
            return;
        _classIslandBridge = new ClassIslandBridgeService(Dispatcher);
        _classIslandBridge.ScheduleUpdated += () => SettingsView.RefreshClassIslandStatus();
        _classIslandBridge.ClassEnded += OnClassIslandClassEnded;
        _classIslandBridge.CommandReceived += OnClassIslandCommand;
        _classIslandBridge.Start();
        SettingsView.RefreshClassIslandStatus();
    }

    private async void OnClassIslandClassEnded()
    {
        await HandleClassIslandClassEndedAsync();
    }

    /// <summary>ClassIsland 下课信号：自动保存墨迹到原 PDF，保存完成后关闭应用（可在设置中关闭）。</summary>
    private async Task HandleClassIslandClassEndedAsync()
    {
        if (_classIslandAutoSaveRunning)
            return;
        if (!_viewModel.Settings.ClassIslandAutoSaveClose)
            return;
        if (!_viewModel.HasPdf)
            return;   // 没打开 PDF 时不打断当前黑板/主页状态

        _classIslandAutoSaveRunning = true;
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
            ShowFloatingTip($"ClassIsland 下课：已将 {savedPages} 页墨迹保存到原 PDF，应用即将关闭", InfoBarSeverity.Success);
            await Task.Delay(300);
            Close();
        }
        catch (Exception ex)
        {
            App.Log("ClassIsland.AutoSaveClose", ex);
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
