# 悬停背景框 0.2s 淡入淡出

## Context

用户要求：所有鼠标悬浮在导航按钮、列表项、各类按钮上出现的背景框，改为「从透明度 0 淡入、鼠标离开后淡出」，时长 0.2s；深色主题下同样从 0 开始淡入；**不改变任何现有颜色**（仍使用原 HoverBrush / AccentSoftBrush / #FEE2E2 等）。

当前所有 hover 背景都是通过 `ControlTemplate.Triggers` 里的 `<Trigger IsMouseOver><Setter TargetName="bd" Property="Background" .../></Trigger>` 瞬间切换，无动画。

## 核心难点与方案

背景设在承载内容的 `bd` Border 上，直接动画 `bd.Opacity` 会让文字/图标一起淡出；且 `HoverBrush` 等是全局共享冻结画刷，动画共享画刷会污染其它控件。

**统一方案**：在每个 hover 模板中新增独立背景层 `hoverBg`（`Opacity="0"`、`IsHitTestVisible="False"`、`Background` 固定为原 hover 色、`CornerRadius` 与原背景一致），用 Trigger 的 `EnterActions/ExitActions + BeginStoryboard + DoubleAnimation(To=1/0, Duration=0:0:0.2)` 只动画该层透明度。内容层保持不透明，颜色一律不动（DynamicResource 自动适配深浅主题）。

布局两种位置规则：
- **基础背景恒为透明**（无交替行/选中态覆盖）的模板：`hoverBg` 放在内容 Border **下方**，透过透明底显示。
- **基础背景可能不透明**（如 ListViewItem 交替行 AltRowBrush、SegmentToggle 常驻 SubtleBrush）的模板：`hoverBg` 放在基础背景**上方、内容下方**，并用 `MultiDataTrigger`（IsMouseOver=True + IsSelected/IsChecked=False）做门控，保持「选中/勾选态优先于 hover」的现有行为不变。

## 动画模式（两处重复使用）

```xml
<Trigger Property="IsMouseOver" Value="True">
    <Trigger.EnterActions>
        <BeginStoryboard>
            <Storyboard>
                <DoubleAnimation Storyboard.TargetName="hoverBg"
                                 Storyboard.TargetProperty="Opacity" To="1" Duration="0:0:0.2" />
            </Storyboard>
        </BeginStoryboard>
    </Trigger.EnterActions>
    <Trigger.ExitActions>
        <BeginStoryboard>
            <Storyboard>
                <DoubleAnimation Storyboard.TargetName="hoverBg"
                                 Storyboard.TargetProperty="Opacity" To="0" Duration="0:0:0.2" />
            </Storyboard>
        </BeginStoryboard>
    </Trigger.ExitActions>
</Trigger>
```

门控版用 `MultiDataTrigger` + `RelativeSource={RelativeSource Self}` 的 IsSelected / IsChecked=False 条件。

## 待修改文件

### MusicPlayer\App.xaml（全局样式）

1. **IconButton**（L62-84）：`bd` Border → `Grid{ hoverBg(CornerRadius=20, HoverBrush) + ContentPresenter }`；IsMouseOver 改动画。
2. **NavButton**（L89-112）：同上，hoverBg 在带 Padding 的透明 Border 之下（覆盖含 padding 全区域）。
3. **PrimaryButton**（L115-138）：`Grid{ bd(AccentBrush 常驻, 保留 IsEnabled=False 时 Opacity=0.5) + hoverBg(AccentHoverBrush) + ContentPresenter }`。
4. **RoundedComboBox 的 ComboBoxItem**（L195-222）：`Grid{ hoverBg(HoverBrush) + bdi(透明底) }`；hoverBg 在下方 → 选中态 AccentSoftBrush 自动盖住 hover（行为不变，无需门控）。
5. **隐式 ListViewItem**（L353-390，即歌曲/专辑/在线列表行）：重构为 `Grid{ bd(背景层, CornerRadius=8) + hoverBg(HoverBrush, 在 bd 上方) + Grid(Margin=Padding){ plain + grid } }`；hover 用 MultiDataTrigger 门控 IsSelected=False，保持选中行悬停仍显示 AccentSoftBrush；保留 IsSelected 触发器与 plain/grid 的 View 切换 DataTrigger。
6. **SortMenuItem**（L538-570）：`Grid{ hoverBg(HoverBrush) + bd(透明底, Padding=10,7) }`；hover 用 **IsHighlighted** 触发器动画（MenuItem 无 IsMouseOver）。
7. **SegmentToggle**（L613-639）：`Grid{ bd(SubtleBrush 常驻) + hoverBg(HoverBrush, 在 bd 上方) + ContentPresenter }`；hover 门控 IsChecked=False，勾选态仍显示 AccentBrush。

