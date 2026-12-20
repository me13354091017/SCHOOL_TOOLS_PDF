using System;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using SchoolPdf.Features.Conversion;
using SchoolPdf.Services;
using SchoolPdf.ViewModels;

namespace SchoolPdf;

/// <summary>文件菜单里的「另存为」：PDF / Word / UInk，以及单独打开 .uink 白板。</summary>
public partial class MainWindow
{
    private bool HasOpenDocument(string action)
    {
        if (_viewModel.HasPdf && _viewModel.Pages.Count > 0)
            return true;
        ShowFloatingTip($"先打开 PDF，再{action}。", iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Warning);
        return false;
    }

    private async void SaveAsPdf_Click(object sender, RoutedEventArgs e)
    {
        if (!HasOpenDocument("另存为 PDF"))
            return;
        var dialog = new SaveFileDialog
        {
            Filter = "PDF 文件 (*.pdf)|*.pdf",
            Title = "另存为 PDF（含批注）",
            DefaultExt = ".pdf",
            FileName = _viewModel.PdfName + "-批注.pdf"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            int pages = await _viewModel.SaveAnnotatedCopyAsync(dialog.FileName);
            ShowFloatingTip(pages == 0
                ? $"当前没有批注，已原样另存：{dialog.FileName}"
                : $"已另存为 PDF（{pages} 页批注）：{dialog.FileName}",
                iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            App.Log("另存为 PDF", ex);
            ShowFloatingTip("另存失败：" + ex.Message, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
        }
    }

    private async void SaveAsWord_Click(object sender, RoutedEventArgs e)
    {
        if (!HasOpenDocument("另存为 Word"))
            return;
        var dialog = new SaveFileDialog
        {
            Filter = "Word 文档 (*.docx)|*.docx",
            Title = "另存为 Word",
            DefaultExt = ".docx",
            FileName = _viewModel.PdfName + ".docx"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            int pages = await _viewModel.ExportWordAsync(dialog.FileName);
            ShowFloatingTip($"已另存为 Word（{pages} 页，带批注）：{dialog.FileName}",
                iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            App.Log("另存为 Word", ex);
            ShowFloatingTip("另存失败：" + ex.Message, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
        }
    }

    private void ConvertExport_Click(object sender, RoutedEventArgs e)
    {
        if (!HasOpenDocument("转换与导出"))
            return;
        new ConvertExportWindow(_viewModel) { Owner = this }.ShowDialog();
    }

    private void SaveAsUInk_Click(object sender, RoutedEventArgs e) => SaveAsUInkFlow(null);

    private void SaveAsUInk11_Click(object sender, RoutedEventArgs e) => SaveAsUInkFlow(UInkSerializer.Version11);

    private async void SaveAsUInkFlow(int? forcedVersion)
    {
        if (!HasOpenDocument("另存 UInk"))
            return;
        int strokeCount = 0;
        int shapeCount = 0;
        foreach (var page in _viewModel.Pages)
        {
            strokeCount += page.Strokes.Count;
            shapeCount += page.Shapes.Count;
        }
        bool only11 = forcedVersion == UInkSerializer.Version11;
        var dialog = new SaveFileDialog
        {
            Filter = only11
                ? "UInk 1.1（新标准） (*.uink)|*.uink"
                : UInkSerializer.SaveFilter,
            FilterIndex = 1,
            Title = only11 ? "另存为 UInk 1.1" : "另存为 UInk 墨迹",
            DefaultExt = UInkSerializer.FileExtension,
            FileName = _viewModel.SuggestUInkFileName()
        };
        if (dialog.ShowDialog(this) != true)
            return;
        if (_viewModel.RequiresUInkOverwriteConfirmation(dialog.FileName))
        {
            var confirm = MessageBox.Show(this,
                "当前 UInk 含有未知内容或回退显示的内容，直接覆盖源文件可能丢失这些内容。\n\n建议另存为新文件。仍要覆盖源文件吗？",
                "覆盖确认", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes)
                return;
        }
        try
        {
            int formatVersion = forcedVersion ?? UInkSerializer.VersionFromFilterIndex(dialog.FilterIndex);
            await _viewModel.SaveUInkPackageAsync(dialog.FileName, formatVersion);
            string extraPart = shapeCount > 0 ? $"、{shapeCount} 个图形" : "";
            string inkPart = strokeCount == 0 && shapeCount == 0 ? "整个 PDF（暂无墨迹）" : $"整个 PDF + {strokeCount} 笔墨迹{extraPart}";
            ShowFloatingTip($"已另存 {inkPart}（{UInkSerializer.VersionLabel(formatVersion)}）：{dialog.FileName}",
                iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            App.Log("另存为 UInk", ex);
            ShowFloatingTip("另存失败：" + ex.Message, iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Error);
        }
    }

    private async void OpenUInk_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "UInk 墨迹 (*.uink)|*.uink|所有文件 (*.*)|*.*",
            Title = "打开 UInk（白板）"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        await _viewModel.OpenUInkFile(dialog.FileName);
    }
}
