---
name: publish-green
description: Clean bin/obj and publish MusicPlayer as a self-contained portable folder under bin/Release with a smoke test. Use when asked to compile, package, or release the app as a green folder (绿色文件夹).
---

# 绿色打包

将 MusicPlayer（WPF / .NET 8）重新编译并打包为自包含绿色文件夹。

## 执行

在仓库根目录直接运行脚本（脚本为纯 ASCII，PowerShell 5.1 下稳定；会从自身位置向上查找仓库根目录，目录改名或移动后无需修改）：

```powershell
powershell -ExecutionPolicy Bypass -File ".trae\skills\publish-green\scripts\publish-green.ps1"
```

带版本号打包（推荐，省略则用 csproj 里的默认版本 `0.6`）：

```powershell
powershell -ExecutionPolicy Bypass -File ".trae\skills\publish-green\scripts\publish-green.ps1" -Version 0.6.1
```

`-Version` 会作为 `-p:Version=` 传给 `dotnet publish`，写入程序集元数据；应用启动时从程序集读取该值，所以界面「设置 → 关于 → 软件版本」显示的版本号会自动跟随，不需要手改 UI。

脚本顺序执行：结束运行中的 Debug/Release 实例（进程名从 csproj 的 `AssemblyName` 读取，并覆盖项目 `bin` 目录下的旧实例，包括改名前的 `LyricFlow音律画壁.exe`）→ 删除 `bin`、`obj` → `dotnet publish -c Release [-p:Version=x.y.z]` → 校验发布布局（产物名、无 PDB、无多余语言包）→ 校验并打印内嵌版本号 → 启动 exe 冒烟测试并关闭 → 删除测试产生的运行时文件。应用是单实例（命名 Mutex），如果还有旧实例没关掉，新 exe 会立即 `Shutdown()` 并以 0 退出，冒烟测试会误报 `NOT_RUNNING`，所以这里必须先停掉所有实例。桌面上的旧 exe 副本不在 `bin` 路径下，需手动关闭。

Release 的单文件/压缩/RID/无 PDB/语言包等全部在 `MusicPlayer.csproj` 的 Release `PropertyGroup` 中定义，脚本不再重复传参。

## 关键路径

