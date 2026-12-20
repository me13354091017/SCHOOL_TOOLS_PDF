using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SchoolPdf.Models;
using SchoolPdf.Services;
using SchoolPdf.Services.Ink;
using SchoolPdf.Services.UInk;

namespace SchoolPdf.Features.Diagnostics;

/// <summary>侧车 .uink 的自检：不建窗口，直接跑「存 → 读 → 逐项比对」。
/// 用法：SCHOOL_TOOLS_PDF.exe --self-test-store &lt;报告输出路径&gt;
/// 退出码：0 全通过 / 1 有失败 / 2 崩溃。供构建机（无触摸屏、无人工）验证持久化链路。</summary>
internal static class InkStoreSelfTest
{
    private static readonly List<string> Lines = new();
    private static int _pass;
    private static int _fail;

    public static int Run(string reportPath)
    {
        var stopwatch = Stopwatch.StartNew();
        Line($"侧车自检开始 {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        string root = Path.Combine(Path.GetTempPath(), "stp-store-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            RoundTrip(root);
            SidecarShapes(root);
            SlotBookkeeping(root);
            CorruptFile(root);
            ForeignUInk(root);
            LegacyMigration(root);
            HashStability(root);
            CleanExpiredFiles();
            Performance(root);
            RenameFollowsDocument(root);
        }
        catch (Exception ex)
        {
            _fail++;
            Line($"[异常] 自检中断: {ex}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 临时目录留着也不影响结论 */ }
        }

        stopwatch.Stop();
        Line($"侧车自检结束：通过 {_pass} / 失败 {_fail}，耗时 {stopwatch.ElapsedMilliseconds}ms");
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
        }
        Console.WriteLine(string.Join(Environment.NewLine, Lines));
        return _fail == 0 ? 0 : 1;
    }

    // ══════════════════════════ 用例 ══════════════════════════

