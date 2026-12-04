using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using KillerPdf.Engine.Documents;
using KillerPdf.Engine.Fonts;
using SchoolPdf.Services;

namespace SchoolPdf.Features.Conversion;

public enum StructuredExportKind
{
    Word,
    Excel,
    PowerPoint,
    Html,
    Markdown,
    PlainText,
    Json,
    Epub,
    PageImages
}

public sealed record ExportFile(byte[] Bytes, string Extension, string Filter);

/// <summary>把 PDF 转成 Word/Excel/PPT/HTML/Markdown/文本/JSON/EPUB，并负责表格提取。</summary>
public static class PdfExportService
{
    public static ExportFile Export(byte[] pdfBytes, StructuredExportKind kind,
        OcrDocumentResult? ocr, IReadOnlyList<int>? pageIndexes,
        CancellationToken cancellationToken = default)
    {
        var format = kind switch
        {
            StructuredExportKind.Word => PdfStructuredExportFormat.WordDocument,
            StructuredExportKind.Excel => PdfStructuredExportFormat.Spreadsheet,
            StructuredExportKind.PowerPoint => PdfStructuredExportFormat.Presentation,
            StructuredExportKind.Html => PdfStructuredExportFormat.Html,
            StructuredExportKind.Markdown => PdfStructuredExportFormat.Markdown,
            StructuredExportKind.PlainText => PdfStructuredExportFormat.PlainText,
            StructuredExportKind.Json => PdfStructuredExportFormat.Json,
            StructuredExportKind.Epub => PdfStructuredExportFormat.Epub,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        byte[] source = ocr is not null && ocr.HasAnyText
            ? OcrService.WriteSearchablePdf(pdfBytes, ocr)
            : pdfBytes;
        PdfDocument document = PdfDocument.Open(source);
        byte[] bytes = PdfStructuredExport.Export(document, format, pageIndexes,
            cancellationToken: cancellationToken);
        return new ExportFile(bytes, ExtensionOf(kind), FilterOf(kind));
    }

    public static string ExtensionOf(StructuredExportKind kind) => kind switch
    {
        StructuredExportKind.Word => ".docx",
        StructuredExportKind.Excel => ".xlsx",
        StructuredExportKind.PowerPoint => ".pptx",
        StructuredExportKind.Html => ".html",
        StructuredExportKind.Markdown => ".md",
        StructuredExportKind.PlainText => ".txt",
        StructuredExportKind.Json => ".json",
        StructuredExportKind.Epub => ".epub",
        StructuredExportKind.PageImages => ".png",
        _ => ".bin"
    };

    public static string FilterOf(StructuredExportKind kind) => kind switch
    {
        StructuredExportKind.Word => "Word 文档 (*.docx)|*.docx",
        StructuredExportKind.Excel => "Excel 工作簿 (*.xlsx)|*.xlsx",
        StructuredExportKind.PowerPoint => "PowerPoint 演示文稿 (*.pptx)|*.pptx",
        StructuredExportKind.Html => "HTML 网页 (*.html)|*.html",
        StructuredExportKind.Markdown => "Markdown (*.md)|*.md",
        StructuredExportKind.PlainText => "纯文本 (*.txt)|*.txt",
        StructuredExportKind.Json => "JSON (*.json)|*.json",
        StructuredExportKind.Epub => "EPUB 电子书 (*.epub)|*.epub",
        StructuredExportKind.PageImages => "PNG 图片 (*.png)|*.png",
        _ => "所有文件 (*.*)|*.*"
    };

    public static string LabelOf(StructuredExportKind kind) => kind switch
    {
        StructuredExportKind.Word => "Word 文档（可编辑）",
        StructuredExportKind.Excel => "Excel 工作簿（表格/文字）",
        StructuredExportKind.PowerPoint => "PowerPoint 演示文稿",
        StructuredExportKind.Html => "HTML 网页",
        StructuredExportKind.Markdown => "Markdown",
        StructuredExportKind.PlainText => "纯文本",
        StructuredExportKind.Json => "JSON",
        StructuredExportKind.Epub => "EPUB 电子书",
        StructuredExportKind.PageImages => "页面图片（每页 PNG）",
        _ => kind.ToString()
    };

    /// <summary>自动发现当前页的规则表格（复用 KillerPDF 的路径聚类思路）。</summary>
    public static IReadOnlyList<PdfExtractedTable> DetectTables(byte[] pdfBytes, int pageIndex,
        CancellationToken cancellationToken = default)
    {
        var document = PdfDocument.Open(pdfBytes);
        PdfPageContent page = new PdfPageContentReader(document).Read(pageIndex, cancellationToken);
        if (page.Paths.Count > 2048) return [];

        var regions = new List<PdfContentBounds>();
        foreach (PdfExtractedPath path in page.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (path.IsClippingPath || path.PaintOperator is not ("S" or "s")) continue;
            PdfContentBounds bounds = path.BoundingBox;
            for (int index = 0; index < regions.Count; index++)
            {
                PdfContentBounds other = regions[index];
                if (bounds.Left > other.Right + 0.75 || bounds.Right < other.Left - 0.75
                    || bounds.Bottom > other.Top + 0.75 || bounds.Top < other.Bottom - 0.75) continue;
                bounds = new PdfContentBounds(
                    Math.Min(bounds.Left, other.Left), Math.Min(bounds.Bottom, other.Bottom),
                    Math.Max(bounds.Right, other.Right), Math.Max(bounds.Top, other.Top));
                regions.RemoveAt(index);
                index = -1;
            }
            regions.Add(bounds);
        }

        var tables = new List<PdfExtractedTable>();
        foreach (PdfContentBounds region in regions.OrderByDescending(region => region.Top))
        {
            if (region.Width <= 0 || region.Height <= 0) continue;
            PdfTableExtractionResult result = PdfTableExtractor.Extract(document, pageIndex,
                new(region.Left - 0.75, region.Bottom - 0.75, region.Right + 0.75, region.Top + 0.75),
                cancellationToken);
            if (result.Table is { } table && (table.RowCount > 1 || table.ColumnCount > 1))
                tables.Add(table);
        }
        return tables;
    }

    public static byte[] ExportTable(PdfExtractedTable table, bool csv,
        IReadOnlyDictionary<(int Row, int Column), string>? edits = null)
    {
        PdfExtractedTable corrected = table;
        if (edits is not null)
        {
            foreach (var ((row, column), text) in edits)
            {
                if (row < 0 || row >= corrected.RowCount || column < 0 || column >= corrected.ColumnCount)
                    continue;
                corrected = corrected.WithCellText(row, column, text ?? string.Empty);
            }
        }
        return PdfTableExport.Export(corrected, csv ? PdfTableExportFormat.Csv : PdfTableExportFormat.Xlsx);
    }
}
