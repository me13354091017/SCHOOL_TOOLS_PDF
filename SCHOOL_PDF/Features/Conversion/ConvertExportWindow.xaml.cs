using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KillerPdf.Engine.Documents;
using Microsoft.Win32;
using SchoolPdf.Features.Conversion.Office;
using SchoolPdf.ViewModels;

namespace SchoolPdf.Features.Conversion;

public partial class ConvertExportWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly ObservableCollection<OcrLine> _ocrLines = [];
    private byte[]? _pdfBytes;
    private OcrDocumentResult? _ocr;
    private PdfExtractedTable? _table;
    private DataTable? _tableData;
    private string? _officePath;

    private sealed record ExportFormatItem(StructuredExportKind Kind, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record TableItem(PdfExtractedTable Table, string Label)
    {
        public override string ToString() => Label;
    }

    public ConvertExportWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        OcrGrid.ItemsSource = _ocrLines;

        foreach (StructuredExportKind kind in Enum.GetValues<StructuredExportKind>())
            ExportFormatBox.Items.Add(new ExportFormatItem(kind, PdfExportService.LabelOf(kind)));
        ExportFormatBox.SelectedIndex = 0;

        Loaded += async (_, _) => await LoadDocumentAsync();
    }

    private async Task LoadDocumentAsync()
    {
        try
        {
            OcrStatusText.Text = "正在读取 PDF…";
            _pdfBytes = await Task.Run(() => _viewModel.PdfRender.ExtractDocumentBytes());
            OcrStatusText.Text = $"已载入 {_viewModel.Pages.Count} 页，可以开始识别。";
        }
        catch (Exception ex)
        {
            OcrStatusText.Text = "读取 PDF 失败：" + ex.Message;
            StartOcrButton.IsEnabled = false;
            ExportButton.IsEnabled = false;
            DetectTableButton.IsEnabled = false;
        }
    }

    private bool EnsureDocument()
    {
        if (_pdfBytes is { Length: > 0 } && _viewModel.Pages.Count > 0) return true;
        MessageBox.Show(this, "还没有打开 PDF。", "转换与导出", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private IReadOnlyList<int> SelectedPages(bool currentOnly)
        => currentOnly
            ? [Math.Clamp(_viewModel.CurrentPage - 1, 0, Math.Max(0, _viewModel.Pages.Count - 1))]
            : Enumerable.Range(0, _viewModel.Pages.Count).ToArray();

    private string BaseName =>
        string.IsNullOrWhiteSpace(_viewModel.PdfName) ? "document" : _viewModel.PdfName.Trim();

    private async void StartOcr_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureDocument()) return;
        string language = (OcrLanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "chi_sim+eng";
        var pages = SelectedPages(CurrentPageOnlyOcr.IsChecked == true);
        SetBusy(true, "正在识别…");

        try
        {
            var progress = new Progress<(int Done, int Total, string Message)>(p =>
            {
                OcrProgress.Maximum = Math.Max(1, p.Total);
                OcrProgress.Value = p.Done;
                OcrStatusText.Text = p.Message;
            });
            _ocr = await OcrService.RecognizeAsync(_viewModel.PdfRender, _pdfBytes!, pages,
                language, progress, CancellationToken.None);

            _ocrLines.Clear();
            foreach (var page in _ocr.Pages.OrderBy(page => page.PageIndex))
                foreach (var line in page.Lines.OrderBy(line => line.Sequence))
                    _ocrLines.Add(line);

            int wordCount = _ocrLines.Count(line => !string.IsNullOrWhiteSpace(line.Text));
            OcrStatusText.Text = wordCount == 0
                ? "没有识别到文字。请确认页面不是空白，或换一种语言再试。"
                : $"识别完成：{_ocr.Pages.Count} 页、{wordCount} 行。可直接在上表校对。";
        }
        catch (Exception ex)
        {
            OcrStatusText.Text = "识别失败：" + ex.Message;
            MessageBox.Show(this, "OCR 失败：\n" + ex.Message, "OCR", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void SetBusy(bool busy, string? message)
    {
        StartOcrButton.IsEnabled = !busy;
        SaveSearchablePdfButton.IsEnabled = !busy;
        ExportOcrTextButton.IsEnabled = !busy;
        ExportOcrMarkdownButton.IsEnabled = !busy;
        ExportButton.IsEnabled = !busy;
        DetectTableButton.IsEnabled = !busy;
        ConvertOfficeButton.IsEnabled = !busy;
        if (message is not null) OcrStatusText.Text = message;
    }

    private void CommitOcrEdits() => OcrGrid.CommitEdit(DataGridEditingUnit.Row, true);

    private async void SaveSearchablePdf_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureDocument()) return;
        if (_ocr is null || !_ocr.HasAnyText)
        {
            MessageBox.Show(this, "请先完成 OCR 识别，并在表格里校对文字。", "可搜索 PDF",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        CommitOcrEdits();
        var dialog = new SaveFileDialog
        {
            Filter = "PDF 文件 (*.pdf)|*.pdf",
            Title = "保存可搜索 PDF",
            DefaultExt = ".pdf",
            FileName = BaseName + "-可搜索.pdf"
        };
        if (dialog.ShowDialog(this) != true) return;

        SetBusy(true, "正在写入文字层…");
        try
        {
            byte[] bytes = await Task.Run(() => OcrService.WriteSearchablePdf(_pdfBytes!, _ocr));
            await File.WriteAllBytesAsync(dialog.FileName, bytes);
            OcrStatusText.Text = "已保存可搜索 PDF：" + dialog.FileName;
        }
        catch (Exception ex)
        {
            OcrStatusText.Text = "保存失败：" + ex.Message;
            MessageBox.Show(this, "保存可搜索 PDF 失败：\n" + ex.Message, "可搜索 PDF",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false, null); }
    }

    private async void ExportOcrText_Click(object sender, RoutedEventArgs e) => await ExportOcrAsync(false);
    private async void ExportOcrMarkdown_Click(object sender, RoutedEventArgs e) => await ExportOcrAsync(true);

    private async Task ExportOcrAsync(bool markdown)
    {
        if (_ocr is null || !_ocr.HasAnyText)
        {
            MessageBox.Show(this, "请先完成 OCR 识别。", "导出文字", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        CommitOcrEdits();
        var dialog = new SaveFileDialog
        {
            Filter = markdown ? "Markdown (*.md)|*.md" : "纯文本 (*.txt)|*.txt",
            DefaultExt = markdown ? ".md" : ".txt",
            FileName = BaseName + (markdown ? "-OCR.md" : "-OCR.txt")
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            string text = OcrService.ExportText(_ocr, markdown);
            await File.WriteAllTextAsync(dialog.FileName, text);
            OcrStatusText.Text = "已导出：" + dialog.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出文字失败：\n" + ex.Message, "导出文字",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureDocument()) return;
        if (ExportFormatBox.SelectedItem is not ExportFormatItem item) return;
        var pages = SelectedPages(CurrentPageOnlyExport.IsChecked == true);

        if (item.Kind == StructuredExportKind.PageImages)
        {
            await ExportPageImagesAsync(pages);
            return;
        }

        if (item.Kind == StructuredExportKind.Word && _ocr is null)
        {
            var answer = MessageBox.Show(this,
                "当前还没有 OCR 结果。扫描件导出的 Word 可能没有可编辑文字，是否继续？",
                "文档导出", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = PdfExportService.FilterOf(item.Kind),
            DefaultExt = PdfExportService.ExtensionOf(item.Kind),
            FileName = BaseName + PdfExportService.ExtensionOf(item.Kind)
        };
        if (dialog.ShowDialog(this) != true) return;

        SetBusy(true, "正在导出…");
        try
        {
            var file = await Task.Run(() => PdfExportService.Export(_pdfBytes!, item.Kind,
                _ocr, pages));
            await File.WriteAllBytesAsync(dialog.FileName, file.Bytes);
            ExportStatusText.Text = $"已导出 {item.Label}：{dialog.FileName}";
        }
        catch (Exception ex)
        {
            ExportStatusText.Text = "导出失败：" + ex.Message;
            MessageBox.Show(this, "导出失败：\n" + ex.Message, "文档导出",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false, null); }
    }

    private async Task ExportPageImagesAsync(IReadOnlyList<int> pages)
    {
        var dialog = new OpenFolderDialog { Title = "选择页面图片导出文件夹" };
        if (dialog.ShowDialog(this) != true) return;
        string folder = Path.Combine(dialog.FolderName, BaseName + "-页面图片");
        SetBusy(true, "正在导出页面图片…");
        try
        {
            int count = 0;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(folder);
                foreach (int pageIndex in pages)
                {
                    var (widthPoints, heightPoints) = _viewModel.PdfRender.GetPageSizePoints(pageIndex);
                    double scale = 150.0 / 72.0;
                    int pixelWidth = Math.Max(80, Math.Min(5000, (int)Math.Round(widthPoints * scale)));
                    int pixelHeight = Math.Max(80, Math.Min(5000, (int)Math.Round(heightPoints * scale)));
                    byte[]? pixels = _viewModel.PdfRender.RenderPagePixels(pageIndex, pixelWidth, pixelHeight);
                    if (pixels is null) continue;
                    byte[] png = OcrService.EncodePng(pixels, pixelWidth, pixelHeight);
                    File.WriteAllBytes(Path.Combine(folder, $"第{pageIndex + 1:000}页.png"), png);
                    count++;
                }
            });
            ExportStatusText.Text = $"已导出 {count} 张页面图片：{folder}";
        }
        catch (Exception ex)
        {
            ExportStatusText.Text = "导出页面图片失败：" + ex.Message;
            MessageBox.Show(this, "导出页面图片失败：\n" + ex.Message, "文档导出",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false, null); }
    }

    private async void DetectTable_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureDocument()) return;
        int pageIndex = Math.Clamp(_viewModel.CurrentPage - 1, 0, _viewModel.Pages.Count - 1);
        TableStatusText.Text = "正在识别表格…";
        try
        {
            var tables = await Task.Run(() => PdfExportService.DetectTables(_pdfBytes!, pageIndex));
            TablePicker.Items.Clear();
            foreach (var table in tables)
                TablePicker.Items.Add(new TableItem(table,
                    $"第 {pageIndex + 1} 页 · {table.RowCount} 行 × {table.ColumnCount} 列"));
            if (TablePicker.Items.Count > 0)
            {
                TablePicker.SelectedIndex = 0;
                TableStatusText.Text = $"发现 {tables.Count} 个表格，可直接修改单元格。";
            }
            else
            {
                _table = null;
                _tableData = null;
                TableGrid.ItemsSource = null;
                TableStatusText.Text = "当前页没有识别到规则表格。";
            }
        }
        catch (Exception ex)
        {
            TableStatusText.Text = "识别失败：" + ex.Message;
        }
    }

    private void TablePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TablePicker.SelectedItem is not TableItem item) return;
        _table = item.Table;
        _tableData = new DataTable();
        for (int column = 0; column < item.Table.ColumnCount; column++)
            _tableData.Columns.Add("第" + (column + 1) + "列", typeof(string));
        for (int row = 0; row < item.Table.RowCount; row++)
        {
            var values = new object[item.Table.ColumnCount];
            for (int column = 0; column < item.Table.ColumnCount; column++)
                values[column] = item.Table.GetCell(row, column).Text;
            _tableData.Rows.Add(values);
        }
        TableGrid.ItemsSource = _tableData.DefaultView;
    }

    private Dictionary<(int Row, int Column), string>? CollectTableEdits()
    {
        if (_table is null || _tableData is null) return null;
        TableGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var edits = new Dictionary<(int Row, int Column), string>();
        for (int row = 0; row < _table.RowCount && row < _tableData.Rows.Count; row++)
            for (int column = 0; column < _table.ColumnCount; column++)
            {
                string original = _table.GetCell(row, column).Text;
                string current = _tableData.Rows[row][column]?.ToString() ?? string.Empty;
                if (!string.Equals(original, current, StringComparison.Ordinal))
                    edits[(row, column)] = current;
            }
        return edits;
    }

    private void ExportTableXlsx_Click(object sender, RoutedEventArgs e) => ExportTable(false);
    private void ExportTableCsv_Click(object sender, RoutedEventArgs e) => ExportTable(true);

    private void ExportTable(bool csv)
    {
        if (_table is null)
        {
            MessageBox.Show(this, "请先识别并选择一个表格。", "表格导出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = csv ? "CSV (*.csv)|*.csv" : "Excel 工作簿 (*.xlsx)|*.xlsx",
            DefaultExt = csv ? ".csv" : ".xlsx",
            FileName = BaseName + (csv ? "-表格.csv" : "-表格.xlsx")
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            byte[] bytes = PdfExportService.ExportTable(_table, csv, CollectTableEdits());
            File.WriteAllBytes(dialog.FileName, bytes);
            TableStatusText.Text = "已导出：" + dialog.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出表格失败：\n" + ex.Message, "表格导出",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PickOffice_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Word / Excel (*.docx;*.doc;*.xlsx;*.xls)|*.docx;*.doc;*.xlsx;*.xls|所有文件 (*.*)|*.*",
            Title = "选择 Word 或 Excel 文件"
        };
        if (dialog.ShowDialog(this) != true) return;
        _officePath = dialog.FileName;
        OfficePathBox.Text = dialog.FileName;
        OfficeStatusText.Text = "已选择文件，可以转换。";
    }

    private async void ConvertOffice_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_officePath) || !File.Exists(_officePath))
        {
            MessageBox.Show(this, "请先选择 Word 或 Excel 文件。", "Office 转 PDF",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Filter = "PDF 文件 (*.pdf)|*.pdf",
            DefaultExt = ".pdf",
            FileName = Path.GetFileNameWithoutExtension(_officePath) + ".pdf"
        };
        if (dialog.ShowDialog(this) != true) return;

        SetBusy(true, "正在转换…");
        OfficeStatusText.Text = "正在转换 " + Path.GetFileName(_officePath) + "…";
        try
        {
            string source = _officePath;
            string target = dialog.FileName;
            byte[] bytes = await Task.Run(() => OfficeConversion.ToPdf(source));
            await File.WriteAllBytesAsync(target, bytes);
            OfficeStatusText.Text = "转换成功：" + target;
            if (OpenAfterConvertCheck.IsChecked == true)
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            OfficeStatusText.Text = "转换失败：" + ex.Message;
            MessageBox.Show(this, "转换失败：\n" + ex.Message, "Office 转 PDF",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { SetBusy(false, null); }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
