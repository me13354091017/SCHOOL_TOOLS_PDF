using System;
using System.Collections.Generic;
using System.Linq;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SchoolPdf.Models;
using SchoolPdf.Services;

namespace SchoolPdf.Controls;

/// <summary>打印预览：打印机/页码范围/份数/方向/颜色/缩放/质量，右侧按页预览。
/// 页面栅格来自原始 PDF + 矢量墨迹，打印前不会改原文件。</summary>
public partial class PrintPreviewWindow : Window
{
    private readonly PdfRenderService _pdf;
    private readonly IReadOnlyList<PageModel> _pages;
    private readonly int _initialPage;
    private readonly string _documentName;
    private readonly List<PrintQueue> _queues = [];
    private LocalPrintServer? _server;
    private int _previewIndex;
    private int _previewGeneration;
    private bool _printing;

    public PrintPreviewWindow(PdfRenderService pdf, IReadOnlyList<PageModel> pages,
        int currentPageIndex, string documentName)
    {
        InitializeComponent();
        _pdf = pdf;
        _pages = pages;
        _documentName = string.IsNullOrWhiteSpace(documentName) ? "PDF" : documentName;
        _initialPage = Math.Clamp(currentPageIndex, 0, Math.Max(0, pages.Count - 1));
        _previewIndex = _initialPage;
        Title = $"打印预览 - {_documentName}";
        Loaded += PrintPreviewWindow_Loaded;
        Closed += (_, _) =>
        {
            try { _server?.Dispose(); } catch { }
        };
    }

    private async void PrintPreviewWindow_Loaded(object sender, RoutedEventArgs e)
    {
        LoadPrinters();
        UpdateRangeUi();
        UpdatePreviewButtons();
        await RefreshPreviewAsync();
    }

    private void LoadPrinters()
    {
        try
        {
            _server = new LocalPrintServer();
            _queues.AddRange(_server.GetPrintQueues(
                [EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections]));
            PrinterCombo.ItemsSource = _queues;
            PrintQueue? defaultQueue = null;
            try { defaultQueue = LocalPrintServer.GetDefaultPrintQueue(); } catch { }
            PrinterCombo.SelectedItem = _queues.FirstOrDefault(q =>
                defaultQueue is not null && q.FullName == defaultQueue.FullName)
                ?? _queues.FirstOrDefault();
            if (_queues.Count == 0)
                PrintStatus.Text = "未检测到打印机。";
        }
        catch (Exception ex)
        {
            PrintStatus.Text = "读取打印机失败：" + ex.Message;
        }
    }

