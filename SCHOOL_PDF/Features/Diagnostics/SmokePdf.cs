using System;
using System.IO;

namespace SchoolPdf.Features.Diagnostics;

/// <summary>界面冒烟用的内嵌样例 PDF：12 页空白 A4（2.6KB，base64 内联，构建机不需要额外素材）。
/// 12 页刚好能区分「只渲染视口 ±2 页」和「整份预热」——前者打开后只有 3 页有位图。</summary>
internal static class SmokePdf
{
    internal const int PageCount = 12;

    private const string SampleBase64 = """
JVBERi0xLjQKJeLjz9MKMSAwIG9iago8PCAvVHlwZSAvQ2F0YWxvZyAvUGFnZXMgMiAwIFIgPj4KZW5kb2JqCjIgMCBvYmoKPDwg
L1R5cGUgL1BhZ2VzIC9D
b3VudCAxMiAvS2lkcyBbMyAwIFIgNSAwIFIgNyAwIFIgOSAwIFIgMTEgMCBSIDEzIDAgUiAxNSAwIFI
gMTcgMCBSIDE5IDAgUiAyMSAwIFIgMjMgMCBSIDI1
IDAgUl0gPj4KZW5kb2JqCjMgMCBvYmoKPDwgL1R5cGUgL1BhZ2UgL1Bhcm
VudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCA1OTUgODQyXSAvUmVzb3VyY2VzIDw8
ID4+IC9Db250ZW50cyA0IDAgUiA+PgplbmRvY
moKNCAwIG9iago8PCAvTGVuZ3RoIDAgPj4Kc3RyZWFtCgplbmRzdHJlYW0KZW5kb2JqCjUgMCBvYmoKPDwg
L1R5cGUgL1BhZ2Ug
L1BhcmVudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCA1OTUgODQyXSAvUmVzb3VyY2VzIDw8ID4+IC9Db250ZW50cyA2IDAgUiA+Pgpl
bmRv
YmoKNiAwIG9iago8PCAvTGVuZ3RoIDAgPj4Kc3RyZWFtCgplbmRzdHJlYW0KZW5kb2JqCjcgMCBvYmoKPDwgL1R5cGUgL1B
hZ2UgL1BhcmVudCAyIDAgUiAv
TWVkaWFCb3ggWzAgMCA1OTUgODQyXSAvUmVzb3VyY2VzIDw8ID4+IC9Db250ZW50cyA4IDAgUi
A+PgplbmRvYmoKOCAwIG9iago8PCAvTGVuZ3RoIDAgPj4K
c3RyZWFtCgplbmRzdHJlYW0KZW5kb2JqCjkgMCBvYmoKPDwgL1R5c
GUgL1BhZ2UgL1BhcmVudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCA1OTUgODQyXSAvUmVz
b3VyY2VzIDw8ID4+IC9Db250ZW50cyAx
MCAwIFIgPj4KZW5kb2JqCjEwIDAgb2JqCjw8IC9MZW5ndGggMCA+PgpzdHJlYW0KCmVuZHN0cmVhbQplbmRvYmoK
MTEgMCBvYmo
KPDwgL1R5cGUgL1BhZ2UgL1BhcmVudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCA1OTUgODQyXSAvUmVzb3VyY2VzIDw8ID4+IC9Db25
0ZW50cyAx
MiAwIFIgPj4KZW5kb2JqCjEyIDAgb2JqCjw8IC9MZW5ndGggMCA+PgpzdHJlYW0KCmVuZHN0cmVhbQplbmRvYmoKMT
MgMCBvYmoKPDwgL1R5cGUgL1BhZ2Ug
L1BhcmVudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCA1OTUgODQyXSAvUmVzb3VyY2VzIDw8I
D4+IC9Db250ZW50cyAxNCAwIFIgPj4KZW5kb2JqCjE0IDAgb2Jq
Cjw8IC9MZW5ndGggMCA+PgpzdHJlYW0KCmVuZHN0cmVhbQpl
bmRvYmoKMTUgMCBvYmoKPDwgL1R5cGUgL1BhZ2UgL1BhcmVudCAyIDAgUiAvTWVkaWFCb3gg
WzAgMCA1OTUgODQyXSAvUmVzb3V
yY2VzIDw8ID4+IC9Db250ZW50cyAxNiAwIFIgPj4KZW5kb2JqCjE2IDAgb2JqCjw8IC9MZW5ndGggMCA+PgpzdHJlYW0K
CmVuZH
N0cmVhbQplbmRvYmoKMTcgMCBvYmoKPDwgL1R5cGUgL1BhZ2UgL1BhcmVudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCA1OTUgODQyXS
AvUmVzb3VyY2Vz
IDw8ID4+IC9Db250ZW50cyAxOCAwIFIgPj4KZW5kb2JqCjE4IDAgb2JqCjw8IC9MZW5ndGggMCA+PgpzdHJlY
W0KCmVuZHN0cmVhbQplbmRvYmoKMTkgMCBv
YmoKPDwgL1R5cGUgL1BhZ2UgL1BhcmVudCAyIDAgUiAvTWVkaWFCb3ggWzAgMCA1
OTUgODQyXSAvUmVzb3VyY2VzIDw8ID4+IC9Db250ZW50cyAyMCAwIFIg
Pj4KZW5kb2JqCjIwIDAgb2JqCjw8IC9MZW5ndGggMCA
+PgpzdHJlYW0KCmVuZHN0cmVhbQplbmRvYmoKMjEgMCBvYmoKPDwgL1R5cGUgL1BhZ2UgL1BhcmVu
dCAyIDAgUiAvTWVkaWFCb3
ggWzAgMCA1OTUgODQyXSAvUmVzb3VyY2VzIDw8ID4+IC9Db250ZW50cyAyMiAwIFIgPj4KZW5kb2JqCjIyIDAgb2JqCjw8IC9M
Z
W5ndGggMCA+PgpzdHJlYW0KCmVuZHN0cmVhbQplbmRvYmoKMjMgMCBvYmoKPDwgL1R5cGUgL1BhZ2UgL1BhcmVudCAyIDAgUiAvT
WVkaWFCb3ggWzAgMCA1
OTUgODQyXSAvUmVzb3VyY2VzIDw8ID4+IC9Db250ZW50cyAyNCAwIFIgPj4KZW5kb2JqCjI0IDAgb2Jq
Cjw8IC9MZW5ndGggMCA+PgpzdHJlYW0KCmVuZHN0
cmVhbQplbmRvYmoKMjUgMCBvYmoKPDwgL1R5cGUgL1BhZ2UgL1BhcmVudCA
yIDAgUiAvTWVkaWFCb3ggWzAgMCA1OTUgODQyXSAvUmVzb3VyY2VzIDw8ID4+
IC9Db250ZW50cyAyNiAwIFIgPj4KZW5kb2JqCj
I2IDAgb2JqCjw8IC9MZW5ndGggMCA+PgpzdHJlYW0KCmVuZHN0cmVhbQplbmRvYmoKeHJlZgowIDI3CjAw
MDAwMDAwMDAgNjU1M
zUgZiAKMDAwMDAwMDAxNSAwMDAwMCBuIAowMDAwMDAwMDY0IDAwMDAwIG4gCjAwMDAwMDAxOTYgMDAwMDAgbiAKMDAwMDAwMDMwM
CAw
MDAwMCBuIAowMDAwMDAwMzQ5IDAwMDAwIG4gCjAwMDAwMDA0NTMgMDAwMDAgbiAKMDAwMDAwMDUwMiAwMDAwMCBuIAowMDAw
MDAwNjA2IDAwMDAwIG4gCjAw
MDAwMDA2NTUgMDAwMDAgbiAKMDAwMDAwMDc2MCAwMDAwMCBuIAowMDAwMDAwODEwIDAwMDAwIG4
gCjAwMDAwMDA5MTYgMDAwMDAgbiAKMDAwMDAwMDk2NiAw
MDAwMCBuIAowMDAwMDAxMDcyIDAwMDAwIG4gCjAwMDAwMDExMjIgMD
AwMDAgbiAKMDAwMDAwMTIyOCAwMDAwMCBuIAowMDAwMDAxMjc4IDAwMDAwIG4gCjAw
MDAwMDEzODQgMDAwMDAgbiAKMDAwMDAwM
TQzNCAwMDAwMCBuIAowMDAwMDAxNTQwIDAwMDAwIG4gCjAwMDAwMDE1OTAgMDAwMDAgbiAKMDAwMDAwMTY5NiAw
MDAwMCBuIAow
MDAwMDAxNzQ2IDAwMDAwIG4gCjAwMDAwMDE4NTIgMDAwMDAgbiAKMDAwMDAwMTkwMiAwMDAwMCBuIAowMDAwMDAyMDA4IDAwMDAw
IG4gCnRy
YWlsZXIKPDwgL1NpemUgMjcgL1Jvb3QgMSAwIFIgPj4Kc3RhcnR4cmVmCjIwNTgKJSVFT0YK
""";

