# Ditto Flow

Ditto Flow 是为当前电脑定制的一体化剪贴板。它把 Ditto 3.25.113.0 封装为隐藏的本地剪贴引擎，对外只保留 Ditto Flow 一个界面、快捷键、启动项、托盘入口和卸载入口。

## 主要功能

- 直接读取现有 Ditto 历史，不迁移、不复制用户数据库。
- 文本、链接、代码、图片和文件类型识别。
- 即时搜索与 `>` 命令筛选。
- 640 × 520 紧凑面板与低密度阴影，适合快捷唤出后立即选择。
- 1–9 数字快速粘贴、方向键导航、回车粘贴。
- 清理格式、合并空白、转换大小写。
- 本地收藏与来源应用记录。
- 一键暂停/恢复 Ditto 剪贴板记录。
- 系统托盘与开机启动。
- 粘贴时保留目标窗口的最大化或全屏状态。
- 内置引擎可从设置或命令面板重新启动。

## 快捷键

- `Ctrl + B`：打开面板（注册失败时回退为 `Ctrl + Shift + V`）。
- `Enter`：原格式粘贴。
- `Ctrl + Shift + F`：清理格式后粘贴。
- `Ctrl + Shift + M`：合并空白后粘贴。
- `Ctrl + Shift + U`：转换英文大小写后粘贴。
- `Ctrl + P`：收藏/取消收藏。
- `Ctrl + Space`：暂停/恢复记录。
- `Esc`：隐藏面板。

## 数据与隐私

Ditto Flow 不联网、不上传剪贴板内容。历史继续保存在 Ditto 原有数据库中；安装时会锁定该数据库路径，避免内置引擎误建第二份历史库。收藏和来源应用元数据保存在 `%APPDATA%\DittoFlow\state.db`。

内置 Ditto 引擎采用 GPL-3.0 许可证，许可证和上游来源说明位于安装目录的 `Engine` 文件夹。

## 构建与安装

环境要求：Windows 10/11 x64、PowerShell 7 和 .NET 8 SDK。

```powershell
dotnet restore
dotnet publish .\DittoFlow.csproj -c Release -r win-x64 --self-contained true -o .\publish\win-x64
pwsh -NoProfile -File .\install.ps1
```

安装脚本会：

- 安装到当前用户的 `%LOCALAPPDATA%\Programs\DittoFlow`。
- 保留并复用现有 `%APPDATA%\Ditto\Ditto.db`。
- 注册 `Ctrl + B`、开机启动、开始菜单快捷方式及卸载入口。
- 禁用内置引擎自己的快捷键和托盘图标，避免出现两个 Ditto。

卸载时默认保留剪贴板历史：

```powershell
pwsh -NoProfile -File "$env:LOCALAPPDATA\Programs\DittoFlow\uninstall.ps1"
```

## 许可证

Ditto Flow 与随附的 Ditto 引擎均按 GNU GPL-3.0 发布。Ditto 引擎的版本、上游地址和第三方说明见 `Engine/ENGINE-NOTICE.md`。
