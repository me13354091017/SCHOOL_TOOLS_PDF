using System.Linq;
using System.Windows;
using System.Windows.Input;
using SchoolPdf.Controls;

namespace SchoolPdf;

/// <summary>打印入口：生成预览前先把正在写的湿墨收进页模型，保证预览与打印都包含刚写的批注。</summary>
public partial class MainWindow
{
    private void PrintPdf_Click(object sender, RoutedEventArgs e) => OpenPrintPreview();

    private void PrintCommand_Executed(object sender, ExecutedRoutedEventArgs e) => OpenPrintPreview();

    private void OpenPrintPreview()
    {
        if (!HasOpenDocument("打印"))
            return;
        PrepareInkForSave();
        var window = new PrintPreviewWindow(
            _viewModel.PdfRender,
            _viewModel.Pages.ToList(),
            _viewModel.CurrentPage - 1,
            _viewModel.PdfName)
        {
            Owner = this
        };
        window.ShowDialog();
    }
}
