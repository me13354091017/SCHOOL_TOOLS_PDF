using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using SchoolPdf.Models;

namespace SchoolPdf.Services.UInk;

/// <summary>UInk 1.1 标准/完整级资源包写入器：生成旧主文件与新主文件引用资源的并集 ZIP，
/// 按 EXTRA-12..17 先提交资源包、最后原子替换主文件，主文件成功后再清理不再引用的资源包。</summary>
public static class UInkExtraWriter
{
    private const int MaxEntries = 4096;
    private const long MaxEntryBytes = 64L << 20;
    private const long MaxTotalBytes = 256L << 20;

    public sealed class ExtraWritePlan
    {
        public byte[]? Bytes { get; init; }
        public bool HasNewResources { get; init; }
        public List<string> RequiredPaths { get; init; } = new();
    }

    /// <summary>构造资源包并集计划；同路径内容变化时按 EXTRA-17 改名为内容摘要路径并同步更新 Media.path。</summary>
    public static ExtraWritePlan BuildPlan(string targetPath, IEnumerable<UInkMedia> mediaItems)
    {
        var oldEntries = ReadExistingEntries(targetPath + ".extra");
        var union = new Dictionary<string, byte[]>(oldEntries, StringComparer.Ordinal);
        var newlyWritten = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var required = new List<string>();
        bool hasNew = false;

        foreach (var media in mediaItems)
        {
            if (media is null || media.ResourceBytes is not { Length: > 0 })
                continue;
            string? path = UInkExtraPackage.NormalizeResourcePath(media.Path);
            if (path is null)
                continue;
            byte[] bytes = media.ResourceBytes;
            if (bytes.Length > MaxEntryBytes)
                continue;

            bool conflict = false;
            if (union.TryGetValue(path, out var existing) && !existing.AsSpan().SequenceEqual(bytes))
                conflict = true;
            if (newlyWritten.TryGetValue(path, out var written) && !written.AsSpan().SequenceEqual(bytes))
                conflict = true;
            if (conflict)
            {
                path = HashedResourcePath(path, bytes);
                media.Path = path;
            }

            union[path] = bytes;
            newlyWritten[path] = bytes;
            if (!required.Contains(path, StringComparer.Ordinal))
                required.Add(path);
            hasNew = true;
        }

        if (union.Count == 0)
            return new ExtraWritePlan { Bytes = null, HasNewResources = false, RequiredPaths = required };

        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                long total = 0;
                int count = 0;
                foreach (var kv in union.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (++count > MaxEntries || kv.Value.Length > MaxEntryBytes)
                        continue;
                    total += kv.Value.Length;
                    if (total > MaxTotalBytes)
                        break;
                    var entry = archive.CreateEntry(kv.Key, CompressionLevel.Optimal);
                    entry.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var stream = entry.Open();
                    stream.Write(kv.Value, 0, kv.Value.Length);
                }
            }
            zipBytes = ms.ToArray();
        }

        return new ExtraWritePlan
        {
            Bytes = zipBytes,
            HasNewResources = hasNew,
            RequiredPaths = required
        };
    }

    private static string HashedResourcePath(string path, byte[] bytes)
    {
        byte[] hash;
        using (var sha = SHA256.Create())
            hash = sha.ComputeHash(bytes);
        string tag = Convert.ToHexString(hash).Substring(0, 10).ToLowerInvariant();
        string dir = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        string candidate = (string.IsNullOrEmpty(dir) ? "" : dir + "/") + name + "-" + tag + ext;
        return UInkExtraPackage.NormalizeResourcePath(candidate) ?? candidate;
    }

    private static Dictionary<string, byte[]> ReadExistingEntries(string extraPath)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (!File.Exists(extraPath))
            return result;
        try
        {
            if (new FileInfo(extraPath).Length > MaxTotalBytes)
                return result;
            using var archive = ZipFile.OpenRead(extraPath);
            int count = 0;
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                if (++count > MaxEntries) break;
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                string? normalized = UInkExtraPackage.NormalizeResourcePath(entry.FullName);
                if (normalized is null || entry.Length > MaxEntryBytes) continue;
                if (total + entry.Length > MaxTotalBytes) break;
                using var stream = entry.Open();
                using var ms = new MemoryStream();
                var buffer = new byte[81920];
                int read;
                long len = 0;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    len += read;
                    if (len > MaxEntryBytes || total + len > MaxTotalBytes)
                        throw new InvalidDataException("资源包超出预算");
                    ms.Write(buffer, 0, read);
                }
                total += ms.Length;
                result[normalized] = ms.ToArray();
            }
        }
        catch
        {
            // 旧资源包损坏时仍允许保存新主文件；无法恢复的旧条目自然丢弃。
        }
        return result;
    }

    /// <summary>按 EXTRA-15 顺序写盘：临时主文件校验 → 临时资源包校验 → 替换资源包 → 原子替换主文件 → 清理旧资源包。</summary>
    public static void CommitWithExtra(string targetPath, byte[] mainBytes, ExtraWritePlan plan,
        Action<byte[]> validateMain)
    {
        string fullTarget = Path.GetFullPath(targetPath);
        string dir = Path.GetDirectoryName(fullTarget)
            ?? throw new InvalidOperationException("无法确定目标目录。");
        Directory.CreateDirectory(dir);
        string extraTarget = fullTarget + ".extra";
        string token = Guid.NewGuid().ToString("N");
        string tempMain = Path.Combine(dir, "." + Path.GetFileName(fullTarget) + "." + token + ".tmp");
        string tempExtra = Path.Combine(dir, "." + Path.GetFileName(extraTarget) + "." + token + ".tmp");
        bool extraReplaced = false;
        try
        {
            using (var stream = new FileStream(tempMain, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(mainBytes, 0, mainBytes.Length);
                stream.Flush(flushToDisk: true);
            }
            validateMain(File.ReadAllBytes(tempMain));

            if (plan.Bytes is { Length: > 0 })
            {
                using (var stream = new FileStream(tempExtra, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(plan.Bytes, 0, plan.Bytes.Length);
                    stream.Flush(flushToDisk: true);
                }
                ValidateExtra(tempExtra, plan.RequiredPaths);
                ReplaceFile(tempExtra, extraTarget);
                extraReplaced = true;
            }

            ReplaceFile(tempMain, fullTarget);

            if (!plan.HasNewResources && File.Exists(extraTarget))
            {
                try { File.Delete(extraTarget); } catch { /* 主文件已经成功，旧资源包清理失败可下次再清 */ }
            }
        }
        catch
        {
            try { if (File.Exists(tempMain)) File.Delete(tempMain); } catch { }
            try { if (File.Exists(tempExtra)) File.Delete(tempExtra); } catch { }
            throw;
        }
    }

    private static void ValidateExtra(string zipPath, IReadOnlyList<string> requiredPaths)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var names = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (++count > MaxEntries)
                throw new InvalidDataException("资源包条目过多");
            string? normalized = UInkExtraPackage.NormalizeResourcePath(entry.FullName);
            if (normalized is null)
                continue;
            if (!names.Add(normalized))
                throw new InvalidDataException("资源包存在重复路径：" + normalized);
            if (entry.Length > MaxEntryBytes)
                throw new InvalidDataException("资源包单个条目过大");
            total += entry.Length;
            if (total > MaxTotalBytes)
                throw new InvalidDataException("资源包总大小超限");
        }
        foreach (string required in requiredPaths)
        {
            if (!names.Contains(required))
                throw new InvalidDataException("资源包缺少 Media 引用：" + required);
        }
    }

    private static void ReplaceFile(string tempPath, string targetPath)
    {
        if (File.Exists(targetPath))
            File.Replace(tempPath, targetPath, null, ignoreMetadataErrors: true);
        else
            File.Move(tempPath, targetPath);
    }
}
