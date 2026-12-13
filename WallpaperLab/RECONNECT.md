# 动态壁纸功能还原清单（RECONNECT）

本说明用于还原已归档的内置动态壁纸代码（2026-11-07，方案 A：物理分离、不参与编译）。源码已归档到 git tag，工作树只保留本说明；需要时按下列步骤取回并反向操作。
`MusicPlayer\` 工程已无任何壁纸代码引用，可独立开发其他功能。

> **说明（0.9）**：0.9 提供独立的桌面歌词（设置 → 外观 → 桌面歌词）与 Wallpaper Engine 壁纸页（[`Tools/nowplaying-html/`](../Tools/nowplaying-html/)），通过主程序「歌曲信息共享」接口即可在桌面显示封面、歌名与歌词，**无需还原本模块**。本清单仅用于恢复旧版内置动态壁纸功能。

## 归档状态（2026-12）

壁纸功能的全部源码（`Services\`、`WallpaperDefault\`、`Resources\default.lwp` 与 `snapshot\`）已归档到 git tag **`wallpaperlab-archive`**，不再占用工作树。需要恢复或做 diff 时先取回：

```powershell
git checkout wallpaperlab-archive -- WallpaperLab/
```

工作树中只保留本说明文件。

## 目录内容

| 路径 | 说明 |
|---|---|
| `Services\WallpaperService.cs` | 壁纸总入口（Enable/Disable/Update/SetPlaying/RecoverAfterCrash、active.flag 崩溃恢复） |
| `Services\Wallpaper\WallpaperWindow.cs` | 纯 Win32 壁纸窗口：挂 WorkerW/Progman、Z 序置底、延迟 Show、Destroy 后强刷宿主。**勿再使用 WM_SPAWN_WORKER**（本机 spawn 出的 WorkerW 不绘制壁纸、关闭后桌面永久黑） |
| `Services\Wallpaper\WallpaperHost.cs` | STA 线程宿主：WebView2 初始化、ready 握手后 ShowWindowOnce、4s 兜底 Timer（WM_APP_SHOW） |
| `Services\Wallpaper\WallpaperPackageManager.cs` | 壁纸包（.lwp zip）扫描/导入/解压/manifest 解析 |
| `Services\Wallpaper\WallpaperPaths.cs` | 本地数据目录（%LocalAppData%\MusicPlayer\wallpaper） |
| `Services\Wallpaper\WallpaperMessages.cs` | JS↔C# 消息协议常量 |
| `Services\Wallpaper\SpectrumService.cs` | NAudio 频谱采样，仅被壁纸代码使用 |
| `WallpaperDefault\` | 内置壁纸包源文件（index.html/app.js/styles.css/manifest.json） |
| `Resources\default.lwp` | 已打包的内置壁纸包（构建 Target 会自动重打包，可直接复用） |
| `snapshot\` | 剥离前主程序 6 个文件的原样快照，diff 参考用，**勿直接覆盖回主程序** |

## 还原步骤

1. **取回并复制代码回主工程**
   - 先执行 `git checkout wallpaperlab-archive -- WallpaperLab/` 取回归档文件
   - `Services\` 整个目录 → `MusicPlayer\Services\`（含 `Wallpaper\` 子目录）
   - `WallpaperDefault\` → `MusicPlayer\WallpaperDefault\`
   - `Resources\default.lwp` → `MusicPlayer\Resources\`（或让构建 Target 重新生成）

2. **`MusicPlayer\MusicPlayer.csproj`**：在 `</Project>` 前恢复（剥离前位于第 56–67 行）：

   ```xml
     <!-- 内置壁纸包：打包成 .lwp（zip）嵌入，首次运行时解压到本地目录，
          与用户导入的外置包走完全相同的加载路径。源文件位于 WallpaperDefault\，
          每次构建自动重新打包。 -->
     <ItemGroup>
       <EmbeddedResource Include="Resources\default.lwp" LogicalName="default.lwp" />
       <None Remove="WallpaperDefault\**" />
     </ItemGroup>

     <Target Name="PackDefaultWallpaper" BeforeTargets="PrepareForBuild" Condition="Exists('WallpaperDefault\index.html')">
       <MakeDir Directories="Resources" />
       <ZipDirectory SourceDirectory="WallpaperDefault" DestinationFile="Resources\default.lwp" Overwrite="true" />
     </Target>
   ```

   主工程已移除 WebView2 / NAudio 的 `PackageReference`（当前主程序不使用）；恢复壁纸功能时需在 `MusicPlayer.csproj` 中重新加入 `Microsoft.Web.WebView2` 与 `NAudio`。

3. **`MusicPlayer\Models\Track.cs`**：`AppPage` 枚举恢复 `Wallpaper` 值（Online 与 Settings 之间）：
   `public enum AppPage { Songs, Playlists, Albums, Online, Wallpaper, Settings }`

4. **`MusicPlayer\ViewModels\MainViewModel.cs`**（对照 `snapshot\ViewModels\MainViewModel.cs`）：
   - `using MusicPlayer.Services.Wallpaper;`
   - 字段 `private readonly WallpaperService _wallpaper;` + 构造函数中 `_wallpaper = new WallpaperService();`
   - 整个壁纸 region（约 222 行）：`WallpaperEnabled` / `WallpaperPackageItem` / `WallpaperOptionItem` / `WallpaperPackages` / `WallpaperOptions` / `HasNoWallpaperOptions` / `SelectedPackageId` / `RefreshWallpaperPackages` / `BuildWallpaperOptions` / `PushWallpaperOption` / `ImportWallpaperPackage` / `PickWallpaperBackgroundImage` / `TearDownWallpaperForExit` / `RestoreWallpaper`
   - 换歌处：`TrackSwitched?.Invoke();` 前的 `_wallpaper.Update(art, track?.Title, track?.Artist, null, force: true);`（含两行注释）
   - `IsPlaying = isPlaying;` 后的 `_wallpaper.SetPlaying(isPlaying);`
   - `OnLyricChanged` 尾部的去抖 `_wallpaper.Update(...)` 两行
   - `SaveUiState` 的 3 个壁纸键：`wallpaperEnabled` / `wallpaperPackage` / `wallpaperOptions`
   - `LoadAppearanceState` 的壁纸还原块（`wpe` / `wpp` / `wpo`，13 行）
   - 注：`WallpaperService.RecoverAfterCrash()` 的调用点在壁纸 region 内的 `RestoreWallpaper()` 中，随 region 一起恢复即可

5. **`MusicPlayer\MainWindow.xaml`**（对照 `snapshot\MainWindow.xaml`）：
   - 导航栏 `NavWallpaperBtn`（原 383–388 行，位于 Online 与 Settings 按钮之间）
   - `PageWallpaper` 整页 Border（原 1749–1912 行，位于 PageSettings 之前）
   - `App.xaml` 的 `WallpaperIcon` 几何资源**未删除**，无需恢复

6. **`MusicPlayer\MainWindow.xaml.cs`**（对照 `snapshot\MainWindow.xaml.cs`）：
   - `Window_Loaded`：`_vm.RestoreWallpaper();`
   - `Window_Closing`：`_vm.TearDownWallpaperForExit();`
   - 导航元组：`(NavWallpaperBtn, AppPage.Wallpaper, PageWallpaper),`
   - 无动画切换 foreach 列表与 `AnimatePageSwitch` 的 `allPages` 中的 `PageWallpaper`
   - 事件处理器 `ImportWallpaper_Click` / `PickWallpaperBg_Click`

7. **已知遗留（无害）**
   - `%LocalAppData%\LyricFlow\ui-state.json` 可能残留壁纸键，加载时被忽略（0.8.x 旧路径已迁移）
   - `%LocalAppData%\MusicPlayer\wallpaper\` 数据目录仍在，壁纸包可直接复用
   - 若还原后桌面层级异常，优先检查 `AttachToDesktop` 的 Progman 挂载 + `HWND_BOTTOM` 置底逻辑是否完整

## 剥离期间的行为约束

- 壁纸源码以 `wallpaperlab-archive` tag 为准；如需改动壁纸功能，先按本清单取回并还原。
- `snapshot\` 仅用于 diff 参考；主程序这 6 个文件在剥离期间可能继续演进，还原时以当前主程序版本为基底做增量恢复。
