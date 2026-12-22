using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using SchoolPdf.Models;
using SchoolPdf.Services;
using SchoolPdf.Services.UInk;
using SchoolPdf.Controls;

namespace SchoolPdf.Features.Diagnostics;

/// <summary>UInk 1.1 核心级 + Inkeys 附加级读/写自检：--self-test-uink &lt;样例目录&gt; &lt;报告路径&gt;
/// 用公开 16 个样例验证 Header/隐式单例、Canvas 唯一键与页序、七种 Shape/逐点宽度、回退/截断/损坏恢复、
/// Inkeys Erase Ink/Clear 区间与撤回快照、兼容烘焙导出，以及写入端的长数组编码、GUID 保留与完整保存校验。</summary>
internal static class UInkSelfTest
{
    private static readonly List<string> Lines = new();
    private static int _pass;
    private static int _fail;

    public static int Run(string samplesDir, string reportPath)
    {
        Line($"UInk 完整级 + Inkeys 附加级自检开始 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        try
        {
            if (!Directory.Exists(samplesDir))
            {
                Check("样例目录存在", false, samplesDir);
            }
            else
            {
                TestCorePages(samplesDir);
                TestPageAppend(samplesDir);
                TestShapesAndCurves(samplesDir);
                TestCompatAndFuture(samplesDir);
                TestFallbackAndRecovery(samplesDir);
                TestInkeysSynthetic();
                TestLayersAndDevices(samplesDir);
                TestOtherFixtures(samplesDir);
                TestFullExtensions(samplesDir);
                TestLongArrayEncoding();
                TestRoundTripIdentity();
                TestFullWriteRoundTrip();
            }
        }
        catch (Exception ex)
        {
            _fail++;
            Line("[异常] " + ex);
        }

        int code = _fail == 0 ? 0 : 1;
        Line($"UInk 完整级 + Inkeys 附加级自检结束：通过 {_pass} / 失败 {_fail}");
        try
        {
            string? dir = Path.GetDirectoryName(reportPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(reportPath, string.Join(Environment.NewLine, Lines), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("写报告失败: " + ex.Message);
            code = 2;
        }
        Console.WriteLine(string.Join(Environment.NewLine, Lines));
        return code;
    }

    private static void Line(string text) => Lines.Add(text);

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) _pass++; else _fail++;
        Line($"{(ok ? "[通过]" : "[失败]")} {name}{(string.IsNullOrEmpty(detail) ? "" : " — " + detail)}");
    }

    private static byte[] Load(string dir, string file) => File.ReadAllBytes(Path.Combine(dir, file));

    private static (UInkSerializer.FileInfo Info, UInkSerializer.ImportResult Result, List<PageModel> Pages)
        LoadApply(string dir, string file, int? fixedWidth = null, int? fixedHeight = null)
    {
        byte[] data = Load(dir, file);
        if (!UInkSerializer.TryInspect(data, out var info, out string error))
        {
            Check($"{file} 预检通过", false, error);
            var none = new List<PageModel>();
            return (info, new UInkSerializer.ImportResult { Error = error }, none);
        }
        var pages = new List<PageModel>();
        for (int i = 0; i < info.PageCount; i++)
        {
            pages.Add(new PageModel
            {
                PageIndex = i,
                ContentWidth = fixedWidth ?? (info.PageWidths.Count > i ? info.PageWidths[i] : info.Width),
                ContentHeight = fixedHeight ?? (info.PageHeights.Count > i ? info.PageHeights[i] : info.Height)
            });
        }
        var result = UInkSerializer.Apply(data, pages, Path.Combine(dir, file));
        return (info, result, pages);
    }

    private static int ColorOf(Stroke s) => ColorOf(s.DrawingAttributes.Color);
    private static int ColorOf(Color c) => (c.R << 16) | (c.G << 8) | c.B;

    private static void TestCorePages(string dir)
    {
        Line("── core-pages.uink：3 页 / 3 笔 / 7 个 Shape / 单点直径 16 / 逐点宽度");
        var (info, result, pages) = LoadApply(dir, "core-pages.uink");
        Check("预检成功且 3 页（含空白第 3 页）", info.PageCount == 3 && result.Ok, $"pages={info.PageCount}, err={result.Error}");
        Check("3 笔墨迹、7 个 Shape", result.StrokeCount == 3 && result.ShapeCount == 7,
            $"strokes={result.StrokeCount}, shapes={result.ShapeCount}");
        if (pages.Count == 3)
        {
            var p0 = pages[0];
            Check("第 1 页 3 笔、0 Shape", p0.Strokes.Count == 3 && p0.Shapes.Count == 0,
                $"{p0.Strokes.Count}/{p0.Shapes.Count}");
            if (p0.Strokes.Count == 3)
            {
                var wave = p0.Strokes[0];
                Check("波浪逐点宽度：8 点，不忽略压感", wave.StylusPoints.Count == 8 && !wave.DrawingAttributes.IgnorePressure,
                    $"n={wave.StylusPoints.Count}, ignore={wave.DrawingAttributes.IgnorePressure}");
                double[] expectWidths = { 4, 6, 8, 10, 10, 8, 6, 4 };
                if (wave.StylusPoints.Count == 8 && !wave.DrawingAttributes.IgnorePressure)
                {
                    double baseW = wave.DrawingAttributes.Width;
                    bool widthOk = true;
                    var sb = new StringBuilder();
                    for (int i = 0; i < 8; i++)
                    {
                        double actual = baseW * (1.5 * wave.StylusPoints[i].PressureFactor + 0.25);
                        sb.Append(actual.ToString("F1")).Append(' ');
                        if (Math.Abs(actual - expectWidths[i]) > 0.2) widthOk = false;
                    }
                    Check("波浪每点反算宽度还原 4→6→8→10→10→8→6→4", widthOk, sb.ToString());
                }
                Check("波浪累加位移终点 x=660", Math.Abs(wave.StylusPoints[7].X - 660) < 0.01,
                    wave.StylusPoints[7].X.ToString("F2"));
                var dot = p0.Strokes[1];
                Check("红色单点：1 点且 IgnorePressure 等宽", dot.StylusPoints.Count == 1 && dot.DrawingAttributes.IgnorePressure,
                    $"n={dot.StylusPoints.Count}, ignore={dot.DrawingAttributes.IgnorePressure}");
                Check("红色单点属性宽=16", Math.Abs(dot.DrawingAttributes.Width - 16) < 0.01 && Math.Abs(dot.DrawingAttributes.Height - 16) < 0.01,
                    $"{dot.DrawingAttributes.Width}×{dot.DrawingAttributes.Height}");
                try
                {
                    var geo = dot.GetGeometry();
                    var b = geo.Bounds;
                    Check("红色单点 WPF 几何直径实测 ≈16（非 28）", Math.Abs(b.Width - 16) < 0.6 && Math.Abs(b.Height - 16) < 0.6,
                        $"{b.Width:F2}×{b.Height:F2} @({b.X:F1},{b.Y:F1})");
                }
                catch (Exception ex)
                {
                    Check("红色单点几何可测量", false, ex.Message);
                }
                Check("红色单点颜色 0xE5484D", ColorOf(dot) == 0xE5484D, ColorOf(dot).ToString("X6"));
                Check("黑色对勾 3 点", p0.Strokes[2].StylusPoints.Count == 3, p0.Strokes[2].StylusPoints.Count.ToString());
            }

            var p1 = pages[1];
            Check("第 2 页 7 个 Shape", p1.Shapes.Count == 7, p1.Shapes.Count.ToString());
            if (p1.Shapes.Count == 7)
            {
                var s = p1.Shapes;
                Check("ShapeType 依次 0..6", Enumerable.Range(0, 7).All(i => s[i].ShapeType == i),
                    string.Join(",", s.Select(x => x.ShapeType)));
                Check("Line 两端点 (200,200)-(500,260)", s[0].Points.Count == 2 && Near(s[0].Points[0].X, 200) && Near(s[0].Points[1].Y, 260));
                Check("Polyline 不闭合 4 点", !s[1].IsClosed && s[1].Points.Count == 4, $"closed={s[1].IsClosed}, n={s[1].Points.Count}");
                Check("Rectangle 240×140 旋转 0.2617994、描边+填充",
                    Near(s[2].Width, 240) && Near(s[2].Height, 140) && Near(s[2].Rotation, 0.2617994, 1e-4) && s[2].HasStroke && s[2].HasFill);
                Check("Square 160 旋转 0.7853982、仅描边",
                    Near(s[3].Size, 160) && Near(s[3].Rotation, 0.7853982, 1e-4) && s[3].HasStroke && !s[3].HasFill);
                Check("Ellipse 260×140 旋转负值、仅填充",
                    Near(s[4].Width, 260) && Near(s[4].Height, 140) && Near(s[4].Rotation, -0.3490659, 1e-4) && !s[4].HasStroke && s[4].HasFill);
                Check("Circle radius=80 蓝色描边宽6", Near(s[5].Radius, 80) && Near(s[5].StrokeWidth, 6) && ColorOf(s[5].StrokeColor) == 0x1E5AFF);
                Check("Polygon 自动闭合 3 点、描边+填充",
                    s[6].IsClosed && s[6].Points.Count == 3 && s[6].HasStroke && s[6].HasFill);
                try
                {
                    var rb = s[2].BuildGeometry().Bounds;
                    Check("Rectangle 旋转后几何非空", rb.Width > 100 && rb.Height > 100, $"{rb.Width:F1}×{rb.Height:F1}");
                }
                catch (Exception ex) { Check("Rectangle 几何可构建", false, ex.Message); }
            }
            Check("第 3 页保留为空白页", pages[2].Strokes.Count == 0 && pages[2].Shapes.Count == 0);
        }
        Check("干净核心样例不需要强制另存", !info.RequiresSaveAs && !info.HasCorruption && !info.Truncated);
    }

    private static void TestPageAppend(string dir)
    {
        Line("── core-page-append.uink：唯一键替换 / 页序 A、C、B / B 只显示 B″");
        var (info, result, pages) = LoadApply(dir, "core-page-append.uink");
        Check("预检 3 页", info.PageCount == 3 && result.Ok, $"{info.PageCount} {result.Error}");
        if (pages.Count == 3)
        {
            Check("页序 GUID 末尾 A,C,B",
                pages[0].UInkPageGuid?.EndsWith("000a") == true && pages[1].UInkPageGuid?.EndsWith("000c") == true
                && pages[2].UInkPageGuid?.EndsWith("000b") == true,
                string.Join(",", pages.Select(p => p.UInkPageGuid)));
            Check("A 1 条蓝笔", pages[0].Strokes.Count == 1 && ColorOf(pages[0].Strokes[0]) == 0x1E5AFF);
            Check("C 1 条绿笔", pages[1].Strokes.Count == 1 && ColorOf(pages[1].Strokes[0]) == 0x22A06B,
                pages[1].Strokes.Count > 0 ? ColorOf(pages[1].Strokes[0]).ToString("X6") : "none");
            var b = pages[2];
            Check("B 只保留 B″：2 笔 + 1 圆", b.Strokes.Count == 2 && b.Shapes.Count == 1,
                $"{b.Strokes.Count}/{b.Shapes.Count}");
            if (b.Strokes.Count == 2)
                Check("B″ 两笔均为红色", b.Strokes.All(s => ColorOf(s) == 0xE5484D),
                    string.Join(",", b.Strokes.Select(s => ColorOf(s).ToString("X6"))));
            if (b.Shapes.Count == 1)
                Check("B″ 圆形 center(760,340) r=60", b.Shapes[0].ShapeType == 5 && Near(b.Shapes[0].CenterX, 760)
                    && Near(b.Shapes[0].CenterY, 340) && Near(b.Shapes[0].Radius, 60));
        }
        Check("总笔画 4、Shape 1", result.StrokeCount == 4 && result.ShapeCount == 1, $"{result.StrokeCount}/{result.ShapeCount}");
    }

    private static void TestShapesAndCurves(string dir)
    {
        Line("── core-shape-curves.uink：Polyline 连线 / Line / Polygon");
        var (info, result, pages) = LoadApply(dir, "core-shape-curves.uink");
        Check("1 页 5 个 Shape", info.PageCount == 1 && result.Ok && result.ShapeCount == 5 && result.StrokeCount == 0,
            $"p={info.PageCount}, s={result.ShapeCount}, k={result.StrokeCount}");
        if (pages.Count == 1)
        {
            var types = pages[0].Shapes.Select(s => s.ShapeType).OrderBy(x => x).ToArray();
            Check("2 Polyline + 2 Line + 1 Polygon", types.SequenceEqual(new[] { 0, 0, 1, 1, 6 }),
                string.Join(",", types));
            var poly = pages[0].Shapes.Where(s => s.ShapeType == 1).ToList();
            Check("Polyline 采样点多于 2（按点连线不做平滑）", poly.All(p => p.Points.Count > 8),
                string.Join(",", poly.Select(p => p.Points.Count)));
            var heart = pages[0].Shapes.FirstOrDefault(s => s.ShapeType == 6);
            Check("心形 Polygon 自动闭合、红描边浅红填充", heart is not null && heart.IsClosed && heart.HasStroke && heart.HasFill);
        }
    }

    private static void TestCompatAndFuture(string dir)
    {
        Line("── compat-v10.uink / future-minor.uink");
        var (info10, res10, pages10) = LoadApply(dir, "compat-v10.uink");
        Check("v10 不拒绝、2 页", info10.Version == 10 && res10.Ok && info10.PageCount == 2 && pages10.Count == 2,
            $"v={info10.Version}, p={info10.PageCount}, err={res10.Error}");
        Check("v10 默认要求另存", info10.RequiresSaveAs);
        if (pages10.Count == 2)
        {
            Check("v10 第 1 页 2 笔（Pen+Highlighter 按 Pen）", pages10[0].Strokes.Count == 2);
            Check("v10 第 2 页 Line + 绿色填充 Ellipse",
                pages10[1].Shapes.Count == 2 && pages10[1].Shapes.Any(s => s.ShapeType == 4 && !s.HasStroke && s.HasFill));
        }

        var (info12, res12, pages12) = LoadApply(dir, "future-minor.uink");
        Check("v12 接受、1 页、跳过未知 Type 9", info12.Version == 12 && res12.Ok && info12.PageCount == 1,
            $"v={info12.Version}, err={res12.Error}");
        Check("v12 标记未知块/未知键并要求另存", info12.RequiresSaveAs && info12.WarningText.Contains("未知"),
            info12.WarningText);
        if (pages12.Count == 1)
        {
            Check("v12 显示蓝笔+矩形+红笔", pages12[0].Strokes.Count == 2 && pages12[0].Shapes.Count == 1
                && pages12[0].Shapes[0].ShapeType == 2 && pages12[0].Shapes[0].HasFill);
        }
    }

    private static void TestFallbackAndRecovery(string dir)
    {
        Line("── fallback-unknown / truncated-tail / corrupt-middle / inkeys-erase-clear");
        var (infoF, resF, pagesF) = LoadApply(dir, "fallback-unknown.uink");
        Check("fallback 不拒绝、1 页", resF.Ok && infoF.PageCount == 1, resF.Error);
        Check("fallback 显示 2 笔（inkType77/200 按 Pen）+ Line/Rectangle，跳过 shapeType99/Media",
            resF.StrokeCount == 2 && resF.ShapeCount == 2 && resF.MediaCount == 1,
            $"k={resF.StrokeCount}, s={resF.ShapeCount}, m={resF.MediaCount}");
        Check("fallback 默认另存 + 提示跳过未知", infoF.RequiresSaveAs && infoF.WarningText.Length > 0, infoF.WarningText);
        if (pagesF.Count == 1)
        {
            Check("fallback 未知图形被跳过", pagesF[0].Shapes.All(s => s.ShapeType is 0 or 2));
            Check("fallback Rectangle fillType99 按 Solid 填充", pagesF[0].Shapes.Any(s => s.ShapeType == 2 && s.HasFill));
        }

        var (infoT, resT, pagesT) = LoadApply(dir, "truncated-tail.uink");
        Check("truncated-tail 保留 2 笔、不拒绝、页数 1", resT.Ok && resT.PageCount == 1 && resT.StrokeCount == 2,
            $"p={resT.PageCount}, k={resT.StrokeCount}");
        Check("truncated-tail 标记 Truncated、validPrefixBytes=553",
            infoT.Truncated && !infoT.HasCorruption && infoT.ValidPrefixBytes == 553,
            $"trunc={infoT.Truncated}, corr={infoT.HasCorruption}, prefix={infoT.ValidPrefixBytes}");
        Check("truncated-tail 默认另存", infoT.RequiresSaveAs);
        if (pagesT.Count == 1 && pagesT[0].Strokes.Count == 2)
            Check("truncated-tail 显示蓝、绿两笔", ColorOf(pagesT[0].Strokes[0]) == 0x1E5AFF && ColorOf(pagesT[0].Strokes[1]) == 0x22A06B);

        var (infoC, resC, pagesC) = LoadApply(dir, "corrupt-middle.uink");
        Check("corrupt-middle 不补 Header 的 2 页：仅 1 页 1 蓝笔",
            resC.Ok && infoC.PageCount == 1 && resC.StrokeCount == 1 && resC.ShapeCount == 0,
            $"p={infoC.PageCount}, k={resC.StrokeCount}");
        Check("corrupt-middle 标记损坏、validPrefixBytes=371、不向后续搜索",
            infoC.HasCorruption && !infoC.Truncated && infoC.ValidPrefixBytes == 371,
            $"corr={infoC.HasCorruption}, prefix={infoC.ValidPrefixBytes}");
        Check("corrupt-middle 默认另存", infoC.RequiresSaveAs);
        if (pagesC.Count == 1 && pagesC[0].Strokes.Count == 1)
            Check("corrupt-middle 只显示蓝笔", ColorOf(pagesC[0].Strokes[0]) == 0x1E5AFF);

        var (infoE, resE, pagesE) = LoadApply(dir, "inkeys-erase-clear.uink");
        Check("erase-clear 按 Inkeys 附加级读取：1 页，B 被切成两段 + C + D 共 4 段、0 Shape",
            resE.Ok && infoE.PageCount == 1 && resE.StrokeCount == 4 && resE.ShapeCount == 0,
            $"k={resE.StrokeCount}, s={resE.ShapeCount}, err={resE.Error}");
        Check("erase-clear 标记 Inkeys 内容并要求烘焙另存",
            infoE.RequiresSaveAs && !infoE.HasFallbackContent && infoE.WarningText.Contains("Inkeys")
            && resE.Note.Contains("Inkeys"),
            infoE.WarningText + " | " + resE.Note);
        if (pagesE.Count == 1)
        {
            var page = pagesE[0];
            var red = page.Strokes.Where(s => ColorOf(s) == 0xE5484D).OrderBy(s => s.StylusPoints[0].X).ToList();
            Check("erase-clear 当前画面 B 在 x=450 附近被 40 宽方形橡皮切断，D 完整",
                red.Count == 2 && Math.Abs(StrokeBounds(red[0]).Right - 430) < 1.0
                && Math.Abs(StrokeBounds(red[1]).Left - 470) < 1.0
                && page.Strokes.Count(s => ColorOf(s) == 0x22A06B) == 1
                && page.Strokes.Count(s => ColorOf(s) == 0x7C3AED) == 1,
                red.Count == 2 ? $"{StrokeBounds(red[0]).Right:F2}/{StrokeBounds(red[1]).Left:F2}" : "red!=2");
            Check("erase-clear 保存 8 个撤回组快照（含 Clear 前后区间）", page.UInkUndoSnapshots.Count == 8,
                page.UInkUndoSnapshots.Count.ToString());
            if (page.UInkUndoSnapshots.Count == 8)
            {
                var beforeClear = page.UInkUndoSnapshots[2];
                var emptyAfterClear = page.UInkUndoSnapshots[3];
                var blue = beforeClear.Strokes.Where(s => ColorOf(s) == 0x1E5AFF).OrderBy(s => s.StylusPoints[0].X).ToList();
                Check("撤回 Clear 前快照：A 被 26.7 宽矩形橡皮切断，矩形带擦除遮罩",
                    blue.Count == 2 && Math.Abs(StrokeBounds(blue[0]).Right - 436.6667) < 1.0
                    && Math.Abs(StrokeBounds(blue[1]).Left - 463.3333) < 1.0
                    && beforeClear.Shapes.Count == 1 && beforeClear.Shapes[0].EraseMasks.Count == 1,
                    blue.Count == 2 ? $"{StrokeBounds(blue[0]).Right:F2}/{StrokeBounds(blue[1]).Left:F2}" : "blue!=2");
                Check("Clear 后快照为空画布", emptyAfterClear.Strokes.Count == 0 && emptyAfterClear.Shapes.Count == 0);
            }

            // 兼容导出（COMPAT-5/6）：只保留最后 Clear 后内容，烘焙橡皮、重编号、换 Header.guid，生成紧凑文件。
            byte[] baked = UInkSerializer.Build(new[] { page }, "inkeys-export", null, null, null,
                UInkSerializer.Version11, 1.0, infoE.Identity, true);
            bool bakedValid = UInkSerializer.TryValidateComplete(baked, out string bakedErr);
            var bakedModels = new List<PageModel> { new() { PageIndex = 0, ContentWidth = 600, ContentHeight = 600 } };
            var bakedRes = UInkSerializer.Apply(baked, bakedModels);
            bool bakedInspect = UInkSerializer.TryInspect(baked, out var bakedInfo, out _);
            Check("Inkeys 兼容导出：完整校验通过、无 Erase/Clear、仅保留 B/C/D 共 4 段、Header 换新",
                bakedValid && bakedInspect && bakedRes.Ok && !bakedInfo.HasInkeysFeatures
                && !bakedInfo.RequiresSaveAs && bakedRes.StrokeCount == 4 && bakedRes.ShapeCount == 0
                && bakedInfo.Identity.HeaderGuid != infoE.Identity.HeaderGuid,
                bakedErr + $" k={bakedRes.StrokeCount} s={bakedRes.ShapeCount}");
            if (bakedRes.Ok && bakedModels[0].Strokes.Count == 4)
            {
                var bakedRed = bakedModels[0].Strokes.Where(s => ColorOf(s) == 0xE5484D)
                    .OrderBy(s => s.StylusPoints[0].X).ToList();
                Check("兼容导出烘焙后 B 缺口保持约 40 宽",
                    bakedRed.Count == 2 && Math.Abs(StrokeBounds(bakedRed[0]).Right - 430) < 1.0
                    && Math.Abs(StrokeBounds(bakedRed[1]).Left - 470) < 1.0);
            }
        }
    }

    private static void TestInkeysSynthetic()
    {
        Line("── Inkeys 合成用例：圆形橡皮、图形烘焙导出、无效 Clear 容错");
        byte[] circleDoc = BuildSimpleUInk(
            w => WriteTestInk(w, 0, 0, 1, 0x1E5AFF, new (float X, float Y, float W)[] { (200, 300, 8), (500, 0, 8) }),
            w => WriteTestInk(w, 1, 1, 0, 0, new (float X, float Y, float W)[] { (450, 200, 40), (0, 300, 40) },
                nibShape: 0, aspect: 0, orientation: 0, cap: 0),
            w => WriteTestInk(w, 2, 2, 1, 0x22A06B, new (float X, float Y, float W)[] { (200, 300, 8), (500, 0, 8) }));
        var circleModels = new List<PageModel> { new() { PageIndex = 0, ContentWidth = 1000, ContentHeight = 600 } };
        bool circleInspect = UInkSerializer.TryInspect(circleDoc, out var circleInfo, out string circleInspectErr);
        var circleRes = UInkSerializer.Apply(circleDoc, circleModels);
        var blueFrags = circleModels[0].Strokes.Where(s => ColorOf(s) == 0x1E5AFF).OrderBy(s => s.StylusPoints[0].X).ToList();
        var greenAfter = circleModels[0].Strokes.Where(s => ColorOf(s) == 0x22A06B).ToList();
        Check("圆形橡皮按顺序擦断之前笔迹，之后笔迹完整",
            circleInspect && circleRes.Ok && blueFrags.Count == 2 && greenAfter.Count == 1
            && Math.Abs(StrokeBounds(blueFrags[0]).Right - 430) < 1.0
            && Math.Abs(StrokeBounds(blueFrags[1]).Left - 470) < 1.0
            && Math.Abs(StrokeBounds(greenAfter[0]).Left - 196) < 1.0
            && Math.Abs(StrokeBounds(greenAfter[0]).Right - 704) < 1.0,
            circleInspectErr + (blueFrags.Count == 2 ? $" blue={StrokeBounds(blueFrags[0]).Right:F1}/{StrokeBounds(blueFrags[1]).Left:F1}" : " blue!=2"));

        byte[] shapeDoc = BuildSimpleUInk(
            w => WriteTestRect(w, 0, 0, 450, 500, 400, 160, 4, 0x1E5AFF),
            w => WriteTestInk(w, 1, 1, 0, 0, new (float X, float Y, float W)[] { (450, 240, 40), (0, 360, 40) },
                nibShape: 1, aspect: 0.6666667f, orientation: 0, cap: 2));
        var shapeModels = new List<PageModel> { new() { PageIndex = 0, ContentWidth = 1000, ContentHeight = 800 } };
        var shapeRes = UInkSerializer.Apply(shapeDoc, shapeModels);
        bool shapeDrawOk = false;
        if (shapeRes.Ok && shapeModels[0].Shapes.Count == 1)
        {
            try
            {
                var visual = new System.Windows.Media.DrawingVisual();
                using (var dc = visual.RenderOpen())
                    shapeModels[0].Shapes[0].Draw(dc);
                shapeDrawOk = true;
            }
            catch { shapeDrawOk = false; }
        }
        Check("矩形橡皮为 Shape 附加擦除遮罩且裁剪绘制不抛异常",
            shapeRes.Ok && shapeModels[0].Shapes.Count == 1 && shapeModels[0].Shapes[0].EraseMasks.Count == 1 && shapeDrawOk);

        byte[] shapeExport = UInkSerializer.Build(shapeModels, "shape-bake", null, null, null,
            UInkSerializer.Version11, 1.0, null, true);
        var shapeBakedModels = new List<PageModel> { new() { PageIndex = 0, ContentWidth = 1000, ContentHeight = 800 } };
        bool shapeExportValid = UInkSerializer.TryValidateComplete(shapeExport, out string shapeExportErr);
        bool shapeExportInspect = UInkSerializer.TryInspect(shapeExport, out var shapeExportInfo, out _);
        var shapeBakedRes = UInkSerializer.Apply(shapeExport, shapeBakedModels);
        Check("带擦除遮罩的 Shape 导出时烘焙为兼容 Polygon，不含 Erase/Clear",
            shapeExportValid && shapeExportInspect && shapeBakedRes.Ok && !shapeExportInfo.HasInkeysFeatures
            && shapeBakedRes.ShapeCount > 0
            && shapeBakedModels[0].Shapes.All(sh => sh.ShapeType == 6 && sh.HasFill && !sh.HasStroke
                && sh.EraseMasks.Count == 0 && ColorOf(sh.FillColor) == 0x1E5AFF),
            shapeExportErr + $" shapes={shapeBakedRes.ShapeCount}");

        byte[] invalidClearDoc = BuildSimpleUInk(
            w => WriteTestInk(w, 0, 0, 1, 0x1E5AFF, new (float X, float Y, float W)[] { (100, 100, 8), (200, 0, 8) }),
            w => WriteTestClear(w, 1, 1),
            w => WriteTestInk(w, 2, 1, 1, 0xE5484D, new (float X, float Y, float W)[] { (100, 200, 8), (200, 0, 8) }));
        var badModels = new List<PageModel> { new() { PageIndex = 0, ContentWidth = 600, ContentHeight = 600 } };
        bool badInspect = UInkSerializer.TryInspect(invalidClearDoc, out var badInfo, out _);
        var badRes = UInkSerializer.Apply(invalidClearDoc, badModels);
        Check("无效 Clear（与后一块共用 undoId）被忽略并标记另存",
            badInspect && badRes.Ok && badRes.StrokeCount == 2 && badInfo.RequiresSaveAs
            && badInfo.WarningText.Contains("无效 Clear") && !badInfo.HasInkeysFeatures
            && badRes.Note.Contains("无效"),
            badInfo.WarningText + " | " + badRes.Note);
    }

    private static byte[] BuildSimpleUInk(params Action<MpWriter>[] blocks)
    {
        var writer = new MpWriter();
        writer.WriteArray(7);
        writer.WriteUInt16(0);
        writer.WriteUInt16((ushort)UInkSerializer.Version11);
        writer.WriteString(Guid.NewGuid().ToString("D"));
        writer.WriteUInt32(1);
        writer.WriteUInt32(1);
        writer.WriteUInt32(1);
        writer.WriteUInt64(0);
        writer.WriteMap(5);
        writer.WriteString("type"); writer.WriteUInt16(2);
        writer.WriteString("pageGuid"); writer.WriteString(Guid.NewGuid().ToString("D"));
        writer.WriteString("pageIndex"); writer.WriteUInt32(0);
        writer.WriteString("pageNumber"); writer.WriteUInt32(1);
        writer.WriteString("layerIndex"); writer.WriteUInt32(0);
        foreach (var block in blocks)
            block(writer);
        return writer.ToArray();
    }

    private static void WriteTestInk(MpWriter w, int contentId, int undoId, int inkType, int color,
        (float X, float Y, float W)[] points, int nibShape = 0, float aspect = 0, int orientation = 0, int cap = 0)
    {
        w.WriteMap(nibShape >= 0 && inkType == 0 ? 10 : 8);
        w.WriteString("type"); w.WriteUInt16(3);
        w.WriteString("contentId"); w.WriteUInt32((uint)contentId);
        w.WriteString("undoId"); w.WriteUInt32((uint)undoId);
        w.WriteString("inkType"); w.WriteInt32(inkType);
        w.WriteString("color"); w.WriteMap(1); w.WriteString("fallback"); w.WriteUInt32((uint)color);
        w.WriteString("opacity"); w.WriteFloat32(1f);
        w.WriteString("texture"); w.WriteInt32(0);
        if (inkType == 0)
        {
            w.WriteString("nib");
            if (nibShape == 1)
            {
                w.WriteMap(3);
                w.WriteString("shape"); w.WriteInt32(1);
                w.WriteString("aspect"); w.WriteFloat32(aspect);
                w.WriteString("orientation"); w.WriteInt32(orientation);
            }
            else
            {
                w.WriteMap(2);
                w.WriteString("shape"); w.WriteInt32(0);
                w.WriteString("orientation"); w.WriteInt32(orientation);
            }
            w.WriteString("cap"); w.WriteInt32(cap);
        }
        w.WriteString("points"); w.WriteArray(points.Length);
        foreach (var p in points)
        {
            w.WriteMap(3);
            w.WriteString("x"); w.WriteFloat32(p.X);
            w.WriteString("y"); w.WriteFloat32(p.Y);
            w.WriteString("width"); w.WriteFloat32(p.W);
        }
    }

    private static void WriteTestRect(MpWriter w, int contentId, int undoId, float cx, float cy,
        float width, float height, float strokeWidth, int color)
    {
        w.WriteMap(6);
        w.WriteString("type"); w.WriteUInt16(5);
        w.WriteString("contentId"); w.WriteUInt32((uint)contentId);
        w.WriteString("undoId"); w.WriteUInt32((uint)undoId);
        w.WriteString("shapeType"); w.WriteInt32(2);
        w.WriteString("geometry"); w.WriteMap(4);
        w.WriteString("centerX"); w.WriteFloat32(cx);
        w.WriteString("centerY"); w.WriteFloat32(cy);
        w.WriteString("width"); w.WriteFloat32(width);
        w.WriteString("height"); w.WriteFloat32(height);
        w.WriteString("stroke"); w.WriteMap(3);
        w.WriteString("color"); w.WriteMap(1); w.WriteString("fallback"); w.WriteUInt32((uint)color);
        w.WriteString("opacity"); w.WriteFloat32(1f);
        w.WriteString("width"); w.WriteFloat32(strokeWidth);
    }

    private static void WriteTestClear(MpWriter w, int contentId, int undoId)
    {
        w.WriteMap(3);
        w.WriteString("type"); w.WriteUInt16(6);
        w.WriteString("contentId"); w.WriteUInt32((uint)contentId);
        w.WriteString("undoId"); w.WriteUInt32((uint)undoId);
    }

    private static void TestLayersAndDevices(string dir)
    {
        Line("── full-layers-devices.uink：多设备 / 多图层 / 子 Workspace 窗口叠加");
        var (info, result, pages) = LoadApply(dir, "full-layers-devices.uink");
        Check("2 页（W1、W2）", info.PageCount == 2 && result.Ok, $"{info.PageCount} {result.Error}");
        if (pages.Count == 2)
        {
            var w1 = pages[0];
            Check("W1 主表面：D1 蓝笔 + 黄矩形 + W2 窗口绿笔叠加",
                w1.Strokes.Count == 2 && ColorOf(w1.Strokes[0]) == 0x1E5AFF
                && w1.Strokes.Any(s => ColorOf(s) == 0x22A06B)
                && w1.Shapes.Count == 1 && w1.Shapes[0].ShapeType == 2 && w1.Shapes[0].HasFill,
                $"{w1.Strokes.Count}/{w1.Shapes.Count}");
            Check("W1 背景为网格 pattern=2", w1.Background.HasBackground && w1.Background.Pattern == 2,
                w1.Background.Pattern.ToString());
            var greenOverlay = w1.Strokes.FirstOrDefault(s => ColorOf(s) == 0x22A06B);
            Check("窗口绿笔已平移 (960,120)：首点 (1060,420)、带窗口裁剪",
                greenOverlay is UInkStroke gs && Near(gs.Ink.Points[0].X, 1060) && Near(gs.Ink.Points[0].Y, 420)
                && gs.Ink.ClipRect is Rect clip && Near(clip.X, 960) && Near(clip.Y, 120)
                && Near(clip.Width, 800) && Near(clip.Height, 600)
                && gs.Ink.Points.Count == 3,
                greenOverlay is UInkStroke g2 && g2.Ink.Points.Count > 0
                    ? $"{g2.Ink.Points[0].X:F0},{g2.Ink.Points[0].Y:F0} clip={g2.Ink.ClipRect}" : "no rich");

            var comp1 = w1.UInkComposition;
            Check("W1 合成表：3 Device（含 scaleFactor 1.25 与父子关系）、2 Workspace",
                comp1 is not null && comp1.Devices.Count == 3 && comp1.Workspaces.Count == 2
                && Near(comp1.Devices[0].ScaleFactor, 1.25, 1e-4)
                && comp1.Devices[2].DeviceType == 1
                && comp1.Devices[2].ParentDeviceGuid == comp1.Devices[0].Guid
                && comp1.Workspaces.Any(w => w.ParentWorkspaceGuid == comp1.PrimaryWorkspaceGuid));
            Check("W1 合成额外表面：D2 Secondary 红笔 + W2/D3 WindowOverlay 绿笔（局部坐标）",
                comp1 is not null
                && comp1.Surfaces.Any(s => s.Kind == "Secondary" && s.DeviceGuid.EndsWith("0002")
                    && s.Strokes.Count == 1 && ColorOf(s.Strokes[0]) == 0xE5484D
                    && s.Strokes[0] is UInkStroke rs && Near(rs.Ink.Points[0].X, 300) && Near(rs.Ink.Points[0].Y, 600))
                && comp1.Surfaces.Any(s => s.Kind == "WindowOverlay" && s.DeviceGuid.EndsWith("0003")
                    && s.Background is not null && s.Strokes.Count == 1 && ColorOf(s.Strokes[0]) == 0x22A06B
                    && Near(s.X, 960) && Near(s.Y, 120) && Near(s.Width, 800) && Near(s.Height, 600)
                    && s.Transform is { Length: 6 } tr && Near(tr[4], 960) && Near(tr[5], 120)
                    && s.Strokes[0] is UInkStroke os && os.Ink.Points.Count == 3
                    && Near(os.Ink.Points[0].X, 100) && Near(os.Ink.Points[2].X, 700)));
            Check("W2 页独立为 D3 绿笔（局部坐标）",
                pages[1].Strokes.Count == 1 && pages[1].Shapes.Count == 0
                && ColorOf(pages[1].Strokes[0]) == 0x22A06B
                && pages[1].Strokes[0] is UInkStroke w2s && Near(w2s.Ink.Points[0].X, 100),
                pages[1].Strokes.Count > 0 ? ColorOf(pages[1].Strokes[0]).ToString("X6") : "none");
        }
    }

    private static void TestOtherFixtures(string dir)
    {
        Line("── 完整级公开样例：基础外观 / 标准 PPT / Media / 对象层 / HDR 高级 / 预设");

        var (_, r1, p1) = LoadApply(dir, "basic-appearance.uink");
        Check("basic-appearance：4 笔 + 6 Shape，背景点阵、半透明、笔尖、端帽、虚线与圆角",
            r1.Ok && r1.StrokeCount == 4 && r1.ShapeCount == 6 && p1.Count == 1
            && p1[0].Background.HasBackground && p1[0].Background.Pattern == 1,
            $"k={r1.StrokeCount}, s={r1.ShapeCount}");
        if (r1.Ok && p1.Count == 1)
        {
            var page = p1[0];
            var strokes = page.Strokes.OfType<UInkStroke>().Select(s => s.Ink).ToList();
            Check("Pen 半透明 0.5、4 点、宽 8", strokes.Count == 4 && Near(strokes[0].Opacity, 0.5)
                && strokes[0].Points.Count == 4 && Near(strokes[0].Points[0].Width, 8), strokes.Count.ToString());
            Check("Highlighter 矩形笔尖 aspect=0.125、Fixed、cap=2、opacity=0.4",
                strokes.Count == 4 && strokes[1].InkType == 2 && Near(strokes[1].Opacity, 0.4)
                && strokes[1].Nib.IsRectangle && Near(strokes[1].Nib.Aspect, 0.125, 1e-4)
                && strokes[1].Nib.Orientation == 0 && strokes[1].Cap == 2
                && Near(strokes[1].Points[0].Width, 24));
            Check("Square(cap=1) 与 Butt(cap=2) 粗笔迹",
                strokes.Count == 4 && strokes[2].Cap == 1 && strokes[3].Cap == 2);
            var sh = page.Shapes;
            Check("双向虚线箭头 dash=[16,8]、两端 OpenArrow",
                sh.Count == 6 && sh[0].ShapeType == 0 && sh[0].HasDash
                && sh[0].DashArray.SequenceEqual(new[] { 16.0, 8.0 })
                && sh[0].StartMarker == 1 && sh[0].EndMarker == 1);
            Check("点线 [0,18] Round 圆点", sh.Count == 6 && sh[1].HasDash
                && sh[1].DashArray.SequenceEqual(new[] { 0.0, 18.0 }) && sh[1].LineCap == 0);
            Check("Butt+Miter+endMarker 折线与 Square+Bevel 折线",
                sh.Count == 6 && sh[2].ShapeType == 1 && sh[2].LineCap == 2 && sh[2].LineJoin == 1
                && sh[2].EndMarker == 1 && !sh[2].HasDash
                && sh[3].LineCap == 1 && sh[3].LineJoin == 2);
            Check("圆角矩形 rx=24 ry=16、fillOpacity=0.3",
                sh.Count == 6 && sh[4].ShapeType == 2 && Near(sh[4].CornerRadiusX, 24)
                && Near(sh[4].CornerRadiusY, 16) && Near(sh[4].FillOpacity, 0.3));
            Check("椭圆 strokeOpacity=0.6、dash=[24,12]、dashOffset=6",
                sh.Count == 6 && sh[5].ShapeType == 4 && Near(sh[5].StrokeOpacity, 0.6)
                && sh[5].DashArray.SequenceEqual(new[] { 24.0, 12.0 }) && Near(sh[5].DashOffset, 6));
        }

        var (info2, r2, p2) = LoadApply(dir, "standard-ppt.uink");
        Check("standard-ppt：5 页、5 笔 + 1 Shape，workspaceType=2、hostId、currentPageIndex=1",
            r2.Ok && r2.PageCount == 5 && r2.StrokeCount == 5 && r2.ShapeCount == 1
            && info2.WorkspaceType == 2 && info2.WorkspaceHostId == "INKEYS-PPT-7B58E2A1"
            && info2.CurrentPageIndex == 1 && info2.NormalPageCount == 4 && info2.RetainedPageCount == 1,
            $"p={r2.PageCount}, k={r2.StrokeCount}, s={r2.ShapeCount}");
        if (p2.Count == 5)
        {
            Check("PPT SlideID 256/257 保留为未绑定并提示，不按页码伪附着",
                p2[0].UInkSlideId == "256" && p2[0].UInkBinding == 0 && !p2[0].UInkSlideBound
                && !string.IsNullOrEmpty(p2[0].UInkSlideWarning)
                && p2[1].UInkSlideId == "257" && !p2[1].UInkSlideBound
                && !string.IsNullOrEmpty(p2[1].UInkSlideWarning));
            Check("binding=1 按 pageIndex+1 绑定；Retained 页 state=1；末页 pageKind=1",
                p2[2].UInkBinding == 1 && p2[2].UInkSlideBound
                && p2[3].UInkPageState == 1 && p2[3].UInkSlideId == "258"
                && p2[4].UInkPageKind == 1);
        }

        var (_, r3, p3) = LoadApply(dir, "standard-media.uink");
        Check("standard-media：1 笔 + 7 个 Media，viewport=(100,50,1.5) 已应用",
            r3.Ok && r3.PageCount == 1 && r3.StrokeCount == 1 && r3.ShapeCount == 0
            && r3.MediaCount == 7 && p3.Count == 1
            && p3[0].MediaItems.Count == 7
            && Near(p3[0].UInkViewportX, 100) && Near(p3[0].UInkViewportY, 50) && Near(p3[0].UInkViewportScale, 1.5),
            $"k={r3.StrokeCount}, m={r3.MediaCount}, err={r3.Error}");
        if (r3.Ok && p3.Count == 1)
        {
            var page = p3[0];
            Check("⑤ 红笔 viewport 后 Device (75,315)→(525,315)、宽 9",
                page.Strokes.Count == 1 && page.Strokes[0] is UInkStroke rs
                && rs.Ink.Points.Count == 2 && Near(rs.Ink.Points[0].X, 75) && Near(rs.Ink.Points[0].Y, 315)
                && Near(rs.Ink.Points[1].X, 525) && Near(rs.Ink.Points[1].Y, 315)
                && Near(rs.Ink.Points[0].Width, 9));
            var media = page.MediaItems;
            Check("Media 顺序/contentId：0,1,2,3,5,6,7",
                media.Select(m => m.ContentId).SequenceEqual(new[] { 0, 1, 2, 3, 5, 6, 7 }),
                string.Join(",", media.Select(m => m.ContentId)));
            if (media.Count == 7)
            {
                Check("① quadrants Contain：框 (60,75) 480×480、图像 32×16 已解码",
                    media[0].Fit == 1 && Near(media[0].Width, 480) && Near(media[0].Height, 480)
                    && Near(media[0].Transform[4], 60) && Near(media[0].Transform[5], 75)
                    && media[0].Image is not null && !media[0].IsMissing
                    && Near(media[0].NaturalWidth, 32) && Near(media[0].NaturalHeight, 16),
                    $"img={media[0].Image is not null} status={media[0].Status}");
                Check("② quadrants Cover：框 (630,75) 240×240", media[1].Fit == 2
                    && Near(media[1].Width, 240) && Near(media[1].Height, 240)
                    && Near(media[1].Transform[4], 630) && Near(media[1].Transform[5], 75));
                Check("③ crop 左半 Fill + 旋转 90°：Transform 映射到 Canvas (930,75)-(1170,315)",
                    media[2].Fit == 0 && media[2].Crop is { } crop
                    && Near(crop.Width, 16) && Near(crop.Height, 16)
                    && media[2].Transform.SequenceEqual(new[] { 0.0, 1.0, -1.0, 0.0, 1170.0, 75.0 }),
                    string.Join(",", media[2].Transform.Select(v => v.ToString("F1"))));
                Check("④ SVG fit=None 64×64→96×96、opacity 0.6、静态栅格化成功",
                    media[3].Fit == 3 && Near(media[3].Width, 96) && Near(media[3].Opacity, 0.6)
                    && media[3].Image is not null && !media[3].IsMissing && media[3].Status == "SVG",
                    media[3].Status);
                Check("⑥ missing.png 缺失保留占位 360×202.5 @(60,615)",
                    media[4].IsMissing && Near(media[4].Width, 360) && Near(media[4].Height, 202.5)
                    && Near(media[4].Transform[4], 60) && Near(media[4].Transform[5], 615));
                Check("⑦ PDF 资源包读取实际第 2 页并渲染",
                    media[5].IsPdf && media[5].Image is not null && !media[5].IsMissing
                    && media[5].ActualPageCount == 2 && media[5].ActualPageIndex == 1
                    && Near(media[5].Width, 480) && Near(media[5].Height, 270)
                    && Near(media[5].Transform[4], 510) && Near(media[5].Transform[5], 615),
                    $"pdfimg={media[5].Image is not null} status={media[5].Status} pages={media[5].ActualPageCount} idx={media[5].ActualPageIndex}");
                Check("⑧ WAV 参数保留：音量 0.8、不自动播放、不循环、资源字节已加载",
                    media[6].IsAudio && Near(media[6].Volume, 0.8, 1e-4) && !media[6].Autoplay
                    && !media[6].Loop && media[6].ResourceBytes is { Length: > 1000 }
                    && !media[6].IsMissing);
            }
        }

        var (_, r4, p4) = LoadApply(dir, "standard-shape-object.uink");
        Check("standard-shape-object：1 笔 + 16 Shape；箭头/长方体 2 个有效对象组；对象3 缺部件回退",
            r4.Ok && r4.StrokeCount == 1 && r4.ShapeCount == 16 && p4.Count == 1
            && p4[0].ObjectGroups.Count == 2
            && p4[0].ObjectGroups[0].PartCount == 2 && p4[0].ObjectGroups[0].Parts.Count == 2
            && p4[0].ObjectGroups[1].PartCount == 12 && p4[0].ObjectGroups[1].Parts.Count == 12
            && p4[0].Shapes.Count(s => s.ObjectGroupId is null) == 2
            && p4[0].UInkUndoSnapshots.Count == 4,
            $"k={r4.StrokeCount}, s={r4.ShapeCount}, groups={p4[0].ObjectGroups.Count}, snaps={p4[0].UInkUndoSnapshots.Count}");
        if (r4.Ok && p4.Count == 1 && p4[0].ObjectGroups.Count == 2)
        {
            Check("长方体 12 部件中 3 条隐藏边 dash=[12,18]",
                p4[0].ObjectGroups[1].Parts.Count(s => s.HasDash
                    && s.DashArray.SequenceEqual(new[] { 12.0, 18.0 })) == 3);
        }

        var (_, r5, p5) = LoadApply(dir, "full-hdr-advanced.uink");
        Check("full-hdr-advanced：可见 3 笔 + 2 Shape（1 原稿被隐藏）",
            r5.Ok && r5.StrokeCount == 3 && r5.ShapeCount == 2 && p5.Count == 1
            && p5[0].UInkHiddenStrokes.Count == 1 && p5[0].UInkUndoSnapshots.Count == 6,
            $"k={r5.StrokeCount}, s={r5.ShapeCount}, hidden={p5[0].UInkHiddenStrokes.Count}, snaps={p5[0].UInkUndoSnapshots.Count}");
        if (r5.Ok && p5.Count == 1)
        {
            var page = p5[0];
            var rich = page.Strokes.OfType<UInkStroke>().Select(s => s.Ink).ToList();
            Check("① scrgb HDR 颜色保留 fallback+components [1.8,0.65,0.1]",
                rich.Count == 3 && rich[0].Color.IsHdr && rich[0].Color.Space == "scrgb"
                && rich[0].Color.Components.SequenceEqual(new[] { 1.8f, 0.65f, 0.1f })
                && rich[0].Color.Fallback == Color.FromRgb(0xFF, 0xCC, 0x00),
                $"space={rich[0].Color.Space} comps={string.Join(",", rich[0].Color.Components)}");
            Check("② Advanced Highlighter 点级锚点成对：idx1 橙 0.6、idx3 洋红 0.3",
                rich.Count == 3 && rich[1].InkType == 3 && Near(rich[1].Opacity, 0.5)
                && rich[1].Nib.IsRectangle && rich[1].Points.Count == 5
                && rich[1].Points[1].Color is not null && Near(rich[1].Points[1].Opacity ?? -1, 0.6)
                && rich[1].Points[1].Color!.Fallback == Color.FromRgb(0xFF, 0x8A, 0x00)
                && rich[1].Points[3].Color is not null && Near(rich[1].Points[3].Opacity ?? -1, 0.3)
                && rich[1].Points[3].Color!.Fallback == Color.FromRgb(0xD6, 0x33, 0x84));
            Check("③ 私有纹理 130 保留不丢、按宽度 8 绘制",
                rich.Count == 3 && rich[2].Texture == 130 && Near(rich[2].Points[0].Width, 8));
            Check("④ srgb 扩展描边 #3366FF 保存；⑥ Circle r120 可见",
                page.Shapes.Count == 2
                && page.Shapes[0].StrokeColorValue.HasExtended
                && page.Shapes[0].StrokeColorValue.Space == "srgb"
                && page.Shapes[0].StrokeColorValue.Components.SequenceEqual(new[] { 0.2f, 0.4f, 1f })
                && page.Shapes[1].ShapeType == 5 && Near(page.Shapes[1].Radius, 120));
            Check("撤回 ⑥ 后 ⑤ 重新显示：第 5 组快照 4 笔，第 6 组快照 3 笔",
                page.UInkUndoSnapshots.Count == 6
                && page.UInkUndoSnapshots[4].Strokes.Count == 4
                && page.UInkUndoSnapshots[5].Strokes.Count == 3);
        }

        var (_, r6, p6) = LoadApply(dir, "full-shape-preset.uink");
        Check("full-shape-preset：16 Shape、3 个对象组（cuboid/circle/未知 preset 整体对象层）",
            r6.Ok && r6.ShapeCount == 16 && p6.Count == 1
            && p6[0].ObjectGroups.Count == 3
            && p6[0].ObjectGroups[0].Preset == "cuboid" && p6[0].ObjectGroups[0].PartCount == 12
            && p6[0].ObjectGroups[1].Preset == "circle" && p6[0].ObjectGroups[1].PartCount == 2
            && p6[0].ObjectGroups[2].Preset == "x-example-unknown" && p6[0].ObjectGroups[2].PartCount == 2,
            $"s={r6.ShapeCount}, groups={p6[0].ObjectGroups.Count}");
        if (r6.Ok && p6.Count == 1 && p6[0].ObjectGroups.Count == 3)
        {
            var g0 = p6[0].ObjectGroups[0];
            Check("cuboid revision=3、transform [1.5..700,620]、隐藏边 3 条 dash=[12,18]",
                g0.Revision == 3 && g0.Transform is { Length: 6 } gt
                && Near(gt[0], 1.5) && Near(gt[4], 700) && Near(gt[5], 620)
                && g0.Parts.Count(s => s.HasDash && s.DashArray.SequenceEqual(new[] { 12.0, 18.0 })) == 3);
            Check("circle aux=1 含中心辅助点；预设注册表识别 cuboid/circle、不识别私有 x-example-unknown",
                p6[0].ObjectGroups[1].Aux == 1
                && UInkPresetRegistry.IsKnown("cuboid") && UInkPresetRegistry.IsKnown("circle")
                && !UInkPresetRegistry.IsKnown("x-example-unknown"));
        }
    }

    private static void TestFullExtensions(string dir)
    {
        Line("── 完整级补充：副屏渲染 / 音视频配套 / 预设编辑重建 / 资源包写出 / PPT 保留页提示");

        var (_, r1, p1) = LoadApply(dir, "full-layers-devices.uink");
        if (r1.Ok && p1.Count > 0 && p1[0].UInkComposition is { } comp)
        {
            var secondary = comp.Surfaces.FirstOrDefault(s => s.Kind == "Secondary");
            bool hasRed = false;
            try
            {
                var canvas = new UInkSurfaceCanvas { Surface = secondary, Width = 192, Height = 108 };
                canvas.Measure(new Size(192, 108));
                canvas.Arrange(new Rect(0, 0, 192, 108));
                canvas.UpdateLayout();
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(192, 108, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(canvas);
                var pixels = new byte[192 * 108 * 4];
                rtb.CopyPixels(pixels, 192 * 4, 0);
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    if (pixels[i + 2] > 160 && pixels[i + 1] < 130 && pixels[i] < 130)
                    {
                        hasRed = true;
                        break;
                    }
                }
            }
            catch { }
            Check("D2 副屏表面已由 UInkSurfaceCanvas 实际绘制（红色笔迹可见）",
                secondary is not null && hasRed, $"hasRed={hasRed}");
        }
        else
            Check("D2 副屏表面已由 UInkSurfaceCanvas 实际绘制（红色笔迹可见）", false, r1.Error);

        var (_, r2, p2) = LoadApply(dir, "standard-media.uink");
        if (r2.Ok && p2.Count > 0 && p2[0].MediaItems.FirstOrDefault(m => m.IsAudio) is { } audio)
        {
            bool prepared = UInkMediaPlaybackLayer.TryPrepareMediaFile(audio, out string? tempPath)
                && !string.IsNullOrEmpty(tempPath) && File.Exists(tempPath);
            Check("音频播放接入：WAV 可安全落到临时播放缓存且保持音量/不自动/不循环参数",
                prepared && Near(audio.Volume, 0.8) && !audio.Autoplay && !audio.Loop
                && (audio.ResourceBytes?.Length ?? 0) > 1000,
                tempPath ?? "null");
            var fakeVideo = new UInkMedia
            {
                MimeType = "video/mp4",
                Path = "video.mp4",
                ResourceBytes = new byte[] { 0, 1, 2, 3 },
                Status = "Video"
            };
            Check("视频播放判定：有资源字节的视频由 UInkMediaPlaybackLayer 播放而非缺失占位",
                fakeVideo.IsVideoPlayable && UInkMediaPlaybackLayer.TryPrepareMediaFile(fakeVideo, out _));
        }
        else
            Check("音频播放接入：WAV 可安全落到临时播放缓存且保持音量/不自动/不循环参数", false, r2.Error);

        var (_, r3, p3) = LoadApply(dir, "full-shape-preset.uink");
        if (r3.Ok && p3.Count > 0 && p3[0].ObjectGroups.Count >= 2)
        {
            var page = p3[0];
            var circle = page.ObjectGroups[1];
            long oldRevision = circle.Revision;
            double oldRadius = circle.Parts.Count > 0 ? circle.Parts[0].Radius : 0;
            var construction = UInkObjectEditor.CloneMap(circle.Construction!);
            var end = (Dictionary<string, object?>)construction["end"]!;
            end["x"] = Convert.ToDouble(end["x"]) + 30;
            bool rebuilt = UInkObjectEditor.TryReplacePreset(page, circle, construction, circle.Style, out string err);
            Check("circle 预设按新参数重建：替换全部部件、revision+1、保持 aux 与对象整组",
                rebuilt && circle.Revision == oldRevision + 1 && circle.Parts.Count == 2
                && circle.Parts.All(p => p.ObjectRevision == circle.Revision && p.ObjectGroupId == circle.Id)
                && page.ObjectGroups[1].Preset == "circle" && circle.Root is not null,
                err);
            if (rebuilt && circle.Parts.Count > 0)
            {
                Check("circle 重建后主圆半径发生变化", Math.Abs(circle.Parts[0].Radius - oldRadius) > 0.5,
                    $"before={oldRadius:F2}, after={circle.Parts[0].Radius:F2}");
            }

            var cuboid = page.ObjectGroups[0];
            long oldCubeRev = cuboid.Revision;
            var cc = UInkObjectEditor.CloneMap(cuboid.Construction!);
            cc["height"] = Convert.ToDouble(cc["height"]) + 40;
            bool cubeRebuilt = UInkObjectEditor.TryReplacePreset(page, cuboid, cc, cuboid.Style, out string cubeErr);
            Check("cuboid 预设编辑后 12 部件整体替换、revision+1、保留 transform",
                cubeRebuilt && cuboid.Revision == oldCubeRev + 1 && cuboid.Parts.Count == 12
                && cuboid.Transform is { Length: 6 } ct && Near(ct[4], 700) && Near(ct[5], 620),
                cubeErr);

            // PRESET-23 闭合虚线拆段
            var rootShape = new UInkShape
            {
                ShapeType = 5, HasStroke = true, HasFill = true, StrokeWidth = 2,
                StrokeColorValue = UInkColor.FromColor(Colors.Black),
                FillColorValue = UInkColor.FromColor(Colors.Red),
                StrokeOpacity = 1, FillOpacity = 0.5
            };
            var synthetic = new UInkObjectGroup
            {
                Id = "preset23-test", Revision = 1, Preset = "circle", PartCount = 1,
                Transform = new double[] { 1, 0, 0, 1, 0, 0 }, Root = rootShape,
                Construction = new Dictionary<string, object?>
                {
                    ["start"] = new Dictionary<string, object?> { ["x"] = 100.0, ["y"] = 100.0 },
                    ["end"] = new Dictionary<string, object?> { ["x"] = 150.0, ["y"] = 100.0 },
                    ["mode"] = 1
                },
                Style = new Dictionary<string, object?>
                {
                    ["stroke"] = true, ["fill"] = true, ["linePattern"] = 1, ["width"] = 2.0,
                    ["strokeColor"] = UInkColor.FromColor(Colors.Black),
                    ["fillColor"] = UInkColor.FromColor(Colors.Red)
                }
            };
            bool p23 = UInkPresetRegistry.TryRebuild(synthetic, out var p23Parts, out string p23Err);
            Check("PRESET-23 闭合虚线拆成填充 + 8 段 Polyline，奇数段反向且 dash=[4w,6w]",
                p23 && p23Parts.Count == 9
                && p23Parts[0].HasFill && !p23Parts[0].HasStroke
                && p23Parts.Skip(1).All(x => x.ShapeType == 1 && x.HasStroke && !x.HasFill)
                && p23Parts[1].DashArray.SequenceEqual(new[] { 8.0, 12.0 })
                && (p23Parts[2].Points[^1] - p23Parts[1].Points[^1]).Length < 0.01,
                p23Err + $" count={p23Parts.Count}");
        }
        else
            Check("预设对象编辑重建", false, r3.Error);

        // 资源包写出：旧/新并集并提交
        if (r2.Ok && p2.Count > 0)
        {
            string tmp = Path.Combine(Path.GetTempPath(), "uink-extra-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                string target = Path.Combine(tmp, "with-extra.uink");
                var plan = UInkExtraWriter.BuildPlan(target, p2[0].MediaItems);
                byte[] dummyMain = new byte[] { 1, 2, 3, 4, 5 };
                bool validated = false;
                UInkExtraWriter.CommitWithExtra(target, dummyMain, plan, bytes =>
                {
                    validated = bytes.SequenceEqual(dummyMain);
                    if (!validated) throw new InvalidDataException("主文件校验字节不一致");
                });
                var names = new HashSet<string>(StringComparer.Ordinal);
                int entryCount;
                using (var zip = ZipFile.OpenRead(target + ".extra"))
                {
                    foreach (var entry in zip.Entries) names.Add(entry.FullName);
                    entryCount = zip.Entries.Count;
                }
                Check("资源包写出：生成 .uink.extra，含全部 Media 引用并先通过临时文件校验",
                    File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(dummyMain)
                    && plan.Bytes is { Length: > 1000 } && plan.RequiredPaths.Count >= 4
                    && plan.RequiredPaths.All(names.Contains) && validated,
                    $"entries={entryCount}, required={plan.RequiredPaths.Count}");
                var plan2 = UInkExtraWriter.BuildPlan(target, Array.Empty<UInkMedia>());
                UInkExtraWriter.CommitWithExtra(target, dummyMain, plan2, _ => { });
                Check("资源包并集写回：主文件不再引用资源时在主文件落盘后清理旧 .extra",
                    !File.Exists(target + ".extra"));
            }
            catch (Exception ex)
            {
                Check("资源包写出：生成 .uink.extra，含全部 Media 引用并先通过临时文件校验", false, ex.Message);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }
        }

        var (_, r4, _) = LoadApply(dir, "standard-ppt.uink");
        Check("PPT 未绑定警告进入打开提示（UInkNotice）", r4.Ok && r4.Note != null
            && r4.Note.Contains("未绑定", StringComparison.Ordinal), r4.Note ?? "null");
    }

    private static void TestLongArrayEncoding()
    {
        Line("── 长数组 MessagePack 边界 15 / 65535 / 65536");
        var w15 = new MpWriter(); w15.WriteArray(15);
        Check("WriteArray(15) = fixarray 0x9F", w15.ToArray().SequenceEqual(new byte[] { 0x9F }));
        var w65535 = new MpWriter(); w65535.WriteArray(65535);
        Check("WriteArray(65535) = array16 0xDC FF FF",
            w65535.ToArray().SequenceEqual(new byte[] { 0xDC, 0xFF, 0xFF }));
        var w65536 = new MpWriter(); w65536.WriteArray(65536);
        Check("WriteArray(65536) = array32 0xDD 00 01 00 00",
            w65536.ToArray().SequenceEqual(new byte[] { 0xDD, 0x00, 0x01, 0x00, 0x00 }));
        var wm = new MpWriter(); wm.WriteMap(65536);
        Check("WriteMap(65536) = map32 0xDF 00 01 00 00",
            wm.ToArray().SequenceEqual(new byte[] { 0xDF, 0x00, 0x01, 0x00, 0x00 }));
        var ws = new MpWriter(); ws.WriteString(new string('a', 65536));
        var sb = ws.ToArray();
        Check("WriteString(65536) = str32 0xDB 00 01 00 00",
            sb.Length == 5 + 65536 && sb[0] == 0xDB && sb[1] == 0 && sb[2] == 1 && sb[3] == 0 && sb[4] == 0,
            $"len={sb.Length}, head={sb.Take(5).Select(b => b.ToString("X2")).Aggregate((a, b) => a + " " + b)}");

        foreach (int count in new[] { 65535, 65536 })
        {
            var page = new PageModel { PageIndex = 0, ContentWidth = 1000, ContentHeight = 1000 };
            var pts = new StylusPointCollection(count);
            for (int i = 0; i < count; i++)
                pts.Add(new StylusPoint(10 + (i % 900), 10 + (i / 900), 0.5f));
            var attrs = new DrawingAttributes { Color = Colors.Blue, Width = 4, Height = 4, IgnorePressure = true };
            page.Strokes.Add(new Stroke(pts, attrs));
            page.Strokes.Add(new Stroke(new StylusPointCollection(new[] { new StylusPoint(500, 500) }),
                new DrawingAttributes { Color = Colors.Red, Width = 6, Height = 6, IgnorePressure = true }));
            byte[] data = UInkSerializer.Build(new[] { page }, "long-" + count, null, null, null,
                UInkSerializer.Version11, 1.0, null, true);
            bool valid = UInkSerializer.TryValidateComplete(data, out string vErr);
            Check($"长笔迹 {count} 点：编码后可完整校验（含后续 Canvas/第二笔）", valid, vErr);
            if (valid)
            {
                var models = new List<PageModel> { new() { PageIndex = 0, ContentWidth = 1000, ContentHeight = 1000 } };
                var res = UInkSerializer.Apply(data, models);
                Check($"长笔迹 {count} 点：回读点数与块边界正确、蓝色笔 1 笔 + 红色笔 1 笔",
                    res.Ok && res.StrokeCount == 2 && models[0].Strokes.Count == 2
                    && models[0].Strokes[0].StylusPoints.Count == count
                    && models[0].Strokes[1].StylusPoints.Count == 1,
                    $"ok={res.Ok}, strokes={res.StrokeCount}, n={(models[0].Strokes.Count > 0 ? models[0].Strokes[0].StylusPoints.Count : -1)}");
            }
        }
    }

    private static void TestRoundTripIdentity()
    {
        Line("── 写入端：身份 GUID 保留 / 另存新逻辑文件换 Header.guid / 完整保存校验");
        var page = new PageModel { PageIndex = 0, ContentWidth = 800, ContentHeight = 600 };
        page.Strokes.Add(new Stroke(new StylusPointCollection(new[] { new StylusPoint(100, 100), new StylusPoint(200, 150) }),
            new DrawingAttributes { Color = Colors.Blue, Width = 5, Height = 5, IgnorePressure = true }));
        page.Shapes.Add(new UInkShape { ShapeType = 2, CenterX = 300, CenterY = 300, Width = 120, Height = 80, Rotation = 0.3,
            HasStroke = true, StrokeColor = Colors.Red, StrokeWidth = 4, HasFill = true, FillColor = Colors.Yellow });
        page.UInkPageGuid = Guid.NewGuid().ToString("D");

        byte[] first = UInkSerializer.Build(new[] { page }, "rt", null, null, null, UInkSerializer.Version11, 1.0, null, true);
        bool firstOk = UInkSerializer.TryValidateComplete(first, out string firstErr);
        Check("首次写入完整校验通过", firstOk, firstErr);
        Check("首次写入可独立读取身份", UInkSerializer.TryReadIdentity(first, out var id1, out _), "");
        if (firstOk)
        {
            Check("首次写入生成合法 Header/Device/Workspace GUID",
                id1.HeaderGuid.Length == 36 && id1.DeviceGuid.Length == 36 && id1.WorkspaceGuid.Length == 36,
                $"{id1.HeaderGuid}/{id1.DeviceGuid}/{id1.WorkspaceGuid}");
            Check("首次写入保留页面 pageGuid", id1.PageGuids.Count == 1 && id1.PageGuids[0] == page.UInkPageGuid);

            byte[] same = UInkSerializer.Build(new[] { page }, "rt", null, null, null, UInkSerializer.Version11, 1.0, id1, false);
            UInkSerializer.TryReadIdentity(same, out var id2, out _);
            Check("同一逻辑文件完整保存：Header/Device/Workspace/页面 GUID 全部保留",
                id2.HeaderGuid == id1.HeaderGuid && id2.DeviceGuid == id1.DeviceGuid
                && id2.WorkspaceGuid == id1.WorkspaceGuid && id2.PageGuids.SequenceEqual(id1.PageGuids));

            byte[] copy = UInkSerializer.Build(new[] { page }, "rt-copy", null, null, null, UInkSerializer.Version11, 1.0, id1, true);
            UInkSerializer.TryReadIdentity(copy, out var id3, out _);
            Check("另存为新逻辑文件：Header.guid 换新，Device/Workspace/页面 GUID 保留",
                id3.HeaderGuid != id1.HeaderGuid && id3.DeviceGuid == id1.DeviceGuid
                && id3.WorkspaceGuid == id1.WorkspaceGuid && id3.PageGuids.SequenceEqual(id1.PageGuids),
                $"{id1.HeaderGuid} -> {id3.HeaderGuid}");

            var models = new List<PageModel> { new() { PageIndex = 0, ContentWidth = 800, ContentHeight = 600 } };
            var res = UInkSerializer.Apply(first, models);
            Check("写入的 Shape 可从 UInk 读回并保留旋转/描边/填充",
                res.Ok && models[0].Shapes.Count == 1 && Near(models[0].Shapes[0].Rotation, 0.3, 1e-4)
                && models[0].Shapes[0].HasStroke && models[0].Shapes[0].HasFill,
                $"shapes={models[0].Shapes.Count}");
        }

        // 完整保存必须拒绝截断数据（模拟校验失败）
        byte[] truncated = first.Take(first.Length - 3).ToArray();
        Check("截断的 UInk 无法通过完整校验", !UInkSerializer.TryValidateComplete(truncated, out _));
    }

    private static void TestFullWriteRoundTrip()
    {
        Line("── 完整级写入：HDR/点级锚点/扩展参数/背景/Media/隐藏原稿/对象层");
        var page = new PageModel { PageIndex = 0, ContentWidth = 1920, ContentHeight = 1080 };
        page.Background.HasBackground = true;
        page.Background.Pattern = 1;
        page.Background.Color = UInkColor.FromColor(Color.FromRgb(0xFA, 0xF7, 0xF0));
        var hdr = UInkColor.Create(Color.FromRgb(0xFF, 0xCC, 0x00), "scrgb", new[] { 1.8f, 0.65f, 0.1f });
        var ink = new UInkInk
        {
            InkType = 3,
            Color = hdr,
            Opacity = 0.5,
            Texture = 130,
            Nib = new UInkNib { Shape = 1, Aspect = 0.125, Orientation = 0 },
            Cap = 2,
            RenderOnlyWhenLatest = false
        };
        ink.Points.Add(new UInkInkPoint { X = 100, Y = 200, Width = 24 });
        ink.Points.Add(new UInkInkPoint { X = 300, Y = 220, Width = 24,
            Color = UInkColor.FromColor(Color.FromRgb(0xFF, 0x8A, 0x00)), Opacity = 0.6 });
        ink.Points.Add(new UInkInkPoint { X = 500, Y = 200, Width = 12 });
        page.Strokes.Add(new UInkStroke(ink));

        var shape = new UInkShape
        {
            ShapeType = 2, CenterX = 400, CenterY = 500, Width = 320, Height = 180,
            CornerRadiusX = 24, CornerRadiusY = 16,
            HasStroke = true, StrokeColor = Color.FromRgb(0x33, 0x66, 0xFF), StrokeWidth = 6,
            StrokeOpacity = 0.6, LineCap = 2, LineJoin = 1,
            HasFill = true, FillColor = Color.FromRgb(0x1E, 0x5A, 0xFF), FillOpacity = 0.3
        };
        shape.StrokeColorValue = UInkColor.Create(Color.FromRgb(0x33, 0x66, 0xFF), "srgb", new[] { 0.2f, 0.4f, 1f });
        shape.DashArray.AddRange(new[] { 24.0, 12.0 });
        shape.DashOffset = 6;
        page.Shapes.Add(shape);

        var line = new UInkShape
        {
            ShapeType = 0, HasStroke = true, StrokeColor = Color.FromRgb(0x1E, 0x5A, 0xFF),
            StrokeWidth = 4
        };
        line.Points.Add(new Point(700, 700));
        line.Points.Add(new Point(900, 700));
        line.DashArray.AddRange(new[] { 16.0, 8.0 });
        line.StartMarker = 1; line.EndMarker = 1; line.LineJoin = 2;
        line.ObjectGroupId = "eeeeeeee-0010-4000-8000-000000000001";
        line.ObjectId = line.ObjectGroupId; line.ObjectRevision = 2; line.ObjectPreset = "arrow";
        line.ObjectPartCount = 1; line.ObjectPartIndex = 0;
        line.ObjectTransform = new double[] { 1, 0, 0, 1, 700, 700 };
        line.ObjectConstruction = new Dictionary<string, object?> { ["start"] = new Dictionary<string, object?> { ["x"] = 700, ["y"] = 700 } };
        page.Shapes.Add(line);

        var media = new UInkMedia { ContentId = 99, Path = "audio/chime.wav", MimeType = "audio/wav",
            Width = 0, Height = 0, Volume = 0.8, Autoplay = false, Loop = false };
        page.MediaItems.Add(media);
        var hiddenInk = new UInkInk { InkType = 1, Color = UInkColor.FromColor(Colors.DimGray), Opacity = 1 };
        hiddenInk.Points.Add(new UInkInkPoint { X = 1000, Y = 300, Width = 5 });
        hiddenInk.Points.Add(new UInkInkPoint { X = 1100, Y = 300, Width = 5 });
        hiddenInk.RenderOnlyWhenLatest = true;
        page.UInkHiddenStrokes.Add(new UInkStroke(hiddenInk));

        byte[] data = UInkSerializer.Build(new[] { page }, "full-write", null, null, null,
            UInkSerializer.Version11, 1.0, null, true);
        bool valid = UInkSerializer.TryValidateComplete(data, out string vErr);
        var models = new List<PageModel> { new() { PageIndex = 0, ContentWidth = 1920, ContentHeight = 1080 } };
        var res = UInkSerializer.Apply(data, models);
        Check("完整级写入通过完整校验并可回读", valid && res.Ok, vErr + res.Error);
        if (valid && res.Ok && models.Count == 1)
        {
            var p = models[0];
            Check("完整级回读背景/可见1笔/隐藏原稿1笔/2 Shape/1 Media",
                p.Background.HasBackground && p.Background.Pattern == 1
                && p.Strokes.Count == 1 && p.UInkHiddenStrokes.Count == 1
                && p.Shapes.Count == 2 && p.MediaItems.Count == 1 && p.ObjectGroups.Count == 1
                && !res.NeedsSaveAs,
                $"bg={p.Background.Pattern} k={p.Strokes.Count} h={p.UInkHiddenStrokes.Count} s={p.Shapes.Count} m={p.MediaItems.Count} g={p.ObjectGroups.Count} nosave={res.NeedsSaveAs}");
            var ri = (p.Strokes[0] as UInkStroke)?.Ink;
            Check("完整级回读 Ink：HDR scrgb、texture130、矩形 Nib、cap2、opacity0.5、点级锚点/宽度",
                ri is not null && ri.Color.IsHdr && ri.Color.Components.SequenceEqual(new[] { 1.8f, 0.65f, 0.1f })
                && ri.Texture == 130 && ri.InkType == 3 && Near(ri.Opacity, 0.5)
                && ri.Nib.IsRectangle && Near(ri.Nib.Aspect, 0.125, 1e-4) && ri.Cap == 2
                && ripplePointsOk(ri),
                ri is null ? "no rich" : $"space={ri.Color.Space} texture={ri.Texture} n={ri.Points.Count}");
            var rs = p.Shapes[0];
            Check("完整级回读 Shape：圆角/透明度/虚线偏移/线端/线接/填充与 srgb 扩展色",
                Near(rs.CornerRadiusX, 24) && Near(rs.CornerRadiusY, 16)
                && Near(rs.StrokeOpacity, 0.6) && Near(rs.FillOpacity, 0.3)
                && rs.LineCap == 2 && rs.LineJoin == 1
                && rs.DashArray.SequenceEqual(new[] { 24.0, 12.0 }) && Near(rs.DashOffset, 6)
                && rs.StrokeColorValue.HasExtended && rs.StrokeColorValue.Space == "srgb"
                && rs.StrokeColorValue.Components.SequenceEqual(new[] { 0.2f, 0.4f, 1f }));
            var ls = p.Shapes[1];
            Check("对象层写入回读：1 组 1 部件、revision2、preset arrow、OpenArrow/虚线",
                ls.ObjectGroupId is not null && ls.ObjectRevision == 2 && ls.ObjectPreset == "arrow"
                && ls.StartMarker == 1 && ls.EndMarker == 1 && ls.HasDash && ls.LineJoin == 2
                && p.ObjectGroups[0].Parts.Count == 1
                && p.ObjectGroups[0].Construction is not null);
            Check("Media 音频写入回读：volume0.8、不自动播放不循环",
                p.MediaItems[0].IsAudio && Near(p.MediaItems[0].Volume, 0.8, 1e-4)
                && !p.MediaItems[0].Autoplay && !p.MediaItems[0].Loop);
        }
    }

    private static bool ripplePointsOk(UInkInk ink)
    {
        if (ink.Points.Count != 3) return false;
        if (!Near(ink.Points[0].Width, 24) || !Near(ink.Points[2].Width, 12)) return false;
        var p1 = ink.Points[1];
        return p1.Color is not null && Near(p1.Opacity ?? -1, 0.6)
            && p1.Color.Fallback == Color.FromRgb(0xFF, 0x8A, 0x00)
            && ink.Points[0].Color is null && ink.Points[2].Color is null;
    }

    private static Rect StrokeBounds(Stroke stroke)
    {
        try { return stroke.GetGeometry().Bounds; }
        catch { return Rect.Empty; }
    }

    private static bool Near(double a, double b, double eps = 1e-3) => Math.Abs(a - b) <= eps;
}
