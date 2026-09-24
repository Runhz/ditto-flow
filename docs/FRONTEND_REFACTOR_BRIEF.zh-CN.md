# DittoFlow 前端重构交接文档

更新基线：DittoFlow 2.4.2，`main` 分支提交 `3fc67db`。仓库：<https://github.com/hzr666ABC/ditto-flow>。

## 交给接手 agent 的任务

重构 DittoFlow 的 WPF 前端，改善界面代码组织、布局一致性、设置页可维护性、不同 DPI 下的清晰度，以及键盘和辅助功能体验。保留当前浅色玻璃、柔和圆角和克制的蓝紫色视觉方向；可以优化细节，但不要把它改造成另一套产品。完成后提供变更说明、离屏截图和验证结果。

这是现有 Windows 桌面应用的前端工作。不要迁移到 Web、Electron、WinUI 或增加第二个常驻进程。业务服务与本地历史数据库应继续可用。

## 产品与用户偏好

DittoFlow 是完全离线的单进程剪贴板工具。平时隐藏在系统托盘，复制内容时记录历史，快捷键打开一个位于屏幕中下方的浮动面板，再选择条目粘贴。用户重视简洁、书信般的秩序感或 Apple Liquid Glass 风格的通透感，不喜欢圆角外露出方框、孤立的右上角胶囊、拥挤的设置页或位置漂移。

用户会在电脑上全屏观看内容。开发、预览和测试应优先离屏运行，不要突然把窗口置顶或抢走焦点。当前应用不应在重构期间被长时间关闭。

## 当前技术结构

| 路径 | 职责 | 前端重构边界 |
| --- | --- | --- |
| `MainWindow.xaml` | 主面板、搜索、筛选、历史列表、命令面板、设置页及局部样式 | 主要重构对象；可拆成资源字典和 WPF UserControl |
| `MainWindow.xaml.cs` | 界面状态、窗口生命周期、搜索/分页、键盘操作、托盘及设置事件 | 可以提取纯 UI 状态或协调逻辑；保留现有功能接线 |
| `App.xaml` / `App.xaml.cs` | 全局资源、单实例启动、自测和离屏预览入口 | 仅改与主题资源或预览有关的部分 |
| `Models/ClipItem.cs` | 列表行数据及显示字段 | 可增加展示用属性，不应破坏存储语义 |
| `Services/AppSettings.cs` | 注册表中的历史上限、外观、快捷键、隐私排除、开机启动 | 设置 UI 继续调用现有配置接口 |
| `Services/ClipRepository.cs` | SQLite 查询、游标分页、收藏和保留策略 | 非本次主要修改范围 |
| `Services/ClipboardMonitor.cs` / `ClipboardWriter.cs` | 剪贴板捕获与粘贴 | 非本次主要修改范围 |
| `Services/DittoMigrationService.cs` | 从旧 Ditto 数据库迁移 | 不修改迁移与源数据库 |
| `Assets/DittoFlow.ico` | 已发布的应用及托盘图标 | 保留品牌识别，可在界面里复用视觉语言 |

程序入口为 `App.OnStartup()` → `MainWindow.InitializeRuntime()`；窗口打开调用 `ShowPanel()`，每次重新读取第一页。新复制由 Windows `WM_CLIPBOARDUPDATE` 触发，经过 `ClipboardMonitor`、`ClipRepository` 后更新 `Items`。设置值写入当前用户注册表，历史保存在 `%APPDATA%\DittoFlow\history.db`。

## 当前界面与交互

主窗口当前固定为 620 × 480 DIP，无系统标题栏、不在任务栏显示。布局从上到下依次是搜索框、五个筛选标签（全部、文本、图片、文件、收藏）、标题与结果数、可虚拟化的历史列表、暂停记录和设置入口。列表行显示类型图标或图片缩略图、内容摘要、来源应用、相对时间；选中行提供粘贴、纯文本粘贴和更多操作。搜索框输入 `>` 进入命令模式。

设置页是覆盖在主面板上的 420 × 404 DIP 居中浮层，分“常规”和“自定义”两页：

- 常规：开机启动、历史上限（100/500/1000/2000/5000）、本地数据库位置、刷新历史、清空非收藏、退出应用。
- 自定义：主题色（蓝/薄荷/紫/橙）、玻璃强度、列表密度、全局唤出快捷键、隐私应用排除。

