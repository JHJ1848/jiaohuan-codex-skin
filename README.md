# jiaohuan-codex-skin

[Download for Windows x64](https://github.com/JHJ1848/jiaohuan-codex-skin/releases/latest)

[简体中文](README.zh-CN.md) · [Create a skin](docs/skins.md)

Animated skins for the **Codex desktop app on Windows**. The first skin, **Ember** (暗红余烬), combines smoked glass, dark red lightning and black flames. It draws in separate windows and leaves the Codex installation untouched.

![Ember preview showing active conversations, a dark glass composer and a fine red lightning arc](docs/ember.png)

*Offline rendering with sample conversations. The settings UI is in Chinese.*

## What changes when you work

- **Typing** triggers short arcs along the edge of the composer. Adjust the glass opacity or turn off the weathered metal texture in settings.
- **Running tasks** light up their own rows in the sidebar, including background conversations. The eight most recent visible chats get progressively subtler borders.
- **Flames** respond to the effort level shown in Codex and the elapsed time of the current task. They do not measure the model’s internal reasoning.
- **Quick phrases** live next to the composer. Open **常用语**, select **＋** to add a phrase, or choose **编辑** to edit it. **Clicking a phrase submits it to the active conversation.** The list starts empty.

## Install and update (Windows)

Use the Microsoft Store version of Codex on 64-bit Windows with .NET Framework 4.x. Sign in to Codex first. A dark appearance works best.

Choose the method that fits your setup:

| Scenario | Recommended method |
| --- | --- |
| Fresh standard install (no local build) | **Option 1: Prebuilt release installer** (`install-ember.cmd`) |
| Fresh install or in-place upgrade (auto-backup, preserves `reference.bin`) | **Option 2: One-command installer / updater** (`tools/install-ember.ps1`) |
| Try once without installing | **Option 3: Portable ZIP** (`LaunchCodex.exe`) |

### Option 1: Fresh install from prebuilt release (`v0.0.4`)

Download [install-ember.cmd](https://github.com/JHJ1848/jiaohuan-codex-skin/releases/download/v0.0.4/install-ember.cmd) and run it, or paste this into Windows PowerShell (no GitHub login or local build required). It verifies the script and ZIP SHA-256, installs to `%LOCALAPPDATA%\CodexObsidian`, and enables automatic follow at Windows sign-in.

```powershell
$f = Join-Path $env:TEMP "$([guid]::NewGuid()).cmd"
Invoke-WebRequest -UseBasicParsing 'https://github.com/JHJ1848/jiaohuan-codex-skin/releases/download/v0.0.4/install-ember.cmd' -OutFile $f
if ((Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash -ne '28C5F0BC1B910E1BA069C615CA745914C7BBA23273EAD95BEF19441B3C88D092') { throw 'SHA256 mismatch' }
& $f
```

The prebuilt installer refuses to overwrite a different existing version. Do not replace a local-artwork build with the standard release package; use Option 2 to upgrade instead.

### Option 2: Install or update in place (`tools/install-ember.ps1`)

Run the same PowerShell command for both fresh installs and upgrades to `v0.0.4`. It verifies the script and source archive SHA-256, builds locally with the built-in .NET Framework 4.x compiler, runs offline self-tests, backs up existing runtime files (`backup-*`) with automatic rollback on failure, and automatically preserves local artwork (`reference.bin`), settings, and saved phrases. Close the Ember settings and phrase editor windows before upgrading.

```powershell
$f = Join-Path $env:TEMP "$([guid]::NewGuid()).ps1"
Invoke-WebRequest -UseBasicParsing 'https://raw.githubusercontent.com/JHJ1848/jiaohuan-codex-skin/f6f5575259a07ace58d3669456d6a552ee83d6a2/tools/install-ember.ps1' -OutFile $f
if ((Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash -ne '77B42E4314529A100272FFF65A25D0675A2E6E0CD1A32B3F79B49431FC67374C') { throw 'SHA256 mismatch' }
powershell.exe -NoProfile -ExecutionPolicy Bypass -File $f
```

Append `-VerifyOnly` to the last line to verify the download, build, and self-tests without modifying your installation.

### Option 3: Portable ZIP and daily controls

If you downloaded a release ZIP, extract the **entire folder**. If you cloned this repository, [build it first](#build-from-source) or run `.\tools\install-ember.ps1`.

| Goal | Action |
| --- | --- |
| Try it once | Run `LaunchCodex.exe`. Keep the adjacent files together. |
| Follow Codex automatically | Run `Setup.exe` and confirm. A helper starts at Windows sign-in and waits for you to open Codex. |
| Adjust effects | Click the gear by the composer. The adjacent button toggles animation and composer styling. Both controls stay near the bottom of the window when the composer is unavailable. |
| Stop for this session | Choose **退出皮肤** in settings. |
| Disable automatic startup | Open **Codex 暗红余烬 - 跟随设置** in the Start menu and confirm. |

The optional `theme.txt` contains a black color preset. Import it separately if your Codex version supports theme codes. Running the overlay does not change your saved colors.

## Build from source

Run PowerShell from the repository root. The build uses the .NET Framework C# compiler and Windows UI Automation assemblies. It does not require a NuGet restore.

```powershell
.\build.ps1 -List
.\build.ps1 -Skin ember -Test -Package
.\tools\install-ember.ps1 -VerifyOnly
```

| Output | Location |
| --- | --- |
| Runnable app | `build/ember/standard/app/` |
| Offline preview | `build/ember/standard/preview.png` |
| Shareable archive | `dist/jiaohuan-codex-skin-ember-standard-win-x64.zip` |

`-Test` runs offline rendering and layout checks. It does not start a live chat. Real-world alignment depends on display scaling, the Codex version and the current layout. The project currently ships one skin. Choose a skin at build time. See the [skin authoring guide](docs/skins.md) to add another.

## Privacy and compatibility

This is an independent, unsigned Windows utility. It is not affiliated with or endorsed by OpenAI. Only run builds you trust.

- The overlay uses Windows UI Automation to read visible controls and their positions. It reads conversation titles, timestamps and working directories from the current user's local Codex database for sidebar styling.
- It temporarily samples the visible scrollbar gutter for alignment. The optional local backdrop also samples the chat margin and the area behind the artwork to avoid painting over messages. These samples stay in memory.
- Quick phrases are stored as **plain text** in `%USERPROFILE%\.codex\obsidian\phrases.json`. Keep secrets out of this file. The overlay submits phrases through the Codex UI. Normal Codex message processing applies.
- The overlay writes local diagnostics to `status.txt` next to the executable. Personal data files, logs and local artwork are excluded from standard archives.

Updates to Codex can change control names or layout. If effects are missing, bring Codex to the foreground, open a conversation with a visible composer and check that only one copy of the overlay is running.

## Remove

Disable automatic startup first, then exit the skin. Portable users can delete the extracted folder. Installed files live under `%LOCALAPPDATA%\CodexObsidian`. Check for an older installation there before deleting files. Remove the settings shortcut from the Start menu if needed. Saved phrases are kept separately.

## Contributing

When reporting a layout issue, include the Windows display scale, Codex version, skin ID and steps to reproduce it. Redact private messages, project names and account details from screenshots. For new skins, include a preview with synthetic content and document the origin of every asset.