    private static void RoundTrip(string root)
    {
        Line("── 用例 1：保存 → 关闭 → 重开 → 逐项比对");
        string pdf = MakePdf(root, "a.pdf");
        string sidecar = InkStoreService.SidecarPathFor(pdf);
        Check("侧车路径为 文档名.uink", sidecar.EndsWith("a.pdf.uink", StringComparison.OrdinalIgnoreCase), sidecar);

        var pen = MakeStroke(new[] { (10.0, 20.0, 1.0f), (30.0, 40.0, 0.5f), (60.0, 25.0, 0.25f) },
            Colors.Black, 3.0, highlighter: false);
        var marker = MakeStroke(new[] { (5.0, 5.0, 1.0f), (200.0, 6.0, 1.0f) },
            Color.FromArgb(120, 255, 220, 0), 24.0, highlighter: true);

        var page0 = new StrokeCollection { pen, marker };
        var page2 = new StrokeCollection { MakeStroke(new[] { (1.0, 1.0, 1.0f) }, Colors.Red, 5.0, false) };

        using (var store = InkStoreService.TryOpen(pdf))
        {
            Check("TryOpen 返回非空", store is not null, "");
            if (store is null)
                return;
            Check("新文档首次打开不产生侧车文件", !File.Exists(sidecar), sidecar);
            store.SetDocumentInfo(5, 800, 1200);
            store.SavePage(0, page0);
            store.SavePage(2, page2);
            store.SaveBoardSlot(1, new StrokeCollection { MakeStroke(new[] { (7.0, 8.0, 1.0f) }, Colors.Blue, 2.0, false) });
            store.SaveViewState(new Dictionary<string, string>
            {
                ["pdf_zoom"] = "1.25",
                ["pdf_page"] = "3",
                ["pdf_rot_2"] = "90",
                ["board_current"] = "2",
            });
            store.Flush();
        }

        Check("Flush 后侧车文件存在", File.Exists(sidecar), sidecar);
        var info = new FileInfo(sidecar);
        Line($"   侧车大小 {info.Length} 字节");

        var parsed = ParseFile(sidecar);
        Check("文件头页数 = 5", parsed?.PageCount == 5, parsed?.PageCount.ToString() ?? "解析失败");
        Check("文件头宽高 = 800×1200", parsed is { Width: 800, Height: 1200 }, $"{parsed?.Width}×{parsed?.Height}");
        Check("文件头带侧车标记", parsed?.HasSidecarMark == true, "");
        Check("文件头 pdfHash 与文档一致", parsed?.PdfHash == InkStoreService.ComputePdfHash(pdf), parsed?.PdfHash ?? "");

        using (var store = InkStoreService.TryOpen(pdf))
        {
            Check("重开返回非空", store is not null, "");
            if (store is null)
                return;
            var pages = store!.LoadPages();
            Check("墨迹页数 = 2（第 1 页空白不落盘）", pages.Count == 2, pages.Count.ToString());

            if (pages.TryGetValue(0, out var isf))
            {
                var restored = InkStoreService.Deserialize(isf);
                Check("第 1 页笔画数 = 2", restored.Count == 2, restored.Count.ToString());
                if (restored.Count == 2)
                {
                    var p = restored[0];
                    var m = restored[1];
                    Check("普通笔：点数 3", p.StylusPoints.Count == 3, p.StylusPoints.Count.ToString());
                    Check("普通笔：颜色黑", p.DrawingAttributes.Color == Colors.Black, p.DrawingAttributes.Color.ToString());
                    Check("普通笔：线宽 3", Math.Abs(p.DrawingAttributes.Width - 3.0) < 0.01, p.DrawingAttributes.Width.ToString("F2"));
                    // ISF 用 float32 存点并做归一化，会有 ±0.05 的格式精度（旧 SQLite 侧车同样如此，非本次回归）
                    Check("普通笔：坐标还原（ISF 精度内）", Near(p.StylusPoints[1].X, 30.0, 0.05) && Near(p.StylusPoints[2].Y, 25.0, 0.05), $"{p.StylusPoints[1].X},{p.StylusPoints[2].Y}");
                    Check("普通笔：压感精确还原", Near(p.StylusPoints[1].PressureFactor, 0.5f, 1e-3), p.StylusPoints[1].PressureFactor.ToString("F3"));
                    Check("荧光笔：标记为荧光", m.DrawingAttributes.IsHighlighter, "");
                    Check("荧光笔：α 保留", Math.Abs(m.DrawingAttributes.Color.A - 120) <= 1, m.DrawingAttributes.Color.A.ToString());
                }
            }
            else
            {
                Check("第 1 页墨迹存在", false, "缺失");
            }

            var slots = store.LoadBoardSlots();
            Check("画板槽位 1 存在", slots.ContainsKey(1), string.Join(",", slots.Keys));
            if (slots.TryGetValue(1, out var slotData))
                Check("槽位 1 笔画数 = 1", InkStoreService.Deserialize(slotData).Count == 1, "");

            var view = store.LoadViewState();
            Check("视图状态 pdf_zoom = 1.25", view.TryGetValue("pdf_zoom", out var z) && z == "1.25", z ?? "");
            Check("视图状态 pdf_rot_2 = 90", view.TryGetValue("pdf_rot_2", out var r) && r == "90", r ?? "");
            Check("视图状态 board_current = 2", view.TryGetValue("board_current", out var bc) && bc == "2", bc ?? "");
            store.Flush();
        }
    }

