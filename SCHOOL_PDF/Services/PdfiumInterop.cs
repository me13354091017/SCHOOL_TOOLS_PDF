using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Docnet.Core;

namespace SchoolPdf.Services;

// PDFium 直连 P/Invoke（抄自 KillerPDF 的 PdfiumInterop，精简为渲染核心）。
//
// 线程模型：PDFium 是单线程的。Docnet 在其内部静态锁（Docnet.Core.DocLib.Lock）上串行每个原生调用；
// 本类所有直接 pdfium.dll 调用必须持有同一把锁（PdfiumLock），否则后台缩略图渲染与 UI 页面渲染
// 可能同时进入 PDFium——原生堆损坏（退出码 0xc0000374）。Raw 后缀的 extern 只能从持锁上下文调用。
#pragma warning disable SYSLIB1054
internal static class PdfiumInterop
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PdfiumFileWrite
    {
        public int Version;
        public IntPtr WriteBlock;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int WriteBlockCallback(IntPtr fileWrite, IntPtr data, uint size);

    private static readonly WriteBlockCallback SaveWriteBlock = WriteToStream;
    private static readonly IntPtr SaveWriteBlockPointer = Marshal.GetFunctionPointerForDelegate(SaveWriteBlock);
    private static readonly ConcurrentDictionary<IntPtr, Stream> SaveStreams = new();

    /// <summary>与 Docnet 共用的 PDFium 全局锁（反射 DocLib.Lock，保证与 Docnet 原生调用互斥）。</summary>
    internal static readonly object PdfiumLock =
        typeof(DocLib).GetField("Lock",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?.GetValue(null) ?? new object();

    // ---- 文档 / 页生命周期 ---------------------------------------------------------------

    [DllImport("pdfium.dll", EntryPoint = "FPDF_LoadDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadDocumentRaw(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filePath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);

    internal static IntPtr FPDF_LoadDocument(string filePath, string? password)
    { lock (PdfiumLock) return FPDF_LoadDocumentRaw(filePath, password); }

    // ---- 内存映射文档：200MB+ 的大文件不让 PDFium 整份读进内存，按块回调读取（FPDF_LoadCustomDocument）----

    [StructLayout(LayoutKind.Sequential)]
    private struct FpdfFileAccess
    {
        public uint FileLength;
        public IntPtr GetBlock;
        public IntPtr Param;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetBlockCallback(IntPtr param, uint position, IntPtr buffer, uint size);

    [DllImport("pdfium.dll", EntryPoint = "FPDF_LoadCustomDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadCustomDocumentRaw(
        ref FpdfFileAccess access,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);

    /// <summary>内存映射打开：PDFium 按块读取（只占页缓存，不整份入堆）。失败返回空句柄；
    /// 成功时 <paramref name="mapped"/> 必须与文档句柄同寿命，关闭文档后再 Dispose。</summary>
    internal static IntPtr FPDF_LoadMappedDocument(string filePath, string? password, out MappedDocument? mapped)
    {
        mapped = null;
        FileStream? stream = null;
        try
        {
            // FileShare.Delete：保存批注时要把新文件 Replace 回原路径，句柄不放开删除会共享冲突
            stream = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
            long length = stream.Length;
            if (length <= 0 || length > uint.MaxValue)
            {
                stream.Dispose();
                return IntPtr.Zero;
            }
            var state = new MappedDocument(stream, (uint)length);
            var access = new FpdfFileAccess
            {
                FileLength = (uint)length,
                GetBlock = state.GetBlockPointer,
                Param = state.Param
            };
            IntPtr doc;
            lock (PdfiumLock) doc = FPDF_LoadCustomDocumentRaw(ref access, password);
            if (doc == IntPtr.Zero)
            {
                state.Dispose();
                return IntPtr.Zero;
            }
            mapped = state;
            return doc;
        }
        catch
        {
            try { stream?.Dispose(); } catch { }
            return IntPtr.Zero;   // 映射不可用（不支持的导出/文件被占用）：调用方回退 FPDF_LoadDocument
        }
    }

    /// <summary>内存映射文档的保活状态：流 + 回调委托 + 自身句柄，缺一不可，直到文档关闭。</summary>
    internal sealed class MappedDocument : IDisposable
    {
        private readonly FileStream _stream;
        private readonly uint _length;
        private readonly GetBlockCallback _callback;   // 必须保活：委托被 GC 后原生回调会跳到已释放地址
        private readonly GCHandle _self;

        internal IntPtr GetBlockPointer { get; }
        internal IntPtr Param => GCHandle.ToIntPtr(_self);

        internal MappedDocument(FileStream stream, uint length)
        {
            _stream = stream;
            _length = length;
            _callback = ReadBlock;
            GetBlockPointer = Marshal.GetFunctionPointerForDelegate(_callback);
            _self = GCHandle.Alloc(this);   // PDFium 只拿到 param 指针，这里把 this 钉住
        }

        private int ReadBlock(IntPtr param, uint position, IntPtr buffer, uint size)
        {
            try
            {
                if (position >= _length || size == 0)
                    return 0;
                uint available = _length - position;
                int toRead = (int)Math.Min(size, available);
                unsafe
                {
                    var span = new Span<byte>((void*)buffer, toRead);
                    int read = RandomAccess.Read(_stream.SafeFileHandle, span, position);
                    return read == toRead ? 1 : 0;
                }
            }
            catch
            {
                return 0;
            }
        }

        public void Dispose()
        {
            try { _stream.Dispose(); } catch { /* 已释放 */ }
            if (_self.IsAllocated)
                _self.Free();
        }
    }

    [DllImport("pdfium.dll", EntryPoint = "FPDF_GetLastError", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_GetLastErrorRaw();

    /// <summary>取最近一次原生调用的错误码（须在失败调用后、同锁内立即读取）。4=FPDF_ERR_PASSWORD。</summary>
    internal static int FPDF_GetLastError()
    { lock (PdfiumLock) return FPDF_GetLastErrorRaw(); }

    [DllImport("pdfium.dll", EntryPoint = "FPDF_CloseDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_CloseDocumentRaw(IntPtr document);
    internal static void FPDF_CloseDocument(IntPtr document)
    { lock (PdfiumLock) FPDF_CloseDocumentRaw(document); }

    [DllImport("pdfium.dll", EntryPoint = "FPDF_GetPageCount", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_GetPageCountRaw(IntPtr document);
    internal static int FPDF_GetPageCount(IntPtr document)
    { lock (PdfiumLock) return FPDF_GetPageCountRaw(document); }

    [DllImport("pdfium.dll", EntryPoint = "FPDF_LoadPage", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_LoadPageRaw(IntPtr document, int page_index);
    internal static IntPtr FPDF_LoadPage(IntPtr document, int page_index)
    { lock (PdfiumLock) return FPDF_LoadPageRaw(document, page_index); }

    [DllImport("pdfium.dll", EntryPoint = "FPDF_ClosePage", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_ClosePageRaw(IntPtr page);
    internal static void FPDF_ClosePage(IntPtr page)
    { lock (PdfiumLock) FPDF_ClosePageRaw(page); }

    [DllImport("pdfium.dll", EntryPoint = "FPDFPageObj_NewImageObj", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFPageObj_NewImageObjRaw(IntPtr document);

    [DllImport("pdfium.dll", EntryPoint = "FPDFImageObj_SetBitmap", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFImageObj_SetBitmapRaw(IntPtr pages, int pageCount, IntPtr imageObject, IntPtr bitmap);

    [DllImport("pdfium.dll", EntryPoint = "FPDFImageObj_SetMatrix", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFImageObj_SetMatrixRaw(IntPtr imageObject, double a, double b, double c, double d, double e, double f);

    [DllImport("pdfium.dll", EntryPoint = "FPDFPage_InsertObject", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPage_InsertObjectRaw(IntPtr page, IntPtr pageObject);

    [DllImport("pdfium.dll", EntryPoint = "FPDFPage_GenerateContent", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDFPage_GenerateContentRaw(IntPtr page);

    [DllImport("pdfium.dll", EntryPoint = "FPDFPageObj_Destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFPageObj_DestroyRaw(IntPtr pageObject);

    [DllImport("pdfium.dll", EntryPoint = "FPDF_SaveAsCopy", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_SaveAsCopyRaw(IntPtr document, IntPtr fileWrite, uint flags);

    internal static void AddInkOverlay(IntPtr document, int pageIndex, int width, int height, byte[] pixels)
    {
        lock (PdfiumLock)
        {
            if (document == IntPtr.Zero || width <= 0 || height <= 0 || pixels.Length < checked(width * height * 4))
                throw new ArgumentException("批注图像尺寸或数据无效。", nameof(pixels));

            // 上游是 WPF 的预乘 alpha 像素（Pbgra32），PDF 图像要的是直通 alpha。直接写入时
            // 半透明像素的通道值比实际偏小，落到页面上就是笔画边缘发黑、整片墨迹偏暗发虚。
            UnpremultiplyInPlace(pixels);

            IntPtr page = FPDF_LoadPageRaw(document, pageIndex);
            if (page == IntPtr.Zero)
                throw new InvalidOperationException($"无法打开 PDF 第 {pageIndex + 1} 页以写入批注。");

            IntPtr imageObject = IntPtr.Zero;
            IntPtr bitmap = IntPtr.Zero;
            IntPtr pageArray = IntPtr.Zero;
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            bool inserted = false;
            try
            {
                bitmap = FPDFBitmap_CreateExRaw(width, height, FPDFBitmapBgra,
                    pinned.AddrOfPinnedObject(), checked(width * 4));
                if (bitmap == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium 无法创建批注图像。");

                imageObject = FPDFPageObj_NewImageObjRaw(document);
                if (imageObject == IntPtr.Zero)
                    throw new InvalidOperationException("PDFium 无法创建 PDF 图像对象。");

                pageArray = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(pageArray, page);
                if (FPDFImageObj_SetBitmapRaw(pageArray, 1, imageObject, bitmap) == 0)
                    throw new InvalidOperationException("PDFium 无法将批注图像写入 PDF。");

                double pageWidth = FPDF_GetPageWidthRaw(page);
                double pageHeight = FPDF_GetPageHeightRaw(page);
                if (pageWidth <= 0 || pageHeight <= 0
                    || FPDFImageObj_SetMatrixRaw(imageObject, pageWidth, 0, 0, pageHeight, 0, 0) == 0)
                    throw new InvalidOperationException("PDFium 无法设置批注图像位置。");

                FPDFPage_InsertObjectRaw(page, imageObject);
                inserted = true;
                if (FPDFPage_GenerateContentRaw(page) == 0)
                    throw new InvalidOperationException("PDFium 无法生成含批注的页面内容。");
            }
            finally
            {
                if (!inserted && imageObject != IntPtr.Zero)
                    FPDFPageObj_DestroyRaw(imageObject);
                if (pageArray != IntPtr.Zero)
                    Marshal.FreeHGlobal(pageArray);
                if (bitmap != IntPtr.Zero)
                    FPDFBitmap_DestroyRaw(bitmap);
                pinned.Free();
                FPDF_ClosePageRaw(page);
            }
        }
    }

    // ────── 新建文档 / 空白页 / 图片页（UInk 白板与图片页临时 PDF 共用）──────

    [DllImport("pdfium.dll", EntryPoint = "FPDF_CreateNewDocument", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDF_CreateNewDocumentRaw();

    [DllImport("pdfium.dll", EntryPoint = "FPDFPage_New", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFPage_NewRaw(IntPtr document, int pageIndex, double width, double height);

    internal static IntPtr CreateNewDocument()
    {
        lock (PdfiumLock)
            return FPDF_CreateNewDocumentRaw();
    }

    /// <summary>在新建文档里插入一张空白页（UInk 白板打开时用）。</summary>
    internal static bool AddBlankPage(IntPtr document, int pageIndex, double pageW, double pageH)
    {
        lock (PdfiumLock)
        {
            if (document == IntPtr.Zero || pageW <= 0 || pageH <= 0)
                return false;
            IntPtr page = FPDFPage_NewRaw(document, pageIndex, pageW, pageH);
            if (page == IntPtr.Zero)
                return false;
            try
            {
                FPDFPage_GenerateContentRaw(page);   // 空白页没有内容，返回 0 也算成功
                return true;
            }
            finally
            {
                FPDF_ClosePageRaw(page);
            }
        }
    }

    /// <summary>在新建文档里插入一页图片（BGRA 像素铺满整页，pageW/pageH 为 PDF 点尺寸）。</summary>
    internal static bool AddImagePage(IntPtr document, int pageIndex, int width, int height,
        double pageW, double pageH, byte[] pixels)
    {
        lock (PdfiumLock)
        {
            if (document == IntPtr.Zero || width <= 0 || height <= 0 || pixels.Length < checked(width * height * 4))
                return false;
            IntPtr page = FPDFPage_NewRaw(document, pageIndex, pageW, pageH);
            if (page == IntPtr.Zero)
                return false;
            IntPtr imageObject = IntPtr.Zero;
            IntPtr bitmap = IntPtr.Zero;
            IntPtr pageArray = IntPtr.Zero;
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            bool inserted = false;
            try
            {
                bitmap = FPDFBitmap_CreateExRaw(width, height, FPDFBitmapBgra,
                    pinned.AddrOfPinnedObject(), checked(width * 4));
                if (bitmap == IntPtr.Zero)
                    return false;
                imageObject = FPDFPageObj_NewImageObjRaw(document);
                if (imageObject == IntPtr.Zero)
                    return false;
                pageArray = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(pageArray, page);
                if (FPDFImageObj_SetBitmapRaw(pageArray, 1, imageObject, bitmap) == 0)
                    return false;
                if (FPDFImageObj_SetMatrixRaw(imageObject, pageW, 0, 0, pageH, 0, 0) == 0)
                    return false;
                FPDFPage_InsertObjectRaw(page, imageObject);
                inserted = true;
                if (FPDFPage_GenerateContentRaw(page) == 0)
                    return false;
                return true;
            }
            finally
            {
                if (!inserted && imageObject != IntPtr.Zero)
                    FPDFPageObj_DestroyRaw(imageObject);
                if (pageArray != IntPtr.Zero)
                    Marshal.FreeHGlobal(pageArray);
                if (bitmap != IntPtr.Zero)
                    FPDFBitmap_DestroyRaw(bitmap);
                pinned.Free();
                FPDF_ClosePageRaw(page);
            }
        }
    }

    /// <summary>预乘 alpha（Pbgra32）→ 直通 alpha（BGRA）：c = c*255/a，a=0 时三通道归零。
    /// 原地改写：批注位图（一页最多 4096×4096×4 ≈ 64MB）写 PDF 前只属于本次保存，
    /// 不再复制一份，省掉每页一次的整块分配与拷贝（保存更快、峰值内存少一整页）。</summary>
    private static void UnpremultiplyInPlace(byte[] pixels)
    {
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            int a = pixels[i + 3];
            if (a == 255)
                continue;
            if (a == 0)
            {
                pixels[i] = 0;
                pixels[i + 1] = 0;
                pixels[i + 2] = 0;
                continue;
            }
            int rounding = a >> 1;
            pixels[i] = (byte)Math.Min(255, (pixels[i] * 255 + rounding) / a);
            pixels[i + 1] = (byte)Math.Min(255, (pixels[i + 1] * 255 + rounding) / a);
            pixels[i + 2] = (byte)Math.Min(255, (pixels[i + 2] * 255 + rounding) / a);
        }
    }

    internal static bool SaveAsCopy(IntPtr document, Stream output)
    {
        lock (PdfiumLock)
        {
            IntPtr fileWrite = Marshal.AllocHGlobal(Marshal.SizeOf<PdfiumFileWrite>());
            try
            {
                var writer = new PdfiumFileWrite { Version = 1, WriteBlock = SaveWriteBlockPointer };
                Marshal.StructureToPtr(writer, fileWrite, false);
                SaveStreams[fileWrite] = output;
                bool saved = FPDF_SaveAsCopyRaw(document, fileWrite, 0) != 0;
                if (saved && output is FileStream fileStream)
                    fileStream.Flush(true);
                return saved;
            }
            finally
            {
                SaveStreams.TryRemove(fileWrite, out _);
                Marshal.FreeHGlobal(fileWrite);
            }
        }
    }

    private static int WriteToStream(IntPtr fileWrite, IntPtr data, uint size)
    {
        if (!SaveStreams.TryGetValue(fileWrite, out var output) || size > int.MaxValue)
            return 0;
        try
        {
            int length = (int)size;
            byte[] buffer = GC.AllocateUninitializedArray<byte>(length);
            Marshal.Copy(data, buffer, 0, length);
            output.Write(buffer, 0, length);
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    // ---- 页面尺寸 ------------------------------------------------------------------------

    [DllImport("pdfium.dll", EntryPoint = "FPDF_GetPageWidth", CallingConvention = CallingConvention.Cdecl)]
    private static extern double FPDF_GetPageWidthRaw(IntPtr page);

    [DllImport("pdfium.dll", EntryPoint = "FPDF_GetPageHeight", CallingConvention = CallingConvention.Cdecl)]
    private static extern double FPDF_GetPageHeightRaw(IntPtr page);

    /// <summary>FS_SIZEF：FPDF_GetPageSizeByIndexF 的输出（float 宽高，pt）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FsSizeF
    {
        public float Width;
        public float Height;
    }

    [DllImport("pdfium.dll", EntryPoint = "FPDF_GetPageSizeByIndexF", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FPDF_GetPageSizeByIndexFRaw(IntPtr document, int pageIndex, out FsSizeF size);

    /// <summary>原生库缺 FPDF_GetPageSizeByIndexF 导出时一次性降级（之后恒走 LoadPage 路径）。</summary>
    private static volatile bool _pageSizeByIndexUnavailable;

    /// <summary>取某页原生尺寸（pt）。优先走 FPDF_GetPageSizeByIndexF：它只读页字典、不构造页面对象，
    /// 打开几百页的大文档时逐页取尺寸比 LoadPage→ClosePage 快一个数量级；原生库缺该导出时退回旧路径。
    /// 句柄无效或取不到尺寸返回 (0,0)。</summary>
    internal static (double W, double H) GetPageSize(IntPtr document, int pageIndex)
    {
        lock (PdfiumLock)
        {
            if (document == IntPtr.Zero) return (0, 0);
            if (!_pageSizeByIndexUnavailable)
            {
                try
                {
                    if (FPDF_GetPageSizeByIndexFRaw(document, pageIndex, out FsSizeF size) != 0
                        && size.Width > 0 && size.Height > 0)
                        return (size.Width, size.Height);
                    // 调用成功但尺寸非正（异常页）或干脆取不到：与旧路径一致返回 (0,0)，不再多跑一次 LoadPage。
                    return (0, 0);
                }
                catch (EntryPointNotFoundException) { _pageSizeByIndexUnavailable = true; }
                catch (DllNotFoundException) { _pageSizeByIndexUnavailable = true; }
                catch (BadImageFormatException) { _pageSizeByIndexUnavailable = true; }
            }
            IntPtr page = FPDF_LoadPageRaw(document, pageIndex);
            if (page == IntPtr.Zero) return (0, 0);
            try { return (FPDF_GetPageWidthRaw(page), FPDF_GetPageHeightRaw(page)); }
            finally { FPDF_ClosePageRaw(page); }
        }
    }

    // ---- 页面渲染 ------------------------------------------------------------------------

    [DllImport("pdfium.dll", EntryPoint = "FPDFBitmap_CreateEx", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FPDFBitmap_CreateExRaw(
        int width, int height, int format, IntPtr firstScan, int stride);

    [DllImport("pdfium.dll", EntryPoint = "FPDFBitmap_Destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFBitmap_DestroyRaw(IntPtr bitmap);

    [DllImport("pdfium.dll", EntryPoint = "FPDFBitmap_FillRect", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDFBitmap_FillRectRaw(
        IntPtr bitmap, int left, int top, int width, int height, uint color);

    [DllImport("pdfium.dll", EntryPoint = "FPDF_RenderPageBitmap", CallingConvention = CallingConvention.Cdecl)]
    private static extern void FPDF_RenderPageBitmapRaw(
        IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY,
        int rotate, int flags);

    private const int FPDFBitmapBgra = 4;
    private const int FpdfAnnot = 0x01;
    private const int FpdfLcdText = 0x02;

    /// <summary>将一页栅格化为 BGRA 像素（叠白 + 注释外观 + LCD 文本），始终按页面未旋转方向输出。
    /// 旋转由 PdfRenderService 在像素层完成。
    /// 持锁 LoadPage→渲染→ClosePage；句柄无效或渲染失败返回 null。
    /// 缩略图渲染使用此入口（小缓冲，不值得走池）。</summary>
    internal static byte[]? FPDF_RenderPage(IntPtr document, int pageIndex, int width, int height)
    {
        lock (PdfiumLock)
        {
            if (document == IntPtr.Zero || width <= 0 || height <= 0) return null;
            var bytes = System.GC.AllocateUninitializedArray<byte>(checked(width * 4 * height));
            return RenderPageIntoLocked(document, pageIndex, width, height, bytes) ? bytes : null;
        }
    }

    /// <summary>同 <see cref="FPDF_RenderPage"/>，但复用调用方提供的缓冲（长度 ≥ width*height*4），
    /// 避免每页新分配 ≈20MB 的大对象堆垃圾。成功返回 true，失败不写入可用内容。</summary>
    internal static bool FPDF_RenderPageInto(IntPtr document, int pageIndex, int width, int height, byte[] target)
    {
        lock (PdfiumLock)
        {
            if (document == IntPtr.Zero || width <= 0 || height <= 0) return false;
            if (target.Length < checked(width * 4 * height)) return false;
            return RenderPageIntoLocked(document, pageIndex, width, height, target);
        }
    }

    /// <summary>栅格化核心（调用方必须持 PdfiumLock）：LoadPage → 铺白 + 渲染 → ClosePage。
    /// 输出 BGRA，stride = width*4。</summary>
    private static bool RenderPageIntoLocked(IntPtr document, int pageIndex, int width, int height, byte[] target)
    {
        try
        {
            IntPtr page = FPDF_LoadPageRaw(document, pageIndex);
            if (page == IntPtr.Zero) return false;
            try
            {
                int stride = checked(width * 4);
                var pinned = GCHandle.Alloc(target, GCHandleType.Pinned);
                try
                {
                    IntPtr bitmap = FPDFBitmap_CreateExRaw(
                        width, height, FPDFBitmapBgra, pinned.AddrOfPinnedObject(), stride);
                    if (bitmap == IntPtr.Zero) return false;
                    try
                    {
                        FPDFBitmap_FillRectRaw(bitmap, 0, 0, width, height, 0xFFFFFFFF);
                        FPDF_RenderPageBitmapRaw(bitmap, page, 0, 0, width, height, 0,
                            FpdfAnnot | FpdfLcdText);
                    }
                    finally { FPDFBitmap_DestroyRaw(bitmap); }
                    return true;
                }
                finally { pinned.Free(); }
            }
            finally { FPDF_ClosePageRaw(page); }
        }
        catch { return false; }
    }
}
#pragma warning restore SYSLIB1054
