using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KillerPdf.Engine.Documents;
using KillerPdf.Engine.Fonts;
using SchoolPdf.Services;
using Tesseract;
using TesseractRect = Tesseract.Rect;

namespace SchoolPdf.Features.Conversion;

/// <summary>一行 OCR 结果。Text 可在校对界面直接修改。</summary>
public sealed class OcrLine
{
    public int PageIndex { get; init; }
    public int Sequence { get; init; }
    public string Text { get; set; } = string.Empty;
    public double Confidence { get; init; }
    public PdfContentBounds Bounds { get; init; }
    public int PixelLeft { get; init; }
    public int PixelTop { get; init; }
    public int PixelRight { get; init; }
    public int PixelBottom { get; init; }

    public string PageLabel => (PageIndex + 1).ToString();
    public string ConfidenceLabel => (Confidence * 100).ToString("0.0") + "%";
}

/// <summary>一页 OCR 结果。</summary>
public sealed class OcrPageResult
{
    public int PageIndex { get; init; }
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    public List<OcrLine> Lines { get; } = [];
}

/// <summary>整份文档的 OCR 结果。</summary>
public sealed class OcrDocumentResult
{
    public string Language { get; init; } = "chi_sim+eng";
    public List<OcrPageResult> Pages { get; } = [];
    public int PageCount { get; init; }
    public bool HasAnyText => Pages.Any(page => page.Lines.Any(line => !string.IsNullOrWhiteSpace(line.Text)));

    public PdfOcrReview BuildReview()
    {
        var words = new List<PdfOcrWord>();
        foreach (var page in Pages)
        {
            int sequence = 0;
            foreach (var line in page.Lines)
            {
                string text = line.Text?.Trim() ?? string.Empty;
                if (text.Length == 0) continue;
                words.Add(new PdfOcrWord(
                    $"page-{line.PageIndex}-line-{sequence++}",
                    line.PageIndex,
                    sequence,
                    text,
                    text,
                    line.Bounds,
                    Math.Clamp(line.Confidence, 0, 1)));
            }
        }
        return new PdfOcrReview(words);
    }
}

/// <summary>用 Tesseract 做 OCR，并把像素坐标映射回 PDF 点坐标。</summary>
public static class OcrService
{
    public static string TessDataPath => Path.Combine(AppContext.BaseDirectory, "Resources", "Ocr");

    public static bool IsAvailable =>
        File.Exists(Path.Combine(TessDataPath, "eng.traineddata"))
        || File.Exists(Path.Combine(TessDataPath, "chi_sim.traineddata"));

