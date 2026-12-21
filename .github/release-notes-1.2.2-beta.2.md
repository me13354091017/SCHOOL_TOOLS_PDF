# SCHOOL_TOOLS_PDF 1.2.2-beta.2

## 新增功能与优化

【UInk】升级为 UInk 1.1 完整级 + Inkeys 附加级：完整读取并显示公开样例中的全部完整级能力，包括多设备（Display / Window）与多 Workspace 合成、同页多 Device 独立表面、子 Workspace 窗口叠加、白底/点阵/网格背景与 viewport 变换。

【UInk】完善完整级笔迹与图形外观：支持 Pen / Highlighter / Advanced Highlighter 的逐点颜色与透明度锚点、圆形/矩形笔尖及朝向、端帽、整笔透明度、scrgb HDR 与 srgb 扩展色、私有纹理保留；支持七种基础图形的线帽、连接、虚线及偏移、OpenArrow 箭头、圆角、描边/填充透明度与扩展色。

【UInk】新增完整级标准能力：识别标准 PPT 元数据（hostId、currentPageIndex、binding、Retained、EndScreen，保留未绑定 SlideID 并提示）、对象层与对象预设（cuboid / circle 等，部件完整时按整体显示，损坏时回退独立图形）、renderOnlyWhenLatest 隐藏原稿与逐组撤回快照恢复。

【UInk】新增 Media 与 `.uink.extra` 资源包：支持图片、SVG 静态安全栅格化、PDF 页渲染、音频参数读取；按规范安全读取同名 `.uink.extra`（限制条目数、大小与压缩比，拒绝越界路径），资源缺失时保留占位并提示。

【UInk】完善完整级写入：完整保存时写出扩展 Ink 外观、HDR 颜色、点级锚点、图形完整样式、对象元数据、背景、隐藏原稿、Workspace / Canvas 元数据与 Media 参数，保持完整校验通过且可回读；继续保留同一逻辑文件 GUID 与另存为新逻辑文件换 Header GUID 的规则。

【UInk】应用内 UInk 能力说明与项目介绍同步更新为“UInk 1.1 完整级 + Inkeys 附加级”。

## Bug 修复

【UInk】修复完整级解析中墨迹轨迹未按规范累加相对位移，导致多点笔迹坐标错位、Inkeys 橡皮切分位置不准的问题。

【UInk】修复 Shape 扩展描边色与填充色在读取后被显示色覆盖，导致 srgb 扩展色与写入回读丢失的问题。

【UInk】修复 SVG Media 静态栅格化时绘制栈 Pop 不匹配导致 SVG 资源解析失败的问题，并修正 #RRGGBBAA 透明度解析。

---

- 应用版本：1.2.2
- 测试构建：beta.2
- 安装包：SCHOOL_TOOLS_PDF_x64_setup.exe