- 仓库根目录：包含 `musicPlayer.sln` 与 `MusicPlayer\` 的目录
- 工程文件：`MusicPlayer\MusicPlayer.csproj`
- 绿色文件夹：`MusicPlayer\bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\`
- 入口：`publish\LyricFlow.exe`（托管程序集单文件 exe）。文件名由 `MusicPlayer.csproj` Release 组的 `AssemblyName` 决定，改名只改那里，脚本会自动读取并校验。**Release 的 AssemblyName 必须保持 ASCII**：.NET 单文件宿主要用应用名创建解压目录，中文名在部分系统上会导致 `BundleExtractionIOError`（`0x800080A0`）而无法启动；中文产品名放在 `Product` / `AssemblyTitle` 即可
- 同目录必须保留 native DLL（`libSkiaSharp.dll`、`WebView2Loader.dll`、`wpfgfx_cor3.dll`、`D3DCompiler_47_cor3.dll` 等）和 `runtimes\` 子目录；`IncludeNativeLibrariesForSelfExtract=false` 时它们不再打进 exe，而是随 exe 加载。**分发时必须打包整个 publish 目录，不能只拷贝 exe**
- 同目录还会有 3 个 WebView2 XML 文档：`Microsoft.Web.WebView2.Core.xml`、`Microsoft.Web.WebView2.WinForms.xml`、`Microsoft.Web.WebView2.Wpf.xml`。它们是编译/打包产物，运行不需要；保留不影响发布
- 冒烟后清理的运行时文件：`diag.log`、`window_size.log`、`window_state.txt`（均在 exe 同目录）

## 结果判定

以脚本最后输出的 `RESULT=` 为准：

- `RESULT=OK`：全部成功，可交付 publish 目录；同时输出 `STEP=LAYOUT files=N exe=N pdb=N langDirs=N nameOk=True`。通过条件是 `exe=1 pdb=0 langDirs=0 nameOk=True`；`files=N` 只是统计值，随依赖版本变化（当前约 15 个文件：exe + native DLL + 3 个 WebView2 XML + `runtimes\` 下的 WebView2Loader）
- `RESULT=INSTANCE_RUNNING`：按 `AssemblyName` 找到了仍在运行的实例且无法结束（通常是权限不足或多用户会话），手动关闭后重试
- `RESULT=BUNDLE_EXTRACTION_FAILED`：退出码为 `-2147450720`（`0x800080A0`），.NET 单文件宿主无法把 native 库解压到 `%TEMP%\.net`。当前配置已把 native 库放在 exe 同目录（`IncludeNativeLibrariesForSelfExtract=false`），正常不会触发；若出现，检查是否误改回 `true`、`%TEMP%` 写权限/杀软拦截，或改用非单文件发布
- `RESULT=CLEAN_FAILED`：旧 bin/obj 被占用未删净，查残留进程/文件句柄
- `RESULT=PROJECT_NOT_FOUND`：脚本向上未找到 `MusicPlayer\MusicPlayer.csproj`，确认脚本仍位于仓库的 `.trae\skills\` 目录下
- `RESULT=PUBLISH_FAILED`：编译失败，读上方 MSBuild 日志
- `RESULT=EXE_COUNT_BAD`：publish 目录里的 exe 不是恰好 1 个
- `RESULT=NAME_MISMATCH`：exe 名与 csproj 的 `AssemblyName` 不一致
- `RESULT=VERSION_MISMATCH`：传入的 `-Version` 与 exe 内嵌的 ProductVersion 不一致
- `RESULT=PDB_PRESENT` / `RESULT=LANG_PACKS_PRESENT`：布局校验失败，检查 csproj 里 `DebugType`、`SatelliteResourceLanguages` 是否被覆盖
- `RESULT=NATIVE_LIBS_MISSING`：publish 根目录缺少 `libSkiaSharp.dll`、`WebView2Loader.dll` 或 `wpfgfx_cor3.dll`。当前配置必须 `IncludeNativeLibrariesForSelfExtract=false`，native 库要随 exe 同目录分发
- `RESULT=NOT_RUNNING`（附 exit 码）/ `RESULT=STILL_RUNNING`：冒烟测试异常

成功时会额外输出 `STEP=VERSION file=X product=Y`，`product` 即应用界面显示的版本号。

## 注意事项

- 冒烟测试启动 exe 时，沙箱可能拦截应用向系统目录（如输入法日志）的写入并报警，不影响打包判定，以 `RESULT=OK` 为准。
- 如果冒烟测试报 `RESULT=NOT_RUNNING exit=0`，先检查是否有残留实例（单实例 Mutex 会让新进程直接退出），不是签名问题；脚本已尝试按 Debug/Release 进程名清理，权限不足时会报 `INSTANCE_RUNNING`。
- 如果报 `RESULT=BUNDLE_EXTRACTION_FAILED`（`0x800080A0`），是单文件宿主的 native 库解压 I/O 失败，不是签名/MOTW 问题；当前配置已改为 native 库随 exe 同目录（`IncludeNativeLibrariesForSelfExtract=false`），正常不会触发。若出现，先确认没有误改回 `true`，再查 `%TEMP%` 写权限/杀软或改用非单文件发布。
- 当前是“托管程序集单文件 + native 库同目录”：首次启动不再解压 native 库，冷启动不再受 `%TEMP%` 影响；冒烟测试仍等待 12 秒以覆盖冷启动。
- 歌单/曲库/歌词缓存等数据写在 `%LOCALAPPDATA%\LyricFlow`；但运行依赖 exe 同目录的 native DLL 和 `runtimes\`，**不能只拷贝 exe**。`diag.log`、`window_size.log`、`window_state.txt` 也写在 exe 同目录，由脚本在冒烟后清理。`playlists.json` 不在 publish 目录里，不要把它当成本地文件删除。
- 产物名只在 Release 组里改，Debug 编译仍是 `MusicPlayer.exe`，方便日常调试；代码命名空间 `MusicPlayer` 不变，XAML 的 pack URI 由编译器按 `AssemblyName` 自动生成，改产物名不会破坏资源加载。