    /// <summary>侧车里的 UInk 图形（PDF 页 + 画板槽位）必须与笔迹一起持久化，且页段写出标准 Shape 块供外部读取。</summary>
    private static void SidecarShapes(string root)
    {
        Line("── 用例 1b：侧车保存/恢复 UInk 图形（含仅图形的页与画板槽位）");
        string pdf = MakePdf(root, "shapes.pdf");
        string sidecar = InkStoreService.SidecarPathFor(pdf);
        var rect = new UInkShape
        {
            ShapeType = 2, CenterX = 120, CenterY = 80, Width = 60, Height = 40, Rotation = 0.25,
            HasStroke = true, StrokeColor = Colors.Red, StrokeWidth = 4, HasFill = true, FillColor = Colors.Yellow
        };
        var line = new UInkShape
        {
            ShapeType = 0, HasStroke = true, StrokeColor = Colors.Blue, StrokeWidth = 2
        };
        line.Points.Add(new Point(10, 20));
        line.Points.Add(new Point(110, 220));
        var ellipse = new UInkShape
        {
            ShapeType = 4, CenterX = 50, CenterY = 60, Width = 30, Height = 20,
            HasStroke = true, StrokeColor = Colors.Green, StrokeWidth = 3
        };

        using (var store = InkStoreService.TryOpen(pdf))
        {
            Check("图形用例打开侧车", store is not null, "");
            if (store is null)
                return;
            store.SetDocumentInfo(2, 800, 1200);
            store.SavePage(0, new StrokeCollection(), new List<UInkShape> { rect, line });   // 仅图形、无笔画
            store.SaveBoardSlot(1, new StrokeCollection(), new List<UInkShape> { ellipse });
            store.SaveBoardSlot(2, new StrokeCollection(), new List<UInkShape> { rect });
            store.ShiftBoardSlots(2, +1);   // 槽位 1 保留，槽位 2 → 3
            store.Flush();
        }

        var sidecarInfo = new FileInfo(sidecar);
        Check("图形侧车文件已生成", sidecarInfo.Exists && sidecarInfo.Length > 0, sidecar);

        // 侧车本身按标准 UInk 读取时，应能读到 PDF 页上的标准 Shape 块。
        if (UInkSerializer.TryInspect(File.ReadAllBytes(sidecar), out var info, out string inspectError))
        {
            var models = new List<PageModel>();
            for (int i = 0; i < info.PageCount; i++)
                models.Add(new PageModel { PageIndex = i, ContentWidth = 800, ContentHeight = 1200 });
            var external = UInkSerializer.Apply(File.ReadAllBytes(sidecar), models);
            Check("侧车按标准 UInk 解析成功", external.Ok, external.Error);
            Check("外部读取侧车能看到标准 Shape 块", external.Ok && external.ShapeCount == 2, $"图形数={external.ShapeCount}");
            if (models.Count > 0 && models[0].Shapes.Count == 2)
            {
                Check("标准 Shape 块保留矩形几何", models[0].Shapes[0].ShapeType == 2
                    && Near(models[0].Shapes[0].Width, 60, 0.05) && Near(models[0].Shapes[0].Height, 40, 0.05), "");
                Check("标准 Shape 块保留折线点", models[0].Shapes[1].ShapeType == 0 && models[0].Shapes[1].Points.Count == 2, "");
            }
            else
            {
                Check("外部读取侧车图形数量正确", false, models.Count > 0 ? models[0].Shapes.Count.ToString() : "无页");
            }
        }
        else
        {
            Check("侧车文件通过标准 UInk 结构校验", false, inspectError);
        }

        using (var store = InkStoreService.TryOpen(pdf))
        {
            Check("重开侧车成功", store is not null, "");
            if (store is null)
                return;
            var pages = store.LoadPages();
            Check("仅图形的页仍随侧车读回", pages.ContainsKey(0), string.Join(",", pages.Keys));
            var pageShapes = store.LoadPageShapes();
            Check("PDF 页恢复 2 个图形", pageShapes.TryGetValue(0, out var restored) && restored.Count == 2,
                pageShapes.TryGetValue(0, out var r0) ? r0.Count.ToString() : "缺失");
            if (pageShapes.TryGetValue(0, out var saved) && saved.Count == 2)
            {
                Check("矩形属性还原", saved[0].ShapeType == 2 && Near(saved[0].CenterX, 120, 0.05)
                    && Near(saved[0].Width, 60, 0.05) && SavedShapeHasFill(saved[0]) && SavedShapeHasStroke(saved[0]), "");
                Check("折线点还原", saved[1].ShapeType == 0 && saved[1].Points.Count == 2
                    && Near(saved[1].Points[1].X, 110, 0.05) && Near(saved[1].Points[1].Y, 220, 0.05), "");
            }
            var boardShapes = store.LoadBoardSlotShapes();
            Check("画板槽位图形随中间加页位移（1,3）", boardShapes.ContainsKey(1) && boardShapes.ContainsKey(3)
                && !boardShapes.ContainsKey(2), string.Join(",", boardShapes.Keys));
            if (boardShapes.TryGetValue(1, out var bs1) && boardShapes.TryGetValue(3, out var bs3))
            {
                Check("槽位 1 椭圆还原", bs1.Count == 1 && bs1[0].ShapeType == 4 && Near(bs1[0].Width, 30, 0.05), "");
                Check("槽位 3 矩形还原", bs3.Count == 1 && bs3[0].ShapeType == 2 && Near(bs3[0].Height, 40, 0.05), "");
            }
            store.Flush();
        }
    }

    private static bool SavedShapeHasStroke(UInkShape shape) => shape.HasStroke && shape.StrokeWidth > 0;
    private static bool SavedShapeHasFill(UInkShape shape) => shape.HasFill;

