![](png/LyricFlow.png)

# LyricFlow 音律画壁

> **当前发布版本：0.9**（2026-12-13）

LyricFlow 音律画壁是一款面向 Windows 的桌面音乐播放器，基于 WPF / .NET 8 开发。它把本地音乐库、逐字歌词、可选的在线音源扩展与桌面歌词放在同一个播放体验中：本地功能开箱即用，在线能力完全由用户自行导入的 JS 脚本或扩展提供，程序本体不内置音源与曲库。

> **项目状态**：主程序可独立构建运行；旧内置动态壁纸模块已归档到 git tag `wallpaperlab-archive`，工作树只保留还原说明 [`WallpaperLab/RECONNECT.md`](WallpaperLab/RECONNECT.md)。0.9 新增独立桌面歌词窗口，并继续提供 Wallpaper Engine 壁纸页（[`Tools/nowplaying-html/`](Tools/nowplaying-html/)）作为桌面展示方案。

## 一、功能特性

![](png/common.png)

- **本地音乐库**：按文件夹导入，自动扫描歌曲、同名歌词与专辑元数据；支持歌单、专辑聚合、搜索、排序与插播。
- **逐字歌词**：支持 TTML、LRCX 与增强 LRC 的词级时间轴，播放时按词渐变擦亮；支持长音强调辉光、间奏呼吸圆点、对唱分行、译文副行、三档字重。
- **桌面歌词与全屏歌词**：独立置顶桌面歌词窗口，单行歌词 + 译文，可拖动、缩放、锁定与位置记忆；全屏歌词支持沉浸式（默认）和填充两种模式。
- **歌词校正**：歌词区右键可单独调整当前歌曲的歌词延迟与歌词来源，并可同时搜索 AMLL TTML 与 LRCLIB LRC，勾选应用后按单曲持久化。
- **联网歌词**：支持 AMLL 在线 TTML 与 LRCLIB 同步歌词检索，可在「在线 TTML 优先 / 本地优先 / 仅本地」之间切换；本地 TTML 与逐字歌词不会被逐行在线歌词覆盖。
- **在线能力（选装）**：兼容 LX Music 的 JS 音源脚本与扩展（搜索、元数据、播放地址解析），解析结果带加密缓存与失效自愈；未配置有效扩展时入口自动隐藏。
- **歌曲信息共享**：仅监听本机的 HTTP 接口，输出当前歌曲、逐字歌词与封面原图；配套 Wallpaper Engine 壁纸页，可把封面、歌名、歌词、时钟与频谱铺到桌面。
- **系统集成**：SMTC 媒体卡片歌词、标题栏歌词、切歌通知、全局媒体键、音量与会话记忆。
- **外观**：浅色 / 深色 / 跟随系统三种主题，无边框卡片界面，纯色 / 封面双色渐变 / 图片背景三种背景样式，组件透明度可调，内嵌阿里巴巴普惠体保证真实字重。
- **绿色发布**：Release 配置下自包含、托管程序集单文件 + native DLL 同目录、压缩，目标 win-x64，无需安装程序。

## 二、技术栈