当前主题使用 WPF 画刷和 DWM Acrylic；Windows 10 有兼容回退。玻璃强度由 `ApplyAppearanceSettings()` 调整，行高由 `RowHeight` 绑定控制。设置页副标题目前写死为“Ditto Flow 2.4”，可在本次重构中改为读取程序集版本。

## 重构目标

1. 把颜色、间距、圆角、文字层级、焦点/悬停状态整理成可复用的 WPF 资源，减少大文件中重复的内联值。
2. 将主面板、历史行、设置页等视觉组件拆分到合理的资源字典或 UserControl；拆分后仍保持数据绑定、事件和自动化名称正常。
3. 优化视觉层级与对齐：搜索、标签、列表、底栏和设置页在 100%/125%/150% DPI 下不拥挤、不裁切。尤其检查圆角外的背景、右上角控件位置、设置页的密度与留白。
4. 保持真实的半透明材质效果，同时让搜索文字、行内容、焦点提示和设置项在浅色/深色桌面背景上清晰可读。
5. 改善加载、空结果、新记录待显示、暂停状态、快捷键冲突等状态的呈现。保持中文文案简洁、具体。
6. 保持键盘可达性、Tab 顺序、可见焦点、屏幕阅读器名称和适当的点击区域。

这些是目标，不要求一次性重写所有 code-behind。优先做能明确提升维护性与体验的拆分。

## 不可丢失的行为

- 搜索使用输入框当前值，约 140 ms 防抖；中文/英文查询、来源应用、类型与收藏筛选，以及 `>` 命令模式继续工作。
- 列表按稳定游标分页，每页最多 100 条；默认只保留最近 100 条**非收藏**历史，收藏不自动清理。用户在中段或底部浏览时，新复制不能把滚动条拉回顶部；再次打开面板应显示最新列表。
- 重复复制相同内容复用原条目并置顶。文本、图片、文件的预览和原格式粘贴入口均需保留；缩略图按可见行加载，避免持续增长的内存占用。
- `Enter` 原格式粘贴，`Ctrl+Enter` 纯文本粘贴，方向键与数字快速选择、收藏、删除、文本转换和暂停记录按现有逻辑可用。具体快捷键以 `README.md` 和 `Window_PreviewKeyDown()` 为准。
- `Esc`、失焦或关闭窗口会收起到托盘；托盘“退出”才结束进程。保留单实例、全局快捷键、开机启动和隐私应用排除。
- 面板位置应稳定地出现在屏幕中下方。当前实现根据鼠标所在显示器的工作区计算底部居中位置；如果要调整多显示器归属规则，请先明确产品规则，避免出现位置不可预期。
- 不修改用户的历史数据库格式、迁移标记、旧 Ditto 源库或安装/卸载语义。软件继续完全离线。

## 验证与交付

在 Windows 10/11 x64、.NET 8 SDK、PowerShell 7 环境构建：

```powershell
dotnet build .\DittoFlow.csproj -c Release
dotnet run -c Release -- --self-test "$env:TEMP\ditto-flow-frontend-self-test.json"
```

现有离屏预览入口：

```powershell
dotnet run -c Release -- --render-preview "$env:TEMP\dittoflow-main.png"
dotnet run -c Release -- --render-preview "$env:TEMP\dittoflow-settings.png" --preview-settings
dotnet run -c Release -- --render-preview "$env:TEMP\dittoflow-custom.png" --preview-settings --preview-custom
```

注意：当前离屏预览会读取真实历史，截图可能包含敏感的剪贴板内容。分享截图前应使用模拟数据或遮蔽内容，不能把含真实历史的图片提交到仓库。`qa/capture-current-ui.ps1`、`qa/run-installed-smoke.ps1` 和 `qa/run-scroll-search-regression.ps1` 会操作或置前真实桌面窗口；用户全屏使用电脑时不要运行。若需要做 UI 自动化，安排不打扰用户的时段并使用隔离测试数据。

交付时请提供：主要组件/资源的新结构、变更前后离屏截图、构建与自测结果、搜索和滚动回归结果、已知限制。不要只报告“命令已启动”；需给出退出状态与具体结果。不要把 `bin/`、`obj/`、`publish/`、数据库或真实剪贴板截图加入 Git。

## 接手 agent 的第一步

先读 `README.md`、`MainWindow.xaml`、`MainWindow.xaml.cs`、`App.xaml.cs` 和 `Services/AppSettings.cs`，确认当前分支及工作区状态。列出拟拆分的组件、保留的交互合同和视觉改进点，再实施并验证。仓库可能还有其他人的改动；不要回退不属于自己的修改。
