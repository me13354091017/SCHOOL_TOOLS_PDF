## SCHOOL_TOOLS_PDF v0.1.46

这次是「保存说没有墨迹」的真正根因修复。0.1.45 的日志已经抓到关键证据：`画布=2、画布笔画=5、页模型笔画=0、DataContext=null`。

### Bug 修复

- 【批注】页面墨迹层的 `ContentControl` 只设了 `ContentTemplate`，没有绑定 `Content`，模板内 `DataContext` 因此为 `null`；`InkCanvas.Strokes="{Binding Strokes}"` 绑定失败，笔迹全部写进画布自己的临时集合，页模型 `PageModel.Strokes` 始终为 0，保存时自然一页都找不到。现补上 `Content="{Binding}"`，画布与页模型恢复同一份笔画集合。
- 【批注】增加 `ContentPresenter` 祖先兜底：即使画布 `DataContext` 再次丢失，保存盘点也能从外层页面项找回 `PageModel` 并归页。
- 【批注】保留 0.1.45 的视觉树补登记、保存/关闭前强制补收笔与全量保存有墨页，作为第二道保险。

### 说明

- 安装 0.1.46 后新写的笔迹才会进入页模型并落库；升级前只存在于旧画布局部集合里的笔迹无法跨进程恢复。
