# Ditto Flow 2.4.2

Ditto Flow 是一个完全离线、单进程的 Windows 剪贴板工具。2.0 版直接监听 Windows 剪贴板并使用自己的 SQLite 数据库，不再启动或依赖 `Ditto.exe`。

## 功能

- 保存 Unicode 文本、HTML、RTF、图片和文件列表，并尽量按原格式粘贴。
- 中文/英文即时搜索、类型筛选和收藏筛选。
- Windows 11 使用原生 DWM Acrylic 背景与系统圆角；Windows 10 自动使用 Acrylic 兼容实现。
- 自定义海蓝、薄荷、鸢尾紫或暖橙主题色，以及清透、平衡或清晰玻璃强度。
- 自定义紧凑、标准或舒适列表密度，设置会在重启后保留。
- 自定义 `Ctrl + B`、`Ctrl + Shift + V`、`Alt + Space` 或 ``Ctrl + ` `` 全局唤出快捷键；冲突时自动恢复原快捷键。
- 可按进程名排除隐私应用，支持逗号、分号和中文标点分隔，并忽略 `.exe` 后缀。
- 常驻分类胶囊、纯文本粘贴、单条删除和清空非收藏历史。
- 稳定的 100 条分页加载；鼠标浏览历史时，新复制内容不会把列表拉回顶部。
- 后台复制的新记录会在下次打开面板时立即刷新；兼容 PNG 流、位图和 DIB/DIBV5 图片剪贴板。
- 重复复制相同内容时复用原记录并移动到列表顶部，不会静默忽略。
- Ctrl+1–9 按编号快速粘贴、方向键导航、回车粘贴。
- 清理格式、合并空白、转换大小写。
- 托盘轻量常驻、暂停记录、开机启动和彻底退出。
- 默认保留 100 条非收藏历史，可在设置中选择 100、500、1000、2000 或 5000 条；收藏不自动清理。
- 首次启动自动从现有 Ditto 数据库迁移历史，源数据库保持不变。

## 数据与隐私

独立历史保存在 `%APPDATA%\DittoFlow\history.db`。软件不联网、不上传内容。升级时旧的 `%APPDATA%\Ditto\Ditto.db` 仅作为只读迁移源，卸载默认保留两份历史数据。

## 快捷键

- `Ctrl + B`：打开面板；冲突时回退为 `Ctrl + Shift + V`。
- `Enter`：按原格式粘贴。
- `Ctrl + Enter`：以纯文本粘贴。
- `Delete`：搜索框为空时删除当前记录。
- `Ctrl + Shift + F`：清理格式后粘贴。
- `Ctrl + Shift + M`：合并空白后粘贴。
- `Ctrl + Shift + U`：转换英文大小写后粘贴。
- `Ctrl + P`：收藏或取消收藏。
- `Ctrl + Space`：暂停或恢复记录。
- `Esc`：收起到托盘。

## 构建与安装

要求 Windows 10/11 x64、PowerShell 7 和 .NET 8 SDK。

```powershell
dotnet restore
dotnet publish .\DittoFlow.csproj -c Release -r win-x64 --self-contained true -o .\publish\win-x64-v2
pwsh -NoProfile -File .\install.ps1
```

安装脚本会安装到 `%LOCALAPPDATA%\Programs\DittoFlow`，停用旧 Ditto 的启动项和快捷键，并注册 Ditto Flow 的开始菜单、开机启动和卸载入口。

```powershell
pwsh -NoProfile -File "$env:LOCALAPPDATA\Programs\DittoFlow\uninstall.ps1"
```

增加 `-RemoveState` 才会删除 `%APPDATA%\DittoFlow` 中的独立历史。

## 验证

```powershell
dotnet run -c Release -- --self-test "$env:TEMP\ditto-flow-self-test.json"
pwsh -NoProfile -File .\qa\run-installed-smoke.ps1
pwsh -NoProfile -File .\qa\run-scroll-search-regression.ps1
```

## 许可证

Ditto Flow 按 GNU GPL-3.0 发布。2.0 发布包不再包含上游 Ditto 二进制文件。