    /// <summary>与大文档策略对齐：超过这个页数走窗口懒加载（不整份预热）。</summary>
    internal const int FullPreloadMaxPages = 100;

    /// <summary>把样例 PDF 写到临时目录并返回路径（文件名带 GUID，避免与旧文件/侧车互串）。
    /// pages 与默认值相同用内嵌字节；其它页数（大文档冒烟）现场生成空白页。</summary>
    internal static string CreateTempFile(int pages = PageCount)
    {
        string path = Path.Combine(Path.GetTempPath(), $"stp-smoke-{Guid.NewGuid():N}.pdf");
        byte[] bytes = pages == PageCount ? Convert.FromBase64String(SampleBase64) : BuildBlankPdf(pages);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>生成 N 页空白 A4 PDF（xref 偏移现算）：大文档冒烟用，避免把几百页 base64 塞进源码。</summary>
    internal static byte[] BuildBlankPdf(int pageCount)
    {
        if (pageCount < 1)
            pageCount = 1;

        using var buffer = new MemoryStream(pageCount * 220 + 512);
        void Ascii(string text)
        {
            byte[] bytes = System.Text.Encoding.Latin1.GetBytes(text);
            buffer.Write(bytes, 0, bytes.Length);
        }

        ReadOnlySpan<byte> header = stackalloc byte[]
        {
            0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34, 0x0A,   // %PDF-1.4
            0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A                        // %âãÏÓ 二进制标记
        };
        buffer.Write(header);

        int maxObject = 2 + pageCount * 2;
        var offsets = new long[maxObject + 1];

        void BeginObject(int number, string body)
        {
            offsets[number] = buffer.Position;
            Ascii($"{number} 0 obj\n{body}\nendobj\n");
        }

        var kids = new System.Text.StringBuilder();
        for (int i = 0; i < pageCount; i++)
        {
            if (i > 0)
                kids.Append(' ');
            kids.Append(3 + i * 2).Append(" 0 R");
        }

        BeginObject(1, "<< /Type /Catalog /Pages 2 0 R >>");
        BeginObject(2, $"<< /Type /Pages /Count {pageCount} /Kids [{kids}] >>");
        for (int i = 0; i < pageCount; i++)
        {
            int pageObject = 3 + i * 2;
            int contentObject = pageObject + 1;
            BeginObject(pageObject,
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << >> /Contents {contentObject} 0 R >>");
            BeginObject(contentObject, "<< /Length 0 >>\nstream\n\nendstream");
        }

        long xrefOffset = buffer.Position;
        Ascii($"xref\n0 {maxObject + 1}\n");
        Ascii("0000000000 65535 f \n");
        for (int n = 1; n <= maxObject; n++)
            Ascii($"{offsets[n]:D10} 00000 n \n");
        Ascii($"trailer\n<< /Size {maxObject + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return buffer.ToArray();
    }
}
