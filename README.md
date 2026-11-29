![](png/LyricFlow.png)

# LyricFlow 音律画壁

LyricFlow 音律画壁是一款面向 Windows 的桌面音乐播放器，基于 WPF / .NET 8 开发。它把本地音乐库、逐字歌词与可选的在线音源扩展放在同一个界面中：本地功能开箱即用，在线能力完全由用户自行导入的 JS 脚本或扩展提供，程序本体不内置音源与曲库。

> **项目状态**：主程序可独立构建运行；动态壁纸模块因 Windows 桌面架构调整暂时从主工程剥离，代码完整保留在 [`WallpaperLab/`](WallpaperLab/)，重新接入步骤见 [`RECONNECT.md`](WallpaperLab/RECONNECT.md)。

## 一、功能特性

![](png/common.png)

- **本地音乐库**：按文件夹导入，自动扫描歌曲、同名歌词与专辑元数据；支持歌单、专辑聚合、搜索、排序与插播。
- **逐字歌词**：支持 TTML、LRCX 与增强 LRC 的词级时间轴，播放时按词渐变擦亮；支持间奏呼吸圆点、对唱合并行、译文副行、三档字重与全屏歌词。
- **在线能力（选装）**：兼容 LX Music 的 JS 音源脚本与扩展（搜索、元数据、播放地址解析），解析结果带加密缓存与失效自愈；未配置有效扩展时入口自动隐藏。
- **系统集成**：SMTC 媒体卡片显示歌词、切歌通知、全局媒体键、音量与会话记忆。
- **外观**：浅色 / 深色主题、无边框卡片界面、纯色 / 封面染色 / 图片背景三种背景样式，内嵌阿里巴巴普惠体保证真实字重。
- **绿色发布**：Release 配置下自包含、托管程序集单文件 + native DLL 同目录、压缩，目标 win-x64，无需安装程序。

## 二、技术栈

| 方面 | 实现 |
| --- | --- |
| 界面 | WPF（.NET 8，`net8.0-windows10.0.19041.0`） |
| 播放 | `Windows.Media.Playback.MediaPlayer` + SMTC |
| 歌词渲染 | SkiaSharp 自绘（[`SkiaLyricsView.cs`](MusicPlayer/Controls/SkiaLyricsView.cs)） |
| 脚本 | Jint 执行 JS 脚本，兼容 LX Music 协议 |
| 扩展 | JSON manifest + JS 入口（搜索 / 元数据） |
| 打包 | `dotnet publish` 托管程序集单文件、自包含，native DLL 同目录 |
| 字体 | 阿里巴巴普惠体 Regular / Bold / Heavy（内嵌） |

## 三、目录结构

```text
LyricFlowApp/
├─ MusicPlayer/                 主程序（WPF）
│  ├─ Models/                   数据模型（Track、LyricLine、Playlist…）
│  ├─ Services/                 曲库、播放、歌单、歌词、主题、通知…
│  │  └─ Lx/                    JS 音源运行时、扩展管理、播放地址解析
│  ├─ ViewModels/               MainViewModel（界面状态与业务编排）
│  ├─ Controls/                 SkiaLyricsView、CenteredWrapPanel
│  ├─ Assets/Fonts/             内嵌字体
│  └─ MusicPlayer.csproj
├─ WallpaperLab/                已剥离的动态壁纸模块（不参与编译）
├─ Tools/
│  ├─ TtmlFetcher/              AMLL TTML 歌词抓取 CLI
│  └─ LRC tool/                 LRCX 歌词打轴工具（单文件 HTML）
├─ samples/extensions/          搜索后端模板（不含第三方平台接口）
├─ .trae/skills/publish-green/  绿色版打包脚本
├─ LyricFlow使用文档.md         面向用户的功能说明
└─ musicPlayer.sln
```

## 四、环境要求

- Windows 10 19041+ 或 Windows 11（x64）
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（开发 / 构建）
- Visual Studio 2022（“.NET 桌面开发”工作负载）或 VS Code + C# 扩展（可选）

## 五、构建与运行

```powershell
# 在仓库根目录
dotnet build musicPlayer.sln -c Debug
dotnet run --project MusicPlayer/MusicPlayer.csproj
```

Debug 产物位于 `MusicPlayer\bin\Debug\net8.0-windows10.0.19041.0\MusicPlayer.exe`。

首次启动会显示用户协议，需等待 10 秒并滚动到底部后才能确认。之后通过「设置 → 音乐库 → 添加文件夹」导入本地音乐；歌词文件放在歌曲同目录、与歌曲同名即可（`.ttml` / `.lrcx` / `.lrc`）。

## 六、Windows 安全提示

首次运行时系统可能提示「Windows 已保护你的电脑」「未知发布者」或「未验证的开发者」。这是未签名程序的常规安全提示，不代表检测到了恶意行为。

确认文件来自本仓库或可信渠道后，可以继续运行：

- SmartScreen 提示：点击「更多信息」→「仍要运行」。
- 用户账户控制（UAC）提示「未知发布者」：点击「是」。

本软件不包含恶意攻击系统的代码，也不会故意破坏系统或用户文件；仍建议只运行可信来源的发布包，往后开发者会为其添加代码签名证书。

## 七、打包绿色版

打包脚本会清理 `bin`/`obj`、以 Release 配置发布（托管程序集单文件，native DLL 随 exe 放在同目录）、校验产物布局与版本号，并启动一次冒烟测试：

