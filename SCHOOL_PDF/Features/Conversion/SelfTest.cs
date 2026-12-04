using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using KillerPdf.Engine.Documents;
using SchoolPdf.Features.Conversion.Office;
using SchoolPdf.Services;

namespace SchoolPdf.Features.Conversion;

/// <summary>无人值守自检：在 Windows 构建机上跑 OCR、可搜索 PDF、全部导出格式与 Office 回转。</summary>
internal static class SelfTest
{
    internal static int Run(string pdfPath, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var log = new StringBuilder();
        string logPath = Path.Combine(outputDirectory, "self-test.log");
        int failures = 0;
        var finished = new ManualResetEventSlim(false);

        void Flush() => File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);

        void Check(string name, Action action)
        {
            try
            {
                action();
                log.AppendLine("PASS  " + name);
            }
            catch (Exception ex)
            {
                failures++;
                log.AppendLine("FAIL  " + name + " :: " + ex.GetType().Name + ": " + ex.Message);
            }
            Flush();
        }

        var watchdog = new Thread(() =>
        {
            if (finished.Wait(TimeSpan.FromMinutes(3))) return;
            log.AppendLine("TIMEOUT 自检超过 3 分钟，已强制退出。最后一步见上方。");
            Flush();
            Environment.Exit(3);
        }) { IsBackground = true, Name = "SelfTest watchdog" };
        watchdog.Start();

        byte[] pdfBytes = File.ReadAllBytes(pdfPath);
        using var renderer = new PdfRenderService();
        renderer.OpenDocument(pdfPath);

        OcrDocumentResult? ocr = null;
        Check("OCR 第 1 页", () =>
        {
            ocr = OcrService.RecognizeAsync(renderer, pdfBytes, [0], "chi_sim+eng",
                null, CancellationToken.None).GetAwaiter().GetResult();
            if (ocr is null || !ocr.HasAnyText)
                throw new InvalidOperationException("没有识别到任何文字。");
        });

        byte[]? searchable = null;
        Check("保存可搜索 PDF", () =>
        {
            if (ocr is null) throw new InvalidOperationException("OCR 未完成。");
            searchable = OcrService.WriteSearchablePdf(pdfBytes, ocr);
            string path = Path.Combine(outputDirectory, "searchable.pdf");
            File.WriteAllBytes(path, searchable);
            var document = PdfDocument.Open(searchable);
            string text = Encoding.UTF8.GetString(
                PdfStructuredExport.Export(document, PdfStructuredExportFormat.PlainText));
            if (!text.Contains(ocr.Pages[0].Lines.First(line => !string.IsNullOrWhiteSpace(line.Text)).Text.Trim(),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("可搜索 PDF 中没有找回 OCR 文字。");
        });

        foreach (StructuredExportKind kind in Enum.GetValues<StructuredExportKind>())
        {
            if (kind == StructuredExportKind.PageImages) continue;
            Check("导出 " + PdfExportService.LabelOf(kind), () =>
            {
                var file = PdfExportService.Export(pdfBytes, kind, ocr, [0]);
                if (file.Bytes.Length < 32) throw new InvalidOperationException("导出文件为空。");
                if (kind is StructuredExportKind.Word or StructuredExportKind.Excel
                    or StructuredExportKind.PowerPoint or StructuredExportKind.Epub
                    && !(file.Bytes[0] == (byte)'P' && file.Bytes[1] == (byte)'K'))
                    throw new InvalidOperationException("Office/EPUB 输出不是 ZIP 包。");
                if (kind == StructuredExportKind.Html
                    && !Encoding.UTF8.GetString(file.Bytes).Contains("<html", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("HTML 输出缺少 html 根元素。");
                File.WriteAllBytes(Path.Combine(outputDirectory, "export" + file.Extension), file.Bytes);
            });
        }

        Check("导出页面图片", () =>
        {
            var (widthPoints, heightPoints) = renderer.GetPageSizePoints(0);
            int width = Math.Max(80, (int)Math.Round(widthPoints * 150 / 72));
            int height = Math.Max(80, (int)Math.Round(heightPoints * 150 / 72));
            byte[]? pixels = renderer.RenderPagePixels(0, width, height);
            if (pixels is null) throw new InvalidOperationException("页面渲染失败。");
            byte[] png = OcrService.EncodePng(pixels, width, height);
            if (png.Length < 8 || png[1] != (byte)'P' || png[2] != (byte)'N' || png[3] != (byte)'G')
                throw new InvalidOperationException("PNG 文件头不正确。");
            File.WriteAllBytes(Path.Combine(outputDirectory, "page.png"), png);
        });

        Check("表格识别", () =>
        {
            _ = PdfExportService.DetectTables(pdfBytes, 0);
        });

        Check("Word 文档回转 PDF", () =>
        {
            string docx = Path.Combine(outputDirectory, "export.docx");
            if (!File.Exists(docx)) throw new InvalidOperationException("缺少 Word 导出文件。");
            byte[] converted = OfficeConversion.ToPdf(docx);
            if (converted.Length < 100 || !Encoding.ASCII.GetString(converted, 0, 5).StartsWith("%PDF"))
                throw new InvalidOperationException("Word 转 PDF 输出无效。");
            File.WriteAllBytes(Path.Combine(outputDirectory, "docx-roundtrip.pdf"), converted);
        });

        Check("Excel 工作簿回转 PDF", () =>
        {
            string xlsx = Path.Combine(outputDirectory, "export.xlsx");
            if (!File.Exists(xlsx)) throw new InvalidOperationException("缺少 Excel 导出文件。");
            byte[] converted = OfficeConversion.ToPdf(xlsx);
            if (converted.Length < 100 || !Encoding.ASCII.GetString(converted, 0, 5).StartsWith("%PDF"))
                throw new InvalidOperationException("Excel 转 PDF 输出无效。");
            File.WriteAllBytes(Path.Combine(outputDirectory, "xlsx-roundtrip.pdf"), converted);
        });

        finished.Set();
        log.AppendLine(failures == 0 ? "SELFTEST OK" : "SELFTEST FAILED: " + failures);
        Flush();
        Console.WriteLine(log.ToString());
        return failures == 0 ? 0 : 1;
    }
}