    private void PrinterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;
        _ = RefreshPreviewAsync();
    }

    private void RangeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;
        UpdateRangeUi();
    }

    private void PreviewOption_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;
        _ = RefreshPreviewAsync();
    }

    private void UpdateRangeUi()
    {
        if (RangeBox is null)
            return;
        RangeBox.IsEnabled = RangeCombo.SelectedIndex == 2;
        if (RangeCombo.SelectedIndex == 1)
            _previewIndex = _initialPage;
        UpdatePreviewButtons();
    }

    private void PrevPage_Click(object sender, RoutedEventArgs e) => GoPreviousPage();

    private void NextPage_Click(object sender, RoutedEventArgs e) => GoNextPage();

    private void PreviewHost_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_pages.Count <= 1)
            return;
        if (e.Delta < 0)
            GoNextPage();
        else if (e.Delta > 0)
            GoPreviousPage();
        e.Handled = true;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.PageDown:
            case Key.Right:
            case Key.Down:
                GoNextPage();
                e.Handled = true;
                break;
            case Key.PageUp:
            case Key.Left:
            case Key.Up:
                GoPreviousPage();
                e.Handled = true;
                break;
            case Key.Home:
                GoToPage(0);
                e.Handled = true;
                break;
            case Key.End:
                GoToPage(_pages.Count - 1);
                e.Handled = true;
                break;
        }
    }

    private void GoPreviousPage() => GoToPage(_previewIndex - 1);

    private void GoNextPage() => GoToPage(_previewIndex + 1);

    private void GoToPage(int index)
    {
        if (_pages.Count == 0)
            return;
        index = Math.Clamp(index, 0, _pages.Count - 1);
        if (index == _previewIndex)
            return;
        _previewIndex = index;
        UpdatePreviewButtons();
        _ = RefreshPreviewAsync();
    }

    private void UpdatePreviewButtons()
    {
        PageLabel.Text = _pages.Count == 0 ? "0 / 0" : $"{_previewIndex + 1} / {_pages.Count}";
        PrevPageButton.IsEnabled = _previewIndex > 0;
        NextPageButton.IsEnabled = _previewIndex < _pages.Count - 1;
    }

    private async Task RefreshPreviewAsync()
    {
        if (_pages.Count == 0)
        {
            PreviewStatus.Text = "没有可打印的页面。";
            return;
        }
        int generation = ++_previewGeneration;
        int pageIndex = _previewIndex;
        PreviewStatus.Text = "正在生成预览…";
        PreviewImage.Source = null;
        try
        {
            bool gray = ColorCombo.SelectedIndex == 1;
            await Dispatcher.Yield(DispatcherPriority.Background);
            BitmapSource bitmap = PrintPageRenderer.Render(
                _pdf, _pages[pageIndex], PrintPageRenderer.PreviewDpi, true, gray);
            if (generation != _previewGeneration || pageIndex != _previewIndex)
                return;
            PreviewImage.Source = bitmap;
            PreviewStatus.Text = string.Empty;
        }
        catch (Exception ex)
        {
            if (generation == _previewGeneration)
                PreviewStatus.Text = "预览失败：" + ex.Message;
        }
    }

    private async void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_printing)
            return;
        if (PrinterCombo.SelectedItem is not PrintQueue queue)
        {
            MessageBox.Show(this, "请先选择打印机。", "打印", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(CopiesBox.Text.Trim(), out int copies) || copies < 1 || copies > 999)
        {
            MessageBox.Show(this, "份数请输入 1–999 之间的整数。", "打印", MessageBoxButton.OK, MessageBoxImage.Warning);
            CopiesBox.Focus();
            return;
        }
        List<int> selected;
        try
        {
            selected = ResolvePages();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "页面范围", MessageBoxButton.OK, MessageBoxImage.Warning);
            RangeBox.Focus();
            return;
        }
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "页面范围里没有可打印的页。", "打印", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _printing = true;
        PrintButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        PrintStatus.Text = "正在准备打印机…";
        PrintRasterDocument? raster = null;
        try
        {
            double dpi = QualityCombo.SelectedIndex == 1
                ? PrintPageRenderer.HighPrintDpi
                : PrintPageRenderer.StandardPrintDpi;
            bool gray = ColorCombo.SelectedIndex == 1;
            int scaleMode = ScaleCombo.SelectedIndex == 1
                ? PrintPagePlacement.ActualSize
                : PrintPagePlacement.FitToPage;

            var ticket = BuildTicket(queue, copies, selected[0]);
            var dialog = new PrintDialog { PrintQueue = queue, PrintTicket = ticket };
            (double areaW, double areaH) = PrintableArea(dialog, queue, ticket);

            raster = new PrintRasterDocument(scaleMode) { PageSize = new Size(areaW, areaH) };
            for (int i = 0; i < selected.Count; i++)
            {
                int pageIndex = selected[i];
                PrintStatus.Text = $"正在生成打印页面 {i + 1} / {selected.Count}（第 {pageIndex + 1} 页）…";
                await Dispatcher.Yield(DispatcherPriority.Background);
                BitmapSource bitmap = PrintPageRenderer.Render(
                    _pdf, _pages[pageIndex], dpi, applyPageRotation: true, grayscale: gray);
                raster.Add(bitmap);
            }

            PrintStatus.Text = "正在发送到打印机…";
            await Dispatcher.Yield(DispatcherPriority.Background);
            dialog.PrintDocument(raster, "SCHOOL_TOOLS_PDF - " + _documentName);
            PrintStatus.Text = $"已发送 {selected.Count} 页到打印机。";
            MessageBox.Show(this, $"已发送 {selected.Count} 页到打印机。", "打印",
                MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            PrintStatus.Text = "打印失败：" + ex.Message;
            MessageBox.Show(this, "打印失败：" + ex.Message, "打印",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            raster?.Dispose();
            _printing = false;
            PrintButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
        }
    }

    private PrintTicket BuildTicket(PrintQueue queue, int copies, int firstPage)
    {
        PrintTicket baseTicket = queue.UserPrintTicket ?? queue.DefaultPrintTicket ?? new PrintTicket();
        PrintTicket ticket = baseTicket.Clone();
        ticket.CopyCount = copies;

        PageOrientation orientation = OrientationCombo.SelectedIndex switch
        {
            1 => PageOrientation.Portrait,
            2 => PageOrientation.Landscape,
            _ => IsLandscape(_pages[firstPage]) ? PageOrientation.Landscape : PageOrientation.Portrait
        };
        ticket.PageOrientation = orientation;
        if (ColorCombo.SelectedIndex == 1)
        {
            try { ticket.OutputColor = OutputColor.Grayscale; } catch { /* 驱动不支持就按彩色位图发送 */ }
        }
        try
        {
            return queue.MergeAndValidatePrintTicket(baseTicket, ticket).ValidatedPrintTicket;
        }
        catch
        {
            return ticket;
        }
    }

    private bool IsLandscape(PageModel page)
    {
        var (w, h) = _pdf.GetPageSizePoints(page.PageIndex);
        if (page.Rotation is 90 or 270)
            (w, h) = (h, w);
        return w > h;
    }

    private static (double Width, double Height) PrintableArea(
        PrintDialog dialog, PrintQueue queue, PrintTicket ticket)
    {
        if (dialog.PrintableAreaWidth > 1 && dialog.PrintableAreaHeight > 1)
            return (dialog.PrintableAreaWidth, dialog.PrintableAreaHeight);
        try
        {
            PrintCapabilities caps = queue.GetPrintCapabilities(ticket);
            if (caps.PageImageableArea is { } area &&
                area.ExtentWidth > 1 && area.ExtentHeight > 1)
                return (area.ExtentWidth, area.ExtentHeight);
        }
        catch { }
        return (816, 1056);   // A4 纵向 96 DPI 兜底
    }

    private List<int> ResolvePages()
    {
        if (RangeCombo.SelectedIndex == 1)
            return [_previewIndex];
        if (RangeCombo.SelectedIndex == 0)
            return Enumerable.Range(0, _pages.Count).ToList();

        var result = new List<int>();
        string text = RangeBox.Text.Trim();
        if (text.Length == 0)
            throw new InvalidOperationException("请输入页码范围，例如 1-3,5,8-10。");
        foreach (string raw in text.Replace('，', ',').Replace('、', ',').Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string part = raw.Trim();
            if (part.Length == 0)
                continue;
            int dash = part.IndexOf('-', StringComparison.Ordinal);
            if (dash < 0)
            {
                AddPage(result, part);
                continue;
            }
            string left = part[..dash].Trim();
            string right = part[(dash + 1)..].Trim();
            int start = left.Length == 0 ? 1 : ParsePage(left);
            int end = right.Length == 0 ? _pages.Count : ParsePage(right);
            if (start > end)
                (start, end) = (end, start);
            for (int i = start; i <= end; i++)
                AddPage(result, i.ToString());
        }
        return result.Distinct().OrderBy(i => i).ToList();
    }

    private int ParsePage(string value)
    {
        if (!int.TryParse(value, out int page))
            throw new InvalidOperationException($"页码「{value}」不是数字。");
        return page;
    }

    private void AddPage(List<int> pages, string value)
    {
        int page = ParsePage(value);
        if (page < 1 || page > _pages.Count)
            throw new InvalidOperationException($"第 {page} 页超出范围（共 {_pages.Count} 页）。");
        pages.Add(page - 1);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
