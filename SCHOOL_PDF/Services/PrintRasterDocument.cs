using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SchoolPdf.Services;

/// <summary>打印分页器：页面先编码成临时 PNG，打印时最多解码两页，几十页文档也不会把整份位图留在内存里。</summary>
internal sealed class PrintRasterDocument : DocumentPaginator, IDisposable
{
    private readonly string _tempDir;
    private readonly List<(string Path, int Width, int Height)> _pages = [];
    private readonly LinkedList<(int Index, BitmapSource Bitmap)> _cache = [];
    private bool _disposed;

    public PrintRasterDocument(int scaleMode)
    {
        ScaleMode = scaleMode;
        _tempDir = Path.Combine(Path.GetTempPath(), "SCHOOL_TOOLS_PDF-print-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public int ScaleMode { get; }

    public void Add(BitmapSource bitmap)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(bitmap);
        string path = Path.Combine(_tempDir, $"p{_pages.Count:D4}.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            encoder.Save(output);
        _pages.Add((path, bitmap.PixelWidth, bitmap.PixelHeight));
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => _pages.Count;
    public override Size PageSize { get; set; }
    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (pageNumber < 0 || pageNumber >= _pages.Count)
            return DocumentPage.Missing;

        int index = pageNumber;
        BitmapSource bitmap;
        LinkedListNode<(int Index, BitmapSource Bitmap)>? node = _cache.First;
        while (node is not null && node.Value.Index != index)
            node = node.Next;

        if (node is not null)
        {
            bitmap = node.Value.Bitmap;
            _cache.Remove(node);
        }
        else
        {
            if (_cache.Count >= 2)
                _cache.RemoveLast();
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(_pages[index].Path, UriKind.Absolute);
            image.EndInit();
            bitmap = image;
            bitmap.Freeze();
        }
        _cache.AddFirst((index, bitmap));

        var placement = PrintPagePlacement.Place(
            bitmap.PixelWidth, bitmap.PixelHeight, PageSize.Width, PageSize.Height,
            ScaleMode, autoRotate: true);
        BitmapSource drawn = placement.Rotated ? PrintPagePlacement.Turn(bitmap) : bitmap;
        var size = new Size(placement.Width, placement.Height);
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(drawn, new Rect(
                new Point((PageSize.Width - size.Width) / 2, (PageSize.Height - size.Height) / 2),
                size));
        }
        return new DocumentPage(visual, PageSize, new Rect(PageSize), new Rect(PageSize));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cache.Clear();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // 打印队列仍持有临时文件时，交给系统临时目录清理
        }
    }
}
