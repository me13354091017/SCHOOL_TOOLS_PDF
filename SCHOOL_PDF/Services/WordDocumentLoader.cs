#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SchoolPdf.Services;

/// <summary>打开本程序「另存为 Word」导出的 .docx：把文档里的页面图重建成临时 PDF，
/// 复用现有 PDF 渲染/批注链路（页面顺序按 page1、page2… 排）。</summary>
public static class WordDocumentLoader
{
    private const double ExportDpi = 150;   // DocxPageExporter 的页面图就是 150dpi
    private static readonly Regex PageName = new(@"page(\d+)\.(png|jpg|jpeg)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>把 .docx 解析成缓存 PDF；失败返回 null 并给出原因。同一文件（大小/时间未变）复用缓存。</summary>
    public static string? TryBuildPdf(string docxPath, out string? reason)
    {
        reason = null;
        try
        {
            var images = ReadPageImages(docxPath);
            if (images.Count == 0)
            {
                reason = "这个 Word 里没有本程序导出的页面图，暂不支持打开（只支持本程序另存的 Word）。";
                return null;
            }

            string hash = InkStoreService.ComputePdfHash(docxPath);
            string cacheDir = Path.Combine(AppDataPaths.DataDirectory, "WordCache");
            Directory.CreateDirectory(cacheDir);
            string baseName = Path.GetFileNameWithoutExtension(docxPath);
            string target = Path.Combine(cacheDir, $"{Sanitize(baseName)}.{hash[..12]}.pdf");
            if (File.Exists(target) && new FileInfo(target).Length > 1024)
                return target;

            string temp = Path.Combine(cacheDir, $"{Sanitize(baseName)}.{hash[..12]}.tmp.pdf");
            IntPtr document = PdfiumInterop.CreateNewDocument();
            if (document == IntPtr.Zero)
            {
                reason = "PDFium 无法创建文档。";
                return null;
            }
            try
            {
                for (int i = 0; i < images.Count; i++)
                {
                    var page = Decode(images[i]);
                    if (page is null)
                    {
                        reason = $"第 {i + 1} 页的图片无法解码。";
                        return null;
                    }
                    var (w, h, pixels) = page.Value;
                    double pageW = w * 72.0 / ExportDpi;
                    double pageH = h * 72.0 / ExportDpi;
                    if (!PdfiumInterop.AddImagePage(document, i, w, h, pageW, pageH, pixels))
                    {
                        reason = $"第 {i + 1} 页写入临时 PDF 失败。";
                        return null;
                    }
                }

                using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (!PdfiumInterop.SaveAsCopy(document, file))
                    {
                        reason = "临时 PDF 保存失败。";
                        return null;
                    }
                }
            }
            finally
            {
                PdfiumInterop.FPDF_CloseDocument(document);
            }

            if (File.Exists(target))
                File.Delete(target);
            File.Move(temp, target);
            return target;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return null;
        }
    }

    private static List<byte[]> ReadPageImages(string docxPath)
    {
        var list = new List<(int Index, byte[] Data)>();
        using var archive = ZipFile.OpenRead(docxPath);
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.StartsWith("word/media/", StringComparison.OrdinalIgnoreCase))
                continue;
            var match = PageName.Match(entry.FullName);
            if (!match.Success)
                continue;
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            list.Add((int.Parse(match.Groups[1].Value), memory.ToArray()));
        }
        return list.OrderBy(x => x.Index).Select(x => x.Data).ToList();
    }

    private static (int Width, int Height, byte[] Pixels)? Decode(byte[] data)
    {
        try
        {
            using var memory = new MemoryStream(data);
            BitmapDecoder decoder = data.Length > 2 && data[0] == 0x89 && data[1] == 0x50
                ? new PngBitmapDecoder(memory, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad)
                : new JpegBitmapDecoder(memory, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapSource source = decoder.Frames[0];
            var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[stride * height];
            converted.CopyPixels(pixels, stride, 0);
            return (width, height, pixels);
        }
        catch
        {
            return null;
        }
    }

    private static string Sanitize(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "word" : name;
    }
}
