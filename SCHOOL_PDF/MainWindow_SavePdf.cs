using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using iNKORE.UI.WPF.Modern.Controls;
using SchoolPdf.Controls;
using SchoolPdf.Models;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

public partial class MainWindow
{
    /// <summary>加载页文案（MainWindow.xaml 里是固定文本“正在打开”）：保存批注复用同一个全屏加载页，
    /// 默认文案在保存期间是错的——保存开始时临时改成“正在保存”，结束（含失败）后恢复。</summary>
    private const string OpeningCaption = "正在打开";
    private const string SavingCaption = "正在保存";
    private const string SavingTitle = "正在保存 - SCHOOL_TOOLS_PDF";

    private async void SaveAnnotationsToPdf_Click(object sender, RoutedEventArgs e)
    {
        // 文案与标题在调用前就换好：SaveAnnotationsToOriginalPdfAsync 内部会立即显示加载页
        if (!_viewModel.HasPdf)
        {
            ShowFloatingTip("当前没有打开 PDF，无法保存到原 PDF", InfoBarSeverity.Warning);
            return;
        }
        var caption = FindOpeningCaption();
        if (caption != null)
            caption.Text = SavingCaption;
        ApplySavingTitle();
        try
        {
            PrepareInkForSave();
            int savedPages = await _viewModel.SaveAnnotationsToOriginalPdfAsync();
            if (savedPages == 0)
            {
                if (_lastSaveStrokeTotal > 0)
                    ShowFloatingTip("检测到墨迹但未能归到页面，请查看错误日志后重试", InfoBarSeverity.Error);
                else if (_lastSaveBoardStrokes > 0)
                    ShowFloatingTip($"PDF 页没有批注；画板里有 {_lastSaveBoardStrokes} 笔墨迹，已保存在画板，下次打开仍在", InfoBarSeverity.Warning);
                else
                    ShowFloatingTip("当前没有待保存的批注", InfoBarSeverity.Warning);
            }
            else
                ShowFloatingTip($"已将 {savedPages} 页批注保存到原 PDF", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            App.Log("保存批注到原 PDF", ex);
            ShowFloatingTip("保存失败，原 PDF 未更改。请查看错误日志。", InfoBarSeverity.Error);
        }
        finally
        {
            if (caption != null)
                caption.Text = OpeningCaption;
            RestoreTitleBinding();
        }
    }

    /// <summary>保存前清场：先让每页把还在绘的会话补收笔，再把画布上多出来的笔画并回页模型，
    /// 避免「屏幕上明明有墨、保存却说没有待保存的批注」。</summary>
    internal void PrepareInkForSave()
    {
        // 列表可能被换文档 Reset 清空、或 Loaded 早于 DataContext 而漏登记：先按视觉树补齐，再盘点。
        EnsurePageCanvasRegistry();
        var seen = new HashSet<PageInkCanvas>();
        int canvasCount = 0, canvasStrokes = 0, modelStrokes = 0, synced = 0, committed = 0, pending = 0;
        foreach (var pageCanvas in EnumerateAllPageCanvases())
        {
            if (!seen.Add(pageCanvas))
                continue;
            canvasCount++;
            pending += pageCanvas.PendingInkSessions;
            committed += pageCanvas.CommitPendingForSave();   // 湿墨/自绘笔画强制落进 Strokes（含兜底订阅）
            canvasStrokes += pageCanvas.Strokes.Count;
            var page = ResolvePageForCanvas(pageCanvas);
            if (page == null)
                continue;
            if (!ReferenceEquals(page.Strokes, pageCanvas.Strokes))
            {
                foreach (var stroke in pageCanvas.Strokes)
                {
                    if (page.Strokes.Contains(stroke))
                        continue;
                    page.Strokes.Add(stroke);
                    synced++;
                }
            }
            modelStrokes += page.Strokes.Count;
        }
        int documentStrokes = 0;
        foreach (var page in _viewModel.Pages)
            documentStrokes += page.Strokes.Count;
        int boardStrokes = Board.GetCurrentBoardStrokeCount();
        _lastSaveCanvasCount = canvasCount;
        _lastSaveStrokeTotal = documentStrokes;
        _lastSaveBoardStrokes = boardStrokes;
        _lastSavePendingSessions = pending;
        App.LogText($"保存前墨迹盘点：HasPdf={_viewModel.HasPdf} 页数={_viewModel.Pages.Count} 画布={canvasCount} 画布笔画={canvasStrokes} 已加载页模型笔画={modelStrokes} 全文档笔画={documentStrokes} 画布补同步={synced} 补收笔={committed} 残留会话={pending} 画板笔画={boardStrokes} 脏页={_dirtyPdfPages.Count} InkStore={(_viewModel.InkStore != null)} 工具={_viewModel.InkTool.ActiveTool} 多指={_viewModel.InkTool.IsMultiFingerInk}");
    }

    private int _lastSaveCanvasCount, _lastSaveStrokeTotal, _lastSaveBoardStrokes, _lastSavePendingSessions;

    /// <summary>保存时的画布全集：注册表 + 视觉树（换文档 Reset 后列表可能为空，但画布还活着）。</summary>
    private IEnumerable<PageInkCanvas> EnumerateAllPageCanvases()
    {
        var seen = new HashSet<PageInkCanvas>();
        foreach (var canvas in _pageInkCanvases)
            if (canvas is PageInkCanvas pageCanvas && seen.Add(pageCanvas))
                yield return pageCanvas;
        if (PagesScrollViewer != null)
        {
            foreach (var pageCanvas in FindVisualChildren<PageInkCanvas>(PagesScrollViewer))
                if (seen.Add(pageCanvas))
                    yield return pageCanvas;
        }
    }

    /// <summary>画布 → 当前文档的 PageModel：DataContext 优先；失效（换文档后指向旧模型/旧集合）时按笔画集合反查，
    /// 最后按 PageIndex 落到当前 Pages 上，保证墨迹一定归到会被保存的页。</summary>
    private PageModel? ResolvePageForCanvas(PageInkCanvas canvas)
    {
        if (canvas.DataContext is PageModel contextPage && _viewModel.Pages.Contains(contextPage))
            return contextPage;
        foreach (var page in _viewModel.Pages)
            if (ReferenceEquals(page.Strokes, canvas.Strokes))
                return page;
        if (_trackedStrokePages.TryGetValue(canvas.Strokes, out int tracked) && tracked >= 0 && tracked < _viewModel.Pages.Count)
            return _viewModel.Pages[tracked];
        if (canvas.DataContext is PageModel stale && stale.PageIndex >= 0 && stale.PageIndex < _viewModel.Pages.Count)
            return _viewModel.Pages[stale.PageIndex];
        // 最后兜底：从外层 ContentPresenter 找页模型（DataContext 为 null 时画布仍能归页保存）
        var ancestor = FindPageModelAncestor(canvas);
        if (ancestor != null)
        {
            if (_viewModel.Pages.Contains(ancestor))
                return ancestor;
            if (ancestor.PageIndex >= 0 && ancestor.PageIndex < _viewModel.Pages.Count)
                return _viewModel.Pages[ancestor.PageIndex];
        }
        return null;
    }

    /// <summary>标题栏临时显示“正在保存”：摘掉 XAML 的 {Binding WindowTitle} 后写本地值，
    /// 否则保存期间任务栏/标题栏还是“正在打开”。恢复见 <see cref="RestoreTitleBinding"/>。</summary>
    private void ApplySavingTitle()
    {
        BindingOperations.ClearBinding(this, TitleProperty);
        Title = SavingTitle;
    }

    /// <summary>重建与 XAML 等价的标题绑定（Source 直接用 _viewModel，不依赖当时的 DataContext）。</summary>
    private void RestoreTitleBinding()
    {
        BindingOperations.SetBinding(this, TitleProperty,
            new Binding(nameof(MainViewModel.WindowTitle))
            {
                Source = _viewModel,
                Mode = BindingMode.OneWay,
            });
    }

    /// <summary>找加载页里的“正在打开”文案（XAML 未给它命名，按文本内容定位）。
    /// 找不到返回 null——将来文案若改，这里静默跳过，不影响保存流程。</summary>
    private TextBlock? FindOpeningCaption() => FindCaptionIn(this);

    private static TextBlock? FindCaptionIn(DependencyObject parent)
    {
        for (int i = 0, count = VisualTreeHelper.GetChildrenCount(parent); i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock block && block.Text == OpeningCaption)
                return block;
            if (FindCaptionIn(child) is { } nested)
                return nested;
        }
        return null;
    }
}