    private static void SlotBookkeeping(string root)
    {
        Line("── 用例 2：槽位增删位移 / 过期裁剪 / 关闭兜底");
        string pdf = MakePdf(root, "b.pdf");
        string sidecar = InkStoreService.SidecarPathFor(pdf);

        var store = InkStoreService.TryOpen(pdf);
        if (store is null)
        {
            Check("槽位用例打开侧车", false, "");
            return;
        }
        var one = new StrokeCollection { MakeStroke(new[] { (0.0, 0.0, 1.0f) }, Colors.Black, 1.0, false) };
        store.SetDocumentInfo(6, 600, 900);
        store.SaveBoardSlot(1, one);
        store.SaveBoardSlot(2, one);
        store.SaveBoardSlot(3, one);
        store.ShiftBoardSlots(2, +1);        // → 1,3,4
        var afterShift = store.LoadBoardSlots().Keys.OrderBy(k => k).ToArray();
        Check("中间加页后槽位 = 1,3,4", afterShift.SequenceEqual(new[] { 1, 3, 4 }), string.Join(",", afterShift));
        store.DeleteBoardSlot(3, 4);         // 删 3，>=4 的 -1 → 1,3
        var afterDelete = store.LoadBoardSlots().Keys.OrderBy(k => k).ToArray();
        Check("删页后槽位 = 1,3", afterDelete.SequenceEqual(new[] { 1, 3 }), string.Join(",", afterDelete));
        store.TrimBoardSlots(2);             // 只留 <=2 → 1
        var afterTrim = store.LoadBoardSlots().Keys.OrderBy(k => k).ToArray();
        Check("裁剪后槽位 = 1", afterTrim.SequenceEqual(new[] { 1 }), string.Join(",", afterTrim));

        store.Dispose();                     // 不手动 Flush：Dispose 必须强制落盘
        Check("Dispose 不 Flush 也已落盘", File.Exists(sidecar), sidecar);
        using (var reopened = InkStoreService.TryOpen(pdf))
        {
            var keys = reopened?.LoadBoardSlots().Keys.OrderBy(k => k).ToArray() ?? Array.Empty<int>();
            Check("重开后槽位仍是 1", keys.SequenceEqual(new[] { 1 }), string.Join(",", keys));
        }
    }

