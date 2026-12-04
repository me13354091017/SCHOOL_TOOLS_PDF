# SCHOOL_TOOLS_PDF 1.1.0

## 新增功能与优化

- 【OCR】新增扫描件 OCR，支持中文、英文及中英混合识别；识别结果按行列出，可直接在表格中校对。
- 【OCR】可将校对后的文字写成不可见文字层，保存为可搜索 PDF。
- 【转换与导出】新增 Word、Excel、PowerPoint、HTML、Markdown、纯文本、JSON、EPUB 八种文档导出格式。
- 【转换与导出】新增页面图片导出，按页输出 PNG。
- 【表格】新增当前页表格识别，识别结果可在表格中修改后导出 XLSX 或 CSV。
- 【Office】新增 Word (.docx) 与 Excel (.xlsx) 反向转 PDF；旧版 .doc/.xls 在安装 Microsoft Office 的电脑上也可转换。
- 【转换与导出】新增「转换与导出」窗口，从文件菜单进入，集中处理 OCR、文档导出、表格检查和 Office 转 PDF。
- 【资源】内置中文字体与中英文 OCR 模型，离线也能识别和生成中文可搜索 PDF。
- 【应用更新】测试通道改为读取独立测试仓库 `SCHOOL_TOOLS_PDF_TEST`，测试版与正式版分开发布。

## Bug 修复

- 【可搜索 PDF】修复带标签 PDF 写入 OCR 文字层时报错、导出 Word 失败的问题。
- 【转换与导出】补齐“页面图片”导出选项，格式下拉不再缺项。