| 方面 | 实现 |
| --- | --- |
| 界面 | WPF（.NET 8，`net8.0-windows10.0.19041.0`） |
| 播放 | `Windows.Media.Playback.MediaPlayer` + SMTC |
| 歌词渲染 | SkiaSharp 自绘（[`SkiaLyricsView.cs`](MusicPlayer/Controls/SkiaLyricsView.cs)） |
| 歌词来源 | AMLL 在线 TTML + LRCLIB 同步 LRC + 本地 TTML/LRCX/LRC，按来源模式回退 |
| 桌面歌词 | 独立置顶 WPF 窗口，复用 SkiaLyricsView 的单行渲染与逐字效果 |
| 脚本 | Jint 执行 JS 脚本，兼容 LX Music 协议 |
| 扩展 | JSON manifest + JS 入口（搜索 / 元数据） |
| 桌面展示 | 本机 HTTP/1.1 服务（TcpListener）+ Wallpaper Engine Web 壁纸 |
| 主题 | 浅色 / 深色 / 跟随 Windows 系统（`AppsUseLightTheme`） |
| 数据 | 统一存放于 `%LocalAppData%\LyricFlow`，旧版目录首次启动自动迁移 |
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
├─ WallpaperLab/                旧内置动态壁纸归档说明（源码见 git tag）
├─ Tools/
│  ├─ TtmlFetcher/              AMLL TTML 歌词抓取 CLI
│  ├─ nowplaying-html/          Wallpaper Engine 壁纸页（配套歌曲信息共享）
│  └─ LRC tool/                 LRCX 歌词打轴工具（单文件 HTML）
├─ samples/extensions/          搜索后端模板（不含第三方平台接口）
├─ .trae/skills/publish-green/  绿色版打包脚本
├─ LyricFlow使用文档.md         面向用户的功能说明
├─ 0.9版本更新说明.md           0.9 新增功能与升级说明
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
powershell -ExecutionPolicy Bypass -File ".trae\skills\publish-green\scripts\publish-green.ps1" -Version 0.9
```

- 脚本会从自身位置向上查找 `MusicPlayer\MusicPlayer.csproj`，项目目录改名或移动后无需修改脚本。
- 产物位置：`MusicPlayer\bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\LyricFlow.exe`
- **publish 目录里的 native DLL（`libSkiaSharp.dll`、`wpfgfx_cor3.dll` 等）必须与 exe 一起分发**；不要只拷贝 exe，否则无法启动。直接压缩整个 `publish` 目录即可。
- 以脚本最后一行 `RESULT=OK` 判定成功；其余失败码见 [`.trae/skills/publish-green/SKILL.md`](.trae/skills/publish-green/SKILL.md)。

> 版本号以 [`MusicPlayer.csproj`](MusicPlayer/MusicPlayer.csproj) 中的 `<Version>` 为准；当前默认值为 `0.9`，不传 `-Version` 时使用该值。

## 八、数据目录

0.9 起所有应用数据统一保存在 `%LocalAppData%\LyricFlow`；首次启动会把旧版 `%LocalAppData%\MusicPlayer` 中的设置、会话、网络歌曲、自定义源、扩展与封面缓存自动迁移。

| 路径 | 内容 |
| --- | --- |
| `%LocalAppData%\LyricFlow` | 统一数据根目录：界面设置、播放会话、歌单、网络歌曲列表、自定义源、扩展、封面/缩略图、歌词缓存 |
| `%LocalAppData%\LyricFlow\desktop_lyrics.json` | 桌面歌词开关、锁定状态、窗口位置与尺寸 |
| `%LocalAppData%\LyricFlow\lyric_overrides.json` | 单曲歌词延迟、单曲来源、手动搜索后应用的歌词 |
| `%LocalAppData%\LyricFlow\amll` | 在线 TTML 歌词磁盘缓存 |
| `%LocalAppData%\LyricFlow\lrclib` | LRCLIB 同步歌词缓存 |
| `%LocalAppData%\MusicPlayer` | 0.8.x 旧目录；迁移后不再写入，保留作回滚，旧壁纸数据 `wallpaper` 仍在此处 |

备份或迁移时复制 `%LocalAppData%\LyricFlow` 即可；删除它相当于恢复初始状态（已导入的音乐文件不会被删除）。

## 九、扩展示例

[`samples/extensions/`](samples/extensions/) 下当前只保留一个默认禁用的自建后端模板：

| 示例 | 类型 | 说明 |
| --- | --- | --- |
| `search-backend-example` | search-backend | 自建搜索后端接口模板，不含真实平台域名或接口实现 |

将示例目录复制到 `%LocalAppData%\LyricFlow\extensions\`，按需修改 `manifest.json` 并设置 `"enabled": true`，再在「设置 → 自定义源」中重新加载扩展。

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

### nowplaying-html

Wallpaper Engine Web 壁纸页，配合主程序「设置 → 歌曲信息共享」使用。把 [`Tools/nowplaying-html/`](Tools/nowplaying-html/) 整个目录导入 Wallpaper Engine，选择「LyricFlow 音律画壁」即可；页面通过 `http://127.0.0.1:51888/` 读取当前歌曲、歌词与封面。

- 需在主程序设置中开启「本地 HTTP 服务」；关闭后页面显示「未在播放」。
- 支持图片 / 音频流体背景、封面、逐字歌词、对唱与译文、时钟、频谱、低音缩放与色差、飘落雪花及布局调节。
- 可用 `?port=51888` 或 `?api=http://127.0.0.1:51888` 覆盖地址；完整说明见 [`Tools/nowplaying-html/README.md`](Tools/nowplaying-html/README.md)。

### LRCX 工具

直接用浏览器打开 `Tools/LRC tool/LRCX-tool.html`，用于制作和校对 LRCX 逐字歌词；同目录的 `demo.lrcx` 为格式示例。

## 十一、动态壁纸

旧内置动态壁纸模块已从工作树移除，源码归档到 git tag `wallpaperlab-archive`；需要还原或做 diff 时按 [`WallpaperLab/RECONNECT.md`](WallpaperLab/RECONNECT.md) 取回。

0.9 的桌面展示可使用以下方式：

- **桌面歌词（本版新增）**：独立置顶窗口，显示当前单行歌词与译文，支持拖动、缩放、锁定与位置记忆。
- **Wallpaper Engine 壁纸页**：使用 [`Tools/nowplaying-html/`](Tools/nowplaying-html/)，通过「设置 → 歌曲信息共享」提供的本机接口把封面、歌名、歌词、时钟与频谱投射到桌面。
- **全屏歌词**：点击播放页封面进入全屏歌词，支持沉浸式与填充两种模式。

## 十二、使用文档

- [0.9 版本更新说明](0.9版本更新说明.md)：0.9 新增功能、行为变化与升级说明。
- [LyricFlow 使用文档](LyricFlow使用文档.md)：功能说明、快捷键、设置项与常见问题。
- [Wallpaper Engine 壁纸页说明](Tools/nowplaying-html/README.md)：导入步骤、可调属性与常见问题。
- [编译与打包指令](编译打包指令.md)：Debug / Release、绿色版打包与排错。

## 十三、说明与免责声明

- 本仓库不内置音源或曲库；`Tools/LRC tool/demo.lrcx` 中的少量歌词仅用于格式演示。
- 程序不提供音乐音源或曲库检索服务；在线播放能力依赖用户自行提供的脚本 / 扩展，其来源、合法性与使用后果由用户自行负责。
- 请支持正版音乐，仅在个人合法范围内使用相关功能。

## 十四、许可证

本项目采用 **Apache License 2.0**，完整许可证文本见 [LICENSE.txt](LICENSE.txt)。

`samples/extensions` 中的搜索后端模板为接口/协议移植后的独立重写，其接口设计参考 **LX Music Desktop**（Apache-2.0）；来源与许可声明见 [samples/extensions/README.md](samples/extensions/README.md)。具体权利义务以 [LICENSE.txt](LICENSE.txt) 原文为准。
