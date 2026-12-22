using System;
using System.Linq;
using System.Windows;
using iNKORE.UI.WPF.Modern.Controls;
using SchoolPdf.Controls;
using SchoolPdf.Models;
using SchoolPdf.Services.UInk;

namespace SchoolPdf;

public partial class MainWindow
{
    private void UInkShapeLayer_EditPresetRequested(PageModel page, UInkObjectGroup group)
    {
        if (!UInkObjectEditor.CanEditPreset(group))
        {
            ShowFloatingTip("该对象没有可编辑的注册预设参数，可整体拖动或按 Delete 删除。", InfoBarSeverity.Informational);
            return;
        }
        if (UInkPresetEditWindow.Show(this, page, group))
        {
            _viewModel.NotifyPagesInkReplaced();
            int index = page.PageIndex;
            if (index >= 0 && index < _viewModel.Pages.Count)
                _viewModel.RefreshThumbnailInk(index);
        }
    }

    private void UInkShapeLayer_ObjectsChanged(PageModel page)
    {
        _viewModel.NotifyPagesInkReplaced();
        if (page.PageIndex >= 0 && page.PageIndex < _viewModel.Pages.Count)
            _viewModel.RefreshThumbnailInk(page.PageIndex);
    }
}
