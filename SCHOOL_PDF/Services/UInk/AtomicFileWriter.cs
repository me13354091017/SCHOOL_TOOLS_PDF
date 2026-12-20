using System;
using System.IO;

namespace SchoolPdf.Services.UInk;

/// <summary>UInk 完整保存的落盘器（SAVE-1）：同目录唯一临时文件写入 → 回读调用方校验 → 原子替换目标。
/// 任一步失败都会清理临时文件，原目标保持不变。</summary>
public static class AtomicFileWriter
{
    public static void WriteAllBytes(string targetPath, byte[] bytes, Action<byte[]>? validate = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("目标路径为空。", nameof(targetPath));
        if (bytes is null)
            throw new ArgumentNullException(nameof(bytes));

        string fullTarget = Path.GetFullPath(targetPath);
        string? dir = Path.GetDirectoryName(fullTarget);
        if (string.IsNullOrEmpty(dir))
            throw new InvalidOperationException("无法确定目标目录。");
        Directory.CreateDirectory(dir);

        string temp = Path.Combine(dir, "." + Path.GetFileName(fullTarget) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (validate is not null)
                validate(File.ReadAllBytes(temp));

            if (File.Exists(fullTarget))
                File.Replace(temp, fullTarget, null, ignoreMetadataErrors: true);
            else
                File.Move(temp, fullTarget);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 清理失败不覆盖真实异常 */ }
            throw;
        }
    }
}
