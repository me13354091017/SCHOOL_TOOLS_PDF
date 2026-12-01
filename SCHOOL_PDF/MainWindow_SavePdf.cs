using System;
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
            ShowFloatingTip(savedPages == 0
                ? "当前没有待保存的批注"
                : $"已将 {savedPages} 页批注保存到原 PDF", InfoBarSeverity.Success);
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
    private void PrepareInkForSave()
    {
        int canvasCount = 0, canvasStrokes = 0, modelStrokes = 0, synced = 0;
        foreach (var canvas in _pageInkCanvases)
        {
            if (canvas is not PageInkCanvas pageCanvas)
                continue;
            canvasCount++;
            pageCanvas.Controller.FinalizeAllForSave();
            canvasStrokes += pageCanvas.Strokes.Count;
            if (pageCanvas.DataContext is PageModel page)
            {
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
        }
        int documentStrokes = 0;
        foreach (var page in _viewModel.Pages)
            documentStrokes += page.Strokes.Count;
        App.LogText($"保存前墨迹盘点：HasPdf={_viewModel.HasPdf} 页数={_viewModel.Pages.Count} 画布={canvasCount} 画布笔画={canvasStrokes} 已加载页模型笔画={modelStrokes} 全文档笔画={documentStrokes} 画布补同步={synced} 脏页={_dirtyPdfPages.Count} InkStore={(_viewModel.InkStore != null)} 工具={_viewModel.InkTool.ActiveTool} 多指={_viewModel.InkTool.IsMultiFingerInk}");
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