### MusicPlayer\MainWindow.xaml（局部模板）

8. **窗口关闭按钮 CloseBtn**（L65-80）：`Grid{ hoverBg(#E5484D) + Path ico }`；保留 ico.Fill=White setter。
9. **歌曲排序按钮 SongsSortBtn**（L273-300）：`Grid{ bd(SubtleBrush 30x30) + hoverBg(HoverBrush) + Path }`。
10. **右键菜单插播/删除**（L349-384）：`Grid{ hoverBg(插播=AccentSoftBrush / 删除=#FEE2E2, CornerRadius=6) + Border(Padding=28,8){TextBlock} }`。
11. **歌单项 plBd**（L638-677）：`Grid{ hoverBg(HoverBrush) + bd(透明底, Padding=10,8){内容} }`；hoverBg 在下方，选中态 AccentSoftBrush 自动盖住（无需门控）。
12. **歌单排序按钮 PlaylistSortBtn**（L740-756）：`Grid{ hoverBg(HoverBrush) + bd(透明 28x28) }`。
13. **专辑卡片**（L878-899）：`Grid{ hoverBg(HoverBrush, CornerRadius=10) + bd(透明底) }`。
14. **返回专辑按钮 BackToAlbumsBtn**（L927-938）：`Grid{ hoverBg(HoverBrush) + bd(透明底, Padding=6) }`。
15. **播放/暂停大按钮**（L1511-1523）：`Grid{ bd(AccentBrush 常驻) + hoverBg(AccentHoverBrush) + ContentPresenter }`。
16. **退出全屏按钮 ExitFullscreenBtn**（L443-461）：`Grid{ bd(SubtleBrush 84x84) + hoverBg(HoverBrush) + Path }`。
17. **播放列表弹窗关闭按钮 PlaylistCloseBtn**（L1618-1634）、**自定义源关闭按钮 CustomSourceCloseBtn**（L1862-1878）：`Grid{ hoverBg(HoverBrush) + bd(透明 32x32){Path} }`。
18. **三个取消/否按钮**（新建歌单 plCancelBd L1761-1768、添加文件夹 cancelBd L1832-1839、确认弹窗 ConfirmNoBtn L1992-1999）：`Grid{ bd(SubtleBrush 常驻) + hoverBg(HoverBrush) + ContentPresenter }`。

### 明确不动（非背景或已有动画）
- 本地/在线 Tab（仅 Foreground 变色）、RoundedComboBox 边框色、ColorSwatch 边框色、滚动条 Thumb（颜色加深非背景）、ToggleSwitch（无 hover 背景）、封面 ArtFullscreenBtn（已有 0.15s 遮罩动画）。

## 验证

1. `dotnet build`（在 MusicPlayer 目录）确认 XAML 编译通过。
2. 运行应用，人工检查：
   - 导航按钮、歌曲列表行、歌单项、专辑卡片、右键菜单、各类图标/关闭按钮：悬停时背景从 0 淡入（0.2s），移开后淡出。
   - 深色模式 + 封面染色下同样从 0 淡入。
   - 选中行/勾选项悬停时保持选中色（AccentSoftBrush / AccentBrush），不被 hover 覆盖。
   - 颜色与改动前一致（无其它颜色变化）。
