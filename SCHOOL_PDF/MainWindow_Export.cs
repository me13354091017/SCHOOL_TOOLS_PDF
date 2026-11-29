using System;
using System.IO;
using System.Windows;
using Microsoft.Win32;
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

    private void SaveAsUInk_Click(object sender, RoutedEventArgs e)
    {
        if (!HasOpenDocument("另存 UInk"))
            return;
        int strokeCount = 0;
        foreach (var page in _viewModel.Pages)
            strokeCount += page.Strokes.Count;
        if (strokeCount == 0)
        {
            ShowFloatingTip("这份文档还没有批注，先写两笔再另存。",
                iNKORE.UI.WPF.Modern.Controls.InfoBarSeverity.Warning);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "UInk 墨迹 (*.uink)|*.uink",
            Title = "另存为 UInk 墨迹",
            DefaultExt = UInkSerializer.FileExtension,
            FileName = UInkSerializer.SuggestFileName(_viewModel.PdfName)
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            File.WriteAllBytes(dialog.FileName, UInkSerializer.Build(_viewModel.Pages, _viewModel.PdfName));
            ShowFloatingTip($"已另存 {strokeCount} 笔墨迹（UInk v10，ICC-CE 可直接打开）：{dialog.FileName}",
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
