using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BoardHelpers = SchoolPdf.Board.Helpers;

namespace SchoolPdf.Board
{
    /// <summary>黑板页码预览：点击页码从右侧滑出缩略图栏（效果对齐本应用 PDF 界面预览），
    /// 缩略图用当前黑板背景 + 实时笔画绘制，点击跳页、红色 × 删单页、删除全部清空。</summary>
    public partial class BoardView
    {
        private const double PreviewThumbWidth = 140;

        private DispatcherTimer? _previewRefreshTimer;

        /// <summary>打开/关闭黑板页预览。</summary>
        public void ToggleBoardPagePreview()
        {
            if (BoardPagePreviewOverlay.Visibility == Visibility.Visible)
                HideBoardPagePreview();
            else
                ShowBoardPagePreview();
        }

        /// <summary>显示黑板页预览并刷新缩略图。</summary>
        public void ShowBoardPagePreview()
        {
            BoardPagePreviewOverlay.Visibility = Visibility.Visible;
            RefreshBoardPagePreview();
            inkCanvas.Strokes.StrokesChanged -= BoardPreview_StrokesChanged;
            inkCanvas.Strokes.StrokesChanged += BoardPreview_StrokesChanged;
        }

        /// <summary>关闭黑板页预览。</summary>
        public void HideBoardPagePreview()
        {
            inkCanvas.Strokes.StrokesChanged -= BoardPreview_StrokesChanged;
            _previewRefreshTimer?.Stop();
            BoardPagePreviewOverlay.Visibility = Visibility.Collapsed;
        }

        private void BoardPreview_StrokesChanged(object sender, StrokeCollectionChangedEventArgs e)
        {
            if (BoardPagePreviewOverlay.Visibility != Visibility.Visible)
                return;
            _previewRefreshTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _previewRefreshTimer.Stop();
            _previewRefreshTimer.Tick -= BoardPreviewRefreshTick;
            _previewRefreshTimer.Tick += BoardPreviewRefreshTick;
            _previewRefreshTimer.Start();
        }

        private void BoardPreviewRefreshTick(object? sender, EventArgs e)
        {
            _previewRefreshTimer?.Stop();
            if (BoardPagePreviewOverlay.Visibility == Visibility.Visible)
                RefreshBoardPagePreview();
        }

        private void BtnBoardPagePreview_Click(object sender, RoutedEventArgs e) => ToggleBoardPagePreview();
        private void BtnBoardPreviewClose_Click(object sender, RoutedEventArgs e) => HideBoardPagePreview();
        private void BoardPagePreviewOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            HideBoardPagePreview();
            e.Handled = true;
        }
        private void BoardPagePreviewPanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

        private (double W, double H) GetPreviewThumbSize()
        {
            double boardW = inkCanvas.ActualWidth > 1 ? inkCanvas.ActualWidth : 16;
            double boardH = inkCanvas.ActualHeight > 1 ? inkCanvas.ActualHeight : 9;
            double h = Math.Round(PreviewThumbWidth * boardH / Math.Max(1, boardW));
            return (PreviewThumbWidth, Math.Clamp(h, 60, 220));
        }

