# SCHOOL_TOOLS_PDF

SCHOOL_TOOLS_PDF（简称 STP）是一款面向课堂讲授与教学资料批注的 Windows PDF 与白板应用。它把 PDF 阅读、触控书写、课堂白板与打印整合在同一工作流中，讲课时可以直接在 PDF 上圈重点、写推导、画示意图，也可以切到窗口化板中板书写，配合 ClassIsland 插件自动同步课表与上下课状态。

应用基于 WPF、PDFium 与 WinRT 墨迹能力构建，支持手写笔、橡皮、荧光笔、激光笔、固定图形与撤销重做；1.1.0 起内置 OCR 与文档转换导出，1.2.0 起新增窗口化板中板、右侧白板页预览、PDF 全屏优化与 ClassIsland 时间/课表联动；1.2.1 起完善 UInk 1.1 核心级读写、基础图形与原子保存，并支持 Inkeys 附加级读取与兼容导出；1.2.2 测试版起升级为 UInk 1.1 完整级 + Inkeys 附加级。

## 功能

- 打开 PDF、查看页面缩略图、缩放和翻页
- 使用手写笔、橡皮和荧光笔进行页面批注，支持多指书写、手掌抑制与笔迹按页持久化
- 激光笔、固定图形、撤销重做，并将批注保存回原 PDF 或直接打印
- OCR 识别、可搜索 PDF 与 Word / Excel / PPT / HTML / Markdown / EPUB 导出
- 窗口化板中板：悬浮在 PDF 上方拖动、缩放，使用 PDF 浮动批注栏；白板页预览停靠屏幕右侧
- `.uink` 墨迹文件读写（黑板默认支持打开，打开时禁用侧车保存）；支持 UInk 1.1 完整级读写与 Inkeys 附加级（完整外观与 HDR、多设备/多图层合成、PPT 元数据、对象层与预设、背景/视口、Media、Erase Ink 橡皮轨迹、Clear 区间及逐组撤回、圆形/矩形橡皮笔尖，导出时烘焙为兼容文件）、七种基础图形、逐点宽度、回退保护与原子保存；侧车同步保存页面与画板图形，导入与打开统一缩放规则
- ClassIsland 时间与课表联动：独立「联动设置」栏目、总开关、上课自动动作与下课自动保存/自动关闭/退出板中板

## 相关仓库

- 主仓库（正式版）：[me13354091017/SCHOOL_TOOLS_PDF](https://github.com/me13354091017/SCHOOL_TOOLS_PDF)
- 测试仓库（测试版 Pre-release）：[me13354091017/SCHOOL_TOOLS_PDF_TEST](https://github.com/me13354091017/SCHOOL_TOOLS_PDF_TEST)
- ClassIsland 联动插件（仅支持 ClassIsland 2.1.0.1）：[me13354091017/SCHOOL_TOOLS_PDF_ClassIsland](https://github.com/me13354091017/SCHOOL_TOOLS_PDF_ClassIsland)

## 运行

需要 Windows 10 19041 或更高版本，以及 .NET 10 SDK / Desktop Runtime。

```powershell
dotnet run --project SCHOOL_TOOLS_PDF.csproj
```

更多说明、快速开始与发版流程见 [仓库根目录 README](../README.md)。

## 来源与许可

本项目从 [Eason-2012/InkCanvasForPDF](https://github.com/Eason-2012/InkCanvasForPDF) 派生，保留其 GPL-3.0 许可证及原始 `LICENSE` 文件。修改和再分发请遵循 GPL-3.0。
