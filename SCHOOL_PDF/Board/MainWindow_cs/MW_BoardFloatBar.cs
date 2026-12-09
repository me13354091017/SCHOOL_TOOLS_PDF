using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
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

            double maxW = Math.Max(50, inkCanvas.ActualWidth * 0.7);
            double maxH = Math.Max(50, inkCanvas.ActualHeight * 0.7);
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
            var holder = new Border { Child = image, Background = Brushes.Transparent };
            InkCanvas.SetLeft(holder, (inkCanvas.ActualWidth - w) / 2);
            InkCanvas.SetTop(holder, (inkCanvas.ActualHeight - h) / 2);
            MakeBoardImageDraggable(holder);
            inkCanvas.Children.Add(holder);
            _insertedImages.Push(holder);
            _redoImages.Clear();
            InkChanged?.Invoke();
            return true;
        }

        /// <summary>插入的图片可拖动（任意工具下按住图片即可移动；点一下不出墨）。</summary>
        private static void MakeBoardImageDraggable(FrameworkElement element)
        {
            Point start = default, origin = default;
            bool dragging = false;
            element.MouseLeftButtonDown += (_, e) =>
            {
                dragging = true;
                start = e.GetPosition(element.Parent as IInputElement ?? element);
                origin = new Point(InkCanvas.GetLeft(element), InkCanvas.GetTop(element));
                element.CaptureMouse();
                e.Handled = true;
            };
            element.MouseMove += (_, e) =>
            {
                if (!dragging) return;
                var p = e.GetPosition(element.Parent as IInputElement ?? element);
                InkCanvas.SetLeft(element, origin.X + (p.X - start.X));
                InkCanvas.SetTop(element, origin.Y + (p.Y - start.Y));
                e.Handled = true;
            };
            element.MouseLeftButtonUp += (_, e) =>
            {
                dragging = false;
                element.ReleaseMouseCapture();
                e.Handled = true;
            };
        }

        /// <summary>撤销栈顶有图片则移除（返回 true 表示本次撤销由图片消费）。</summary>
        private bool UndoInsertedImage()
        {
            if (!_insertedImages.TryPop(out var img))
                return false;
            inkCanvas.Children.Remove(img);
            _redoImages.Push(img);
            return true;
        }

        private bool RedoInsertedImage()
        {
            if (!_redoImages.TryPop(out var img))
                return false;
            inkCanvas.Children.Add(img);
            _insertedImages.Push(img);
            return true;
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

        /// <summary>窗口化时：底栏只留图标（希沃同款），并给底部拖动条让出 22px。</summary>
        private void ApplyWindowedBarStyle(bool windowed)
        {
            foreach (var tb in EnumerateBarLabels(BlackboardLeftSide))
                tb.Visibility = windowed ? Visibility.Collapsed : Visibility.Visible;
            foreach (var tb in EnumerateBarLabels(BlackboardRightSide))
                tb.Visibility = windowed ? Visibility.Collapsed : Visibility.Visible;
            foreach (var vb in new[] { ViewboxBlackboardLeftSide, ViewboxBlackboardCenterSide, ViewboxBlackboardRightSide })
                vb.Margin = windowed ? new Thickness(vb.Margin.Left, 0, vb.Margin.Right, 22) : new Thickness(vb.Margin.Left, 0, vb.Margin.Right, 0);
            if (BoardWindowDragBar != null)
                BoardWindowDragBar.Visibility = windowed ? Visibility.Visible : Visibility.Collapsed;
            if (BoardResizeGripLeftBottom != null)
                BoardResizeGripLeftBottom.Visibility = windowed ? Visibility.Visible : Visibility.Collapsed;
            if (BoardResizeGripRightBottom != null)
                BoardResizeGripRightBottom.Visibility = windowed ? Visibility.Visible : Visibility.Collapsed;
        }

        private static IEnumerable<TextBlock> EnumerateBarLabels(DependencyObject root)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is TextBlock tb && tb.FontSize <= 13)
                    yield return tb;
                else
                    foreach (var inner in EnumerateBarLabels(child))
                        yield return inner;
            }
        }

        private void BoardWindowDragBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_boardWindowed) return;
            _windowDragging = true;
            _windowDragStart = BoardWindowDragBar.PointToScreen(e.GetPosition(BoardWindowDragBar));
            // 以当前实际位置改为左/上对齐，后续拖动只动 RenderTransform
            double left = 0, top = 0;
            if (Parent is FrameworkElement host)
            {
                var origin = TransformToAncestor(host).Transform(new Point(0, 0));
                left = origin.X;
                top = origin.Y;
            }
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
            _windowDragMargin = new Thickness(left, top, 0, 0);
            Margin = _windowDragMargin;
            _windowDragTransform = new TranslateTransform();
            RenderTransform = _windowDragTransform;
            Effect = null;   // 拖动期摘投影：否则每帧都要离屏合成一遍整窗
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
            var now = BoardWindowDragBar.PointToScreen(e.GetPosition(BoardWindowDragBar));
            double dx = now.X - _windowDragStart.X;
            double dy = now.Y - _windowDragStart.Y;
            double hostH = (Parent as FrameworkElement)?.ActualHeight ?? double.MaxValue;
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
            if (_windowShadow != null && _boardWindowed)
                Effect = _windowShadow;
            BoardWindowDragBar.ReleaseMouseCapture();
        }

        // ────────── 窗口化：左下/右下调角改大小 ──────────

        private void BoardResizeGrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_boardWindowed || Parent is not FrameworkElement host || sender is not FrameworkElement grip)
                return;
            _resizing = true;
            _resizeCorner = ReferenceEquals(sender, BoardResizeGripLeftBottom) ? "bl" : "br";
            _resizeStart = grip.PointToScreen(e.GetPosition(grip));
            _resizeW = ActualWidth;
            _resizeH = ActualHeight;
            var origin = TransformToAncestor(host).Transform(new Point(0, 0));
            _resizeLeft = origin.X;
            _resizeTop = origin.Y;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
            Margin = new Thickness(_resizeLeft, _resizeTop, 0, 0);
            Effect = null;   // 调大小期摘投影，尺寸每变一次都要重绘，投影会放大合成成本
            grip.CaptureMouse();
            e.Handled = true;
        }

        private void BoardResizeGrip_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_resizing || Parent is not FrameworkElement host || sender is not FrameworkElement grip)
                return;
            if (e.LeftButton == MouseButtonState.Released)   // Up 事件丢失时兜底收尾
            {
                EndResize();
                return;
            }
            var now = grip.PointToScreen(e.GetPosition(grip));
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
            if (_windowShadow != null && _boardWindowed)
                Effect = _windowShadow;
        }
    }
}
