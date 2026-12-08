using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Ink;

namespace SchoolPdf.Board
{
    /// <summary>画板侧笔速橡皮（与 PDF 侧共用同一开关 InkTool.IsSpeedEraser）：擦头直径随移动速度变粗变细。
    /// 公式与 PDF 侧一致（照 Inkeys 笔速粗细），这里没有整层缩放，速度直接用画板 DIP。</summary>
    public partial class BoardView
    {
        private readonly Dictionary<int, (Point Last, double Speed)> _boardSpeedState = new();
        private double _boardSpeedSize;
        private long _boardSpeedTickMs;

        /// <summary>笔速橡皮开关（由 MainWindow 注入，镜像 PDF 橡皮菜单里的开关）。</summary>
        public bool SpeedEraserEnabled { get; set; }

        private void HookBoardSpeedEraser()
        {
            inkCanvas.PreviewStylusMove += (_, e) => UpdateBoardSpeedEraser(e.GetPosition(inkCanvas));
            inkCanvas.PreviewMouseMove += (_, e) =>
            {
                if (e.StylusDevice == null)
                    UpdateBoardSpeedEraser(e.GetPosition(inkCanvas));
            };
        }

        /// <summary>开关/工具变化时清状态：下一笔从当前基准直径重新起算。</summary>
        public void ResetBoardSpeedEraser()
        {
            _boardSpeedState.Clear();
            _boardSpeedTickMs = 0;
        }

        private void UpdateBoardSpeedEraser(Point pos)
        {
            if (!SpeedEraserEnabled || !forcePointEraser || inkCanvas.EditingMode != InkCanvasEditingMode.EraseByPoint)
                return;

            int id = 0;   // 画板一次只有一路指针（多指书写另有叠加层，不在此路径）
            double speed = 0;
            if (_boardSpeedState.TryGetValue(id, out var state))
            {
                double dx = pos.X - state.Last.X;
                double dy = pos.Y - state.Last.Y;
                speed = (state.Speed + Math.Sqrt(dx * dx + dy * dy)) / 2;
            }
            _boardSpeedState[id] = (pos, speed);

            double target = speed <= 30 ? Math.Max(25.0, speed * 2.33 + 2.33) : Math.Min(200.0, speed + 30.0);
            double current = _boardSpeedSize <= 0 ? EraserDiameter : _boardSpeedSize;
            if (current < target)
                current += Math.Max(0.1, (target - current) / 50);
            else if (current > target)
                current += Math.Min(-0.1, (target - current) / 50);
            _boardSpeedSize = current;

            inkCanvas.EraserShape = new EllipseStylusShape(current, current);
            long now = Environment.TickCount64;
            if (now - _boardSpeedTickMs >= 120)
            {
                _boardSpeedTickMs = now;
                inkCanvas.InvalidateVisual();
            }
        }
    }
}
