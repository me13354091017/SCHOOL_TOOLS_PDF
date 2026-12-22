using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
// 项目内存在同名 SchoolPdf.Board.Canvas，图片层明确用 WPF 画布面板
using WpfCanvas = System.Windows.Controls.Canvas;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SchoolPdf.Board
{
    /// <summary>浮动栏（InkToolBar）在板中板上写字：工具/画笔属性/撤销从浮动栏同步到画板；
    /// 图片插入（任意图片格式）、窗口化拖动条与希沃式精简底栏。</summary>
    public partial class BoardView
    {
        // ────────── 浮动栏 → 画板：工具 ──────────

        /// <summary>浮动栏当前工具（0=浏览 1=笔 2=橡皮 3=选择 4=激光）映射到画板自己的工具切换，
        /// 走与画板底栏按钮完全相同的入口（弹面板的分支不会触发：传 null sender 且不满足「已激活」判定）。</summary>
        public void ApplyFloatBarTool(int pdfTool)
        {
            switch (pdfTool)
            {
                case 1:
                case 4:   // 画板没有激光笔，激光并入画笔
                    HideSubPanelsImmediately();
                    drawingShapeMode = 0;
                    forceEraser = false;
                    inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                    Main_Grid.Background = new SolidColorBrush(StringToColor("#01FFFFFF"));
                    inkCanvas.IsHitTestVisible = true;
                    inkCanvas.Visibility = Visibility.Visible;
                    GridBackgroundCoverHolder.Visibility = Visibility.Visible;
                    GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;
                    ColorSwitchCheck();
                    break;
                case 2:
                    if (Settings.Canvas.EraserModeByStrokeSetting)
                        EraserIconByStrokes_Click(null, null);
                    else
                        EraserIcon_Click(null, null);
                    break;
                case 3:
                    SelectIcon_MouseUp(null, null);
                    break;
                default:
                    SymbolIconCursor_Click(null, null);
                    break;
            }
        }

        /// <summary>浮动栏撤销/重做：优先回退/重做插入的图片，再走画板自己的墨迹历史。</summary>
        public void UndoFromFloatBar() => BtnUndo_Click(null, null);

        public void RedoFromFloatBar() => BtnRedo_Click(null, null);

        // ────────── 浮动栏 → 画板：画笔属性 ──────────

        private bool _floatBarPenOverride;
        private DrawingAttributes? _floatBarPenSource;

        /// <summary>浮动栏接管画板画笔：颜色/粗细/笔尖按 PDF 侧 DrawingAttributes 原样复制（宽度乘整层缩放，屏幕观感一致）。
        /// 关闭后回到画板自己的色板/粗细设置。</summary>
        public void ApplyFloatBarPen(DrawingAttributes? source, double scale, bool enable)
        {
            _floatBarPenOverride = enable && source != null;
            _floatBarPenSource = enable ? source?.Clone() : null;
            _floatBarPenScale = Math.Max(0.05, scale);
            if (_floatBarPenOverride)
            {
                CheckColorTheme();
                ApplyInkCursor();
            }
            else
            {
                CheckColorTheme();   // 退出板中板：画笔回到画板自己的色板/粗细
            }
        }

        private double _floatBarPenScale = 1.0;

        /// <summary>把浮动栏的画笔属性写进画布（CheckColorTheme 的画笔分支入口，接管期间替代画板自身色板计算）。</summary>
        private void ApplyFloatBarPenCore()
        {
            if (!_floatBarPenOverride || _floatBarPenSource == null || drawingAttributes == null)
                return;
            var s = _floatBarPenSource;
            drawingAttributes.Color = s.Color;
            drawingAttributes.Width = Math.Max(0.5, s.Width * _floatBarPenScale);
            drawingAttributes.Height = Math.Max(0.5, s.Height * _floatBarPenScale);
            drawingAttributes.StylusTip = s.StylusTip;
            drawingAttributes.StylusTipTransform = s.StylusTipTransform;
            drawingAttributes.IsHighlighter = s.IsHighlighter;
            drawingAttributes.IgnorePressure = s.IgnorePressure;
            _pressureEnabled = !s.IgnorePressure;
            RefreshTimePressureArmed();
            ApplyInkCursor();
        }

        // ────────── 图片插入（打开文件按钮只做这件事；任意图片格式） ──────────

        private readonly Stack<UIElement> _insertedImages = new();
        private readonly Stack<UIElement> _redoImages = new();
        private WpfCanvas? _boardImageLayer;
        private Border? _selectedBoardImage;
        private static readonly Brush BoardImageSelectionBrush =
            new SolidColorBrush(Color.FromRgb(0x18, 0xB5, 0x66));

        /// <summary>插入图片的独立层：挂在 InkCanvas 之外（Main_Grid 内），空白区域背景为 null
        /// 不参与命中、不挡书写；只有图片 Border 可命中。不能放进 inkCanvas.Children——
        /// InkCanvas 的 Stylus 收笔/鼠标捕获会抢走拖动，表现为图片选不中、拖不动。</summary>
        private WpfCanvas EnsureBoardImageLayer()
        {
            if (_boardImageLayer != null)
                return _boardImageLayer;
            _boardImageLayer = new WpfCanvas
            {
                Background = null,
                ClipToBounds = true
            };
            // 放在底部拖动条/调角手柄之前：图片不盖住窗口控件；位于 inkCanvas 与其湿墨层之上
            int idx = BoardWindowDragBar != null ? Main_Grid.Children.IndexOf(BoardWindowDragBar) : -1;
            if (idx < 0)
                idx = Main_Grid.Children.Count;
            Main_Grid.Children.Insert(idx, _boardImageLayer);
            return _boardImageLayer;
        }

        /// <summary>把图片文件插到画板中央（按画布 70% 等比缩放），图片可拖动，撤销/重做生效。</summary>
        internal bool InsertImageIntoBoard(string path)
        {
            BitmapSource? bitmap = null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;   // 立刻读完释放文件句柄，文件之后可改名/删除
                bmp.UriSource = new Uri(path);
                bmp.EndInit();
                bmp.Freeze();
                bitmap = bmp;
            }
            catch (Exception ex)
            {
                App.Log("Board.InsertImage", ex);
            }
            if (bitmap == null)
                return false;

            double hostW = inkCanvas.ActualWidth > 1 ? inkCanvas.ActualWidth
                         : Main_Grid.ActualWidth > 1 ? Main_Grid.ActualWidth : 800;
            double hostH = inkCanvas.ActualHeight > 1 ? inkCanvas.ActualHeight
                         : Main_Grid.ActualHeight > 1 ? Main_Grid.ActualHeight : 600;
            double maxW = Math.Max(50, hostW * 0.7);
            double maxH = Math.Max(50, hostH * 0.7);
            double ratio = Math.Min(maxW / bitmap.PixelWidth, maxH / bitmap.PixelHeight);
            if (ratio > 1 && bitmap.PixelWidth <= maxW && bitmap.PixelHeight <= maxH)
                ratio = 1;   // 小图不放大
            double w = bitmap.PixelWidth * ratio;
            double h = bitmap.PixelHeight * ratio;

            var image = new Image
            {
                Source = bitmap,
                Width = w,
                Height = h,
                Stretch = Stretch.Uniform,
                SnapsToDevicePixels = true
            };
            // 边框厚度恒定（透明→选中色），避免选中瞬间图片尺寸收缩
            var holder = new Border
            {
                Child = image,
                Background = Brushes.Transparent,
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(1.5),
                Cursor = Cursors.SizeAll
            };
            WpfCanvas.SetLeft(holder, (hostW - w) / 2);
            WpfCanvas.SetTop(holder, (hostH - h) / 2);
            MakeBoardImageDraggable(holder);
            EnsureBoardImageLayer().Children.Add(holder);
            SelectBoardImage(holder);
            _insertedImages.Push(holder);
            _redoImages.Clear();
            InkChanged?.Invoke();
            return true;
        }

        /// <summary>选中图片：绿色描边；传 null 清除上一张的选中态。</summary>
        private void SelectBoardImage(Border? holder)
        {
            if (_selectedBoardImage != null && !ReferenceEquals(_selectedBoardImage, holder))
                _selectedBoardImage.BorderBrush = Brushes.Transparent;
            _selectedBoardImage = holder;
            if (holder != null)
                holder.BorderBrush = BoardImageSelectionBrush;
        }

        /// <summary>插入的图片可拖动（任意工具下按住图片即可移动；事件由独立图片层接收，不会变成墨迹）。</summary>
        private void MakeBoardImageDraggable(Border element)
        {
            Point start = default, origin = default;
            bool dragging = false;
            element.MouseLeftButtonDown += (_, e) =>
            {
                if (_boardImageLayer == null) return;
                dragging = true;
                start = e.GetPosition(_boardImageLayer);
                origin = new Point(WpfCanvas.GetLeft(element), WpfCanvas.GetTop(element));
                if (double.IsNaN(origin.X)) origin.X = 0;
                if (double.IsNaN(origin.Y)) origin.Y = 0;
                element.CaptureMouse();
                SelectBoardImage(element);
                e.Handled = true;
            };
            element.MouseMove += (_, e) =>
            {
                if (!dragging || _boardImageLayer == null) return;
                if (e.LeftButton == MouseButtonState.Released)
                {
                    if (element.IsMouseCaptured) element.ReleaseMouseCapture();
                    dragging = false;
                    return;
                }
                var p = e.GetPosition(_boardImageLayer);
                double nx = origin.X + (p.X - start.X);
                double ny = origin.Y + (p.Y - start.Y);
                double layerW = _boardImageLayer.ActualWidth;
                double layerH = _boardImageLayer.ActualHeight;
                // 始终保留至少 80px 宽 / 40px 高可抓区域，图片不会被完全拖出画布
                nx = Math.Clamp(nx, -element.ActualWidth + 80, Math.Max(80, layerW - 80));
                ny = Math.Clamp(ny, 0, Math.Max(40, layerH - 40));
                WpfCanvas.SetLeft(element, nx);
                WpfCanvas.SetTop(element, ny);
                e.Handled = true;
            };
            element.MouseLeftButtonUp += (_, e) =>
            {
                if (!dragging) return;
                dragging = false;
                if (element.IsMouseCaptured) element.ReleaseMouseCapture();
                e.Handled = true;
            };
        }

        /// <summary>撤销栈顶有图片则移除（返回 true 表示本次撤销由图片消费）。</summary>
        private bool UndoInsertedImage()
        {
            if (!_insertedImages.TryPop(out var img))
                return false;
            _boardImageLayer?.Children.Remove(img);
            if (ReferenceEquals(_selectedBoardImage, img))
                SelectBoardImage(null);
            _redoImages.Push(img);
            return true;
        }

        private bool RedoInsertedImage()
        {
            if (!_redoImages.TryPop(out var img))
                return false;
            EnsureBoardImageLayer().Children.Add(img);
            _insertedImages.Push(img);
            if (img is Border b)
                SelectBoardImage(b);
            return true;
        }

        /// <summary>清屏/翻页/退出黑板时清空插入图片（图片不随 .uink 持久化，只属于当前页）。
        /// 图片已移出 inkCanvas.Children，InkCanvas.Strokes.Clear() 不会带走它们，需显式清理。</summary>
        internal void ClearInsertedImages()
        {
            _selectedBoardImage = null;
            _boardImageLayer?.Children.Clear();
            _insertedImages.Clear();
            _redoImages.Clear();
        }

        /// <summary>窗口阴影只挂在不含墨迹的背景层上。不能挂 BoardView 根：DropShadowEffect 会把
        /// InkCanvas 的实时墨迹（独立 stylus 渲染表面）一起离屏合成，窗口化书写时湿墨不刷新、
        /// 抬笔笔画进入静态层后才显示。</summary>
        private void SetBoardWindowShadow(bool on)
        {
            if (GridBackgroundCover != null)
                GridBackgroundCover.Effect = null;
            if (BoardWindowShadowLayer != null)
                BoardWindowShadowLayer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        // ────────── 窗口化：希沃式精简底栏 + 底部拖动条 ──────────

        private Point _windowDragStart;
        private Thickness _windowDragMargin;
        private bool _windowDragging;
        // 拖动只走 RenderTransform：改 Margin 每帧都会触发布局，整块画板（含 InkCanvas）重排一遍
        private TranslateTransform? _windowDragTransform;

        private Point _resizeStart;
        private double _resizeW, _resizeH, _resizeLeft, _resizeTop;
        private bool _resizing;
        private string _resizeCorner = "br";

        /// <summary>窗口化时给底部拖动条让出 22px，并显示拖动条/左下右下调角手柄。
        /// 按钮文字始终保留（纯图标版本已按用户反馈回退），不再折叠标签。</summary>
        private void ApplyWindowedBarStyle(bool windowed)
        {
            foreach (var vb in new[] { ViewboxBlackboardLeftSide, ViewboxBlackboardCenterSide, ViewboxBlackboardRightSide })
            {
                if (vb == null) continue;
                vb.Margin = windowed
                    ? new Thickness(vb.Margin.Left, 0, vb.Margin.Right, 22)
                    : new Thickness(vb.Margin.Left, 0, vb.Margin.Right, 0);
            }
            if (BoardWindowDragBar != null)
                BoardWindowDragBar.Visibility = windowed ? Visibility.Visible : Visibility.Collapsed;
            if (BoardResizeGripLeftBottom != null)
                BoardResizeGripLeftBottom.Visibility = windowed ? Visibility.Visible : Visibility.Collapsed;
            if (BoardResizeGripRightBottom != null)
                BoardResizeGripRightBottom.Visibility = windowed ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BoardWindowDragBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_boardWindowed) return;
            if (Parent is not FrameworkElement host)
                return;
            _windowDragging = true;
            // 用相对父容器的 DIP 坐标：PointToScreen 给的是物理像素，系统缩放 ≠100% 时
            // 位移差会被 DPI 放大，表现为拖一点窗口/调角就跳一大段。
            _windowDragStart = e.GetPosition(host);
            // 以当前实际位置改为左/上对齐，后续拖动只动 RenderTransform
            var origin = TransformToAncestor(host).Transform(new Point(0, 0));
            double left = origin.X, top = origin.Y;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
            _windowDragMargin = new Thickness(left, top, 0, 0);
            Margin = _windowDragMargin;
            _windowDragTransform = new TranslateTransform();
            RenderTransform = _windowDragTransform;
            SetBoardWindowShadow(false);   // 拖动期摘背景层投影，减少每帧离屏合成
            CacheMode = new BitmapCache();   // 整窗先栅格化一次，平移只搬位图，不再逐帧重绘墨迹
            BoardWindowDragBar.CaptureMouse();
            e.Handled = true;
        }

        private void BoardWindowDragBar_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_windowDragging || _windowDragTransform == null) return;
            if (e.LeftButton == MouseButtonState.Released)   // Up 事件丢失时兜底收尾
            {
                EndWindowDrag();
                return;
            }
            if (Parent is not FrameworkElement dragHost) return;
            var now = e.GetPosition(dragHost);
            double dx = now.X - _windowDragStart.X;
            double dy = now.Y - _windowDragStart.Y;
            double hostH = dragHost.ActualHeight;
            double left = Math.Max(-ActualWidth + 80, _windowDragMargin.Left + dx);
            double top = Math.Max(0, Math.Min(_windowDragMargin.Top + dy, hostH - 80));
            // 只写变换，不碰 Margin/尺寸 → 不触发布局，拖动零重排
            _windowDragTransform.X = left - _windowDragMargin.Left;
            _windowDragTransform.Y = top - _windowDragMargin.Top;
            e.Handled = true;
        }

        private void BoardWindowDragBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_windowDragging) return;
            EndWindowDrag();
            e.Handled = true;
        }

        /// <summary>结束拖动：把变换落回 Margin（一次布局），恢复投影。</summary>
        private void EndWindowDrag()
        {
            _windowDragging = false;
            if (_windowDragTransform != null)
            {
                Margin = new Thickness(_windowDragMargin.Left + _windowDragTransform.X,
                                       _windowDragMargin.Top + _windowDragTransform.Y, 0, 0);
                _windowDragTransform = null;
                RenderTransform = null;
                CacheMode = null;
            }
            SetBoardWindowShadow(_boardWindowed);
            BoardWindowDragBar.ReleaseMouseCapture();
        }

        // ────────── 窗口化：左下/右下调角改大小 ──────────

        private void BoardResizeGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_boardWindowed || Parent is not FrameworkElement host || sender is not FrameworkElement grip)
                return;
            _resizing = true;
            _resizeCorner = ReferenceEquals(sender, BoardResizeGripLeftBottom) ? "bl" : "br";
            _resizeStart = e.GetPosition(host);   // 相对父容器的 DIP 坐标，避免高 DPI 下缩放幅度过大
            _resizeW = ActualWidth;
            _resizeH = ActualHeight;
            var origin = TransformToAncestor(host).Transform(new Point(0, 0));
            _resizeLeft = origin.X;
            _resizeTop = origin.Y;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
            Margin = new Thickness(_resizeLeft, _resizeTop, 0, 0);
            SetBoardWindowShadow(false);   // 调大小期摘背景投影，尺寸每变一次都要重绘
            grip.CaptureMouse();
            e.Handled = true;
        }

        private void BoardResizeGrip_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_resizing || Parent is not FrameworkElement host)
                return;
            if (e.LeftButton == MouseButtonState.Released)   // Up 事件丢失时兜底收尾
            {
                EndResize();
                return;
            }
            var now = e.GetPosition(host);
            double dx = now.X - _resizeStart.X;
            double dy = now.Y - _resizeStart.Y;

            double maxW = Math.Max(480, host.ActualWidth - 8);
            double maxH = Math.Max(320, host.ActualHeight - 8);
            double minW = Math.Min(480, maxW);
            double minH = Math.Min(320, maxH);

            if (_resizeCorner == "bl")
            {
                double w = Math.Clamp(_resizeW - dx, minW, Math.Min(maxW, _resizeW + _resizeLeft));
                Width = w;
                Height = Math.Clamp(_resizeH + dy, minH, Math.Min(maxH, maxH - _resizeTop));
                // 左下角：右边界固定，左边跟着移动；再兜一次左边界不小于 0
                double left = Math.Max(0, _resizeLeft + (_resizeW - w));
                Margin = new Thickness(left, _resizeTop, 0, 0);
            }
            else
            {
                Width = Math.Clamp(_resizeW + dx, minW, Math.Max(minW, maxW - _resizeLeft));
                Height = Math.Clamp(_resizeH + dy, minH, Math.Max(minH, maxH - _resizeTop));
            }
            e.Handled = true;
        }

        private void BoardResizeGrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_resizing) return;
            EndResize();
            e.Handled = true;
        }

        private void EndResize()
        {
            _resizing = false;
            BoardResizeGripLeftBottom?.ReleaseMouseCapture();
            BoardResizeGripRightBottom?.ReleaseMouseCapture();
            SetBoardWindowShadow(_boardWindowed);
        }
    }
}