> 完整的编译与打包命令清单见 [编译打包指令.md](编译打包指令.md)。

```powershell
powershell -ExecutionPolicy Bypass -File ".trae\skills\publish-green\scripts\publish-green.ps1"
```

带版本号打包（写入程序集元数据，界面「设置 → 关于」同步显示）：

```powershell
powershell -ExecutionPolicy Bypass -File ".trae\skills\publish-green\scripts\publish-green.ps1" -Version 0.6.1
```

- 脚本会从自身位置向上查找 `MusicPlayer\MusicPlayer.csproj`，项目目录改名或移动后无需修改脚本。
- 产物位置：`MusicPlayer\bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\LyricFlow.exe`
- **publish 目录里的 native DLL（`libSkiaSharp.dll`、`wpfgfx_cor3.dll` 等）必须与 exe 一起分发**；不要只拷贝 exe，否则无法启动。直接压缩整个 `publish` 目录即可。
- 以脚本最后一行 `RESULT=OK` 判定成功；其余失败码见 [`.trae/skills/publish-green/SKILL.md`](.trae/skills/publish-green/SKILL.md)。

> 版本号以 [`MusicPlayer.csproj`](MusicPlayer/MusicPlayer.csproj) 中的 `<Version>` 为准；不传 `-Version` 时使用该默认值。

## 八、数据目录

程序不向安装目录写数据，设置与缓存均保存在当前用户目录：

| 路径 | 内容 |
| --- | --- |
| `%LocalAppData%\MusicPlayer` | 界面设置、播放会话、网络歌曲列表、自定义音源、封面缓存、扩展目录、协议确认记录 |
| `%LocalAppData%\LyricFlow` | 歌单、媒体库元数据缓存、TTML 歌词缓存、通知封面、应用图标 |

备份或迁移时复制上述两个目录即可；删除它们相当于恢复初始状态（已导入的音乐文件不会被删除）。

## 九、扩展示例

[`samples/extensions/`](samples/extensions/) 下当前只保留一个默认禁用的自建后端模板：

| 示例 | 类型 | 说明 |
| --- | --- | --- |
| `search-backend-example` | search-backend | 自建搜索后端接口模板，不含真实平台域名或接口实现 |

将示例目录复制到 `%LocalAppData%\MusicPlayer\extensions\`，按需修改 `manifest.json` 并设置 `"enabled": true`，再在「设置 → 自定义源」中重新加载扩展。

> 原 `metadata-public-api` 和 `search-public-api` 包含第三方平台真实接口，已从仓库移除，不随源码分发；如自行实现，请自行评估并遵守各平台服务条款。

该模板的接口设计参考 **LX Music Desktop**（Apache-2.0），代码为面向 LyricFlow 的独立重写；来源与许可说明见 [samples/extensions/README.md](samples/extensions/README.md)。

## 十、工具

### TtmlFetcher

按歌名 / 歌手搜索 AMLL TTML 歌词库并保存到本地，与主程序共享磁盘缓存：

```powershell
dotnet run --project Tools/TtmlFetcher/TtmlFetcher.csproj -- 晴天 -a 周杰伦
```

在线搜不到时（断网、限流，或手敲的歌名带 `(feat. …)` 之类后缀与缓存键不一致），加 `-c` / `--from-cache` 改为从本地缓存导出主程序已经缓存过的 TTML：

```powershell
ttmlfetch 水龙吟(feat. 优素) -a HOYO-MiX -c
```

缓存反查按 `amll:meta` 里的曲名 / 歌手做模糊匹配（忽略大小写、空格、标点，并自动退化掉括号与 `feat.` 后缀），命中后会打印实际命中的曲名、歌手、专辑与缓存日期，便于核对是否选错版本。缓存目录为 `%LocalAppData%\LyricFlow\amll`。

### LRCX 工具

直接用浏览器打开 `Tools/LRC tool/LRCX-tool.html`，用于制作和校对 LRCX 逐字歌词；同目录的 `demo.lrcx` 为格式示例。

## 十一、动态壁纸

动态壁纸功能因 Windows 桌面架构调整暂时从主程序剥离，相关代码、壁纸包与剥离前快照保存在 [`WallpaperLab/`](WallpaperLab/)，当前不参与编译。重新接入的步骤见 [`WallpaperLab/RECONNECT.md`](WallpaperLab/RECONNECT.md)。

## 十二、使用文档

- [LyricFlow 使用文档](LyricFlow使用文档.md)：功能说明、快捷键、设置项与常见问题。

## 十三、说明与免责声明

- 本仓库不内置音源或曲库；`Tools/LRC tool/demo.lrcx` 中的少量歌词仅用于格式演示。
- 程序不提供音乐音源或曲库检索服务；在线播放能力依赖用户自行提供的脚本 / 扩展，其来源、合法性与使用后果由用户自行负责。
- 请支持正版音乐，仅在个人合法范围内使用相关功能。

## 十四、许可证

本项目采用 **Apache License 2.0**，完整许可证文本见 [LICENSE.txt](LICENSE.txt)。

`samples/extensions` 中的搜索后端模板为接口/协议移植后的独立重写，其接口设计参考 **LX Music Desktop**（Apache-2.0）；来源与许可声明见 [samples/extensions/README.md](samples/extensions/README.md)。具体权利义务以 [LICENSE.txt](LICENSE.txt) 原文为准。