    public static async Task<OcrDocumentResult> RecognizeAsync(
        PdfRenderService renderer,
        byte[] pdfBytes,
        IReadOnlyList<int> pageIndexes,
        string language,
        IProgress<(int Done, int Total, string Message)>? progress,
        CancellationToken cancellationToken)
    {
        if (pageIndexes.Count == 0)
            throw new InvalidOperationException("没有要识别的页面。");
        if (!IsAvailable)
            throw new InvalidOperationException("OCR 语言模型缺失，请重新安装完整版本。");

        return await Task.Run(() =>
        {
            var document = PdfDocument.Open(pdfBytes);
            var pageInfo = PdfPageInformation.Read(document);
            var result = new OcrDocumentResult
            {
                Language = language,
                PageCount = pageInfo.Count
            };

            using var engine = new TesseractEngine(TessDataPath, language, EngineMode.Default);
            engine.SetVariable("preserve_interword_spaces", "1");

            for (int position = 0; position < pageIndexes.Count; position++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int pageIndex = pageIndexes[position];
                if (pageIndex < 0 || pageIndex >= pageInfo.Count)
                    throw new ArgumentOutOfRangeException(nameof(pageIndexes));

                progress?.Report((position, pageIndexes.Count,
                    $"正在识别第 {pageIndex + 1} 页…"));

                var (widthPoints, heightPoints) = renderer.GetPageSizePoints(pageIndex);
                double scale = 200.0 / 72.0;
                int pixelWidth = Math.Max(80, Math.Min(3500, (int)Math.Round(widthPoints * scale)));
                int pixelHeight = Math.Max(80, Math.Min(3500, (int)Math.Round(heightPoints * scale)));
                byte[]? pixels = renderer.RenderPagePixels(pageIndex, pixelWidth, pixelHeight);
                if (pixels is null)
                    throw new InvalidOperationException($"第 {pageIndex + 1} 页渲染失败。");

                byte[] png = EncodePng(pixels, pixelWidth, pixelHeight);
                var pageResult = new OcrPageResult
                {
                    PageIndex = pageIndex,
                    PixelWidth = pixelWidth,
                    PixelHeight = pixelHeight
                };

                using var pix = Pix.LoadFromMemory(png);
                using var page = engine.Process(pix, PageSegMode.Auto);
                using var iterator = page.GetIterator();
                iterator.Begin();
                int sequence = 0;
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string text = iterator.GetText(PageIteratorLevel.TextLine)?.Trim() ?? string.Empty;
                    if (text.Length == 0) continue;
                    if (!iterator.TryGetBoundingBox(PageIteratorLevel.TextLine, out TesseractRect rect))
                        continue;
                    if (rect.Width <= 0 || rect.Height <= 0) continue;
                    int left = Math.Clamp(rect.X1, 0, pixelWidth);
                    int top = Math.Clamp(rect.Y1, 0, pixelHeight);
                    int right = Math.Clamp(rect.X2, 0, pixelWidth);
                    int bottom = Math.Clamp(rect.Y2, 0, pixelHeight);
                    if (right <= left || bottom <= top) continue;

                    double confidence = Math.Clamp(iterator.GetConfidence(PageIteratorLevel.TextLine) / 100.0, 0, 1);
                    pageResult.Lines.Add(new OcrLine
                    {
                        PageIndex = pageIndex,
                        Sequence = sequence++,
                        Text = text,
                        Confidence = confidence,
                        Bounds = MapBounds(left, top, right, bottom, pixelWidth, pixelHeight,
                            pageInfo[pageIndex]),
                        PixelLeft = left,
                        PixelTop = top,
                        PixelRight = right,
                        PixelBottom = bottom
                    });
                } while (iterator.Next(PageIteratorLevel.TextLine));

                result.Pages.Add(pageResult);
            }

            progress?.Report((pageIndexes.Count, pageIndexes.Count, "识别完成"));
            return result;
        }, cancellationToken);
    }

    /// <summary>把 OCR 校对结果写成可搜索 PDF（原页面 + 不可见文字层）。</summary>
    public static byte[] WriteSearchablePdf(byte[] pdfBytes, OcrDocumentResult ocr)
    {
        var document = PdfDocument.Open(pdfBytes);
        var font = LoadCjkFont();
        var pages = Enumerable.Range(0, ocr.PageCount).Select(index =>
        {
            var page = ocr.Pages.FirstOrDefault(item => item.PageIndex == index);
            if (page is null)
                return new PdfOcrPixelPage(1000, 1000, []);
            var words = page.Lines
                .Where(line => !string.IsNullOrWhiteSpace(line.Text))
                .Select(line => new PdfOcrPixelWord(line.Text.Trim(),
                    (float)Math.Clamp(line.Confidence, 0, 1),
                    line.PixelLeft, line.PixelTop, line.PixelRight, line.PixelBottom))
                .ToList();
            return new PdfOcrPixelPage(page.PixelWidth, page.PixelHeight, words);
        }).ToList();
        return PdfOcrSearchableTextWriter.Write(document, pages, _ => font).Document;
    }

    public static string ExportText(OcrDocumentResult ocr, bool markdown)
    {
        var pages = Enumerable.Range(0, ocr.PageCount)
            .Select(index =>
            {
                var page = ocr.Pages.FirstOrDefault(p => p.PageIndex == index);
                return page is null ? string.Empty
                    : string.Join(Environment.NewLine,
                        page.Lines.Where(line => !string.IsNullOrWhiteSpace(line.Text))
                            .OrderBy(line => line.Sequence)
                            .Select(line => line.Text.Trim()));
            })
            .ToList();
        return PdfOcrTextExporter.Format(pages,
            markdown ? PdfOcrTextFormat.Markdown : PdfOcrTextFormat.PlainText);
    }

    internal static TrueTypeFont LoadCjkFont()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Resources", "Fonts",
            "NotoSansCJKsc-Regular.otf");
        if (!File.Exists(path))
            throw new InvalidOperationException("内置中文字体缺失，无法生成可搜索 PDF。");
        return TrueTypeFont.Load(File.ReadAllBytes(path));
    }

    public static byte[] EncodePng(byte[] bgra, int width, int height)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96,
            PixelFormats.Bgra32, null, bgra, checked(width * 4));
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static PdfContentBounds MapBounds(int left, int top, int right, int bottom,
        int pixelWidth, int pixelHeight, PdfPageInformation page)
    {
        bool quarterTurn = page.Rotation is 90 or 270;
        double displayWidth = quarterTurn ? page.Height : page.Width;
        double displayHeight = quarterTurn ? page.Width : page.Height;
        double x1 = left * displayWidth / pixelWidth;
        double x2 = right * displayWidth / pixelWidth;
        double y1 = (pixelHeight - bottom) * displayHeight / pixelHeight;
        double y2 = (pixelHeight - top) * displayHeight / pixelHeight;

        (double X, double Y) Unrotate(double x, double y) => page.Rotation switch
        {
            90 => (page.Width - y, x),
            180 => (page.Width - x, page.Height - y),
            270 => (y, page.Height - x),
            _ => (x, y)
        };

        var points = new[]
        {
            Unrotate(x1, y1), Unrotate(x2, y1),
            Unrotate(x1, y2), Unrotate(x2, y2)
        };
        return new PdfContentBounds(
            points.Min(point => point.X), points.Min(point => point.Y),
            points.Max(point => point.X), points.Max(point => point.Y));
    }
}
