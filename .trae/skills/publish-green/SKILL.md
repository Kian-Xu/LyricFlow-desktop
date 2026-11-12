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

脚本顺序执行：结束运行中的 MusicPlayer 进程 → 删除 `bin`、`obj` → `dotnet publish -c Release [-p:Version=x.y.z]` → 校验发布布局（产物名、无 PDB、无多余语言包）→ 校验并打印内嵌版本号 → 启动 exe 冒烟测试并关闭 → 删除测试产生的运行时文件。

Release 的单文件/压缩/RID/无 PDB/语言包等全部在 `MusicPlayer.csproj` 的 Release `PropertyGroup` 中定义，脚本不再重复传参。

## 关键路径

- 仓库根目录：包含 `musicPlayer.sln` 与 `MusicPlayer\` 的目录
- 工程文件：`MusicPlayer\MusicPlayer.csproj`
- 绿色文件夹：`MusicPlayer\bin\Release\net8.0-windows10.0.19041.0\win-x64\publish\`
- 入口：`publish\LyricFlow音律画壁.exe`（单文件，目录内仅此一个文件）。文件名由 `MusicPlayer.csproj` Release 组的 `AssemblyName` 决定，改名只改那里，脚本会自动读取并校验
- 冒烟后清理的运行时文件：`debug.log`、`diag.log`、`playlists.json`、`window_size.log`、`window_state.txt`

## 结果判定

以脚本最后输出的 `RESULT=` 为准：

- `RESULT=OK`：全部成功，可交付 publish 目录；同时输出 `STEP=LAYOUT files=N exe=N pdb=N langDirs=N nameOk=True`，正常应为 `files=1 exe=1 pdb=0 langDirs=0 nameOk=True`
- `RESULT=CLEAN_FAILED`：旧 bin/obj 被占用未删净，查残留进程/文件句柄
- `RESULT=PROJECT_NOT_FOUND`：脚本向上未找到 `MusicPlayer\MusicPlayer.csproj`，确认脚本仍位于仓库的 `.trae\skills\` 目录下
- `RESULT=PUBLISH_FAILED`：编译失败，读上方 MSBuild 日志
- `RESULT=EXE_COUNT_BAD`：publish 目录里的 exe 不是恰好 1 个
- `RESULT=NAME_MISMATCH`：exe 名与 csproj 的 `AssemblyName` 不一致
- `RESULT=VERSION_MISMATCH`：传入的 `-Version` 与 exe 内嵌的 ProductVersion 不一致
- `RESULT=PDB_PRESENT` / `RESULT=LANG_PACKS_PRESENT`：布局校验失败，检查 csproj 里 `DebugType`、`SatelliteResourceLanguages` 是否被覆盖
- `RESULT=NOT_RUNNING`（附 exit 码）/ `RESULT=STILL_RUNNING`：冒烟测试异常

成功时会额外输出 `STEP=VERSION file=X product=Y`，`product` 即应用界面显示的版本号。

## 注意事项

- 冒烟测试启动 exe 时，沙箱可能拦截应用向系统目录（如输入法日志）的写入并报警，不影响打包判定，以 `RESULT=OK` 为准。
- 单文件压缩后首次启动会解压到临时目录，冷启动比普通发布慢，冒烟测试因此等待 12 秒。
- 程序数据写在 `%LOCALAPPDATA%`，不依赖 exe 同目录文件，单文件发布不影响数据路径。
- 产物名只在 Release 组里改，Debug 编译仍是 `MusicPlayer.exe`，方便日常调试；代码命名空间 `MusicPlayer` 不变，XAML 的 pack URI 由编译器按 `AssemblyName` 自动生成，改产物名不会破坏资源加载。