    private static void CorruptFile(string root)
    {
        Line("── 用例 3：侧车文件损坏");
        string pdf = MakePdf(root, "c.pdf");
        string sidecar = InkStoreService.SidecarPathFor(pdf);
        File.WriteAllBytes(sidecar, new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 });
        var store = InkStoreService.TryOpen(pdf);
        Check("损坏侧车不影响打开", store is not null, "");
        if (store is not null)
        {
            Check("损坏侧车按空数据处理", store.LoadPages().Count == 0, "");
            store.Flush();
        }
        Check("损坏文件改名留底 .bad", File.Exists(sidecar + ".bad"), "");
    }

    private static void ForeignUInk(string root)
    {
        Line("── 用例 4：同名 .uink 不是本程序侧车（防止覆盖用户另存的墨迹）");
        string pdf = MakePdf(root, "d.pdf");
        string sidecar = InkStoreService.SidecarPathFor(pdf);
        byte[] foreign = MinimalUInk();
        File.WriteAllBytes(sidecar, foreign);

        var store = InkStoreService.TryOpen(pdf);
        Check("外部 UInk 也能打开（不崩）", store is not null, "");
        if (store is not null)
        {
            store.SavePage(0, new StrokeCollection { MakeStroke(new[] { (3.0, 3.0, 1.0f) }, Colors.Green, 2.0, false) });
            store.Flush();
            store.Dispose();
        }
        Check("用户文件未被覆盖", File.ReadAllBytes(sidecar).SequenceEqual(foreign), "内容变了");
    }

    private static void LegacyMigration(string root)
    {
        Line("── 用例 5：旧版 .db 自动迁移");
        string pdf = MakePdf(root, "e.pdf");
        string hash = InkStoreService.ComputePdfHash(pdf);
        string dbPath = Path.Combine(InkStoreService.DataInkDirectory, "e." + hash + ".db");
        Directory.CreateDirectory(InkStoreService.DataInkDirectory);
        byte[] legacyIsf = InkStoreService.Serialize(new StrokeCollection
        {
            MakeStroke(new[] { (12.0, 34.0, 1.0f), (56.0, 78.0, 0.8f) }, Colors.Purple, 4.0, false),
        });
        WriteLegacyDb(dbPath, legacyIsf);

        using (var store = InkStoreService.TryOpen(pdf))
        {
            Check("迁移后侧车非空", store is not null, "");
            var pages = store?.LoadPages() ?? new Dictionary<int, byte[]>();
            Check("旧库第 1 页墨迹已导入", pages.ContainsKey(0), string.Join(",", pages.Keys));
            if (pages.TryGetValue(0, out var isf))
                Check("迁移墨迹笔画数 = 1", InkStoreService.Deserialize(isf).Count == 1, "");
        }
        Check("旧 .db 已改名 .migrated", File.Exists(dbPath + ".migrated"), dbPath);
        Check("迁移后 PDF 旁生成 .uink", File.Exists(InkStoreService.SidecarPathFor(pdf)), "");

        using (var store = InkStoreService.TryOpen(pdf))
        {
            var pages = store?.LoadPages() ?? new Dictionary<int, byte[]>();
            Check("重开仍能读到迁移墨迹", pages.ContainsKey(0), string.Join(",", pages.Keys));
        }
    }

    private static void HashStability(string root)
    {
        Line("── 用例 6：文档指纹稳定性");
        string pdf = MakePdf(root, "f.pdf");
        string first = InkStoreService.ComputePdfHash(pdf);
        string second = InkStoreService.ComputePdfHash(pdf);
        Check("同文件两次哈希一致", first == second, $"{first} / {second}");
        Check("哈希为 16 位十六进制", first.Length == 16 && first.All(Uri.IsHexDigit), first);

        string other = MakePdf(root, "g.pdf");
        Check("不同内容哈希不同", InkStoreService.ComputePdfHash(other) != first, "");
    }

    /// <summary>文档改名后侧车要跟着认回来（否则学生改个文件名，批注全丢）。</summary>
    private static void RenameFollowsDocument(string root)
    {
        Line("── 用例 9：文档改名后按内容哈希认回侧车");
        string pdf = MakePdf(root, "rename-a.pdf");
        var ink = new StrokeCollection { MakeStroke(new[] { (9.0, 9.0, 1.0f), (19.0, 29.0, 0.9f) }, Colors.Black, 3.0, false) };
        using (var store = InkStoreService.TryOpen(pdf))
        {
            store!.SetDocumentInfo(1, 500, 700);
            store.SavePage(0, ink);
            store.Flush();
        }

        string renamed = Path.Combine(root, "rename-b.pdf");
        File.Move(pdf, renamed);
        Check("旧侧车还在原处", File.Exists(pdf + ".uink"), pdf + ".uink");

        using (var store = InkStoreService.TryOpen(renamed))
        {
            var pages = store?.LoadPages() ?? new Dictionary<int, byte[]>();
            Check("改名后仍读到墨迹", pages.ContainsKey(0), string.Join(",", pages.Keys));
            store?.Flush();
        }
        Check("侧车已改名为新文档名", File.Exists(renamed + ".uink"), renamed + ".uink");
        Check("旧名侧车已不在", !File.Exists(pdf + ".uink"), pdf + ".uink");
    }

    /// <summary>性能观测：50 页 × 每页 60 笔的组合规模，测保存/重开耗时。只记录不设硬阈值（构建机性能波动大），
    /// 只兜底一个"明显病态"上限，防止出现秒级以上的退化。</summary>
    private static void Performance(string root)
    {
        Line("── 用例 8：保存 / 重开耗时（50 页 × 60 笔）");
        string pdf = MakePdf(root, "perf.pdf");
        var pages = new List<StrokeCollection>();
        for (int page = 0; page < 50; page++)
        {
            var strokes = new StrokeCollection();
            for (int stroke = 0; stroke < 60; stroke++)
            {
                var points = new (double, double, float)[12];
                for (int i = 0; i < points.Length; i++)
                    points[i] = (page * 2 + stroke * 3 + i, stroke * 2 + i, 0.6f + i * 0.02f);
                strokes.Add(MakeStroke(points, Colors.Black, 2.5, false));
            }
            pages.Add(strokes);
        }

        var store = InkStoreService.TryOpen(pdf);
        if (store is null)
        {
            Check("性能用例打开侧车", false, "");
            return;
        }
        store.SetDocumentInfo(pages.Count, 1000, 1400);

        var saveWatch = Stopwatch.StartNew();
        for (int page = 0; page < pages.Count; page++)
            store.SavePage(page, pages[page]);
        long encodeMs = saveWatch.ElapsedMilliseconds;
        store.Flush();
        saveWatch.Stop();
        long flushMs = saveWatch.ElapsedMilliseconds - encodeMs;
        Line($"   编码 50 页 {encodeMs}ms，落盘 {flushMs}ms，文件 {new FileInfo(InkStoreService.SidecarPathFor(pdf)).Length / 1024}KB");
        Check("编码后仍能从页段回读 50 页", store.LoadPages().Count == 50, store.LoadPages().Count.ToString());

        var openWatch = Stopwatch.StartNew();
        using (var reopened = InkStoreService.TryOpen(pdf))
        {
            int count = reopened?.LoadPages().Count ?? 0;
            openWatch.Stop();
            Check("50 页全部读回", count == 50, count.ToString());
        }
        Line($"   重开+解析 {openWatch.ElapsedMilliseconds}ms");
        Check("保存总耗时 < 5000ms", saveWatch.ElapsedMilliseconds < 5000, saveWatch.ElapsedMilliseconds + "ms");
        Check("重开耗时 < 2000ms", openWatch.ElapsedMilliseconds < 2000, openWatch.ElapsedMilliseconds + "ms");
    }

    private static void CleanExpiredFiles()
    {
        Line("── 用例 7：过期墨迹清理");
        Directory.CreateDirectory(InkStoreService.DataInkDirectory);
        string stale = Path.Combine(InkStoreService.DataInkDirectory, "selftest-stale-" + Guid.NewGuid().ToString("N")[..6] + ".uink");
        string fresh = Path.Combine(InkStoreService.DataInkDirectory, "selftest-fresh-" + Guid.NewGuid().ToString("N")[..6] + ".uink");
        File.WriteAllBytes(stale, new byte[] { 1 });
        File.WriteAllBytes(fresh, new byte[] { 1 });
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-10));

        InkStoreService.CleanExpired(3);
        Check("过期文件被删除", !File.Exists(stale), stale);
        Check("未过期文件保留", File.Exists(fresh), fresh);
        try { File.Delete(fresh); } catch { /* 清理 */ }
    }

    // ══════════════════════════ 辅助 ══════════════════════════

    private static Stroke MakeStroke((double X, double Y, float P)[] points, Color color, double width, bool highlighter)
    {
        var stylus = new StylusPointCollection();
        foreach (var (x, y, p) in points)
            stylus.Add(new StylusPoint(x, y, p));
        var attributes = new DrawingAttributes
        {
            Color = color,
            Width = width,
            Height = width,
            IsHighlighter = highlighter,
            FitToCurve = false,
            IgnorePressure = false,
        };
        return new Stroke(stylus, attributes);
    }

    private static string MakePdf(string root, string name)
    {
        string path = Path.Combine(root, name);
        var bytes = new byte[4096];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static UInkSidecarCodec.Parsed? ParseFile(string path)
    {
        try
        {
            return UInkSidecarCodec.TryParse(File.ReadAllBytes(path), out var parsed, out _) ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>造一份"别家软件写的"最小 UInk：只有头 + 扩展，没有 schoolSidecar 标记。</summary>
    private static byte[] MinimalUInk()
    {
        var w = new MpWriter();
        w.WriteArray(7);
        w.WriteUInt16(0);
        w.WriteUInt16(10);
        w.WriteString(Guid.NewGuid().ToString());
        w.WriteUInt32(1);
        w.WriteUInt32(1);
        w.WriteUInt32(0);
        w.WriteUInt64((ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        w.WriteMap(3);
        w.WriteString("type");
        w.WriteUInt16(1);
        w.WriteString("devices");
        w.WriteArray(0);
        w.WriteString("workspaces");
        w.WriteArray(0);
        return w.ToArray();
    }

    private static void WriteLegacyDb(string dbPath, byte[] isf)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v TEXT);
CREATE TABLE IF NOT EXISTS pdf_strokes(page INTEGER PRIMARY KEY, data BLOB);
CREATE TABLE IF NOT EXISTS board_strokes(slot INTEGER PRIMARY KEY, data BLOB);
CREATE TABLE IF NOT EXISTS view_state(k TEXT PRIMARY KEY, v TEXT);
INSERT OR REPLACE INTO view_state(k, v) VALUES('pdf_zoom', '1.5');";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT OR REPLACE INTO pdf_strokes(page, data) VALUES(0, @data)";
            cmd.Parameters.AddWithValue("@data", isf);
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();   // 迁移要改名，先放开文件句柄
    }

    private static bool Near(double a, double b, double tolerance = 0.01) => Math.Abs(a - b) <= tolerance;

    private static void Check(string name, bool ok, string detail)
    {
        if (ok)
        {
            _pass++;
            Line($"  ✓ {name}");
        }
        else
        {
            _fail++;
            Line($"  ✗ {name}" + (string.IsNullOrEmpty(detail) ? "" : $"（{detail}）"));
        }
    }

    private static void Line(string text) => Lines.Add(text);
}