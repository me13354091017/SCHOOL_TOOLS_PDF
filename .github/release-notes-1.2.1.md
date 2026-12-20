# SCHOOL_TOOLS_PDF 1.2.1 正式版

## 新增功能与优化

【UInk】完善 UInk 1.1 核心级读取：支持严格的 Header 校验（7 项数组、type=0、合法 UUID、版本 10–19），缺失 Header Extension 或 Device/Workspace 注册表时自动建立隐式单例，Canvas 可省略 GUID；按 `(workspaceGuid, deviceGuid, pageGuid, layerIndex)` 唯一键用后写版本替换旧 Canvas，按实际对象流计算页序、保留空白页并重排重复或空洞的 pageIndex。

【UInk】完整支持七种基础图形：直线、折线、矩形、正方形、椭圆、圆与多边形，还原几何、旋转、描边与单色填充，采样曲线按采样点连线；笔迹按每个点的 width 还原粗细，修正单点笔迹直径偏大问题。

【UInk】完善回退显示与另存保护：跳过未知块与未知键，尾部截断或中间损坏时保留此前完整内容；未知 inkType 按普通笔绘制，Erase Ink 跳过，Clear 只保留最后一次清空之后的内容；打开外部回退文件不自动写回，保存时默认另存为并提示，覆盖原文件前明确确认。

【UInk】完善核心级写入：PDF 与白板的完整保存统一改为先写同目录临时文件、完整回读校验后再原子替换；同一逻辑文件完整保存时保留 Header、Device、Workspace 与页面 GUID，另存为新逻辑文件时生成新的 Header GUID。

【UInk】修正 MessagePack 长数组编码：支持 array32 / map32 / str32，65535 与 65536 点边界的长笔迹及后续 Canvas、第二笔可完整回读。

【UInk】侧车 `.uink` 改为标准块结构：停止写出未注册的顶层 Type ID 1001/1002，私有数据迁入标准 Header Extension 与 Canvas 的 `extra`，同一侧车反复保存保留 GUID；页内笔迹与图形复用核心级编码写出标准 Ink / Shape 块，PDF 页与画板槽位的 UInk 图形随侧车一起保存和恢复，继续兼容读取旧版侧车文件。应用内 UInk 能力声明同步调整为只声明核心级读取与核心级写入。

【UInk】统一 UInk 导入流程：导入前按核心级规则预检，导入到 PDF 时与打开 UInk 一样按来源页尺寸缩放，导入完成后刷新缩略图并同步侧车。

## Bug 修复

【UInk】修复部分 UInk 1.1 文件因 Header Extension 缺少 devices/workspaces 而在预检阶段被拒绝的问题。

【UInk】修复多图层页面与重复 pageIndex 场景下笔迹未保留、页序错误的问题；修复空白页被省略的问题。

【UInk】修复基础 Shape 只计数不绘制、单点 width=16 的笔迹实测直径变为 28 的问题。

【UInk】修复未知块、未知键、未知 inkType、Clear 与 Erase 记录导致打开失败的问题，以及截断或损坏文件被误判、回退结果被自动写回的风险。

【UInk】修复超过 65535 点的笔迹被编码成长度为 0 的 points、其余点成为游离顶层对象的问题；修复侧车写入未注册顶层类型的问题。

【UInk】修复导入或自动保存后重新打开 PDF / 画板时 UInk 图形丢失的问题；修复导入 UInk 后旧侧车残留、清空页未写回的问题；修复清空当前页与烘焙保存后界面仍残留 UInk 图形的问题。