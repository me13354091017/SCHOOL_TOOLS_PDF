#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;

namespace SchoolPdf.Services;

/// <summary>把 .uink 单独打开：按文件里的页数与画布尺寸生成一份空白 PDF，墨迹由 MainViewModel 灌进去。</summary>
public static class UInkDocumentLoader
{
    public static string? BuildBlankPdf(string uinkPath, UInkSerializer.FileInfo info, out string? reason)
    {
        reason = null;
        try
        {
            string hash = InkStoreService.ComputePdfHash(uinkPath);
            string cacheDir = Path.Combine(AppDataPaths.DataDirectory, "UInkCache");
            Directory.CreateDirectory(cacheDir);
            string baseName = Path.GetFileNameWithoutExtension(uinkPath);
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
                // Header 的宽高是页面像素；PDF 用点，按 96dpi → 72pt 换算（只影响纸张物理尺寸，不影响比例）
                double pageW = info.Width * 72.0 / 96.0;
                double pageH = info.Height * 72.0 / 96.0;
                for (int i = 0; i < info.PageCount; i++)
                {
                    if (!PdfiumInterop.AddBlankPage(document, i, pageW, pageH))
                    {
                        reason = $"第 {i + 1} 页空白画布创建失败。";
                        return null;
                    }
                }

                using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    if (!PdfiumInterop.SaveAsCopy(document, file))
                    {
                        reason = "空白画布保存失败。";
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

    /// <summary>把 .uink 内嵌的 PDF 落到缓存目录，返回可交给 PDFium 打开的本地路径。
    /// 用内容哈希命名，同一份 PDF 只落一次；返回 null 时调用方回退到空白画布。</summary>
    public static string? MaterializeEmbeddedPdf(string uinkPath, UInkSerializer.FileInfo info, out string? reason)
    {
        reason = null;
        byte[]? bytes = info.PdfBytes;
        if (bytes is null || bytes.Length < 1024)
        {
            reason = "内嵌 PDF 数据为空或过短。";
            return null;
        }

        // PDF 头允许出现在文件开头 1024 字节内（少数生成器会在前面塞 BOM/空白）。
        bool looksPdf = false;
        int scan = Math.Min(1024, bytes.Length - 4);
        for (int i = 0; i <= scan; i++)
        {
            if (bytes[i] == (byte)'%' && bytes[i + 1] == (byte)'P'
                && bytes[i + 2] == (byte)'D' && bytes[i + 3] == (byte)'F'
                && bytes[i + 4] == (byte)'-')
            {
                looksPdf = true;
                break;
            }
        }
        if (!looksPdf)
        {
            reason = "内嵌数据不是有效的 PDF（找不到 %PDF- 文件头）。";
            return null;
        }

        try
        {
            string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16];
            string cacheDir = Path.Combine(AppDataPaths.DataDirectory, "UInkCache");
            Directory.CreateDirectory(cacheDir);
            string baseName = Path.GetFileNameWithoutExtension(uinkPath);
            string target = Path.Combine(cacheDir, $"{Sanitize(baseName)}.{hash}.embedded.pdf");
            if (File.Exists(target) && new FileInfo(target).Length == bytes.Length)
                return target;

            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, bytes);
            if (File.Exists(target))
                File.Delete(target);
            File.Move(temp, target);
            return target;
        }
        catch (Exception ex)
        {
            reason = "内嵌 PDF 写入缓存失败：" + ex.Message;
            return null;
        }
    }

    private static string Sanitize(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "uink" : name;
    }
}
