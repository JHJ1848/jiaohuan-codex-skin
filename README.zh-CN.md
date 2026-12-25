# jiaohuan-codex-skin

[下载 Windows x64 版](https://github.com/JHJ1848/jiaohuan-codex-skin/releases/latest)

[English](README.md) · [皮肤开发指南](docs/skins.md)

为 Windows 版 Codex 提供动态皮肤。首款皮肤 **Ember · 暗红余烬** 使用独立窗口绘制烟玻璃、暗红电弧和黑炎，无需修改 Codex 安装文件。

![暗红余烬离线演示，使用模拟会话](docs/ember.png)

## 安装与升级

先安装并登录 Microsoft Store 版 Codex。需要 64 位 Windows 和 .NET Framework 4.x，建议使用深色外观。

| 场景 | 推荐方式 |
| --- | --- |
| 首次安装标准版（免编译） | **方式一：Release 预编译包一键安装** |
| 首次安装或就地升级（自动备份、保留个人素材） | **方式二：`tools/install-ember.ps1` 一键安装/升级** |
| 仅试用不安装 | **方式三：解压便携 ZIP 运行 `LaunchCodex.exe`** |

### 方式一：预编译标准包一键首次安装（`v0.0.4`）

下载 [install-ember.cmd](https://github.com/JHJ1848/jiaohuan-codex-skin/releases/download/v0.0.4/install-ember.cmd) 并运行，或在 PowerShell 中执行以下命令（无需登录 GitHub、无需本地编译）。命令会校验脚本与 ZIP 的 SHA-256，安装到 `%LOCALAPPDATA%\CodexObsidian` 并启用登录时自动跟随。

```powershell
$f = Join-Path $env:TEMP "$([guid]::NewGuid()).cmd"
Invoke-WebRequest -UseBasicParsing 'https://github.com/JHJ1848/jiaohuan-codex-skin/releases/download/v0.0.4/install-ember.cmd' -OutFile $f
if ((Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash -ne '28C5F0BC1B910E1BA069C615CA745914C7BBA23273EAD95BEF19441B3C88D092') { throw 'SHA256 mismatch' }
& $f
```

预编译安装器不会覆盖已有不同版本；个人素材版请勿用标准包替换，升级请使用方式二。

### 方式二：一键安装或就地升级（`tools/install-ember.ps1`）

首次安装与升级到 `v0.0.4` 使用同一条命令。脚本会校验自身与源码归档的 SHA-256，调用系统自带的 .NET Framework 4.x 编译器构建并运行离线自测；检测到已有安装时会先备份运行时文件（`backup-*`），失败自动回滚，并自动保留个人素材 `reference.bin`、特效配置与常用语。升级前请先关闭特效设置和常用语编辑窗口。

```powershell
$f = Join-Path $env:TEMP "$([guid]::NewGuid()).ps1"
Invoke-WebRequest -UseBasicParsing 'https://raw.githubusercontent.com/JHJ1848/jiaohuan-codex-skin/f6f5575259a07ace58d3669456d6a552ee83d6a2/tools/install-ember.ps1' -OutFile $f
if ((Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash -ne '77B42E4314529A100272FFF65A25D0675A2E6E0CD1A32B3F79B49431FC67374C') { throw 'SHA256 mismatch' }
powershell.exe -NoProfile -ExecutionPolicy Bypass -File $f
```

如需仅校验下载、编译和自测而不改动本机安装，在最后一行末尾追加 `-VerifyOnly`。

### 方式三：便携试用与常用控制

完整解压构建好的 ZIP 后，任选一种启动方式；若已克隆仓库，也可直接执行 `.\tools\install-ember.ps1`。

- **试用**。双击 `LaunchCodex.exe`，保留同目录中的素材文件。
- **自动跟随**。双击 `Setup.exe` 并确认。跟随程序会在登录 Windows 后等待，只在你打开 Codex 时加载特效。
- **调整或退出**。点输入框旁的齿轮调整特效或选择「退出皮肤」。旁边的播放或暂停按钮也控制输入框样式。暂时找不到输入框时，按钮留在窗口下方，常用语收起。
- **关闭跟随**。在开始菜单打开「Codex 暗红余烬 - 跟随设置」，确认关闭。

`theme.txt` 是可选的纯黑配色。程序不会自动改写 Codex 配色。

## 日常操作

打字时，输入框边缘会出现短促电弧。黑炎根据界面显示的推理档位和任务时长变化，无法读取模型内部实时思考深度。侧栏标记运行中的会话，并为可见范围内最近的八个会话显示深浅不同的边框。

输入框旁的「常用语」默认留空。点击「＋」新增，点击「编辑」修改或删除。**单击短语正文会直接向当前会话发送消息。** 列表以明文保存在 `%USERPROFILE%\.codex\obsidian\phrases.json`，不要写入密码或密钥。

## 从源码构建

在项目根目录打开 PowerShell，执行以下命令。

```powershell
.\build.ps1 -List
.\build.ps1 -Skin ember -Test -Package
.\tools\install-ember.ps1 -VerifyOnly
```

程序和离线预览位于 `build/ember/standard/`，分享包位于 `dist/`。现在按构建参数选择皮肤，一次只能运行一套。标准包不包含本地专用眼纹素材。新增皮肤和本地素材格式见[开发指南](docs/skins.md)。

## 隐私与移除

本项目是独立开发、未经数字签名的第三方工具，与 OpenAI 无隶属关系。仅运行可信来源的构建。程序通过 Windows 辅助功能接口定位控件，只读访问本地会话标题、时间和工作目录。滚动条定位和可选底纹遮罩会短暂采样对应区域的像素，采样留在内存中。诊断信息写入程序旁的 `status.txt`。常用语由 Codex 按普通消息处理。

移除前先关闭跟随、退出皮肤。便携版可直接删除解压目录。安装版位于 `%LOCALAPPDATA%\CodexObsidian`，与旧版共享路径，清理前请确认没有其他版本需要这些文件。开始菜单设置快捷方式和常用语文件可单独移除。
