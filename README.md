# Ditto Flow 3.0

Ditto Flow 是一个完全离线、单进程的 Windows 剪贴板工具。3.0 版重构了 Claude Editorial 极简主题、全套 24×24 纯矢量 SVG 图标、120Hz 物理果冻动效引擎与空闲内存回收机制，直接监听 Windows 剪贴板并使用本地 SQLite + FTS5 数据库，不依赖 `Ditto.exe`。

## 核心特性

- **Claude Editorial 极简双主题**：日间 Warm Alabaster（`#FAF9F5`）与夜间 Warm Obsidian（`#1A1917`），支持按时间段（19:00–07:00）与系统深色模式自动切换；内置陶土红（`terracotta`，默认）、钴蓝、鼠尾草绿、梅子紫、琥珀橙 5 套强调色。
- **120Hz 物理果冻动效（`MotionEngine`）**：基于 `CompositionTarget.Rendering` 与 `Stopwatch` 增量步进的耦合挤压拉伸弹出动画、双边缘滞后拉伸液态果冻分类/选项卡胶囊、全按钮/开关果冻回弹以及帧率无关惯性滚动。
- **零闪烁与开窗即最新**：`Show()` 前完成数据与置顶/选中状态预备并按 `Render` 帧起播入场，每次唤起自动回到顶部并选中最新一条记录。
- **快捷粘贴与 9 条分页编号**：支持 `Ctrl + 1~9` 快捷粘贴当前编号条目，每滑过 9 条自动从 `1` 重新分段编号，支持搜索结果与末尾页精准匹配。
- **规范化去重置顶**：跨应用复制相同纯文本（忽略浏览器/IM 附带 HTML 包装差异）、图片（规范化 `Bgra32` 像素哈希）或文件列表时自动合并冗余重复并置顶；在面板内复制或导出已有记录也会同步置顶。
- **全格式采集与生产力工具**：
  - 保存 Unicode 文本、HTML、RTF、图片（160px 高质量圆角缩略图）与文件列表，支持原格式/纯文本/文件形式粘贴与 OLE 拖拽。
  - 中文拼音首字母/全拼检索、FTS5 全文检索、类型/常用/收藏/片段筛选与 `>` 命令面板。
  - 快速预览（Space）内置智能分词（支持点击与左键拖选词块）、JSON 格式化、格式转换工具箱、二维码生成与识别、Windows 离线图片 OCR。
  - 连粘流水线 HUD（`Ctrl + Q`）、可变量展开片段模板、按目标应用自动应用的粘贴规则、隐私进程排除与敏感字段自动脱敏。
- **原生高 DPI 与艺术极简图标**：`app.manifest` 声明 `PerMonitorV2` 感知，全套 24×24 固定视口矢量描边 SVG 图标与双层错落艺术风格托盘/应用图标。
- **低常驻内存占用**：隐藏闲置或后台启动后自动释放预览图、离线缩略图、SQLite 页缓存/连接池并压缩托管堆与工作集；再次唤起时先完成预备再完整播放 120Hz 果冻动画。

## 数据与隐私

历史数据库默认优先保存在 `D:\DittoFlowData\history.db`（不存在 `D:` 时保存在 `%APPDATA%\DittoFlow\history.db`），设置保存在注册表 `HKCU\Software\DittoFlow`。软件完全离线运行，不联网、不上传任何剪贴板内容。升级时旧的 `%APPDATA%\Ditto\Ditto.db` 仅作为只读迁移源，卸载默认保留历史数据。

## 快捷键

- `Ctrl + B` / `Ctrl + Shift + V`（可在设置中切换为 `Alt + Space` 或 ``Ctrl + ` ``）：全局唤出面板。
- `Ctrl + 1~9`：直接粘贴当前 9 条分段编号对应条目。
- `Enter` / `Ctrl + Enter`：按原格式粘贴 / 以纯文本粘贴。
- `Space`：打开快速预览、智能分词与二维码面板。
- `Ctrl + Q`：将选中多条记录加入连粘流水线并弹出悬浮进度条。
- `Ctrl + C` / `Ctrl + Shift + C`：复制到剪贴板 / 以文件形式复制。
- `Ctrl + P` / `Ctrl + T`：切换收藏 / 切换常用置顶。
- `Ctrl + Shift + F` / `Ctrl + Shift + M` / `Ctrl + Shift + U`：清理格式 / 合并空白 / 切换大小写。
- `Ctrl + Space`：暂停或恢复剪贴板监听。
- `Delete` / `Esc`：删除当前记录 / 收起到托盘。

## 构建与安装

要求 Windows 10/11 x64 与 .NET 8 SDK。

```powershell
dotnet restore
dotnet publish .\DittoFlow.csproj -c Release -r win-x64 --no-self-contained -o .\publish\win-x64-v2
# 如需单机独立运行时可改用 --self-contained true
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\install.ps1
```

安装脚本会停止旧进程并清理部署 `%LOCALAPPDATA%\Programs\DittoFlow`，停用旧 Ditto 的启动项和快捷键，保留历史数据库并注册 Ditto Flow 的开始菜单、开机启动和卸载入口：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\DittoFlow\uninstall.ps1"
```

仅当显式传入 `-RemoveState` 时才会删除 `%APPDATA%\DittoFlow` 中的状态文件。

## 验证

```powershell
dotnet run -c Release -- --self-test "$env:TEMP\ditto-flow-self-test.json"
"$env:LOCALAPPDATA\Programs\DittoFlow\DittoFlow.exe" --clipboard-probe "$env:TEMP\ditto-flow-clipboard-probe.json"
```

## 许可证

Ditto Flow 按 GNU GPL-3.0 发布。
