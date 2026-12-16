using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BoardHelpers = SchoolPdf.Board.Helpers;

namespace SchoolPdf.Board
{
    /// <summary>黑板页码预览：点击页码弹出页面缩略图（对齐希沃白板授课 / 本应用 PDF 预览），
    /// 支持点击缩略图跳页、右上角红色 × 删除单页、顶部「删除全部」清空所有页面。</summary>
    public partial class BoardView
    {
        private const double PreviewThumbW = 240;
        private const double PreviewThumbH = 135;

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
            RefreshBoardPagePreview();
            BoardPagePreviewOverlay.Visibility = Visibility.Visible;
        }

        /// <summary>关闭黑板页预览。</summary>
        public void HideBoardPagePreview()
        {
            BoardPagePreviewOverlay.Visibility = Visibility.Collapsed;
        }

        private void BtnBoardPagePreview_Click(object sender, RoutedEventArgs e) => ToggleBoardPagePreview();
        private void BtnBoardPreviewClose_Click(object sender, RoutedEventArgs e) => HideBoardPagePreview();
        private void BoardPagePreviewOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            HideBoardPagePreview();
            e.Handled = true;
        }
        private void BoardPagePreviewPanel_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

        private void RefreshBoardPagePreview()
        {
            BoardPreviewWrapPanel.Children.Clear();
            int total = Math.Max(1, WhiteboardTotalCount);
            BoardPreviewTitle.Text = $"白板页预览（第 {CurrentWhiteboardIndex} / {total} 页）";
            BtnBoardPreviewDeleteAll.IsEnabled = true;

            for (int page = 1; page <= total; page++)
            {
                var card = BuildPreviewCard(page, total);
                BoardPreviewWrapPanel.Children.Add(card);
            }
        }

        private UIElement BuildPreviewCard(int page, int total)
        {
            bool isCurrent = page == CurrentWhiteboardIndex;
            var container = new Grid
            {
                Width = PreviewThumbW + 16,
                Height = PreviewThumbH + 46,
                Margin = new Thickness(8)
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
                Width = PreviewThumbW,
                Height = PreviewThumbH,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                BorderThickness = new Thickness(isCurrent ? 3 : 1),
                BorderBrush = isCurrent
                    ? new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF))
                    : new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)),
                Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x2E, 0x24))
            };
            var thumbnail = RenderPageThumbnail(page);
            if (thumbnail != null)
                thumbBorder.Child = new Image { Source = thumbnail, Stretch = Stretch.UniformToFill };
            stack.Children.Add(thumbBorder);
            stack.Children.Add(new TextBlock
            {
                Text = $"第 {page} 页" + (isCurrent ? "（当前）" : ""),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
                Foreground = isCurrent ? new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : Brushes.White,
                FontSize = 13
            });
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
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 4, 4, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Content = "✕",
                FontSize = 12,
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
                        TimeMachineHistories[i] = TimeMachineHistories[i + 1];
                    TimeMachineHistories[WhiteboardTotalCount] = null;
                }
                else
                {
                    TimeMachineHistories[WhiteboardTotalCount] = null;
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
                    TimeMachineHistories[i] = TimeMachineHistories[i + 1];
            }
            TimeMachineHistories[WhiteboardTotalCount] = null;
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

        /// <summary>把一页笔画渲染成缩略图位图。</summary>
        private ImageSource? RenderPageThumbnail(int page)
        {
            try
            {
                double boardW = inkCanvas.ActualWidth > 1 ? inkCanvas.ActualWidth : 1920;
                double boardH = inkCanvas.ActualHeight > 1 ? inkCanvas.ActualHeight : 1080;
                double scale = Math.Min(PreviewThumbW / boardW, PreviewThumbH / boardH);
                double offsetX = (PreviewThumbW - boardW * scale) / 2;
                double offsetY = (PreviewThumbH - boardH * scale) / 2;

                var root = new Grid
                {
                    Width = PreviewThumbW,
                    Height = PreviewThumbH,
                    Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x2E, 0x24)),
                    ClipToBounds = true
                };
                var canvas = new InkCanvas
                {
                    Width = boardW,
                    Height = boardH,
                    Background = Brushes.Transparent,
                    EditingMode = InkCanvasEditingMode.None,
                    RenderTransform = new TransformGroup
                    {
                        Children =
                        {
                            new ScaleTransform(scale, scale),
                            new TranslateTransform(offsetX, offsetY)
                        }
                    }
                };
                var strokes = BuildPreviewStrokes(page);
                foreach (var stroke in strokes)
                {
                    // 克隆后放入离屏 InkCanvas，避免共享同一 Stroke 实例导致渲染异常
                    canvas.Strokes.Add(new Stroke(stroke.StylusPoints.Clone(), stroke.DrawingAttributes.Clone()));
                }
                root.Children.Add(canvas);
                root.Measure(new Size(PreviewThumbW, PreviewThumbH));
                root.Arrange(new Rect(0, 0, PreviewThumbW, PreviewThumbH));
                root.UpdateLayout();

                var rtb = new RenderTargetBitmap((int)(PreviewThumbW * 2), (int)(PreviewThumbH * 2), 192, 192, PixelFormats.Pbgra32);
                rtb.Render(root);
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
            timeMachine.ClearStrokeHistory();
            UpdateIndexInfoDisplay();
        }
    }
}
