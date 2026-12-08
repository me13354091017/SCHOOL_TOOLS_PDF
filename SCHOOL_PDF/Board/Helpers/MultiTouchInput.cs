#nullable disable warnings

using System;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace SchoolPdf.Board.Helpers
{
    public class VisualCanvas : FrameworkElement
    {
        protected override Visual GetVisualChild(int index)
        {
            return Visual;
        }

        protected override int VisualChildrenCount => 1;

        public VisualCanvas(DrawingVisual visual)
        {
            Visual = visual;
            AddVisualChild(visual);
        }

        public DrawingVisual Visual { get; }
    }

    /// <summary>
    ///     用于显示笔迹的类
    /// </summary>
    public class StrokeVisual : DrawingVisual
    {
        /// <summary>
        ///     创建显示笔迹的类
        /// </summary>
        public StrokeVisual() : this(new DrawingAttributes()
        {
            Color = Colors.Red,
            //FitToCurve = true,
            Width = 3,
            Height = 3
        })
        {
        }

        /// <summary>
        ///     创建显示笔迹的类
        /// </summary>
        /// <param name="drawingAttributes"></param>
        public StrokeVisual(DrawingAttributes drawingAttributes)
        {
            _drawingAttributes = drawingAttributes;
        }

        /// <summary>
        ///     设置或获取显示的笔迹
        /// </summary>
        public Stroke Stroke { set; get; }

        /// <summary>
        ///     在笔迹中添加点
        /// </summary>
        /// <param name="point"></param>
        public void Add(StylusPoint point)
        {
            if (Stroke == null)
            {
                var collection = new StylusPointCollection { point };
                Stroke = new Stroke(collection) { DrawingAttributes = _drawingAttributes };
            }
            else
            {
                Stroke.StylusPoints.Add(point);
            }
        }

        /// <summary>
        ///     重新画出笔迹（按渲染帧合并：一次输入事件只排队一次重绘，同一帧内的多个点合并绘制）。
        /// </summary>
        public void Redraw()
        {
            if (_redrawQueued)
                return;
            _redrawQueued = true;
            var dispatcher = Dispatcher;
            if (dispatcher is { HasShutdownStarted: false })
            {
                dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Render,
                    new Action(() =>
                    {
                        _redrawQueued = false;
                        RedrawCore();
                    }));
            }
            else
            {
                _redrawQueued = false;
                RedrawCore();
            }
        }

        private bool _redrawQueued;
        private int _drawnPoints;   // 增量绘制游标：Visual 里已经画到的点数

        /// <summary>硬笔（无压感、不透明、圆头）可以只补画新增的线段：原本每来一个点就把整条笔迹从头重画，
        /// 一笔写到几百点时每帧都是 O(n)，书写越久越卡；增量后每帧恒为 O(新增点数)。
        /// 压感笔的宽度随点变化、半透明荧光笔叠加会变深，这两类仍整条重画（但已按帧合并）。</summary>
        private bool CanDrawIncrementally()
        {
            var da = _drawingAttributes;
            return da.IgnorePressure
                   && !da.IsHighlighter
                   && da.Color.A == 0xFF
                   && da.StylusTip == StylusTip.Ellipse;
        }

        private void RedrawCore()
        {
            try
            {
                var stroke = Stroke;
                var pts = stroke?.StylusPoints;
                if (pts == null || pts.Count == 0)
                    return;

                if (_drawnPoints >= 1 && pts.Count > _drawnPoints && CanDrawIncrementally())
                {
                    var da = _drawingAttributes;
                    var pen = new System.Windows.Media.Pen(new SolidColorBrush(da.Color), Math.Max(0.5, da.Width))
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    pen.Freeze();
                    using (var dc = RenderOpen())
                    {
                        for (int i = _drawnPoints; i < pts.Count; i++)
                        {
                            var a = pts[i - 1];
                            var b = pts[i];
                            dc.DrawLine(pen, new Point(a.X, a.Y), new Point(b.X, b.Y));
                        }
                    }
                    _drawnPoints = pts.Count;
                    return;
                }

                using (var dc2 = RenderOpen())
                {
                    stroke.Draw(dc2);
                }
                _drawnPoints = pts.Count;
            }
            catch { }
        }

        private readonly DrawingAttributes _drawingAttributes;

        public static implicit operator Stroke(StrokeVisual v)
        {
            throw new NotImplementedException();
        }
    }
}
