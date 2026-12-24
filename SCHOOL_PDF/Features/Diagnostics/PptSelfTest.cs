using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SchoolPdf.Services;

namespace SchoolPdf.Features.Diagnostics;

/// <summary>构建机自检：--self-test-ppt &lt;报告路径&gt;。生成含母版/版式/占位符/图片/表格/旋转图形的 PPTX，
/// 用 PptxSlideshowRenderer 渲染后校验页数、尺寸、背景、主题色、占位符文字、图片裁剪与形状像素。</summary>
internal static class PptSelfTest
{
    private const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public static int Run(string reportPath)
    {
        var lines = new List<string>();
        int failed = 0;
        void Check(bool ok, string name)
        {
            lines.Add((ok ? "[PASS] " : "[FAIL] ") + name);
            if (!ok)
                failed++;
        }

        string dir = Path.Combine(Path.GetTempPath(), "stp-ppt-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string pptx = Path.Combine(dir, "sample.pptx");
        try
        {
            CreateSamplePptx(pptx);
            var doc = PptxSlideshowRenderer.Render(pptx, 1280);
            Check(doc.Slides.Count == 3, $"渲染出 3 页幻灯片（实际 {doc.Slides.Count}）");
            Check(doc.SlideWidth == 1280 && doc.SlideHeight == 720,
                $"16:9 画布长边缩放到 1280×720（实际 {doc.SlideWidth}×{doc.SlideHeight}）");
            if (doc.Slides.Count < 3)
                throw new InvalidOperationException("幻灯片数量不足，后续像素校验跳过");

            var s1 = ToBgra(doc.Slides[0], out int w1, out int h1, out int stride1);
            var s2 = ToBgra(doc.Slides[1], out int w2, out int h2, out int stride2);
            Check(w1 == 1280 && h1 == 720, "第 1 页位图尺寸 1280×720");
            Check(w2 == 1280 && h2 == 720, "第 2 页位图尺寸 1280×720");

            // 背景继承自母版 bgPr 的纯色 #F3F7FF
            Check(ColorNear(s1, stride1, 8, 8, 0xF3, 0xF7, 0xFF),
                "第 1 页背景使用母版纯色 #F3F7FF");
            // 母版非占位符装饰条（accent1 主题色 #2E75B6）
            Check(ColorNear(s1, stride1, 640, 700, 0x2E, 0x75, 0xB6),
                "母版非占位符图形与 accent1 主题色绘制正常");
            // 占位符文字实际渲染（标题区域应有深色文字像素）
            Check(CountDarkPixels(s1, stride1, 96, 48, 1184, 192) > 120,
                "slide 中 title 占位符继承位置并绘制出中文标题文字");
            Check(CountDarkPixels(s1, stride1, 100, 200, 700, 330) > 60,
                "idx 占位符继承位置并绘制出正文文字");
            // 绿色圆角矩形（显式 srgbClr 填充 + 白色文字）
            Check(ColorNear(s1, stride1, 660, 260, 0x1E, 0x7F, 0x3A),
                "preset roundRect 形状纯色填充与描边绘制正常");
            // 图片：左红右蓝（64×32 PNG 拉伸到 256×128）
            Check(ColorNear(s1, stride1, 150, 480, 0xFF, 0x00, 0x00, 20),
                "嵌入图片绘制正常（左半红色）");
            Check(ColorNear(s1, stride1, 300, 480, 0x00, 0x00, 0xFF, 20),
                "嵌入图片绘制正常（右半蓝色）");

            // 第 2 页：表格单元格纯色与文字
            Check(ColorNear(s2, stride2, 130, 245, 0xD9, 0xEA, 0xF7),
                "第 2 页表格单元格填充颜色正常");
            Check(ColorNear(s2, stride2, 450, 245, 0xFC, 0xE4, 0xD6),
                "第 2 页表格第二列填充颜色正常");
            Check(CountDarkPixels(s2, stride2, 100, 192, 730, 430) > 60,
                "第 2 页表格文字绘制正常");
            // 旋转 30° 的红色三角形中心点仍在三角形内
            Check(ColorNear(s2, stride2, 936, 360, 0xC0, 0x00, 0x00),
                "旋转预设三角形（rot=30°）填充绘制正常");
            // 自定义几何（custGeom 三角形）紫色填充
            Check(ColorNear(s2, stride2, 864, 560, 0x70, 0x30, 0xA0),
                "自定义几何（custGeom）路径绘制正常");

            // 第 3 页：动画场景、内嵌视频层、比例不适配图片等比居中而非压扁
            var s3 = ToBgra(doc.Slides[2], out int w3, out int h3, out int stride3);
            Check(w3 == 1280 && h3 == 720, "第 3 页位图尺寸 1280×720");
            var scene3 = doc.SlideScenes.Count > 2 ? doc.SlideScenes[2] : null;
            Check(scene3 != null && scene3.Steps.Count == 2,
                $"第 3 页解析出 2 个动画步骤（实际 {scene3?.Steps.Count ?? -1}）");
            Check(scene3 != null && scene3.Layers.Count == 2,
                $"第 3 页生成 2 个动画对象图层（实际 {scene3?.Layers.Count ?? -1}）");
            Check(scene3 != null && scene3.Steps.Count >= 1
                  && scene3.Steps[0].TriggerOnClick
                  && scene3.Steps[0].Effects.Count == 1
                  && scene3.Steps[0].Effects[0].ShapeId == 10
                  && scene3.Steps[0].Effects[0].Kind == PptxAnimationKind.Fade
                  && scene3.Steps[0].Effects[0].IsEntrance
                  && scene3.Steps[0].Effects[0].DurationMs == 500,
                "第 1 个点击动画：绿色形状淡入、500ms");
            Check(scene3 != null && scene3.Steps.Count >= 2
                  && !scene3.Steps[1].TriggerOnClick
                  && scene3.Steps[1].Effects.Count == 1
                  && scene3.Steps[1].Effects[0].ShapeId == 12
                  && scene3.Steps[1].Effects[0].Kind == PptxAnimationKind.Wipe
                  && scene3.Steps[1].Effects[0].Direction == "top",
                "第 2 个自动动画：橙色形状向上擦除进入");
            PptxAnimationLayer? fadeLayer = null;
            if (scene3 != null)
            {
                foreach (var layer in scene3.Layers)
                {
                    if (layer.ShapeId == 10)
                        fadeLayer = layer;
                }
            }
            Check(fadeLayer != null && fadeLayer.Bounds.Top < 40 && fadeLayer.Bounds.Height > 80,
                $"动画对象文字溢出占位符时裁剪框自动扩展（bounds={fadeLayer?.Bounds}）");
            // 段落带 lnSpc=100% 但未写 defRPr 时，行高必须按 run 的实际 44pt 计算；
            // 若误用默认 18pt 行高，大字号标题只剩底部一截（白字像素高度被压到 ≤29px）。
            int titleInkSpan = 0;
            if (fadeLayer != null)
            {
                var lb = ToBgra(fadeLayer.Image, out int lw, out int lh, out int lstride);
                int minY = int.MaxValue, maxY = -1;
                for (int y = 0; y < lh; y++)
                {
                    for (int x = 0; x < lw; x++)
                    {
                        int i = y * lstride + x * 4;
                        if (lb[i] >= 225 && lb[i + 1] >= 225 && lb[i + 2] >= 225 && lb[i + 3] >= 200)
                        {
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }
                titleInkSpan = maxY >= minY ? maxY - minY + 1 : 0;
            }
            Check(titleInkSpan >= 32,
                $"标题行距按实际字号计算、字形纵向完整不被截断（白字像素高度={titleInkSpan}px）");
            Check(scene3 != null && scene3.MediaLayers.Count == 1
                  && scene3.MediaLayers[0].ShapeId == 11
                  && scene3.MediaLayers[0].AutoPlay
                  && !string.IsNullOrEmpty(scene3.MediaLayers[0].MediaPath)
                  && File.Exists(scene3.MediaLayers[0].MediaPath),
                "第 3 页识别视频对象并提取内嵌媒体到临时文件");
            string? mediaTempDir = doc.MediaTempDirectory;
            string? extractedMediaPath = scene3?.MediaLayers.Count > 0 ? scene3.MediaLayers[0].MediaPath : null;
            // 源图 64×32（红/蓝各半）放入 200×200 方形框：应保持 2:1 等比居中，上下留背景而不是被压成方形
            Check(ColorNear(s3, stride3, 140, 600, 0xFF, 0x00, 0x00, 20)
                  && ColorNear(s3, stride3, 250, 600, 0x00, 0x00, 0xFF, 20),
                "第 3 页比例不适配图片保持左右红蓝内容绘制");
            Check(ColorNear(s3, stride3, 196, 520, 0xF3, 0xF7, 0xFF, 16),
                "第 3 页比例不适配图片上下留边（未被拉伸压扁）");
            PptxSlideshowRenderer.CleanupTempMedia(doc);
            Check(string.IsNullOrEmpty(mediaTempDir) || !Directory.Exists(mediaTempDir),
                "PPT 关闭清理临时媒体目录");
            Check(string.IsNullOrEmpty(extractedMediaPath) || !File.Exists(extractedMediaPath),
                "PPT 关闭清理已提取的视频临时文件");

            // 异步 STA 渲染入口也应正常返回冻结位图
            var asyncDoc = PptxSlideshowRenderer.RenderAsync(pptx, 640).GetAwaiter().GetResult();
            Check(asyncDoc.Slides.Count == 3 && asyncDoc.SlideWidth == 640
                  && asyncDoc.Slides[0].IsFrozen,
                "RenderAsync 独立 STA 线程入口可用且位图冻结");
            PptxSlideshowRenderer.CleanupTempMedia(asyncDoc);
        }
        catch (Exception ex)
        {
            lines.Add("[FAIL] 自检异常: " + ex);
            failed++;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        lines.Insert(0, $"PPT 放映自检：{(failed == 0 ? "通过" : "失败")}（失败 {failed} 项）");
        try
        {
            string? reportDir = Path.GetDirectoryName(reportPath);
            if (!string.IsNullOrEmpty(reportDir))
                Directory.CreateDirectory(reportDir);
            File.WriteAllLines(reportPath, lines, new UTF8Encoding(false));
        }
        catch { }
        return failed == 0 ? 0 : 1;
    }

    private static byte[] ToBgra(BitmapSource bmp, out int width, out int height, out int stride)
    {
        BitmapSource src = bmp.Format == PixelFormats.Bgra32 || bmp.Format == PixelFormats.Pbgra32
            ? bmp
            : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
        width = src.PixelWidth;
        height = src.PixelHeight;
        stride = width * 4;
        var pixels = new byte[stride * height];
        src.CopyPixels(pixels, stride, 0);
        return pixels;
    }

    private static bool ColorNear(byte[] pixels, int stride, int x, int y, byte r, byte g, byte b, int tol = 14)
    {
        int idx = y * stride + x * 4;
        if (idx < 0 || idx + 3 >= pixels.Length)
            return false;
        byte pb = pixels[idx];
        byte pg = pixels[idx + 1];
        byte pr = pixels[idx + 2];
        return Math.Abs(pr - r) <= tol && Math.Abs(pg - g) <= tol && Math.Abs(pb - b) <= tol;
    }

    private static int CountDarkPixels(byte[] pixels, int stride, int x0, int y0, int x1, int y1)
    {
        int count = 0;
        int height = pixels.Length / Math.Max(1, stride);
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(stride / 4 - 1, x1); y1 = Math.Min(height - 1, y1);
        for (int y = y0; y <= y1; y += 2)
        {
            for (int x = x0; x <= x1; x += 2)
            {
                int idx = y * stride + x * 4;
                int lum = (pixels[idx] + pixels[idx + 1] + pixels[idx + 2]) / 3;
                if (lum < 110)
                    count++;
            }
        }
        return count;
    }

    // ══════════════════ 生成测试 PPTX ══════════════════

    private static void CreateSamplePptx(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        // 64×32 测试图片：左半红、右半蓝
        byte[] imageBytes = CreateTestPng(64, 32);
        AddBytes(zip, "ppt/media/image1.png", imageBytes);
        // 仅用于验证内嵌视频对象识别、提取与临时文件清理（无需可解码视频内容）
        AddBytes(zip, "ppt/media/video1.mp4", new byte[] { 0, 0, 0, 24, 102, 116, 121, 112, 109, 112, 52, 50 });

        AddXml(zip, "_rels/.rels", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="ppt/presentation.xml"/>
            </Relationships>
            """);

        AddXml(zip, "[Content_Types].xml", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
              <Default Extension="xml" ContentType="application/xml"/>
              <Default Extension="png" ContentType="image/png"/>
              <Default Extension="mp4" ContentType="video/mp4"/>
              <Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>
              <Override PartName="/ppt/slides/slide1.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
              <Override PartName="/ppt/slides/slide2.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
              <Override PartName="/ppt/slides/slide3.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.slide+xml"/>
            </Types>
            """);

        AddXml(zip, "ppt/presentation.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:presentation xmlns:a="{NsA}" xmlns:r="{NsR}" xmlns:p="{NsP}">
              <p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rIdMaster"/></p:sldMasterIdLst>
              <p:sldIdLst>
                <p:sldId id="256" r:id="rIdSlide1"/>
                <p:sldId id="257" r:id="rIdSlide2"/>
                <p:sldId id="258" r:id="rIdSlide3"/>
              </p:sldIdLst>
              <p:sldSz cx="12192000" cy="6858000"/>
            </p:presentation>
            """);

        AddXml(zip, "ppt/_rels/presentation.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rIdSlide1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide1.xml"/>
              <Relationship Id="rIdSlide2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide2.xml"/>
              <Relationship Id="rIdSlide3" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide" Target="slides/slide3.xml"/>
              <Relationship Id="rIdMaster" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="slideMasters/slideMaster1.xml"/>
            </Relationships>
            """);

        AddXml(zip, "ppt/theme/theme1.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <a:theme xmlns:a="{NsA}" name="STPTest">
              <a:themeElements>
                <a:clrScheme name="STPTest">
                  <a:dk1><a:srgbClr val="000000"/></a:dk1>
                  <a:lt1><a:srgbClr val="FFFFFF"/></a:lt1>
                  <a:dk2><a:srgbClr val="44546A"/></a:dk2>
                  <a:lt2><a:srgbClr val="E7E6E6"/></a:lt2>
                  <a:accent1><a:srgbClr val="2E75B6"/></a:accent1>
                  <a:accent2><a:srgbClr val="ED7D31"/></a:accent2>
                  <a:accent3><a:srgbClr val="A5A5A5"/></a:accent3>
                  <a:accent4><a:srgbClr val="FFC000"/></a:accent4>
                  <a:accent5><a:srgbClr val="5B9BD5"/></a:accent5>
                  <a:accent6><a:srgbClr val="70AD47"/></a:accent6>
                  <a:hlink><a:srgbClr val="0563C1"/></a:hlink>
                  <a:folHlink><a:srgbClr val="954F72"/></a:folHlink>
                </a:clrScheme>
                <a:fontScheme name="STPTest">
                  <a:majorFont><a:latin typeface="Arial"/><a:ea typeface="Microsoft YaHei"/><a:cs typeface=""/></a:majorFont>
                  <a:minorFont><a:latin typeface="Arial"/><a:ea typeface="Microsoft YaHei"/><a:cs typeface=""/></a:minorFont>
                </a:fontScheme>
              </a:themeElements>
            </a:theme>
            """);

        // 母版：背景 + title/body 占位符模板 + 底部 accent1 装饰条 + txStyles
        AddXml(zip, "ppt/slideMasters/slideMaster1.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:sldMaster xmlns:a="{NsA}" xmlns:r="{NsR}" xmlns:p="{NsP}">
              <p:cSld>
                <p:bg><p:bgPr><a:solidFill><a:srgbClr val="F3F7FF"/></a:solidFill><a:effectLst/></p:bgPr></p:bg>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="2" name="Title Placeholder"/><p:cNvSpPr><a:spLocks noGrp="1"/></p:cNvSpPr><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                    <p:spPr><a:xfrm><a:off x="914400" y="457200"/><a:ext cx="10363200" cy="1371600"/></a:xfrm></p:spPr>
                    <p:txBody><a:bodyPr anchor="ctr"/><a:lstStyle><a:lvl1pPr><a:defRPr sz="4400"/></a:lvl1pPr></a:lstStyle><a:p/></p:txBody>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="3" name="Body Placeholder"/><p:cNvSpPr><a:spLocks noGrp="1"/></p:cNvSpPr><p:nvPr><p:ph type="body" idx="1"/></p:nvPr></p:nvSpPr>
                    <p:spPr><a:xfrm><a:off x="914400" y="2011680"/><a:ext cx="10363200" cy="3200400"/></a:xfrm></p:spPr>
                    <p:txBody><a:bodyPr anchor="t"/><a:lstStyle><a:lvl1pPr><a:defRPr sz="2000"/></a:lvl1pPr></a:lstStyle><a:p/></p:txBody>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="4" name="Master Bar"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                    <p:spPr>
                      <a:xfrm><a:off x="0" y="6400800"/><a:ext cx="12192000" cy="457200"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom>
                    </p:spPr>
                    <p:style><a:fillRef idx="1"><a:schemeClr val="accent1"/></a:fillRef></p:style>
                  </p:sp>
                </p:spTree>
              </p:cSld>
              <p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>
              <p:txStyles>
                <p:titleStyle><a:lvl1pPr><a:defRPr sz="4400"/></a:lvl1pPr></p:titleStyle>
                <p:bodyStyle><a:lvl1pPr><a:defRPr sz="2000"/></a:lvl1pPr></p:bodyStyle>
                <p:otherStyle><a:lvl1pPr><a:defRPr sz="1800"/></a:lvl1pPr></p:otherStyle>
              </p:txStyles>
            </p:sldMaster>
            """);
        AddXml(zip, "ppt/slideMasters/_rels/slideMaster1.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rIdLayout" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>
              <Relationship Id="rIdTheme" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme" Target="../theme/theme1.xml"/>
            </Relationships>
            """);

        // 版式：覆盖 title/body 占位符坐标（测试版式优先于母版）
        AddXml(zip, "ppt/slideLayouts/slideLayout1.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:sldLayout xmlns:a="{NsA}" xmlns:r="{NsR}" xmlns:p="{NsP}" type="titleOnly" preserve="1">
              <p:cSld name="Title and Content">
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="2" name="Title"/><p:cNvSpPr/><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                    <p:spPr><a:xfrm><a:off x="914400" y="457200"/><a:ext cx="10363200" cy="1371600"/></a:xfrm></p:spPr>
                    <p:txBody><a:bodyPr anchor="ctr"/><a:lstStyle><a:lvl1pPr><a:defRPr sz="4400"/></a:lvl1pPr></a:lstStyle><a:p/></p:txBody>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="3" name="Content"/><p:cNvSpPr/><p:nvPr><p:ph type="body" idx="1"/></p:nvPr></p:nvSpPr>
                    <p:spPr><a:xfrm><a:off x="914400" y="1965960"/><a:ext cx="10363200" cy="3246120"/></a:xfrm></p:spPr>
                    <p:txBody><a:bodyPr anchor="t"/><a:lstStyle><a:lvl1pPr><a:defRPr sz="2000"/></a:lvl1pPr></a:lstStyle><a:p/></p:txBody>
                  </p:sp>
                </p:spTree>
              </p:cSld>
            </p:sldLayout>
            """);
        AddXml(zip, "ppt/slideLayouts/_rels/slideLayout1.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rIdMaster" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideMaster" Target="../slideMasters/slideMaster1.xml"/>
            </Relationships>
            """);

        // 第 1 页：title/body 占位符继承 + roundRect + 图片
        AddXml(zip, "ppt/slides/slide1.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:sld xmlns:a="{NsA}" xmlns:r="{NsR}" xmlns:p="{NsP}">
              <p:cSld>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="2" name="Title"/><p:cNvSpPr><a:spLocks noGrp="1"/></p:cNvSpPr><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                    <p:spPr/>
                    <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang="zh-CN" sz="4400" b="1"><a:solidFill><a:srgbClr val="111111"/></a:solidFill></a:rPr><a:t>PPT 放映测试</a:t></a:r></a:p></p:txBody>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="3" name="Body"/><p:cNvSpPr><a:spLocks noGrp="1"/></p:cNvSpPr><p:nvPr><p:ph idx="1"/></p:nvPr></p:nvSpPr>
                    <p:spPr/>
                    <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:pPr marL="342900"><a:buChar char="•"/></a:pPr><a:r><a:rPr lang="zh-CN" sz="2000"><a:solidFill><a:srgbClr val="222222"/></a:solidFill></a:rPr><a:t>第一页：标题、正文、形状与图片</a:t></a:r></a:p></p:txBody>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="4" name="Green Box"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                    <p:spPr>
                      <a:xfrm><a:off x="6096000" y="2286000"/><a:ext cx="4572000" cy="1828800"/></a:xfrm>
                      <a:prstGeom prst="roundRect"><a:avLst/></a:prstGeom>
                      <a:solidFill><a:srgbClr val="1E7F3A"/></a:solidFill>
                      <a:ln w="25400"><a:solidFill><a:srgbClr val="0B3D1C"/></a:solidFill></a:ln>
                    </p:spPr>
                    <p:txBody><a:bodyPr anchor="ctr"/><a:lstStyle/><a:p><a:pPr algn="ctr"/><a:r><a:rPr lang="zh-CN" sz="3200" b="1"><a:solidFill><a:srgbClr val="FFFFFF"/></a:solidFill></a:rPr><a:t>形状文字</a:t></a:r></a:p></p:txBody>
                  </p:sp>
                  <p:pic>
                    <p:nvPicPr><p:cNvPr id="5" name="Picture 1"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr>
                    <p:blipFill><a:blip r:embed="rIdImg"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>
                    <p:spPr>
                      <a:xfrm><a:off x="914400" y="4000000"/><a:ext cx="2438400" cy="1219200"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom>
                    </p:spPr>
                  </p:pic>
                </p:spTree>
              </p:cSld>
            </p:sld>
            """);
        AddXml(zip, "ppt/slides/_rels/slide1.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rIdLayout" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>
              <Relationship Id="rIdImg" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="../media/image1.png"/>
            </Relationships>
            """);

        // 第 2 页：标题 + 表格 + 旋转三角形 + 自定义几何
        AddXml(zip, "ppt/slides/slide2.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:sld xmlns:a="{NsA}" xmlns:r="{NsR}" xmlns:p="{NsP}">
              <p:cSld>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="2" name="Title"/><p:cNvSpPr><a:spLocks noGrp="1"/></p:cNvSpPr><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr>
                    <p:spPr/>
                    <p:txBody><a:bodyPr/><a:lstStyle/><a:p><a:r><a:rPr lang="zh-CN" sz="4000" b="1"><a:solidFill><a:srgbClr val="111111"/></a:solidFill></a:rPr><a:t>第二页：表格与旋转图形</a:t></a:r></a:p></p:txBody>
                  </p:sp>
                  <p:graphicFrame>
                    <p:nvGraphicFramePr><p:cNvPr id="3" name="Table 1"/><p:cNvGraphicFramePr/><p:nvPr/></p:nvGraphicFramePr>
                    <p:xfrm><a:off x="914400" y="2011680"/><a:ext cx="6096000" cy="2286000"/></p:xfrm>
                    <a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/table">
                      <a:tbl>
                        <a:tblPr firstRow="1"/><a:tblGrid><a:gridCol w="3048000"/><a:gridCol w="3048000"/></a:tblGrid>
                        <a:tr h="1143000">
                          <a:tc><a:txBody><a:bodyPr anchor="ctr"/><a:lstStyle/><a:p><a:pPr algn="ctr"/><a:r><a:rPr lang="zh-CN" sz="2400"><a:solidFill><a:srgbClr val="112233"/></a:solidFill></a:rPr><a:t>表格 A1</a:t></a:r></a:p></a:txBody><a:tcPr marL="91440" marR="91440" marT="45720" marB="45720"><a:solidFill><a:srgbClr val="D9EAF7"/></a:solidFill></a:tcPr></a:tc>
                          <a:tc><a:txBody><a:bodyPr anchor="ctr"/><a:lstStyle/><a:p><a:pPr algn="ctr"/><a:r><a:rPr lang="zh-CN" sz="2400"><a:solidFill><a:srgbClr val="112233"/></a:solidFill></a:rPr><a:t>表格 B1</a:t></a:r></a:p></a:txBody><a:tcPr marL="91440" marR="91440" marT="45720" marB="45720"><a:solidFill><a:srgbClr val="FCE4D6"/></a:solidFill></a:tcPr></a:tc>
                        </a:tr>
                        <a:tr h="1143000">
                          <a:tc><a:txBody><a:bodyPr anchor="ctr"/><a:lstStyle/><a:p><a:pPr algn="ctr"/><a:r><a:rPr lang="zh-CN" sz="2400"><a:solidFill><a:srgbClr val="112233"/></a:solidFill></a:rPr><a:t>A2</a:t></a:r></a:p></a:txBody><a:tcPr marL="91440" marR="91440" marT="45720" marB="45720"><a:solidFill><a:srgbClr val="FFF2CC"/></a:solidFill></a:tcPr></a:tc>
                          <a:tc><a:txBody><a:bodyPr anchor="ctr"/><a:lstStyle/><a:p><a:pPr algn="ctr"/><a:r><a:rPr lang="zh-CN" sz="2400"><a:solidFill><a:srgbClr val="112233"/></a:solidFill></a:rPr><a:t>B2</a:t></a:r></a:p></a:txBody><a:tcPr marL="91440" marR="91440" marT="45720" marB="45720"><a:solidFill><a:srgbClr val="E2EFDA"/></a:solidFill></a:tcPr></a:tc>
                        </a:tr>
                      </a:tbl>
                    </a:graphicData></a:graphic>
                  </p:graphicFrame>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="4" name="Rotated Triangle"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                    <p:spPr>
                      <a:xfrm rot="1800000"><a:off x="7315200" y="2286000"/><a:ext cx="3200400" cy="2286000"/></a:xfrm>
                      <a:prstGeom prst="triangle"><a:avLst/></a:prstGeom>
                      <a:solidFill><a:srgbClr val="C00000"/></a:solidFill>
                    </p:spPr>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="5" name="Custom Shape"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                    <p:spPr>
                      <a:xfrm><a:off x="7680960" y="4800600"/><a:ext cx="1828800" cy="1143000"/></a:xfrm>
                      <a:custGeom>
                        <a:avLst/><a:gdLst/><a:ahLst/><a:cxnLst/>
                        <a:rect l="0" t="0" r="r" b="b"/>
                        <a:pathLst>
                          <a:path w="100" h="100">
                            <a:moveTo><a:pt x="50" y="0"/></a:moveTo>
                            <a:lnTo><a:pt x="100" y="100"/></a:lnTo>
                            <a:lnTo><a:pt x="0" y="100"/></a:lnTo>
                            <a:close/>
                          </a:path>
                        </a:pathLst>
                      </a:custGeom>
                      <a:solidFill><a:srgbClr val="7030A0"/></a:solidFill>
                    </p:spPr>
                  </p:sp>
                </p:spTree>
              </p:cSld>
            </p:sld>
            """);
        AddXml(zip, "ppt/slides/_rels/slide2.xml.rels", """
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rIdLayout" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>
            </Relationships>
            """);

        // 第 3 页：动画、内嵌视频、比例不适配图片
        AddXml(zip, "ppt/slides/slide3.xml", $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <p:sld xmlns:a="{NsA}" xmlns:r="{NsR}" xmlns:p="{NsP}">
              <p:cSld>
                <p:spTree>
                  <p:nvGrpSpPr><p:cNvPr id="1" name=""/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>
                  <p:grpSpPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/><a:chOff x="0" y="0"/><a:chExt cx="0" cy="0"/></a:xfrm></p:grpSpPr>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="10" name="Fade Shape"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                    <p:spPr>
                      <a:xfrm><a:off x="457200" y="457200"/><a:ext cx="1828800" cy="457200"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom>
                      <a:solidFill><a:srgbClr val="00A651"/></a:solidFill>
                    </p:spPr>
                    <p:txBody><a:bodyPr anchor="ctr"/><a:lstStyle/><a:p><a:pPr algn="ctr"><a:lnSpc><a:spcPct val="100000"/></a:lnSpc></a:pPr><a:r><a:rPr lang="zh-CN" sz="4400" b="1"><a:solidFill><a:srgbClr val="FFFFFF"/></a:solidFill></a:rPr><a:t>标题</a:t></a:r></a:p></p:txBody>
                  </p:sp>
                  <p:sp>
                    <p:nvSpPr><p:cNvPr id="12" name="Wipe Shape"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>
                    <p:spPr>
                      <a:xfrm><a:off x="3048000" y="457200"/><a:ext cx="1828800" cy="1143000"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom>
                      <a:solidFill><a:srgbClr val="ED7D31"/></a:solidFill>
                    </p:spPr>
                  </p:sp>
                  <p:pic>
                    <p:nvPicPr>
                      <p:cNvPr id="11" name="Video 1"/><p:cNvPicPr/>
                      <p:nvPr><a:videoFile r:link="rIdVideo"/></p:nvPr>
                    </p:nvPicPr>
                    <p:blipFill><a:blip r:embed="rIdImg"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>
                    <p:spPr>
                      <a:xfrm><a:off x="6000000" y="457200"/><a:ext cx="2438400" cy="1371600"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom>
                    </p:spPr>
                  </p:pic>
                  <p:pic>
                    <p:nvPicPr><p:cNvPr id="13" name="Aspect Picture"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr>
                    <p:blipFill><a:blip r:embed="rIdImg"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>
                    <p:spPr>
                      <a:xfrm><a:off x="914400" y="4762500"/><a:ext cx="1905000" cy="1905000"/></a:xfrm>
                      <a:prstGeom prst="rect"><a:avLst/></a:prstGeom>
                    </p:spPr>
                  </p:pic>
                </p:spTree>
              </p:cSld>
              <p:timing>
                <p:tnLst>
                  <p:par>
                    <p:cTn id="1" dur="indefinite" restart="never" nodeType="tmRoot">
                      <p:childTnLst>
                        <p:seq concurrent="1" nextAc="seek">
                          <p:cTn id="2" dur="indefinite" nodeType="mainSeq">
                            <p:childTnLst>
                              <p:par>
                                <p:cTn id="3" fill="hold">
                                  <p:stCondLst><p:cond delay="indefinite"/></p:stCondLst>
                                  <p:childTnLst>
                                    <p:par>
                                      <p:cTn id="4" fill="hold">
                                        <p:stCondLst><p:cond delay="0"/></p:stCondLst>
                                        <p:childTnLst>
                                          <p:par>
                                            <p:cTn id="5" presetID="10" presetClass="entr" presetSubtype="0" fill="hold" grpId="0" nodeType="clickEffect">
                                              <p:stCondLst><p:cond delay="0"/></p:stCondLst>
                                              <p:childTnLst>
                                                <p:set>
                                                  <p:cBhvr>
                                                    <p:cTn id="6" dur="1" fill="hold"><p:stCondLst><p:cond delay="0"/></p:stCondLst></p:cTn>
                                                    <p:tgtEl><p:spTgt spid="10"/></p:tgtEl>
                                                    <p:attrNameLst><p:attrName>style.visibility</p:attrName></p:attrNameLst>
                                                  </p:cBhvr>
                                                  <p:to><p:strVal val="visible"/></p:to>
                                                </p:set>
                                                <p:animEffect transition="in" filter="fade">
                                                  <p:cBhvr>
                                                    <p:cTn id="7" dur="500"/>
                                                    <p:tgtEl><p:spTgt spid="10"/></p:tgtEl>
                                                  </p:cBhvr>
                                                </p:animEffect>
                                              </p:childTnLst>
                                            </p:cTn>
                                          </p:par>
                                        </p:childTnLst>
                                      </p:cTn>
                                    </p:par>
                                  </p:childTnLst>
                                </p:cTn>
                              </p:par>
                              <p:par>
                                <p:cTn id="8" fill="hold">
                                  <p:stCondLst><p:cond delay="0"/></p:stCondLst>
                                  <p:childTnLst>
                                    <p:par>
                                      <p:cTn id="9" fill="hold">
                                        <p:stCondLst><p:cond delay="0"/></p:stCondLst>
                                        <p:childTnLst>
                                          <p:par>
                                            <p:cTn id="10" presetID="22" presetClass="entr" presetSubtype="4" fill="hold" grpId="0" nodeType="afterEffect">
                                              <p:stCondLst><p:cond delay="0"/></p:stCondLst>
                                              <p:childTnLst>
                                                <p:animEffect transition="in" filter="wipe(up)">
                                                  <p:cBhvr>
                                                    <p:cTn id="11" dur="400"/>
                                                    <p:tgtEl><p:spTgt spid="12"/></p:tgtEl>
                                                  </p:cBhvr>
                                                </p:animEffect>
                                              </p:childTnLst>
                                            </p:cTn>
                                          </p:par>
                                        </p:childTnLst>
                                      </p:cTn>
                                    </p:par>
                                  </p:childTnLst>
                                </p:cTn>
                              </p:par>
                              <p:par>
                                <p:cTn id="12" fill="hold">
                                  <p:stCondLst><p:cond delay="indefinite"/></p:stCondLst>
                                  <p:childTnLst>
                                    <p:par>
                                      <p:cTn id="13" fill="hold">
                                        <p:stCondLst><p:cond delay="0"/></p:stCondLst>
                                        <p:childTnLst>
                                          <p:par>
                                            <p:cTn id="14" presetID="1" presetClass="mediacall" presetSubtype="0" fill="hold" grpId="0" nodeType="clickEffect">
                                              <p:stCondLst><p:cond delay="0"/></p:stCondLst>
                                              <p:childTnLst>
                                                <p:cmd type="call" cmd="playFrom(0.0)">
                                                  <p:cBhvr>
                                                    <p:cTn id="15" dur="1" fill="hold"/>
                                                    <p:tgtEl><p:spTgt spid="11"/></p:tgtEl>
                                                  </p:cBhvr>
                                                </p:cmd>
                                              </p:childTnLst>
                                            </p:cTn>
                                          </p:par>
                                        </p:childTnLst>
                                      </p:cTn>
                                    </p:par>
                                  </p:childTnLst>
                                </p:cTn>
                              </p:par>
                            </p:childTnLst>
                          </p:cTn>
                          <p:prevCondLst><p:cond evt="onPrev" delay="0"><p:tgtEl><p:sldTgt/></p:tgtEl></p:cond></p:prevCondLst>
                          <p:nextCondLst><p:cond evt="onNext" delay="0"><p:tgtEl><p:sldTgt/></p:tgtEl></p:cond></p:nextCondLst>
                        </p:seq>
                      </p:childTnLst>
                    </p:cTn>
                  </p:par>
                </p:tnLst>
              </p:timing>
            </p:sld>
            """);
        AddXml(zip, "ppt/slides/_rels/slide3.xml.rels", """
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rIdLayout" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/slideLayout" Target="../slideLayouts/slideLayout1.xml"/>
              <Relationship Id="rIdImg" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="../media/image1.png"/>
              <Relationship Id="rIdVideo" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/video" Target="../media/video1.mp4"/>
            </Relationships>
            """);
    }

    private static byte[] CreateTestPng(int width, int height)
    {
        int stride = width * 4;
        var pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + x * 4;
                if (x < width / 2)
                {
                    pixels[i] = 0; pixels[i + 1] = 0; pixels[i + 2] = 255; pixels[i + 3] = 255;       // 红（BGRA）
                }
                else
                {
                    pixels[i] = 255; pixels[i + 1] = 0; pixels[i + 2] = 0; pixels[i + 3] = 255;       // 蓝
                }
            }
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static void AddXml(ZipArchive zip, string name, string content)
        => AddBytes(zip, name, new UTF8Encoding(false).GetBytes(content.TrimStart()));

    private static void AddBytes(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(bytes, 0, bytes.Length);
    }
}