        /// <summary>缩略图背景取真实黑板底色（暗色 #1F1F1F / 白板 #F2F2F2），不再硬编码深绿。</summary>
        private Brush GetBoardPreviewBackgroundBrush()
        {
            if (GridBackgroundCover?.Background is Brush source)
            {
                Brush copy = source.Clone();
                copy.Opacity = 1;
                copy.Freeze();
                return copy;
            }
            var fallback = new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F));
            fallback.Freeze();
            return fallback;
        }

        private void RefreshBoardPagePreview()
        {
            BoardPreviewWrapPanel.Children.Clear();
            int total = Math.Max(1, WhiteboardTotalCount);
            BoardPreviewTitle.Text = $"白板页预览 {CurrentWhiteboardIndex}/{total}";
            BtnBoardPreviewDeleteAll.IsEnabled = true;
            var size = GetPreviewThumbSize();

            for (int page = 1; page <= total; page++)
                BoardPreviewWrapPanel.Children.Add(BuildPreviewCard(page, total, size.W, size.H));
        }

        private UIElement BuildPreviewCard(int page, int total, double thumbW, double thumbH)
        {
            bool isCurrent = page == CurrentWhiteboardIndex;
            var container = new Grid
            {
                Width = thumbW + 12,
                Height = thumbH + 42,
                Margin = new Thickness(0, 0, 0, 10)
            };

            var previewBtn = new Button
            {
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = isCurrent ? "当前页" : "点击切换到这一页",
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            var stack = new StackPanel();
            var thumbBorder = new Border
            {
                Width = thumbW,
                Height = thumbH,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                BorderThickness = new Thickness(isCurrent ? 2 : 1)
            };
            thumbBorder.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
            if (isCurrent)
                thumbBorder.SetResourceReference(Border.BorderBrushProperty, iNKORE.UI.WPF.Modern.ThemeKeys.AccentFillColorDefaultBrushKey);
            else
                thumbBorder.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");

            var thumbnail = RenderPageThumbnail(page, thumbW, thumbH);
            if (thumbnail != null)
            {
                var image = new Image { Source = thumbnail, Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                thumbBorder.Child = image;
            }
            stack.Children.Add(thumbBorder);
            var label = new TextBlock
            {
                Text = $"第 {page} 页" + (isCurrent ? "（当前）" : ""),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
                FontSize = 11
            };
            label.SetResourceReference(TextBlock.ForegroundProperty,
                isCurrent ? iNKORE.UI.WPF.Modern.ThemeKeys.AccentFillColorDefaultBrushKey : "SecondaryForegroundBrush");
            stack.Children.Add(label);
            previewBtn.Content = stack;
            previewBtn.Click += (_, _) =>
            {
                HideBoardPagePreview();
                if (page != CurrentWhiteboardIndex)
                    SwitchToBoardPage(page);
            };
            container.Children.Add(previewBtn);

            // 右上角红色小 ×：删除这一页
            var deleteBtn = new Button
            {
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 2, 2, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Content = "×",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                Background = new SolidColorBrush(Color.FromRgb(0xD1, 0x34, 0x38)),
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                ToolTip = "删除这一页"
            };
            deleteBtn.Click += (_, e) =>
            {
                e.Handled = true;
                DeleteBoardPageAt(page);
                RefreshBoardPagePreview();
            };
            container.Children.Add(deleteBtn);
            return container;
        }

        private void BtnBoardPreviewDeleteAll_Click(object sender, RoutedEventArgs e)
        {
            DeleteAllBoardPages();
            RefreshBoardPagePreview();
        }

        /// <summary>切换到指定白板页（不改变总页数）。</summary>
        private void SwitchToBoardPage(int page)
        {
            if (page < 1 || page > WhiteboardTotalCount || page == CurrentWhiteboardIndex)
                return;
            SaveStrokes();
            ClearStrokes(true);
            CurrentWhiteboardIndex = page;
            RestoreStrokes();
            UpdateIndexInfoDisplay();
        }

        /// <summary>删除指定页（支持删除当前页、中间页与唯一页）。</summary>
        private void DeleteBoardPageAt(int page)
        {
            if (page < 1 || page > WhiteboardTotalCount)
                return;

            if (WhiteboardTotalCount <= 1)
            {
                ClearStrokes(true);
                BoardPageShapes[1]?.Clear();
                BoardPageShapes[1] = null;
                BoardPageGuids[1] = null;
                TimeMachineHistories[1] = null;
                timeMachine.ClearStrokeHistory();
                CurrentWhiteboardIndex = 1;
                WhiteboardTotalCount = 1;
                BoardSlotDeleted?.Invoke(1);
                UpdateIndexInfoDisplay();
                return;
            }

            if (page == CurrentWhiteboardIndex)
            {
                int removed = page;
                ClearStrokes(true);
                if (CurrentWhiteboardIndex != WhiteboardTotalCount)
                {
                    for (int i = page; i < WhiteboardTotalCount; i++)
                    {
                        TimeMachineHistories[i] = TimeMachineHistories[i + 1];
                        BoardPageShapes[i] = BoardPageShapes[i + 1];
                        BoardPageGuids[i] = BoardPageGuids[i + 1];
                    }
                    TimeMachineHistories[WhiteboardTotalCount] = null;
                    BoardPageShapes[WhiteboardTotalCount] = null;
                    BoardPageGuids[WhiteboardTotalCount] = null;
                }
                else
                {
                    TimeMachineHistories[WhiteboardTotalCount] = null;
                    BoardPageShapes[WhiteboardTotalCount] = null;
                    BoardPageGuids[WhiteboardTotalCount] = null;
                    CurrentWhiteboardIndex--;
                }
                WhiteboardTotalCount--;
                timeMachine.ClearStrokeHistory();
                BoardSlotDeleted?.Invoke(removed);
                RestoreStrokes();
                UpdateIndexInfoDisplay();
                return;
            }

            // 删的是非当前页：先保存当前画布与历史，再整体左移槽位
            SaveStrokes();
            if (page < WhiteboardTotalCount)
            {
                for (int i = page; i < WhiteboardTotalCount; i++)
                {
                    TimeMachineHistories[i] = TimeMachineHistories[i + 1];
                    BoardPageShapes[i] = BoardPageShapes[i + 1];
                    BoardPageGuids[i] = BoardPageGuids[i + 1];
                }
            }
            TimeMachineHistories[WhiteboardTotalCount] = null;
            BoardPageShapes[WhiteboardTotalCount] = null;
            BoardPageGuids[WhiteboardTotalCount] = null;
            int oldCurrent = CurrentWhiteboardIndex;
            WhiteboardTotalCount--;
            if (page < oldCurrent)
                CurrentWhiteboardIndex = oldCurrent - 1;
            // 画布仍是当前页内容；把仍在槽位里的历史重新装回时间机器，保持撤销栈
            var keepHistory = TimeMachineHistories[CurrentWhiteboardIndex];
            if (keepHistory != null)
                timeMachine.ImportTimeMachineHistory(keepHistory);
            BoardSlotDeleted?.Invoke(page);
            UpdateIndexInfoDisplay();
        }

        /// <summary>删除全部白板页：回到 1/1 空白页，清理内存历史与持久化槽位。</summary>
        private void DeleteAllBoardPages()
        {
            ClearStrokes(true);
            foreach (var list in BoardPageShapes) list?.Clear();
            Array.Clear(BoardPageShapes);
            Array.Clear(BoardPageGuids);
            ResetBoardUInkSource();
            Array.Clear(TimeMachineHistories, 0, TimeMachineHistories.Length);
            timeMachine.ClearStrokeHistory();
            CurrentWhiteboardIndex = 1;
            WhiteboardTotalCount = 1;
            BoardSlotsCleared?.Invoke();
            UpdateIndexInfoDisplay();
        }

        /// <summary>取指定页的最终笔画（当前页直接用画布内容；其他页回放历史，不改动真实历史）。</summary>
        private List<Stroke> BuildPreviewStrokes(int page)
        {
            var result = new List<Stroke>();
            if (page == CurrentWhiteboardIndex)
            {
                foreach (var stroke in inkCanvas.Strokes)
                    result.Add(stroke);
                return result;
            }
            var hist = TimeMachineHistories[page];
            if (hist == null)
                return result;
            foreach (var item in hist)
            {
                if (item == null)
                    continue;
                switch (item.CommitType)
                {
                    case BoardHelpers.TimeMachineHistoryType.UserInput:
                        if (item.CurrentStroke == null) break;
                        foreach (var stroke in item.CurrentStroke)
                        {
                            if (!item.StrokeHasBeenCleared) { if (!result.Contains(stroke)) result.Add(stroke); }
                            else result.Remove(stroke);
                        }
                        break;
                    case BoardHelpers.TimeMachineHistoryType.ShapeRecognition:
                        if (item.StrokeHasBeenCleared)
                        {
                            if (item.CurrentStroke != null)
                                foreach (var stroke in item.CurrentStroke)
                                    result.Remove(stroke);
                            if (item.ReplacedStroke != null)
                                foreach (var stroke in item.ReplacedStroke)
                                    if (!result.Contains(stroke)) result.Add(stroke);
                        }
                        else
                        {
                            if (item.CurrentStroke != null)
                                foreach (var stroke in item.CurrentStroke)
                                    if (!result.Contains(stroke)) result.Add(stroke);
                            if (item.ReplacedStroke != null)
                                foreach (var stroke in item.ReplacedStroke)
                                    result.Remove(stroke);
                        }
                        break;
                    case BoardHelpers.TimeMachineHistoryType.Clear:
                        if (!item.StrokeHasBeenCleared)
                        {
                            if (item.CurrentStroke != null)
                                foreach (var stroke in item.CurrentStroke)
                                    if (!result.Contains(stroke)) result.Add(stroke);
                            if (item.ReplacedStroke != null)
                                foreach (var stroke in item.ReplacedStroke)
                                    result.Remove(stroke);
                        }
                        else
                        {
                            if (item.ReplacedStroke != null)
                                foreach (var stroke in item.ReplacedStroke)
                                    if (!result.Contains(stroke)) result.Add(stroke);
                            if (item.CurrentStroke != null)
                                foreach (var stroke in item.CurrentStroke)
                                    result.Remove(stroke);
                        }
                        break;
                    default:
                        break;
                }
            }
            return result;
        }

        /// <summary>把一页笔画用 DrawingVisual 直接绘制成缩略图（不依赖离屏 InkCanvas 的 Loaded/布局，
        /// 墨迹实时可见；背景与黑板当前底色一致）。</summary>
        private ImageSource? RenderPageThumbnail(int page, double thumbW, double thumbH)
        {
            try
            {
                double boardW = inkCanvas.ActualWidth > 1 ? inkCanvas.ActualWidth : 1920;
                double boardH = inkCanvas.ActualHeight > 1 ? inkCanvas.ActualHeight : 1080;
                double scale = Math.Min(thumbW / boardW, thumbH / boardH);
                double offsetX = (thumbW - boardW * scale) / 2;
                double offsetY = (thumbH - boardH * scale) / 2;
                var background = GetBoardPreviewBackgroundBrush();

                var visual = new DrawingVisual();
                RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
                using (var dc = visual.RenderOpen())
                {
                    dc.DrawRectangle(background, null, new Rect(0, 0, thumbW, thumbH));
                    var transform = new TransformGroup();
                    transform.Children.Add(new ScaleTransform(scale, scale));
                    transform.Children.Add(new TranslateTransform(offsetX, offsetY));
                    dc.PushTransform(transform);
                    foreach (var stroke in BuildPreviewStrokes(page))
                        stroke.Draw(dc);
                    if (page >= 1 && page < BoardPageShapes.Length && BoardPageShapes[page] is { } previewShapes)
                    {
                        foreach (var shape in previewShapes)
                            shape.Draw(dc);
                    }
                    dc.Pop();
                }

                int pixelW = Math.Max(1, (int)Math.Round(thumbW * 2));
                int pixelH = Math.Max(1, (int)Math.Round(thumbH * 2));
                var rtb = new RenderTargetBitmap(pixelW, pixelH, 192, 192, PixelFormats.Pbgra32);
                rtb.Render(visual);
                rtb.Freeze();
                return rtb;
            }
            catch (Exception ex)
            {
                App.Log("Board.PreviewThumb", ex);
                return null;
            }
        }

        /// <summary>自动化用：清空当前黑板页。</summary>
        public void ClearCurrentBoardPageForAutomation()
        {
            ClearStrokes(true);
            ClearBoardShapesForPage(CurrentWhiteboardIndex);
            timeMachine.ClearStrokeHistory();
            UpdateIndexInfoDisplay();
        }
    }
}
