using System;
using System.Windows.Controls;
using System.Windows.Ink;
using SchoolPdf.Services;
using System.Windows.Input;

namespace SchoolPdf.Board
{
    /// <summary>
    /// 画板侧笔速橡皮（与 PDF 侧共用同一开关 InkTool.IsSpeedEraser）：擦头直径随移动速度变粗变细，
    /// 擦除动作由 <see cref="SpeedEraserEngine"/> 接管（不用 WPF 自带点擦，见引擎注释），画板没有整层缩放，速度直接用 DIP。
    /// </summary>
    public partial class BoardView
    {
        private SpeedEraserEngine? _boardSpeedEraser;

        /// <summary>笔速橡皮开关（由 MainWindow 注入，镜像 PDF 橡皮菜单里的开关）。</summary>
        public bool SpeedEraserEnabled { get; set; }

        private void HookBoardSpeedEraser()
        {
            _boardSpeedEraser ??= new SpeedEraserEngine(
                inkCanvas,
                () => SpeedEraserEnabled
                      && forcePointEraser
                      && forceEraser
                      && inkCanvas.EditingMode == InkCanvasEditingMode.EraseByPoint,
                () => Math.Max(1.0, EraserDiameter),
                () => 1.0,
                FlushBoardSpeedEraserBatch,
                ApplySpeedEraserDiameter,
                enableTouch: true,
                isPalmTouch: IsPalmTouchForSpeedEraser,
                touchBlocked: () => _eraseGestureBatchGuard);
        }

        /// <summary>触摸落点是否应让给手掌面积擦（与 Main_Grid_TouchDown 同一判据：
        /// 手掌开关 + 特殊屏许可 + 接触宽度超阈值）。仅用于笔速引擎决定不接管，不改画板状态。</summary>
        private bool IsPalmTouchForSpeedEraser(TouchEventArgs e)
            => Vm?.Settings.IsPalmEraseEnabled == true
               && PalmEraseMetrics.IsTouchEraseAllowed()
               && PalmEraseMetrics.GetTouchBoundWidth(e) > BoundsWidth;

        /// <summary>开关/工具变化时清状态：下一笔从当前基准直径重新起算。</summary>
        public void ResetBoardSpeedEraser()
        {
            _boardSpeedEraser?.Reset();
            ClearSpeedEraserDiameter();
        }

        /// <summary>抬手落账：与 inkCanvas_MouseUp 同一段提交逻辑（面积擦累加器），重复调用无副作用。</summary>
        private void FlushBoardSpeedEraserBatch()
        {
            if (ReplacedStroke == null && AddedStroke == null)
                return;
            var replaced = ReplacedStroke ?? new StrokeCollection();
            var added = AddedStroke ?? new StrokeCollection();
            timeMachine.CommitStrokeEraseHistory(replaced, added);
            ReplacedStroke = null!;
            AddedStroke = null!;
        }
    }
}
