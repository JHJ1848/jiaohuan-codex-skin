# jiaohuan-codex-skin

[下载 Windows x64 版](https://github.com/JHJ1848/jiaohuan-codex-skin/releases/latest)

[English](README.md) · [皮肤开发指南](docs/skins.md)

为 Windows 版 Codex 提供动态皮肤。首款皮肤 **Ember · 暗红余烬** 使用独立窗口绘制烟玻璃、暗红电弧和黑炎，无需修改 Codex 安装文件。

![暗红余烬离线演示，使用模拟会话](docs/ember.png)

## 使用

先安装并登录 Microsoft Store 版 Codex。需要 64 位 Windows 和 .NET Framework 4.x，建议使用深色外观。

完整解压构建好的 ZIP 后，任选一种启动方式。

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
```

程序和离线预览位于 `build/ember/standard/`，分享包位于 `dist/`。现在按构建参数选择皮肤，一次只能运行一套。标准包不包含本地专用眼纹素材。新增皮肤和本地素材格式见[开发指南](docs/skins.md)。

## 隐私与移除

本项目是独立开发、未经数字签名的第三方工具，与 OpenAI 无隶属关系。仅运行可信来源的构建。程序通过 Windows 辅助功能接口定位控件，只读访问本地会话标题、时间和工作目录。滚动条定位和可选底纹遮罩会短暂采样对应区域的像素，采样留在内存中。诊断信息写入程序旁的 `status.txt`。常用语由 Codex 按普通消息处理。

移除前先关闭跟随、退出皮肤。便携版可直接删除解压目录。安装版位于 `%LOCALAPPDATA%\CodexObsidian`，与旧版共享路径，清理前请确认没有其他版本需要这些文件。开始菜单设置快捷方式和常用语文件可单独移除。
