using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SchoolPdf.Features.Conversion.Office;

/// <summary>Word/Excel 转 PDF 时使用的字体：系统 Latin 字体 + 内置 Noto CJK。</summary>
internal static class OfficeFontProvider
{
    private static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Arial"] = "arial.ttf",
        ["Arial Narrow"] = "arialn.ttf",
        ["Calibri"] = "calibri.ttf",
        ["Cambria"] = "cambria.ttc",
        ["Segoe UI"] = "segoeui.ttf",
        ["Tahoma"] = "tahoma.ttf",
        ["Times New Roman"] = "times.ttf",
        ["Courier New"] = "cour.ttf",
        ["Verdana"] = "verdana.ttf",
        ["Georgia"] = "georgia.ttf"
    };

    public static byte[]? FaceBytes(string family, bool bold, bool italic)
    {
        if (string.IsNullOrWhiteSpace(family)) return null;
        if (family.Contains("YaHei", StringComparison.OrdinalIgnoreCase)
            || family.Contains("SimSun", StringComparison.OrdinalIgnoreCase)
            || family.Contains("DengXian", StringComparison.OrdinalIgnoreCase)
            || family.Contains("Noto", StringComparison.OrdinalIgnoreCase)
            || family.Contains("宋体", StringComparison.OrdinalIgnoreCase)
            || family.Contains("微软雅黑", StringComparison.OrdinalIgnoreCase))
            return CjkBytes();

        string? file = Files.GetValueOrDefault(family);
        if (file is null) return null;
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static string PickFamily(string preferred, string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (rune.Value is < 0x2E80 or > 0x9FFF) continue;
            return "Noto Sans CJK SC";
        }
        return preferred;
    }

    private static byte[]? CjkBytes()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Resources", "Fonts",
            "NotoSansCJKsc-Regular.otf");
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
