using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.ViewModels;

namespace MusicPlayer
{
    public partial class MainWindow : Window
    {
        private readonly PlaybackService _playback;
        private readonly MainViewModel _vm;
        private bool _isDragging;
        private bool _isLyricsFullscreen;

        // 全屏封面布局：进入/退出过渡动画完成后才响应尺寸变化重定位，
        // 防止过渡动画期间被 SizeChanged 打断
        private bool _coverLayoutReady;
        // 封面动画代次令牌，快速反向时旧动画结束回调自动失效
        private int _coverAnimToken;
        // 全屏封面双图叠层中当前显示的那张（另一张作为下一次换歌的淡入层）
        private System.Windows.Controls.Image? _fullCoverActive;
        // 飞入/飞出期间是否正在逐帧补偿封面圆角（仅在过渡动画期间订阅，结束即退订）
        private bool _coverRadiusSync;

        /// <summary>歌词全屏模式下"正在播放"卡片的背景画刷（按封面取色渐变）。</summary>
        private readonly LinearGradientBrush _lyricsFullscreenBrush = new()
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0.35, 1),
            GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Colors.White, 1) }
        };

        private const string WindowStateFile = "window_state.txt";

        // ---- 系统媒体键（如外接键盘 Fn+F9 = 下一首）----
        // Windows 把媒体键以 WM_APPCOMMAND 交给 shell 转发，不会作为普通 KeyDown 进入 WPF 窗口，
        // 因此必须用 RegisterHotKey 全局注册后接收 WM_HOTKEY。
        private const int WM_HOTKEY = 0x0312;
        private const uint MOD_NOREPEAT = 0x4000;
        private const uint VK_MEDIA_NEXT_TRACK = 0xB0;
        private const uint VK_MEDIA_PREV_TRACK = 0xB1;
        private const uint VK_MEDIA_PLAY_PAUSE = 0xB3;
        private const int HotkeyNextId = 0x5101;
        private const int HotkeyPrevId = 0x5102;
        private const int HotkeyPlayPauseId = 0x5103;
        private IntPtr _hotkeyHwnd;
        private bool _mediaKeysRegistered;

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        public MainWindow()
        {
            InitializeComponent();
            // 全屏歌词模式的背景画刷（初始与 CardBrush 同为白色，外观无差异）。
            NowPlayingCard.Background = _lyricsFullscreenBrush;
            LoadSavedWindowSize();
            // Hide the system title bar (CaptionHeight=0 removes the caption strip and
            // the built-in min/max/close buttons) while keeping the native window
            // border, drop shadow, and the OS maximise/restore animation. GlassFrameThickness
            // = -1 lets DWM draw its default chrome, which is what preserves those effects.
            System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 0,
                GlassFrameThickness = new Thickness(-1),
                UseAeroCaptionButtons = false
            });
            _playback = new PlaybackService();
            _vm = new MainViewModel(_playback);
            DataContext = _vm;
            _vm.PropertyChanged += OnVmPropertyChanged;
            // 进度条：点击任意位置跳转、按住拖动跟随、悬浮时间提示（见下方 Seek_* 处理器）
            SeekSlider.PreviewMouseLeftButtonDown += Seek_PreviewMouseDown;
            SeekSlider.PreviewMouseMove += Seek_PreviewMouseMove;
            SeekSlider.PreviewMouseLeftButtonUp += Seek_PreviewMouseUp;
            SeekSlider.MouseLeave += Seek_MouseLeave;
            SeekSlider.LostMouseCapture += Seek_LostMouseCapture;
            // 外观：主题/强调色/封面染色变化时刷新全局配色
            _vm.AppearanceChanged += ApplyAppearance;
            _vm.CoverColorChanged += OnCoverColorChanged;
            _vm.LyricFontSizeChanged += ApplyLyricFontSize;
            _vm.LyricFontWeightChanged += ApplyLyricFontWeight;
            // 上次关闭前生效的封面色先套用：窗口一出来就是上次的背景色，
            // 等封面真正加载算出的颜色与它一致，避免"先素白、再突然染色"的跳变。
            _coverColor = _vm.SavedCoverTint;
            ApplyAppearance();
            ApplyLyricFontSize();
            ApplyLyricFontWeight();
            ApplyLyricAlignment();
            // 歌词集合被清空重建后，旧容器引用失效，标记让渲染循环重建视觉缓存
            _vm.CurrentLyrics.CollectionChanged += (_, _) =>
            {
                _lyricContainersStale = true;
                _lyricSnapPending = true;
                // 换歌/重解析后旧的行号语义失效，居中行需要按新集合重新判定。
                _lyricAnchorIdx = -1;
                _lyricStartIdx = -1;
            };
            // 播放队列有内容时才占用系统媒体键；队列为空时释放，避免抢占其他应用的媒体键
            _playback.QueueChanged += UpdateMediaKeyRegistration;
            Closed += (_, _) =>
            {
                // 记住上次关闭前的播放列表与当前歌曲（下次启动恢复）
                _vm.SaveSession();
                UnregisterMediaKeys();
                _playback.Dispose();
            };
            // 非全局快捷键（窗口获得焦点时生效；输入框内不拦截）
            PreviewKeyDown += Window_PreviewKeyDown;
            // 全屏歌词模式下窗口尺寸变化时，封面位置即时重算
            NowPlayingCard.SizeChanged += NowPlayingCard_SizeChanged;
            // Compensate for WindowChrome's 8px resize border that pushes maximized
            // content off-screen; recompute the root margin on resize/state change.
            SizeChanged += (_, _) =>
            {
                UpdateMaximizedCompensation();
                LogWindowSize("SizeChanged");
            };
            StateChanged += (_, _) =>
            {
                UpdateMaximizedCompensation();
                LogWindowSize("StateChanged");
            };
            // 底部标题跑马灯的视口宽度随窗口伸缩，视口变化时重算是否需要滑动。
            MarqueeCanvas.SizeChanged += (_, _) => UpdateMarquee();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // Initial volume reflects the player default.
            VolumeSlider.Value = _playback.Volume;
            UpdateModeButtons();
            UpdatePlatformButton();
            UpdateNavButtons();
            UpdateOnlineAvailability();
            SyncTabButtons();
            SyncDelayBoxText();
            EnsureMinSize();
            LogWindowSize("Loaded");
            // 加载已保存的歌单并重新扫描关联文件夹
            await _vm.LoadPlaylistsAsync();
            // 曲目切换动画 & 滚到当前播放行
            _vm.TrackSwitched += () =>
            {
                AnimateTrackChange();
                if (_vm.CurrentPage == AppPage.Songs)
                    Dispatcher.BeginInvoke(new Action(ScrollPlaylistToCurrent),
                        System.Windows.Threading.DispatcherPriority.Loaded);
            };
            // 还原上次关闭前的播放列表与当前歌曲（事件订阅完成后再恢复，界面才会同步刷新）
            await _vm.RestoreSessionAsync();
            // 当前曲目确定后再装载封面：列表可视区就在当前曲目附近
            _vm.StartThumbnailLoading();
            _vm.RestoreWallpaper();   // 按持久化状态恢复动态壁纸（含关闭后再次启动）
            // 首次启动的用户协议（确认过一次后不再出现）
            ShowAgreementIfNeeded();
        }

        // ---- 首次启动的用户协议 ----

        /// <summary>倒计时秒数：到点前确认按钮始终禁用。</summary>
        private const int AgreementCountdownSeconds = 10;

        /// <summary>确认标记文件；存在即代表已同意，后续启动不再弹窗。</summary>
        private static string AgreementFlagPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusicPlayer", "agreement-accepted.txt");

        private DispatcherTimer? _agreementTimer;
        private int _agreementRemaining;
        private bool _agreementReadToEnd;

        /// <summary>首次启动显示协议弹窗：需等倒计时结束且滚动到底部才能确认。</summary>
        private void ShowAgreementIfNeeded()
        {
            try
            {
                if (File.Exists(AgreementFlagPath)) return;
            }
            catch { /* 读取失败按未同意处理 */ }

            _agreementRemaining = AgreementCountdownSeconds;
            _agreementReadToEnd = false;
            WelcomeOverlay.Visibility = Visibility.Visible;
            UpdateAgreementGate();
            // 布局完成后再判断一次：内容短于视口时直接视为"已读到尾部"，
            // 避免窗口很矮/文字很短时永远无法满足条件。
            Dispatcher.BeginInvoke(new Action(UpdateAgreementGate), DispatcherPriority.Loaded);

            _agreementTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _agreementTimer.Tick += (_, _) =>
            {
                _agreementRemaining--;
                if (_agreementRemaining <= 0)
                {
                    _agreementRemaining = 0;
                    _agreementTimer?.Stop();
                }
                UpdateAgreementGate();
            };
            _agreementTimer.Start();
        }

        private void AgreementScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateAgreementGate();

        /// <summary>两个条件都满足时才允许确认：倒计时结束 + 已滚动到底部。</summary>
        private void UpdateAgreementGate()
        {
            if (AgreementScroll.ScrollableHeight <= 0.5
                || AgreementScroll.VerticalOffset >= AgreementScroll.ScrollableHeight - 1)
            {
                _agreementReadToEnd = true;
            }

            bool timeUp = _agreementRemaining <= 0;
            AgreementAcceptBtn.IsEnabled = timeUp && _agreementReadToEnd;

            if (!timeUp && !_agreementReadToEnd)
                AgreementHint.Text = $"请滑动阅读至底部，{_agreementRemaining} 秒后可确认";
            else if (!timeUp)
                AgreementHint.Text = $"已阅读完毕，{_agreementRemaining} 秒后可确认";
            else if (!_agreementReadToEnd)
                AgreementHint.Text = "请滑动阅读至底部后再确认";
            else
                AgreementHint.Text = "";
        }

        private void AgreementAccept_Click(object sender, RoutedEventArgs e)
        {
            _agreementTimer?.Stop();
            _agreementTimer = null;
            WelcomeOverlay.Visibility = Visibility.Collapsed;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AgreementFlagPath)!);
                File.WriteAllText(AgreementFlagPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            }
            catch { /* 写入失败时下次仍会提示，不影响本次使用 */ }
        }

        /// <summary>专辑网格增量加载：滚动接近底部时再放出下一批，
        /// 避免一次性为全部专辑创建 WrapPanel 卡片（启动/首次进入专辑页卡顿）。</summary>
        private void AlbumScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            try
            {
                if (e.ExtentHeight <= 0) return;
                if (e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 320)
                    _vm.LoadMoreAlbums();
            }
            catch { /* 增量加载失败不影响浏览 */ }
        }

        // ---- Window size persistence ----

        /// <summary>Reads the previously saved window size from disk. If the file
        /// doesn't exist (first run) or is invalid, the XAML defaults (1440x870) apply.</summary>
        private void LoadSavedWindowSize()
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, WindowStateFile);
                if (!File.Exists(path)) return; // first run: keep XAML defaults
                var text = File.ReadAllText(path).Trim();
                var parts = text.Split(',');
                if (parts.Length != 2) return;
                if (double.TryParse(parts[0], out double w) && double.TryParse(parts[1], out double h))
                {
                    // Clamp to the window's minimums so a previously-saved smaller size can't bypass them.
                    Width = Math.Max(MinWidth, w);
                    Height = Math.Max(MinHeight, h);
                }
            }
            catch { /* non-fatal */ }
        }

        /// <summary>Saves the current window size for next launch. Called on closing.</summary>
        private void SaveWindowSize()
        {
            try
            {
                var path = Path.Combine(AppContext.BaseDirectory, WindowStateFile);
                File.WriteAllText(path, $"{Width:0.#},{Height:0.#}");
            }
            catch { /* non-fatal */ }
        }

        /// <summary>Enforces the minimum size after layout (catches edge cases where
        /// WindowChrome's resize border allows a slightly smaller client area).</summary>
        private void EnsureMinSize()
        {
            if (Width < MinWidth) Width = MinWidth;
            if (Height < MinHeight) Height = MinHeight;
        }

        private void Window_Closing(object? sender, CancelEventArgs e)
        {
            // Restore the original desktop wallpaper if the dynamic wallpaper was on.
            _vm.TearDownWallpaperForExit();
            SaveWindowSize();
        }

        // ---- Window size logging (for tuning MinWidth/MinHeight) ----

        private static readonly object _sizeLogLock = new();
        private const string SizeLogFile = "window_size.log";

        private void LogWindowSize(string trigger)
        {
            try
            {
                var wa = SystemParameters.WorkArea;
                var line = $"[{DateTime.Now:HH:mm:ss.fff}] {trigger,-12} | State={WindowState,-9} | " +
                           $"WPF={ActualWidth:F0}x{ActualHeight:F0} | " +
                           $"WorkArea={wa.Width:F0}x{wa.Height:F0} | " +
                           $"MinSize={MinWidth}x{MinHeight}";
                lock (_sizeLogLock)
                    File.AppendAllText(Path.Combine(AppContext.BaseDirectory, SizeLogFile), line + Environment.NewLine);
            }
            catch { /* non-fatal */ }
        }

        // ---- Maximized spacing compensation ----

        /// <summary>Compensates for WindowChrome's 8px resize border that, when
        /// maximized, pushes the window rect ~8px past the work area on every side.
        /// We inflate the root margin by the overshoot so the visible spacing between
        /// components and the screen edge matches the windowed (17px) spacing.</summary>
        private void UpdateMaximizedCompensation()
        {
            const double baseMargin = 17;
            if (WindowState != WindowState.Maximized)
            {
                if (RootGrid.Margin.Left != baseMargin)
                    RootGrid.Margin = new Thickness(baseMargin);
                return;
            }

            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                GetWindowRect(hwnd, out var wr);
                var wa = SystemParameters.WorkArea;
                // Overshoot per edge = how far the window rect extends past the work area.
                double left = baseMargin + (wa.Left - wr.Left);
                double top = baseMargin + (wa.Top - wr.Top);
                double right = baseMargin + (wr.Right - wa.Right);
                double bottom = baseMargin + (wr.Bottom - wa.Bottom);
                RootGrid.Margin = new Thickness(
                    Math.Max(baseMargin, left),
                    Math.Max(baseMargin, top),
                    Math.Max(baseMargin, right),
                    Math.Max(baseMargin, bottom));
            }
            catch
            {
                RootGrid.Margin = new Thickness(baseMargin);
            }
        }

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out RECT lpRect);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        // ---- 系统媒体键处理 ----

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var source = PresentationSource.FromVisual(this) as HwndSource;
            if (source == null) return;
            _hotkeyHwnd = source.Handle;
            source.AddHook(MediaKeyWndProc);
            UpdateMediaKeyRegistration();
        }

        /// <summary>队列有曲目时注册媒体键，队列清空时注销。</summary>
        private void UpdateMediaKeyRegistration()
        {
            if (_playback.Queue.Count > 0) RegisterMediaKeys();
            else UnregisterMediaKeys();
        }

        private void RegisterMediaKeys()
        {
            if (_mediaKeysRegistered || _hotkeyHwnd == IntPtr.Zero) return;
            // 三个键全部注册成功才算生效；任何一个被其他应用占用则整体回退
            _mediaKeysRegistered =
                RegisterHotKey(_hotkeyHwnd, HotkeyNextId, MOD_NOREPEAT, VK_MEDIA_NEXT_TRACK) &&
                RegisterHotKey(_hotkeyHwnd, HotkeyPrevId, MOD_NOREPEAT, VK_MEDIA_PREV_TRACK) &&
                RegisterHotKey(_hotkeyHwnd, HotkeyPlayPauseId, MOD_NOREPEAT, VK_MEDIA_PLAY_PAUSE);
        }

        private void UnregisterMediaKeys()
        {
            if (!_mediaKeysRegistered || _hotkeyHwnd == IntPtr.Zero) return;
            UnregisterHotKey(_hotkeyHwnd, HotkeyNextId);
            UnregisterHotKey(_hotkeyHwnd, HotkeyPrevId);
            UnregisterHotKey(_hotkeyHwnd, HotkeyPlayPauseId);
            _mediaKeysRegistered = false;
        }

        private IntPtr MediaKeyWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_HOTKEY)
            {
                switch (wParam.ToInt32())
                {
                    case HotkeyNextId: _vm.Next(); handled = true; break;
                    case HotkeyPrevId: _vm.Previous(); handled = true; break;
                    case HotkeyPlayPauseId: _vm.TogglePlayPause(); handled = true; break;
                }
            }
            return IntPtr.Zero;
        }

        // ---- Custom title bar (window controls) ----

        /// <summary>Drags the window when the user presses on the title bar area;
        /// double-click toggles maximized state.</summary>
        private void TitleBar_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
            if (e.ClickCount >= 2)
            {
                ToggleMaximize();
                return;
            }
            try { DragMove(); } catch { /* ignore if mouse already captured */ }
        }

        private void MinBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void MaxBtn_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

        private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

        private void ToggleMaximize() =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        // Window_StateChanged / UpdateMaximizedLayout removed: with the default
        // WindowStyle the OS sizes the maximized client area to the work area, so
        // the XAML Margin="16" on RootGrid applies uniformly in both states and
        // components keep their spacing from the window edge when maximized.

        private async void AddFolder_Click(object sender, RoutedEventArgs e)
        {
            var (ok, path, createPlaylist, playlistName) = await ShowAddFolderDialogAsync();
            if (!ok) return;

            if (createPlaylist)
            {
                // 创建歌单并扫描
                var playlist = await _vm.AddFolderWithPlaylistAsync(path, playlistName);
                if (playlist != null)
                {
                    _vm.SelectPlaylist(playlist);
                    _vm.CurrentPage = Models.AppPage.Playlists;
                    UpdateNavButtons();
                }
            }
            else
            {
                // 普通添加文件夹（不创建歌单）
                await _vm.AddFolderAsync(path);
                if (_vm.Tracks.Count > 0)
                {
                    _vm.CurrentPage = Models.AppPage.Songs;
                    UpdateNavButtons();
                }
            }
        }

        // ---- 歌单页面事件 ----

        private void Playlist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.DataContext is Models.Playlist pl)
            {
                // 点击已选中的歌单不触发过渡动画
                bool isSamePlaylist = object.ReferenceEquals(_vm.SelectedPlaylist, pl)
                    || string.Equals(_vm.SelectedPlaylist?.Id, pl.Id, StringComparison.Ordinal);
                _vm.SelectPlaylist(pl);
                if (!isSamePlaylist)
                    AnimateContentIn(PlaylistDetailPanel);
            }
        }

        private async void DeletePlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is Models.Playlist pl)
            {
                bool okToDelete = await ShowConfirmAsync(
                    "删除歌单",
                    $"确定要删除歌单「{pl.Name}」吗？\n\n歌单记录将被移除，本地文件不会被删除。",
                    "确定", "取消");
                if (okToDelete)
                    _vm.DeletePlaylist(pl);
            }
        }

        private async void PlaylistDetail_MouseDoubleClick(object sender, RoutedEventArgs e)
        {
            if (PlaylistDetailList.SelectedItem is Models.Track track)
            {
                if (_vm.NeedsOverwriteConfirm(_vm.PlaylistSourceKey)
                    && !await ShowQueueOverwriteConfirmAsync())
                    return;
                await _vm.PlayPlaylistTrackAsync(track);
            }
        }

        private async void RefreshPlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is Models.Playlist pl)
            {
                e.Handled = true; // 阻止冒泡触发外层的歌单选中
                _vm.SelectPlaylist(pl); // 先选中该歌单，刷新后能立即看到结果

                // 加载状态：按钮禁用 + 图标旋转
                btn.IsEnabled = false;
                var rotate = new System.Windows.Media.RotateTransform();
                System.Windows.Shapes.Path? icon = null;
                if (btn.Content is System.Windows.Shapes.Path p)
                {
                    icon = p;
                    icon.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                    icon.RenderTransform = rotate;
                    var spin = new System.Windows.Media.Animation.DoubleAnimation(0, 360,
                        new System.Windows.Duration(TimeSpan.FromSeconds(0.9)))
                    { RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever };
                    rotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, spin);
                }

                try
                {
                    await _vm.RefreshFolderAsync(pl.FolderPath);
                }
                finally
                {
                    // 恢复按钮状态
                    rotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
                    if (icon != null) icon.RenderTransform = null;
                    btn.IsEnabled = true;
                }
            }
        }

        private async void RemoveFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string folderPath)
            {
                bool okToRemove = await ShowConfirmAsync(
                    "移除文件夹",
                    $"确定要移除文件夹「{folderPath}」吗？\n\n该文件夹中的所有歌曲将从播放列表中移除（本地文件不会被删除）。",
                    "确定", "取消");
                if (okToRemove)
                {
                    _vm.RemoveFolder(folderPath);
                }
            }
        }

        private async void Playlist_MouseDoubleClick(object sender, RoutedEventArgs e)
        {
            if (Playlist.SelectedItem is MusicPlayer.Models.Track track)
            {
                // 有过插播操作后，再从其他列表播放需要确认覆盖
                if (_vm.NeedsOverwriteConfirm(_vm.SongListSourceKey)
                    && !await ShowQueueOverwriteConfirmAsync())
                    return;
                await _vm.PlaySongListItemAsync(track);
            }
        }

        // ---- 键盘快捷键（非全局，仅窗口有焦点时生效）----
        // 空格：播放/暂停   Ctrl+Q：上一首   Ctrl+E：下一首
        // Ctrl+↑/↓：音量加/减   Ctrl+S：随机播放开关   Ctrl+R：循环模式
        private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // 输入框内不拦截（空格/字母用于输入，方向键用于编辑光标）
            if (Keyboard.FocusedElement is System.Windows.Controls.TextBox
                or System.Windows.Controls.Primitives.TextBoxBase)
                return;

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

            switch (e.Key)
            {
                case Key.Space when !ctrl:
                    _vm.TogglePlayPause();
                    e.Handled = true; // 阻止触发焦点按钮的默认点击行为
                    break;
                case Key.Q when ctrl:
                    _vm.Previous();
                    e.Handled = true;
                    break;
                case Key.E when ctrl:
                    _vm.Next();
                    e.Handled = true;
                    break;
                case Key.Up when ctrl:
                    _vm.Volume = Math.Min(1.0, _vm.Volume + 0.05);
                    e.Handled = true;
                    break;
                case Key.Down when ctrl:
                    _vm.Volume = Math.Max(0.0, _vm.Volume - 0.05);
                    e.Handled = true;
                    break;
                case Key.S when ctrl:
                    _vm.ToggleShuffle();
                    e.Handled = true;
                    break;
                case Key.R when ctrl:
                    _vm.CycleRepeat();
                    e.Handled = true;
                    break;
                // 键盘/外接键盘媒体键（窗口有焦点时的兜底；全局路径见 WM_HOTKEY）
                case Key.MediaPreviousTrack:
                    _vm.Previous();
                    e.Handled = true;
                    break;
                case Key.MediaNextTrack:
                    _vm.Next();
                    e.Handled = true;
                    break;
                case Key.MediaPlayPause:
                    _vm.TogglePlayPause();
                    e.Handled = true;
                    break;
            }
        }

        // ---- 底部播放栏标题跑马灯：超出视口宽度时匀速往返滑动，两端各停留 1.4s ----
        private void MarqueeTitle_TargetUpdated(object sender, System.Windows.Data.DataTransferEventArgs e) => UpdateMarquee();
        private void MarqueeTitle_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateMarquee();

        private void UpdateMarquee()
        {
            if (MarqueeTitle == null || MarqueeCanvas == null) return;
            var tt = MarqueeTitle.RenderTransform as TranslateTransform;
            if (tt == null) { tt = new TranslateTransform(); MarqueeTitle.RenderTransform = tt; }
            tt.BeginAnimation(TranslateTransform.XProperty, null);
            tt.X = 0;

            // 暂停时不滚动：跑马灯是 RepeatBehavior.Forever 的持续动画，静止画面无需为它保持逐帧合成。
            // 标题位置被网络解析状态占用时（标题已隐藏）同样无需滚动。
            if (!_vm.IsPlaying || _vm.HasOnlineTransportStatus) return;

            MarqueeTitle.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double textW = MarqueeTitle.DesiredSize.Width;
            double viewW = MarqueeCanvas.ActualWidth;
            if (viewW <= 0 || textW <= viewW) return; // 未超出：静止显示

            double offset = textW - viewW + 20; // 尾部留 20px 空隙再回滑
            double slideSec = offset / 28.0;    // 28 px/s 匀速
            var anim = new DoubleAnimationUsingKeyFrames
            {
                RepeatBehavior = RepeatBehavior.Forever,
                AutoReverse = true
            };
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.4))));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(-offset, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.4 + slideSec))));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(-offset, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.4 + slideSec + 1.4))));
            tt.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        private void PlayPause_Click(object sender, RoutedEventArgs e) => _vm.TogglePlayPause();
        private void Next_Click(object sender, RoutedEventArgs e) => _vm.Next();
        private void Previous_Click(object sender, RoutedEventArgs e) => _vm.Previous();

        private void Shuffle_Click(object sender, RoutedEventArgs e)
        {
            _vm.ToggleShuffle();
            UpdateModeButtons();
        }

        private void Repeat_Click(object sender, RoutedEventArgs e)
        {
            _vm.CycleRepeat();
            UpdateModeButtons();
        }

        /// <summary>Tints the shuffle/repeat buttons to show their active state.</summary>
        private void UpdateModeButtons()
        {
            var accent = (Brush)FindResource("AccentBrush");
            var dim = (Brush)FindResource("TextSecondary");
            ShuffleBtn.Foreground = _vm.IsShuffle ? accent : dim;
            RepeatBtn.Foreground = _vm.RepeatMode != RepeatMode.None ? accent : dim;
        }

        // ---- Navigation sidebar ----

        private void Nav_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && Enum.TryParse<AppPage>(btn.Tag as string, out var page))
            {
                bool isSamePage = _vm.CurrentPage == page;
                _vm.Navigate(page);
                // 相同页面不触发过渡动画，只有切换到不同页面才播放淡入淡出 + 滑动
                UpdateNavButtons(animatePages: !isSamePage);
                if (page == AppPage.Songs)
                    Dispatcher.BeginInvoke(new Action(ScrollPlaylistToCurrent),
                        System.Windows.Threading.DispatcherPriority.Loaded);
            }
        }

        // ==================== 导航栏展开/收起 ====================

        private const double NavExpandedWidth = 172;
        private const double NavCollapsedWidth = 72;

        /// <summary>点击切换按钮：展开↔收起导航栏，带宽度与文字透明度渐变动画。</summary>
        private void ToggleNavBtn_Click(object sender, RoutedEventArgs e)
        {
            bool expand = !_vm.IsNavExpanded;
            _vm.IsNavExpanded = expand;
            AnimateNavSidebar(expand);
        }

        /// <summary>动画切换导航栏宽度与所有文字标签透明度。</summary>
        private void AnimateNavSidebar(bool expand)
        {
            double targetW = expand ? NavExpandedWidth : NavCollapsedWidth;
            double targetO = expand ? 1 : 0;
            double targetAngle = expand ? 0 : 180;
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var dur = TimeSpan.FromMilliseconds(250);

            // 宽度动画
            var wAnim = new DoubleAnimation(targetW, dur) { EasingFunction = ease };
            NavSidebar.BeginAnimation(WidthProperty, wAnim);

            // 箭头旋转动画
            var rAnim = new DoubleAnimation(targetAngle, dur) { EasingFunction = ease };
            ToggleNavChevron.RenderTransform.BeginAnimation(RotateTransform.AngleProperty, rAnim);

            // 所有文字标签透明度渐变（包括切换按钮自身的"收起"文字）
            var oAnim = new DoubleAnimation(targetO, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
            foreach (var tb in new TextBlock[] { NavHeaderText, NavSongsText, NavPlaylistsText,
                                                NavAlbumsText, NavOnlineText, NavSettingsText, ToggleNavText })
                tb.BeginAnimation(TextBlock.OpacityProperty, oAnim);
        }

        /// <summary>Scrolls the playlist so the currently-playing row is visible.
        /// No-op when the playlist isn't on screen (e.g. Albums/Settings page).</summary>
        private void ScrollPlaylistToCurrent()
        {
            int idx = _vm.FilteredCurrentIndex;
            if (idx < 0 || idx >= Playlist.Items.Count || !Playlist.IsVisible) return;
            Playlist.ScrollIntoView(Playlist.Items[idx]);
            // Bring into view more reliably for GridView: also scroll the container.
            var container = Playlist.ItemContainerGenerator.ContainerFromIndex(idx) as ListViewItem;
            container?.BringIntoView();
        }

        /// <summary>歌曲列表工具栏：滚动到正在播放的歌曲。</summary>
        private void SongsLocate_Click(object sender, RoutedEventArgs e)
            => ScrollListToTrack(Playlist, _vm.FilteredTracks);

        /// <summary>歌单详情工具栏：滚动到正在播放的歌曲。</summary>
        private void PlaylistLocate_Click(object sender, RoutedEventArgs e)
            => ScrollListToTrack(PlaylistDetailList, _vm.PlaylistTracks);

        /// <summary>把列表滚动到当前播放曲目所在行；列表不可见或曲目不在其中时忽略。</summary>
        private void ScrollListToTrack(ListView list, IList<MusicPlayer.Models.Track> source)
        {
            var track = _vm.CurrentTrack;
            if (track == null || !list.IsVisible) return;

            int idx = MainViewModel.IndexOfTrack(source, track);
            if (idx < 0 || idx >= list.Items.Count) return;

            list.ScrollIntoView(list.Items[idx]);
            // 滚动后先完成布局，容器才会被真正创建，才能进一步精确地滚到整行可见
            list.UpdateLayout();
            if (list.ItemContainerGenerator.ContainerFromIndex(idx) is ListViewItem item)
                item.BringIntoView();
        }

        /// <summary>歌单工具栏：从第一首开始顺序播放整张歌单。</summary>
        private async void PlaylistPlayAll_Click(object sender, RoutedEventArgs e)
            => await _vm.PlayCurrentPlaylistAsync(shuffle: false);

        /// <summary>歌单工具栏：随机播放整张歌单。</summary>
        private async void PlaylistShufflePlay_Click(object sender, RoutedEventArgs e)
            => await _vm.PlayCurrentPlaylistAsync(shuffle: true);

        /// <summary>Highlights the nav button matching the current page (accent + soft
        /// background); resets the others to the dim default. Optionally animates the
        /// corresponding page Border with fade + slide.</summary>
        private void UpdateNavButtons(bool animatePages = false)
        {
            var accent = (Brush)FindResource("AccentBrush");
            var dim = (Brush)FindResource("TextSecondary");
            var accentSoft = (Brush)FindResource("AccentSoftBrush");
            AppPage cur = _vm.CurrentPage;

            Border? toShow = null;
            // 决定要显示的页面 Border
            foreach (var (btn, page, border) in new (Button, AppPage, Border?)[]
            {
                (NavSongsBtn, AppPage.Songs, PageSongs),
                (NavPlaylistsBtn, AppPage.Playlists, PagePlaylists),
                (NavAlbumsBtn, AppPage.Albums, PageAlbums),
                (NavOnlineBtn, AppPage.Online, PageOnline),
                (NavWallpaperBtn, AppPage.Wallpaper, PageWallpaper),
                (NavSettingsBtn, AppPage.Settings, PageSettings)
            })
            {
                bool active = cur == page;
                btn.Foreground = active ? accent : dim;
                btn.Background = active ? accentSoft : Brushes.Transparent;
                if (active && border != null) toShow = border;
            }

            if (animatePages)
                AnimatePageSwitch(toShow);
            else if (toShow != null)
            {
                // 无动画：只保证初始状态正确（启动时第一次调用）。
                // 显示目标页前先清掉可能残留的动画时钟（HoldEnd 时钟会压过本地值）
                foreach (var b in new[] { PageSongs, PagePlaylists, PageAlbums, PageOnline, PageWallpaper, PageSettings })
                    if (b != null)
                    {
                        b.Visibility = (b == toShow) ? Visibility.Visible : Visibility.Collapsed;
                        if (b == toShow)
                        {
                            b.ApplyAnimationClock(UIElement.OpacityProperty, null);
                            b.Opacity = 1;
                            if (b.RenderTransform is TranslateTransform tt)
                            {
                                tt.ApplyAnimationClock(TranslateTransform.XProperty, null);
                                tt.X = 0;
                            }
                        }
                    }
            }
        }

        /// <summary>没有可搜索扩展时隐藏“网络音乐”页及其导航按钮；若当前正停在该页则退回歌曲列表。</summary>
        private void UpdateOnlineAvailability()
        {
            bool available = _vm.HasSearchExtension;
            NavOnlineBtn.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            if (available) return;

            if (_vm.CurrentPage == AppPage.Online)
            {
                _vm.CurrentPage = AppPage.Songs;
                UpdateNavButtons();
            }
            PageOnline.Visibility = Visibility.Collapsed;
        }

        // ---- 动态壁纸页：导入壁纸包 / 选择背景图 ----

        private void ImportWallpaper_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择壁纸包",
                Filter = "壁纸包 (*.lwp;*.zip)|*.lwp;*.zip|所有文件 (*.*)|*.*",
            };
            if (dlg.ShowDialog(this) != true) return;

            if (!_vm.ImportWallpaperPackage(dlg.FileName))
                System.Windows.MessageBox.Show(this,
                    "导入失败：请确认文件是包含 manifest.json 的有效壁纸包（.zip / .lwp）。",
                    "动态壁纸", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }

        private void PickWallpaperBg_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext
                is not MainViewModel.WallpaperOptionItem item) return;

            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择背景图片",
                Filter = "图片 (*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp",
            };
            if (dlg.ShowDialog(this) != true) return;

            _vm.PickWallpaperBackgroundImage(item, dlg.FileName);
        }

        // ---- 渐变动画工具 ----
        private static readonly TimeSpan PageFadeInDur = TimeSpan.FromMilliseconds(280);
        private static readonly TimeSpan PageFadeOutDur = TimeSpan.FromMilliseconds(180);
        private static readonly TimeSpan ContentFadeDur = TimeSpan.FromMilliseconds(240);

        /// <summary>页面切换渐变：旧页淡出+右滑 + 新页淡入+左滑。</summary>
        private void AnimatePageSwitch(Border? targetPage)
        {
            var allPages = new[] { PageSongs, PagePlaylists, PageAlbums, PageOnline, PageWallpaper, PageSettings }
                           .Where(b => b != null).Cast<Border>().ToList();
            if (targetPage == null) return;

            var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
            var sbAll = new System.Windows.Media.Animation.Storyboard();

            bool anyHiding = false;
            foreach (var b in allPages)
            {
                if (b == targetPage) continue;
                if (b.Visibility != Visibility.Visible) continue;
                anyHiding = true;
                // 旧页：淡出 + 向右滑出
                var tt = GetOrCreateTranslate(b);
                var fadeOut = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = b.Opacity, To = 0, Duration = PageFadeOutDur, FillBehavior = FillBehavior.HoldEnd,
                    EasingFunction = easeIn
                };
                var slideOut = new System.Windows.Media.Animation.DoubleAnimation
                {
                    From = 0, To = 8, Duration = PageFadeOutDur, FillBehavior = FillBehavior.HoldEnd,
                    EasingFunction = easeIn
                };
                System.Windows.Media.Animation.Storyboard.SetTarget(fadeOut, b);
                System.Windows.Media.Animation.Storyboard.SetTargetProperty(fadeOut, new PropertyPath(UIElement.OpacityProperty));
                System.Windows.Media.Animation.Storyboard.SetTarget(slideOut, b);
                System.Windows.Media.Animation.Storyboard.SetTargetProperty(slideOut,
                    new PropertyPath("RenderTransform.(TranslateTransform.X)"));
                sbAll.Children.Add(fadeOut);
                sbAll.Children.Add(slideOut);
                // 动画完成后 Collapse，重置变换
                object tag = b;
                sbAll.Completed += (_, __) =>
                {
                    if (ReferenceEquals(tag, b))
                    {
                        // 必须先清掉 HoldEnd 的动画时钟，否则时钟仍占住 Opacity=0，
                        // 后续 UpdateNavButtons 无动画显示本页时本地值不生效（页面"消失"）
                        b.ApplyAnimationClock(UIElement.OpacityProperty, null);
                        tt.ApplyAnimationClock(TranslateTransform.XProperty, null);
                        b.Visibility = Visibility.Collapsed;
                        b.Opacity = 0;
                        tt.X = -10;
                    }
                };
            }

            // 新页：在旧页淡出一半（可选）时淡入
            targetPage.Visibility = Visibility.Visible;
            var ttNew = GetOrCreateTranslate(targetPage);
            ttNew.X = -10;
            targetPage.Opacity = 0;
            var fadeIn = new System.Windows.Media.Animation.DoubleAnimation
            {
                From = 0, To = 1, Duration = PageFadeInDur, FillBehavior = FillBehavior.HoldEnd,
                BeginTime = anyHiding ? TimeSpan.FromMilliseconds(80) : TimeSpan.Zero,
                EasingFunction = easeOut
            };
            var slideIn = new System.Windows.Media.Animation.DoubleAnimation
            {
                From = -10, To = 0, Duration = TimeSpan.FromMilliseconds(340), FillBehavior = FillBehavior.HoldEnd,
                BeginTime = anyHiding ? TimeSpan.FromMilliseconds(80) : TimeSpan.Zero,
                EasingFunction = easeOut
            };
            System.Windows.Media.Animation.Storyboard.SetTarget(fadeIn, targetPage);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(fadeIn, new PropertyPath(UIElement.OpacityProperty));
            System.Windows.Media.Animation.Storyboard.SetTarget(slideIn, targetPage);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(slideIn,
                new PropertyPath("RenderTransform.(TranslateTransform.X)"));
            sbAll.Children.Add(fadeIn);
            sbAll.Children.Add(slideIn);

            // 新页动画结束后，把最终值落到本地属性（清除 HoldEnd 的动画依赖），
            // 否则后续在同一属性上的 Stop 填充动画会回退到 XAML 初始值 0 导致"页面消失"
            object tgt = targetPage;
            sbAll.Completed += (_, __) =>
            {
                if (ReferenceEquals(tgt, targetPage) && targetPage.Visibility == Visibility.Visible)
                {
                    targetPage.ApplyAnimationClock(UIElement.OpacityProperty, null);
                    targetPage.SetCurrentValue(UIElement.OpacityProperty, 1.0);
                    ttNew.ApplyAnimationClock(TranslateTransform.XProperty, null);
                    ttNew.SetCurrentValue(TranslateTransform.XProperty, 0.0);
                }
            };

            sbAll.Begin(this, true);
        }

        private static TranslateTransform GetOrCreateTranslate(UIElement el)
        {
            if (el.RenderTransform is TranslateTransform tt) return tt;
            tt = new TranslateTransform();
            el.RenderTransform = tt;
            el.RenderTransformOrigin = new System.Windows.Point(0, 0.5);
            return tt;
        }

        /// <summary>对 FrameworkElement 执行"内容刷新"的淡入上移动画。</summary>
        private void AnimateContentIn(FrameworkElement el)
        {
            if (el == null) return;
            var tt = el.RenderTransform as TranslateTransform ?? new TranslateTransform();
            el.RenderTransform = tt;
            el.RenderTransformOrigin = new System.Windows.Point(0.5, 1);
            tt.Y = 8;
            el.Opacity = 0;

            var sb = new System.Windows.Media.Animation.Storyboard { FillBehavior = FillBehavior.HoldEnd };
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var fade = new System.Windows.Media.Animation.DoubleAnimation
            { From = 0, To = 1, Duration = ContentFadeDur, EasingFunction = ease };
            var shift = new System.Windows.Media.Animation.DoubleAnimation
            { From = 8, To = 0, Duration = TimeSpan.FromMilliseconds(300), EasingFunction = ease };
            System.Windows.Media.Animation.Storyboard.SetTarget(fade, el);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(fade, new PropertyPath(UIElement.OpacityProperty));
            System.Windows.Media.Animation.Storyboard.SetTarget(shift, el);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(shift,
                new PropertyPath("RenderTransform.(TranslateTransform.Y)"));
            sb.Children.Add(fade);
            sb.Children.Add(shift);
            sb.Begin(el, true);
        }

        /// <summary>切歌视觉反馈：只在底部播放栏的封面做轻微的放大脉冲，
        /// 不对整个页面动 Opacity（之前整页 Opacity 脉冲会造成明显闪烁）。</summary>
        private void AnimateTrackChange()
        {
            // 目标：专辑封面图（位于底部播放栏）。如果不可见（无封面）也不报错。
            FrameworkElement? target = ArtImage;
            if (target == null) return;

            // 准备 ScaleTransform（保证围绕中心点缩放）
            var scale = target.RenderTransform as ScaleTransform;
            if (scale == null)
            {
                scale = new ScaleTransform(1, 1);
                target.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                target.RenderTransform = scale;
            }

            var sb = new System.Windows.Media.Animation.Storyboard();
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            // 轻微放大：1 → 1.05 → 1（总共 420ms），只有 ~5% 的局部放大，柔和不闪
            var sx = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames
            { Duration = TimeSpan.FromMilliseconds(420), FillBehavior = FillBehavior.HoldEnd };
            sx.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1.06,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(140)), ease));
            sx.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(1.0,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(420)), ease));
            System.Windows.Media.Animation.Storyboard.SetTarget(sx, target);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(sx,
                new PropertyPath("RenderTransform.(ScaleTransform.ScaleX)"));
            sb.Children.Add(sx);

            var sy = sx.Clone();
            System.Windows.Media.Animation.Storyboard.SetTarget(sy, target);
            System.Windows.Media.Animation.Storyboard.SetTargetProperty(sy,
                new PropertyPath("RenderTransform.(ScaleTransform.ScaleY)"));
            sb.Children.Add(sy);

            // 结束后把缩放写回到本地值 1，避免残留动画属性
            sb.Completed += (_, __) =>
            {
                target.ApplyAnimationClock(ScaleTransform.ScaleXProperty, null);
                target.ApplyAnimationClock(ScaleTransform.ScaleYProperty, null);
                scale.SetCurrentValue(ScaleTransform.ScaleXProperty, 1.0);
                scale.SetCurrentValue(ScaleTransform.ScaleYProperty, 1.0);
            };

            sb.Begin(target, true);
        }

        private void Album_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.DataContext is AlbumGroup album)
            {
                // 点击已选中的专辑不触发过渡动画
                bool isSameAlbum = object.ReferenceEquals(_vm.SelectedAlbum, album);
                _vm.SelectAlbum(album);
                if (!isSameAlbum)
                    AnimateContentIn(AlbumDetailPanel);
            }
        }

        private void BackToAlbums_Click(object sender, RoutedEventArgs e)
        {
            bool hadSelection = _vm.SelectedAlbum != null;
            _vm.SelectAlbum(null);
            if (hadSelection)
                AnimateContentIn(AlbumGridView);
        }

        private async void AlbumList_MouseDoubleClick(object sender, RoutedEventArgs e)
        {
            if (AlbumList.SelectedItem is MusicPlayer.Models.Track track)
                await _vm.PlayAlbumTrackAsync(track);
        }

        // ---- 排序 ----

        private void SortBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.ContextMenu == null) return;
            var menu = btn.ContextMenu;
            menu.PlacementTarget = btn;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            // 打开前按当前排序条件同步菜单勾选
            if (ReferenceEquals(menu, SongsSortMenu))
                SyncSortMenuChecks(menu, _vm.SongsSortMode);
            else if (ReferenceEquals(menu, PlaylistSortMenu))
                SyncSortMenuChecks(menu, _vm.PlaylistSortMode);
            menu.IsOpen = true;
        }

        private void SongsSortMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi && Enum.TryParse<TrackSortMode>(mi.Tag as string, out var mode))
                _vm.SongsSortMode = mode;
            SyncSortMenuChecks(SongsSortMenu, _vm.SongsSortMode);
        }

        private void PlaylistSortMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem mi && Enum.TryParse<TrackSortMode>(mi.Tag as string, out var mode))
                _vm.PlaylistSortMode = mode;
            SyncSortMenuChecks(PlaylistSortMenu, _vm.PlaylistSortMode);
        }

        private void SortMenu_Closed(object sender, RoutedEventArgs e)
        {
            // 关闭时按当前排序条件恢复勾选（IsCheckable 点击已选中项会临时取消勾选）
            if (ReferenceEquals(sender, SongsSortMenu))
                SyncSortMenuChecks(SongsSortMenu, _vm.SongsSortMode);
            else if (ReferenceEquals(sender, PlaylistSortMenu))
                SyncSortMenuChecks(PlaylistSortMenu, _vm.PlaylistSortMode);
        }

        private static void SyncSortMenuChecks(ContextMenu menu, TrackSortMode mode)
        {
            foreach (var item in menu.Items.OfType<MenuItem>())
                item.IsChecked = Enum.TryParse<TrackSortMode>(item.Tag as string, out var m) && m == mode;
        }

        // ---- 进度条交互：点击跳转 / 拖动 / 悬浮时间提示 ----

        /// <summary>把进度条上的横向坐标换算成时间刻度。两端各留半个滑块宽度，
        /// 与 Track 里 Thumb 的排布范围一致，保证滑块与已播放部分始终对齐。</summary>
        private double SeekValueAt(double x)
        {
            double w = SeekSlider.ActualWidth;
            double min = SeekSlider.Minimum, max = SeekSlider.Maximum;
            if (w <= 0 || max <= min) return min;
            const double thumbWidth = 14;
            double usable = Math.Max(1, w - thumbWidth);
            double ratio = Math.Clamp((x - thumbWidth / 2) / usable, 0, 1);
            return min + (max - min) * ratio;
        }

        // 按下即跳转（点击任意位置），按住移动则持续预览目标位置，松开才真正 Seek。
        private void Seek_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_vm.DurationSeconds <= 0) return;
            _isDragging = true;
            SeekSlider.CaptureMouse();
            double x = e.GetPosition(SeekSlider).X;
            SeekSlider.Value = SeekValueAt(x);
            UpdateSeekTip(x);
            e.Handled = true;
        }

        private void Seek_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            double x = e.GetPosition(SeekSlider).X;
            if (_isDragging) SeekSlider.Value = SeekValueAt(x);
            UpdateSeekTip(x);
        }

        private void Seek_PreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDragging) return;
            _isDragging = false;
            SeekSlider.ReleaseMouseCapture();
            _vm.Seek(TimeSpan.FromSeconds(SeekSlider.Value));
            e.Handled = true;
        }

        /// <summary>拖拽途中意外丢失鼠标捕获（切窗口等）时同样落盘，避免进度条停在"拖拽中"状态。</summary>
        private void Seek_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (!_isDragging) return;
            _isDragging = false;
            _vm.Seek(TimeSpan.FromSeconds(SeekSlider.Value));
        }

        private void Seek_MouseLeave(object sender, MouseEventArgs e)
        {
            if (!_isDragging) SeekTipContent.Visibility = Visibility.Collapsed;
        }

        /// <summary>悬浮提示：显示光标处的目标时间，气泡以光标为中心浮在进度条上方。</summary>
        private void UpdateSeekTip(double x)
        {
            if (_vm.DurationSeconds <= 0)
            {
                SeekTipContent.Visibility = Visibility.Collapsed;
                return;
            }
            SeekTipText.Text = MainViewModel.FormatTime(TimeSpan.FromSeconds(SeekValueAt(x)));
            SeekTipContent.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var tip = SeekTipContent.DesiredSize;
            // 进度条左上角在提示层坐标系里的位置（提示层铺满整个播放条）
            var origin = SeekSlider.TranslatePoint(new Point(0, 0), SeekTipLayer);
            double left = Math.Clamp(origin.X + x - tip.Width / 2, 0,
                Math.Max(0, SeekTipLayer.ActualWidth - tip.Width));
            Canvas.SetLeft(SeekTipContent, left);
            Canvas.SetTop(SeekTipContent, origin.Y - tip.Height - 6);
            SeekTipContent.Visibility = Visibility.Visible;
        }

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.SongListTab))
            {
                SyncTabButtons();
            }
            else if (e.PropertyName == nameof(MainViewModel.IsPlaying))
            {
                // 播放/暂停切换时启停底部标题跑马灯。
                UpdateMarquee();
            }
            else if (e.PropertyName == nameof(MainViewModel.HasOnlineTransportStatus))
            {
                // 网络解析状态占用/让出标题位置时，重新判定跑马灯是否需要滚动。
                UpdateMarquee();
            }
            else if (e.PropertyName == nameof(MainViewModel.SelectedPlatform) ||
                     e.PropertyName == nameof(MainViewModel.SelectedOnlineSource))
            {
                // 音源/平台变化后同步搜索栏的平台按钮文字与可用状态。
                UpdatePlatformButton();
            }
            else if (e.PropertyName == nameof(MainViewModel.Position) && !_isDragging)
            {
                // Keep the seek thumb in sync with playback without fighting a user drag.
                double max = SeekSlider.Maximum;
                double val = _vm.Position.TotalSeconds;
                if (max > 0 && val <= max) SeekSlider.Value = val;
            }
            else if (e.PropertyName == nameof(MainViewModel.AlbumArt))
            {
                ArtImage.Source = _vm.AlbumArt;
                // 全屏模式下换歌：封面交叉渐变 + 背景跟随新封面变色；
                // 非全屏时进入全屏会同步当前封面，这里无需处理。
                if (_isLyricsFullscreen)
                {
                    SwapFullscreenCover(_vm.AlbumArtLarge ?? _vm.AlbumArt, true);
                }
            }
            else if (e.PropertyName == nameof(MainViewModel.IsShuffle) ||
                     e.PropertyName == nameof(MainViewModel.RepeatMode))
            {
                UpdateModeButtons();
                // 随机播放开关会改变播放列表的展示顺序（打乱/恢复）
                if (PlaylistOverlay.IsVisible) _vm.RefreshPlayQueue();
            }
            else if (e.PropertyName == nameof(MainViewModel.CurrentIndex))
            {
                // Keep the playing row scrolled into view. Deferred to Background so
                // the ListView has already applied the new SelectedIndex first.
                Dispatcher.BeginInvoke(new Action(ScrollPlaylistToCurrent),
                    System.Windows.Threading.DispatcherPriority.Background);
            }
            else if (e.PropertyName == nameof(MainViewModel.LyricDelaySeconds))
            {
                // Keep the input box in sync when the slider drives the value.
                if (!LyricDelayBox.IsFocused) SyncDelayBoxText();
            }
            else if (e.PropertyName == nameof(MainViewModel.HasLyrics))
            {
                // 异步歌词解析完成后 HasLyrics 由 false→true，此时启动逐帧循环。
                if (_vm.HasLyrics) StartLyricLoop(); else StopLyricLoop();
            }
            else if (e.PropertyName == nameof(MainViewModel.CurrentTrack))
            {
                // 新曲目：歌词列表在 OnTrackChanged 中重建。重置滚动状态并启动逐帧循环。
                // 播放列表弹窗若正打开，同步刷新：当前曲目恒为第一首（自动续播/切歌同样生效）。
                if (PlaylistOverlay.IsVisible) _vm.RefreshPlayQueue();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    UpdateLyricsPadding();
                    var sv = FindVisualChild<System.Windows.Controls.ScrollViewer>(LyricsBox);
                    if (sv != null)
                    {
                        sv.ScrollToVerticalOffset(0);
                    }
                    // 复位合成变换与偏移缓存，避免从上一首的偏移长距离平滑过来。
                    if (_lyricTransform != null) _lyricTransform.Y = 0;
                    _lyricOffsetY = 0;
                    _lyricTargetY = 0;
                    _itemTops = null;
                    _lyricMetricsDirty = true;
                    _lyricSnapPending = true;
                    _lyricSv = null;
                    _lyricHost = null;
                    _lyricTransform = null;
                    RebuildLyricVisualCache();

                    if (_vm.HasLyrics)
                        StartLyricLoop();
                    else
                        StopLyricLoop();
                }), DispatcherPriority.Loaded);
            }
        }

        // ==================== 歌词全屏模式 ====================

        /// <summary>点击封面切换歌词全屏：非全屏时进入（列表收起、背景随封面变色），
        /// 全屏时返回歌曲列表。</summary>
        private void ArtFullscreenBtn_Click(object sender, RoutedEventArgs e)
            => SetLyricsFullscreen(true);

        private void ExitFullscreenBtn_Click(object sender, RoutedEventArgs e)
            => SetLyricsFullscreen(false);

        /// <summary>进入/退出歌词全屏：左侧歌曲列表列宽动画收起为 0（歌词组件占据
        /// 整个歌曲页），同时卡片背景按当前封面取色渐变过渡；退出时全部还原。</summary>
        private void SetLyricsFullscreen(bool fullscreen)
        {
            if (_isLyricsFullscreen == fullscreen) return;
            _isLyricsFullscreen = fullscreen;
            _vm.SetLyricsFullscreen(fullscreen);
            // 全屏：正文/逐字行左对齐、对唱行右对齐；退出恢复全部居中。
            ApplyLyricAlignment();

            var dur = TimeSpan.FromMilliseconds(420);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            var leftTo = fullscreen ? new GridLength(0, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
            var sepTo = new GridLength(fullscreen ? 0 : 20, GridUnitType.Pixel);

            var leftAnim = new GridLengthAnimation { To = leftTo, Duration = new Duration(dur), EasingFunction = ease };
            var sepAnim = new GridLengthAnimation { To = sepTo, Duration = new Duration(dur), EasingFunction = ease };

            // 进入动画期间禁用尺寸变化重定位，防止打断过渡动画
            _coverLayoutReady = false;

            // 过渡期间冻结歌词重排/逐帧效果，并移除模糊特效（模糊随尺寸变化每帧重绘最耗性能）
            _lyricStabilizing = true;
            SuspendLyricBlur();
            SuspendLyricMask();

            if (fullscreen) SongsListColumn.MinWidth = 0;

            // 若上一次动画尚未结束，先把当前视觉值固化为基础值，避免反向动画跳变。
            FreezeColumnValue(SongsListColumn);
            FreezeColumnValue(SongsSeparatorColumn);
            var leftFrom = SongsListColumn.Width;
            var sepFrom = SongsSeparatorColumn.Width;

            // 封面飞入/飞出（纯变换动画，不触发布局），并返回歌词框的目标边距
            var marginTo = AnimateCoverFullscreen(fullscreen);
            int token = _coverAnimToken;

            // ---- 歌词框"宽度障眼法" ----
            // 过渡期间把歌词框宽度直接设为终值，宽度变化改用 RenderTransform 的
            // TranslateX + ScaleX 模拟。这样歌词内容在整段动画里不再换行、不再重排，
            // 每帧只剩一个合成变换——这是 lrcx 掉帧的根治点。
            var lyricOrigin = LyricsBox.TranslatePoint(new Point(0, 0), NowPlayingCardInner);
            double fromLead = lyricOrigin.X;
            double fromWidth = LyricsBox.ActualWidth;
            double toWidth = 0, toLead = 0;
            bool useWidthTrick = fromWidth > 1;

            if (useWidthTrick)
            {
                // 目标几何：临时切到终态强制一次布局后读取（读取与恢复都在同一事件内完成，
                // 不会产生可见的中间帧），避免手工推算列宽星号分配与卡片宽度。
                SongsListColumn.Width = leftTo;
                SongsSeparatorColumn.Width = sepTo;
                LyricsBox.Margin = marginTo;
                LyricsBox.Width = double.NaN;
                ((FrameworkElement)NowPlayingCard.Parent).UpdateLayout();
                toWidth = LyricsBox.ActualWidth;
                toLead = LyricsBox.TranslatePoint(new Point(0, 0), NowPlayingCardInner).X;

                // 按目标宽度重建行高度量并对齐一次；过渡期宽度恒定，度量不会再失效
                if (RebuildItemMetrics()) SnapLyricOffsetToTarget();

                // 恢复起始列宽：动画从当前视觉值出发；歌词框保持终态几何，靠变换"拉回"起点
                SongsListColumn.Width = leftFrom;
                SongsSeparatorColumn.Width = sepFrom;
                LyricsBox.Margin = marginTo;
                LyricsBox.Width = toWidth > 1 ? toWidth : double.NaN;
                LyricsBox.HorizontalAlignment = HorizontalAlignment.Left;

                if (toWidth > 1)
                {
                    ApplyLyricTransitionTransform(fromLead, toLead, fromWidth, toWidth, dur, ease,
                        () => token == _coverAnimToken);
                }
                else
                {
                    useWidthTrick = false;
                }
            }

            // 列宽 + 占位文字边距由同一 Storyboard 推进（歌词框边距在障眼法下不再参与布局动画）。
            var marginAnimPlaceholder = new ThicknessAnimation(marginTo, dur) { EasingFunction = ease };
            var storyboard = new Storyboard();
            AddStoryboardAnimation(storyboard, leftAnim, SongsListColumn, ColumnDefinition.WidthProperty);
            AddStoryboardAnimation(storyboard, sepAnim, SongsSeparatorColumn, ColumnDefinition.WidthProperty);
            AddStoryboardAnimation(storyboard, marginAnimPlaceholder, PlaceholderText, FrameworkElement.MarginProperty);
            if (!useWidthTrick)
            {
                // 无法测量歌词框几何（无歌词/未布局）时退回普通边距动画
                var marginAnim = new ThicknessAnimation(marginTo, dur) { EasingFunction = ease };
                AddStoryboardAnimation(storyboard, marginAnim, LyricsBox, FrameworkElement.MarginProperty);
            }

            // 动画结束后移除动画并固化终值，避免残留 HoldEnd 动画影响后续布局。
            storyboard.Completed += (_, _) =>
            {
                // 快速反向时旧动画的回调作废，只让最新一代固化
                if (token != _coverAnimToken) return;

                SongsListColumn.BeginAnimation(ColumnDefinition.WidthProperty, null);
                SongsListColumn.Width = leftTo;
                if (!fullscreen) SongsListColumn.MinWidth = 300;
                SongsSeparatorColumn.BeginAnimation(ColumnDefinition.WidthProperty, null);
                SongsSeparatorColumn.Width = sepTo;
                LyricsBox.BeginAnimation(FrameworkElement.MarginProperty, null);
                LyricsBox.Margin = marginTo;
                PlaceholderText.BeginAnimation(FrameworkElement.MarginProperty, null);
                PlaceholderText.Margin = marginTo;

                // 撤掉障眼法变换，恢复自适应宽度（终态宽度与动画中一致，换行不变）
                if (useWidthTrick)
                {
                    LyricsBox.RenderTransform = null;
                    LyricsBox.HorizontalAlignment = HorizontalAlignment.Stretch;
                    LyricsBox.Width = double.NaN;
                }

                // 进入全屏完成：布局稳定后允许尺寸变化重定位，并按当前卡片尺寸重算一次
                // 封面/歌词位置（与动画终值一致，同时固化本地值）
                if (fullscreen)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _coverLayoutReady = true;
                        if (_isLyricsFullscreen)
                            ApplyCoverAutoLayout();
                    }), DispatcherPriority.Loaded);
                }

                // 过渡结束：解除歌词冻结，按最终宽度重建度量并瞬时对齐（模糊由下一帧按距离恢复）。
                ResolveLyricAfterTransition();
            };

            storyboard.Begin(this);
        }

        // ---- 全屏封面：84px → 设计稿基准 400px，随内容区尺寸等比缩放 ----
        private const double CoverSmallSize = 84;
        // 全屏封面的视觉圆角半径（静止态）。飞入/飞出缩放时按比例反向补偿，保证视觉上始终是这么大。
        private const double FullCoverCornerRadius = 10;
        private const double CoverMinSize = 400;      // 封面最小逻辑像素（高度极小时除外，硬底 240）
        private const double CoverFloorSize = 240;    // 高度极小时的封面硬底
        // 设计稿基准：3×130 边距 + 封面 400 + 歌词 600 = 1390；上下对称留白 150，基准高 900
        private const double FsBaseW = 1390;
        private const double FsBaseH = 900;
        private const double FsMargin = 130;
        private const double FsCover = 400;
        private const double FsVMargin = 150;
        private const double FsCoverRatio = FsCover / FsBaseW; // ≈0.2878，大窗口封面占比上限

        /// <summary>全屏布局度量（margin/cover/vMargin 已 Math.Round，LyricsWidth 取余量吸收圆整误差）。
        /// 恒等式：3*Margin + CoverWidth + LyricsWidth = W；放得下时 CoverTop=VMargin 上下对称。
        /// MarginLeft == Gap == MarginRight 恒成立（同一个圆整值）。</summary>
        private readonly struct FullscreenLayout
        {
            public readonly double CoverWidth;
            public readonly double CoverHeight;
            public readonly double MarginLeft;
            public readonly double Gap;
            public readonly double MarginRight;
            public readonly double LyricsWidth;
            public readonly double CoverTop;     // 相对内容行（Row1）顶部
            public readonly double VMargin;
            public FullscreenLayout(double coverWidth, double coverHeight, double marginLeft, double gap,
                double marginRight, double lyricsWidth, double coverTop, double vMargin)
            { CoverWidth = coverWidth; CoverHeight = coverHeight; MarginLeft = marginLeft; Gap = gap;
              MarginRight = marginRight; LyricsWidth = lyricsWidth; CoverTop = coverTop; VMargin = vMargin; }
        }

        /// <summary>按卡片内容区实际尺寸 W/H（已扣标题栏、底部栏、内边距）计算全屏布局。
        /// 三个水平边距始终相等：scale=W/1390、margin=130·scale、cover=400·scale；
        /// cover&lt;400 时锁 400 并等比压缩 margin（歌词≥25%W）；W≥1390 时 cover≤W·0.2878；
        /// vMargin=clamp(150H/900,40,180) 上下对称；高度极小时 cover=max(240,H-2vMargin) 允许跌破 400；
        /// lyrics=W-3margin-cover（最终保底 120）；全部 Math.Round。</summary>
        private static FullscreenLayout ComputeFullscreenLayout(double W, double H)
        {
            double scale = W / FsBaseW;
            double margin0 = FsMargin * scale;
            double cover0 = FsCover * scale;

            // 规则：大窗口封面不超设计稿占比（等比公式天然等于该占比，显式钳制定保险）。
            if (W >= FsBaseW && cover0 > W * FsCoverRatio)
                cover0 = W * FsCoverRatio;
            bool widthLocked = cover0 < CoverMinSize;
            if (widthLocked) cover0 = CoverMinSize;

            // 垂直：上下对称留白 vMargin；放不下时封面让到 max(240, H-2vMargin)。
            double vMargin0 = Math.Clamp(FsVMargin * H / FsBaseH, 40, 180);
            double fitH = H - 2.0 * vMargin0;
            bool heightClipped = cover0 > fitH;
            if (heightClipped) cover0 = Math.Max(CoverFloorSize, fitH);

            // 水平边距：宽度不足封面锁 400 时按比例压缩，预算内为歌词保留 ≥25%W。
            double margin;
            if (widthLocked)
            {
                double lyricsReserve = 0.25 * W;
                double budget = W - cover0 - lyricsReserve;
                double f = margin0 > 0 ? Math.Clamp(budget / (3.0 * margin0), 0, 1) : 0;
                margin = margin0 * f;
            }
            else
            {
                margin = margin0;
            }

            // 圆整。LyricsWidth 取余量保证 3*margin+cover+lyrics=W 精确成立。
            double rMargin = Math.Round(margin);
            double rCover = Math.Round(cover0);
            double rVMargin = Math.Round(vMargin0);

            double lyrics = W - 3.0 * rMargin - rCover;
            // 歌词最终保底 120：继续压缩三个相等边距（不动已受约束的封面）。
            if (lyrics < 120 && rMargin > 0)
            {
                double shrink = Math.Ceiling((120 - lyrics) / 3.0);
                rMargin = Math.Max(0, rMargin - shrink);
                lyrics = W - 3.0 * rMargin - rCover;
            }

            // 顶部偏移：放得下时与底部对称 = vMargin；硬底 240 仍放不下时居中。
            double top = (!heightClipped || fitH >= CoverFloorSize) ? rVMargin : Math.Round((H - rCover) * 0.5);
            if (top < 0) top = 0;

            double dpi = 1;
            try
            {
                if (Application.Current?.MainWindow is Visual v)
                    dpi = VisualTreeHelper.GetDpi(v).PixelsPerDip;
            }
            catch { }
            System.Diagnostics.Debug.WriteLine(
                $"[FullscreenLayout] W={W:F1} H={H:F1} scale={scale:F3} vMargin={rVMargin:F0} fitH={fitH:F1} " +
                $"widthLocked400={widthLocked} heightClipped={heightClipped} " +
                $"margin={rMargin:F0}(x3) C={rCover:F0} lyrics={lyrics:F1} top={top:F0} " +
                $"RasterizationScale={dpi:F2}");

            return new FullscreenLayout(rCover, rCover, rMargin, rMargin, rMargin, lyrics, top, rVMargin);
        }

        /// <summary>最大可能封面逻辑像素：按窗口最大化估算卡片内容区 W/H
        /// （扣 RootGrid 边距/导航列/卡片边框，窗口标题与底部栏约 160，卡片标题栏约 110），
        /// 套同一布局公式推算，供封面高清解码宽度（× RasterizationScale × 1.5）使用。</summary>
        public static double MaxPossibleCoverWidth()
        {
            double workW = SystemParameters.WorkArea.Width;
            double workH = SystemParameters.WorkArea.Height;
            double W = workW - 34 - 172 - 17 - 2;
            double H = workH - 34 - 160 - 110;
            if (W <= 0 || H <= 0) return CoverMinSize;
            return ComputeFullscreenLayout(W, H).CoverWidth;
        }

        /// <summary>瞬时写回全屏封面真实布局尺寸（不做动画）：Border 宽高与圆角 Clip 同步；
        /// 内部双图未设显式尺寸，随父级 Grid 自动填满。resize 与进入动画起始均调用。</summary>
        private void ApplyFullscreenCoverSize(double c)
        {
            FullscreenCover.Width = c;
            FullscreenCover.Height = c;
            if (FullCoverClip != null)
            {
                FullCoverClip.Rect = new Rect(0, 0, c, c);
                // 半径先复位为静止态；随后的起始缩放写入会触发逐帧补偿重新计算
                FullCoverClip.RadiusX = FullCoverCornerRadius;
                FullCoverClip.RadiusY = FullCoverCornerRadius;
            }
        }

        /// <summary>飞入/飞出期间逐帧补偿封面圆角：Clip 的圆角在 RenderTransform 之前生效，
        /// 会随封面一起被缩放——半径固定 10 时，缩到 84px（scale≈0.21）视觉圆角只剩约 2px，
        /// 看起来就是直角。让视觉圆角恒为 FullCoverCornerRadius：本地半径 = 半径 / 当前缩放。</summary>
        private void OnCoverRadiusRendering(object? sender, EventArgs e) => UpdateFullCoverRadius();

        private void UpdateFullCoverRadius()
        {
            if (FullCoverClip == null) return;
            double scale = FullCoverScale.ScaleX;
            double r = scale > 0.01 ? FullCoverCornerRadius / scale : FullCoverCornerRadius;
            FullCoverClip.RadiusX = r;
            FullCoverClip.RadiusY = r;
        }

        private void StartCoverRadiusSync()
        {
            if (_coverRadiusSync) return;
            CompositionTarget.Rendering += OnCoverRadiusRendering;
            _coverRadiusSync = true;
        }

        private void StopCoverRadiusSync()
        {
            if (!_coverRadiusSync) return;
            CompositionTarget.Rendering -= OnCoverRadiusRendering;
            _coverRadiusSync = false;
            // 定格到当前缩放对应的半径（动画已到终值时即静止态半径）
            UpdateFullCoverRadius();
        }

        /// <summary>全屏封面飞入/飞出（纯变换动画，不触发布局）。返回歌词框/占位文字应有的
        /// 目标边距，由调用方的同一个 Storyboard 与列宽一起驱动。</summary>
        private Thickness AnimateCoverFullscreen(bool entering)
        {
            var dur = TimeSpan.FromMilliseconds(420);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            // 原封面位置：小封面与退出按钮互斥占位、位置完全相同；
            // 动画中途快速反向时其中一个可能仍是折叠状态，故取当前可见的那个测量
            var originSrc = ArtFullscreenBtn.IsVisible ? (FrameworkElement)ArtFullscreenBtn : ExitFullscreenBtn;
            var origin = originSrc.TransformToAncestor(NowPlayingCard).Transform(new Point(0, 0));

            // 代次令牌：本次动画结束回调只对最新一代生效，防止快速反向时
            // 旧回调固化旧值、杀掉新动画
            int token = ++_coverAnimToken;

            Func<bool> stillCurrent = () => token == _coverAnimToken;
            Thickness marginTo;
            if (entering)
            {
                // 目标位置必须按"列宽收起后的最终卡片尺寸"计算：此刻卡片 ActualWidth 仍为
                // 旧的窄宽度，父容器（三列 Grid）宽度减去卡片 1px 边框×2 就是最终内容宽 W；
                // 列宽动画不影响行高，内容行高 H 直接读卡片当前的 Row1 实际高度。
                // 若用旧 ActualWidth，飞入结束后重定位会把封面瞬间挪到正确位置，产生割裂跳变。
                var host = (FrameworkElement)NowPlayingCard.Parent;
                double finalW = host.ActualWidth - 2.0;
                double contentH = NowPlayingContentRow.ActualHeight;
                var layout = ComputeFullscreenLayout(finalW, contentH);
                double targetY = NowPlayingHeader.ActualHeight + layout.CoverTop;

                // 先瞬时把封面真实尺寸改为本次目标 C，起始缩放才对应"84px 小封面"；
                // 否则 startScale 会按旧尺寸计算，飞入起点大小错误。
                ApplyFullscreenCoverSize(layout.CoverWidth);
                double startScale = CoverSmallSize / layout.CoverWidth;

                // 小封面隐去；全屏封面以 startScale 缩放（视觉 84px）出现在原位置，再飞入目标位置
                ArtFullscreenBtn.Visibility = Visibility.Collapsed;
                // 进入前同步当前封面（无动画），保证飞入的就是当前歌曲封面
                SwapFullscreenCover(_vm.AlbumArtLarge ?? _vm.AlbumArt, false);
                FullscreenCover.Visibility = Visibility.Visible;
                SetTransformInstant(FullCoverScale, ScaleTransform.ScaleXProperty, startScale);
                SetTransformInstant(FullCoverScale, ScaleTransform.ScaleYProperty, startScale);
                SetTransformInstant(FullCoverTranslate, TranslateTransform.XProperty, origin.X);
                SetTransformInstant(FullCoverTranslate, TranslateTransform.YProperty, origin.Y);
                // 起始缩放对应 84px 小封面，圆角同步按缩放反向补偿（否则视觉上几乎无圆角），
                // 过渡期间逐帧跟随缩放重新计算
                StartCoverRadiusSync();
                UpdateFullCoverRadius();

                AnimateTransformProp(FullCoverScale, ScaleTransform.ScaleXProperty, 1, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverScale, ScaleTransform.ScaleYProperty, 1, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverTranslate, TranslateTransform.XProperty, layout.MarginLeft, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverTranslate, TranslateTransform.YProperty, targetY, dur, ease,
                    completed: StopCoverRadiusSync, isValid: stillCurrent);

                // 歌词：左缘距 = 边距 + 封面C + 间距G（=2*margin+C），右缘距 = margin
                marginTo = new Thickness(layout.MarginLeft + layout.CoverWidth + layout.Gap, 0, layout.MarginRight, 4);
                FadeExitButton(true);
            }
            else
            {
                // 起始缩放按当前真实封面尺寸（动态 C）反算，保证视觉恰好缩回 84px。
                double startScale = CoverSmallSize / FullscreenCover.Width;
                // 缩小时 Clip 圆角会一起缩小，同样逐帧补偿，缩回 84px 时圆角仍与静态小封面一致
                StartCoverRadiusSync();
                UpdateFullCoverRadius();
                // 全屏封面从当前位置飞回原封面位置并缩回 84px；
                // 到位后与退出按钮、小封面做同步互换（标题布局不发生跳变）
                AnimateTransformProp(FullCoverScale, ScaleTransform.ScaleXProperty, startScale, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverScale, ScaleTransform.ScaleYProperty, startScale, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverTranslate, TranslateTransform.XProperty, origin.X, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverTranslate, TranslateTransform.YProperty, origin.Y, dur, ease,
                    () =>
                    {
                        StopCoverRadiusSync();
                        FullscreenCover.Visibility = Visibility.Collapsed;
                        ExitFullscreenBtn.BeginAnimation(OpacityProperty, null);
                        ExitFullscreenBtn.Opacity = 1;
                        ExitFullscreenBtn.Visibility = Visibility.Collapsed;
                        ArtFullscreenBtn.Visibility = Visibility.Visible;
                    }, stillCurrent);

                marginTo = new Thickness(0, 0, 0, 4);
                FadeExitButton(false);
            }

            // 歌词框边距不再单独起动画：由调用方把它并入同一个 Storyboard，
            // 与列宽共用时钟，避免两套动画分别触发布局。
            // 歌词框与"聆听好音乐"占位文字（无歌词曲目）互斥显示，同步应用同一偏移，
            // 保证无歌词曲目进入全屏后文字也移到封面右侧的对应位置。
            return marginTo;
        }

        /// <summary>构造"宽度障眼法"变换：横向以左缘为锚按比例缩放 + 平移。
        /// 起始值对应"真实起始几何"，终值对应"真实终态几何"，全程只走合成层，不触发布局。
        /// 子元素顺序为 [平移, 缩放]：WPF 按顺序相乘，实际表现为"先缩放、再平移"。</summary>
        private void ApplyLyricTransitionTransform(double fromLead, double toLead,
            double fromWidth, double toWidth, TimeSpan dur, IEasingFunction ease, Func<bool> isValid)
        {
            var translate = new TranslateTransform(fromLead - toLead, 0);
            var scale = new ScaleTransform(fromWidth / toWidth, 1);
            var group = new TransformGroup();
            group.Children.Add(translate);
            group.Children.Add(scale);
            LyricsBox.RenderTransformOrigin = new Point(0, 0.5);
            LyricsBox.RenderTransform = group;
            AnimateTransformProp(translate, TranslateTransform.XProperty, 0, dur, ease, isValid: isValid);
            AnimateTransformProp(scale, ScaleTransform.ScaleXProperty, 1, dur, ease, isValid: isValid);
        }

        /// <summary>把动画挂到 Storyboard 的指定目标/属性（同一时钟推进，单帧统一写入）。</summary>
        private static void AddStoryboardAnimation(Storyboard sb, AnimationTimeline anim,
            DependencyObject target, DependencyProperty property)
        {
            sb.Children.Add(anim);
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, new PropertyPath(property));
        }

        /// <summary>全屏封面换图：双图叠层交叉渐变。
        /// active 为当前显示层，inactive 层先装入新封面再淡入，active 同时淡出；
        /// animate=false 时直接瞬时切换（进入全屏时同步当前封面用）。
        /// 动画不指定 From，从各自当前透明度起，快速连续换歌时渐变也能自然接续。</summary>
        private void SwapFullscreenCover(System.Windows.Media.Imaging.BitmapImage? art, bool animate)
        {
            var active = _fullCoverActive ?? FullCoverImageA;
            var incoming = ReferenceEquals(active, FullCoverImageA) ? FullCoverImageB : FullCoverImageA;
            incoming.Source = art;

            if (!animate)
            {
                active.BeginAnimation(OpacityProperty, null);
                incoming.BeginAnimation(OpacityProperty, null);
                active.Opacity = 0;
                incoming.Opacity = 1;
            }
            else
            {
                var fadeDur = TimeSpan.FromMilliseconds(300);
                incoming.BeginAnimation(OpacityProperty, new DoubleAnimation(1, fadeDur));
                active.BeginAnimation(OpacityProperty, new DoubleAnimation(0, fadeDur));
            }

            _fullCoverActive = incoming;
        }

        /// <summary>头部退出按钮的淡入/淡出（200ms）。
        /// 进入：淡入并显示占位；退出：仅视觉淡出、Visibility 保持 Visible 继续占位，
        /// 由封面飞回完成回调（420ms）与小封面同步互换，避免标题两次布局跳变（歌曲名闪现）。</summary>
        private void FadeExitButton(bool visible)
        {
            var fadeDur = TimeSpan.FromMilliseconds(200);
            ExitFullscreenBtn.BeginAnimation(OpacityProperty, null);
            if (visible)
            {
                ExitFullscreenBtn.Opacity = 0;
                ExitFullscreenBtn.Visibility = Visibility.Visible;
                // 进入全屏时退出按钮延迟 0.25 秒开始淡入，让封面飞入动画先落位
                ExitFullscreenBtn.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, fadeDur) { BeginTime = TimeSpan.FromMilliseconds(250) });
            }
            else
            {
                ExitFullscreenBtn.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(1, 0, fadeDur));
            }
        }

        /// <summary>全屏状态下卡片尺寸变化（含最大化/还原）时，按当前卡片尺寸重算封面位置和歌词边距。</summary>
        private void NowPlayingCard_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!_isLyricsFullscreen || !_coverLayoutReady) return;
            ApplyCoverAutoLayout();
        }

        /// <summary>
        /// 按当前卡片内容区域（内层 Grid 宽 / Row1 内容行高，已天然扣除卡片边框、标题栏）
        /// 自动布局全屏封面与歌词；窗口尺寸变化时全部瞬时重算（无动画）。
        /// </summary>
        private void ApplyCoverAutoLayout()
        {
            // 用内层 Grid 与内容行的真实度量，不手工扣减，避免边框/标题栏估算误差。
            double w = NowPlayingCardInner.ActualWidth;
            double h = NowPlayingContentRow.ActualHeight;
            if (w <= 0 || h <= 0) return;

            var layout = ComputeFullscreenLayout(w, h);
            // 封面 Y 坐标以内层 Grid（含标题栏 Row0）为原点：标题栏高 + 内容行内居中偏移。
            double targetY = NowPlayingHeader.ActualHeight + layout.CoverTop;

            // resize 瞬时写回：封面真实尺寸/圆角 Clip 与变换，不做动画避免高亮区漂移。
            ApplyFullscreenCoverSize(layout.CoverWidth);
            SetTransformInstant(FullCoverScale, ScaleTransform.ScaleXProperty, 1);
            SetTransformInstant(FullCoverScale, ScaleTransform.ScaleYProperty, 1);
            SetTransformInstant(FullCoverTranslate, TranslateTransform.XProperty, layout.MarginLeft);
            SetTransformInstant(FullCoverTranslate, TranslateTransform.YProperty, targetY);

            // 歌词/占位文字：左缘距 = 边距 + 封面C + 间距G（=2*margin+C），右缘距 = margin
            var margin = new Thickness(layout.MarginLeft + layout.CoverWidth + layout.Gap, 0, layout.MarginRight, 4);
            LyricsBox.BeginAnimation(MarginProperty, null);
            LyricsBox.Margin = margin;
            PlaceholderText.BeginAnimation(MarginProperty, null);
            PlaceholderText.Margin = margin;
        }

        private static void SetTransformInstant(Animatable target, DependencyProperty prop, double value)
        {
            target.BeginAnimation(prop, null);
            target.SetValue(prop, value);
        }

        /// <summary>对变换属性做平滑动画；先固化当前值避免快速反复切换时跳变，结束后写回本地值。
        /// 可选 completed 回调在终值固化后触发（用于动画到位后的可见性切换）。
        /// isValid：结束回调提交前的代次校验，返回 false（已有更新的动画）时放弃提交。</summary>
        private static void AnimateTransformProp(Animatable target, DependencyProperty prop,
            double to, TimeSpan dur, IEasingFunction ease, Action? completed = null,
            Func<bool>? isValid = null)
        {
            var cur = (double)target.GetValue(prop);
            target.BeginAnimation(prop, null);
            target.SetValue(prop, cur);

            var anim = new DoubleAnimation(cur, to, dur) { EasingFunction = ease };
            // 不能在 Completed 事件内直接提交终值：此时时钟仍占用属性，提交不可靠，
            // 等时钟被清理后属性会回退到动画前的本地值（封面瞬间跳回原位）。
            // 延迟到下一帧再移除时钟并写回终值。
            anim.Completed += (_, _) =>
                target.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (isValid != null && !isValid()) return;
                    target.BeginAnimation(prop, null);
                    target.SetValue(prop, to);
                    // 终值固化核验：确认无 1.0001/0.9999 残留（仅调试输出）
                    System.Diagnostics.Debug.WriteLine($"[CoverTransform] settle {prop.Name} = {to}");
                    completed?.Invoke();
                }), DispatcherPriority.Render);
            target.BeginAnimation(prop, anim);
        }

        /// <summary>移除列宽上的动画并把当前（可能被动画持有的）值固化为基础值。</summary>
        private void FreezeColumnValue(ColumnDefinition column)
        {
            var current = column.Width; // 被动画持有时 GetValue 返回动画当前值
            column.BeginAnimation(ColumnDefinition.WidthProperty, null);
            column.Width = current;
        }

        /// <summary>应用"正在播放"卡片/歌词区背景渐变：与主题、封面染色共用同一套取色逻辑，
        /// 全屏与非全屏表现一致（深色模式下同步变暗）。
        /// 必须与 ThemeService 的画刷切换同帧生效：原先用 400ms 颜色渐变动画，启动/换歌时
        /// 界面背景已瞬间变色、歌词框还在渐变，视觉上就是"慢半拍"。</summary>
        private void ApplyNowPlayingBackground()
        {
            var (top, bottom) = ThemeService.GetNowPlayingBackground();
            var stops = _lyricsFullscreenBrush.GradientStops;
            // 清掉可能残留的旧动画再写基础值，否则新颜色会被动画持有而显示不出来
            stops[0].BeginAnimation(GradientStop.ColorProperty, null);
            stops[1].BeginAnimation(GradientStop.ColorProperty, null);
            stops[0].Color = top;
            stops[1].Color = bottom;
        }

        // ==================== 歌词：Apple Music 风格逐帧滚动 ====================
        //
        // 设计要点：
        //  - 不按"行切换"触发动画，而是用 CompositionTarget.Rendering（rAF）每帧根据
        //    audio.currentTime 计算 currentIndex 和到下一行的进度 p，用 easeInOutSine(p)
        //    插值目标偏移 targetOffsetY，使当前行中心固定在视口 45% 高度。
        //  - 显示偏移 offsetY 用指数阻尼（弹簧）每帧向 targetOffsetY 逼近，避免生硬。
        //  - 每行按"与播放头的距离"动态设置 scale / opacity / blur / 前景色，只更新
        //    transform/opacity/effect，不重建列表。
        //  - 顶部/底部用 OpacityMask 渐变遮罩（XAML 中定义）。
        //  - 拖动歌词时暂停自动跟随，松手回弹到当前时间行；点击某行则 seek 到该行时间。

        /// <summary>缓存每个已生成歌词容器的可写视觉对象，避免每帧 ContainerFromIndex +
        /// FindVisualChild 的可视化树遍历开销。</summary>
        private sealed class LyricItemVisual
        {
            public ListBoxItem Container = null!;
            /// <summary>逐项位移变换：间奏期间把"前一句及以上"整体上移一行，后一句保持原位。</summary>
            public TranslateTransform Translate = null!;
            /// <summary>DataTemplate 根元素（整行内容）。模糊挂在这里，逐字行才能整行同时模糊。</summary>
            public FrameworkElement Content = null!;
            /// <summary>词级歌词宿主（ItemsControl + WrapPanel）；普通 LRC 行为 null。</summary>
            public ItemsControl? WordsHost;
            /// <summary>本行带逐字时间数据（词自身着色，容器前景不参与）。</summary>
            public bool IsWordLine;
            public List<LyricWordVisual> Words = new();
            public bool WordsBuilt;
            /// <summary>本行正处于"逐字播放"状态（用于离开时一次性复位词视觉）。</summary>
            public bool WordActive;
            /// <summary>上一帧更新到的最后一个词索引；用于回退/跳转时复位已经亮过的尾段词。</summary>
            public int WordCursor = -1;
            /// <summary>已经确认写成"全亮终态"的前缀词数。逐字更新只从第一个未落定的词开始，
            /// 跳转/页面切换重建后前缀可能从没写过终态（默认暗色），需要按此补写。</summary>
            public int SettledPrefix;
            /// <summary>抢唱强调度 0..1：本句正在唱时平滑升到 1（满尺寸/满不透明），
            /// 唱完平滑回落到 0，避免开唱/唱完瞬间尺寸突变。</summary>
            public double Emphasis;
            /// <summary>演唱强调权重 0..1：正在唱为 1（满亮、无模糊），唱完在约 0.4s 内
            /// 衰减到 0 再交回距离样式。视图会提前 LEAD 秒开始滚动，若唱完瞬间硬切，
            /// 已离开中心的这一行会突然变暗、变模糊，看起来像颜色突变。</summary>
            public double SingBoost;

            public BlurEffect? Blur;

            // 已应用的值缓存：每帧只写入真正变化的属性，避免无谓的 DP 写入与特效重绘。
            public double AppliedOpacity = double.NaN;
            public double AppliedBlur = double.NaN;   // -1 表示已清除模糊效果
            public double AppliedLift = double.NaN;
            public bool AppliedActive;
            public bool AppliedActiveSet;
            /// <summary>已收敛到"远离播放头"的静态样式，后续每帧直接跳过。</summary>
            public bool IsStatic;
        }

        /// <summary>单个词的视觉缓存：一个 TextBlock，前景用四色标渐变实现软边擦除；
        /// 未唱/唱完的终态直接换成共享的纯色前景。</summary>
        private sealed class LyricWordVisual
        {
            public FrameworkElement Root = null!;       // 词容器 Grid
            public TextBlock Text = null!;              // 词 TextBlock（前景唯一写入点）
            public LyricWordSegment Segment = null!;    // 词级时间数据
            public TranslateTransform Lift = null!;     // 上浮偏移

            /// <summary>前景渐变（RelativeToBoundingBox，横向 0→1）：亮→亮→暗→暗。</summary>
            public GradientStop StopOnStart = null!;    // 亮色起点（固定 0）
            public GradientStop StopOnEnd = null!;      // 亮色终点（前沿 - 半软边）
            public GradientStop StopOffStart = null!;   // 暗色起点（前沿 + 半软边）
            public GradientStop StopOffEnd = null!;     // 暗色终点（固定 1）

            public Brush Gradient = null!;              // 擦除中用渐变
            public Brush ActiveBrush = null!;           // p>=1 的终态纯色（与全局强调色同一实例）
            public Brush InactiveBrush = null!;         // p<=0 的终态纯色（与全局暗色同一实例）
            public Brush? AppliedForeground;            // 已写入的前景实例，避免重复赋值

            public double Width;                        // 词的布局宽度（首次更新时惰性读取）
            public double Height;                       // 词的高度
            public double AppliedLift = double.NaN;
            public double AppliedOnEnd = double.NaN;
            public double AppliedOffStart = double.NaN;
        }

        private readonly List<LyricItemVisual> _lyricVisuals = new();

        // ---- 歌词距离衰减参数（每增加一行）----
        // 只做"变淡 + 模糊"，不随距离缩小（Apple Music 的距离衰减没有缩放）。
        private const double LyricOpacityStep = 0.28, LyricOpacityMin = 0.12;
        private const double LyricBlurStep = 2.8, LyricBlurMax = 13.0;
        // 播放头 ±N 行内才做逐帧效果更新；窗口外的行一次性收敛为静态样式。
        private const int LyricActiveRange = 8;
        // 逐字效果只更新/复位居中行 ±N 行内的句子。
        private const int LyricWordRange = 4;
        // 正在唱的词上浮 3px（负值向上），上浮过渡时长 1s（smootherstep 缓入缓出）。
        private const double LyricWordLiftTarget = -3.0;
        private const double LyricWordLiftRamp = 1.0;

        /// <summary>预算的每行开始/结束时间（秒），与 CurrentLyrics 同索引；
        /// 逐帧循环直接查表，不再每帧取 Time/EndTime。</summary>
        private double[]? _lineStarts;
        private double[]? _lineEnds;
        /// <summary>是否存在时间重叠的对唱行；没有时整段跳过抢唱强调的平滑计算。</summary>
        private bool _hasDuetLines;
        /// <summary>上一帧已经处理过的行窗口 [lo, hi]；窗口外新增的范围只收敛一次。</summary>
        private int _stateLo;
        private int _stateHi = int.MaxValue;

        /// <summary>暂停且位移静止后连续跑了多少帧；超过阈值就停掉逐帧样式重算（播放/seek 自动恢复）。</summary>
        private int _lyricIdleFrames;
        private double _lyricIdlePlayLine = double.NaN;
        /// <summary>已写入的合成偏移，避免每帧无条件写 TranslateTransform.Y。</summary>
        private double _appliedTransformY = double.NaN;
        /// <summary>间奏上移的已应用目标（索引 + 位移），未变化时跳过整表遍历。</summary>
        private int _appliedLiftIndex = int.MinValue;
        private double _appliedLiftValue;
        /// <summary>间奏"前一句上移"的阻尼跟随状态（未处于间奏时为 NaN）。</summary>
        private double _interludeLift = double.NaN;

        private readonly SolidColorBrush _lyricActiveBrush = new(Color.FromRgb(0x4F, 0x46, 0xE5));
        private readonly SolidColorBrush _lyricInactiveBrush = new(Color.FromRgb(0x9A, 0xA0, 0xA6));

        private ScrollViewer? _lyricSv;
        private FrameworkElement? _lyricHost;           // ItemsHost StackPanel
        private TranslateTransform? _lyricTransform;    // 挂在 _lyricHost 上
        private bool _lyricLoopSubscribed;

        private double _lyricOffsetY;       // 当前显示偏移（已平滑）
        private double _lyricTargetY;       // 目标偏移（由播放位置算出）
        private TimeSpan _lyricLastFrameTs = TimeSpan.Zero;
        private double _lyricViewportH;     // 视口高度
        // 各项顶部偏移与高度（含外层 Margin.Top/Bottom）。自动换行后每项高度不等，
        // 废弃固定行高公式 i*lineHeight，改用逐项累加的度量缓存。
        private double[]? _itemTops;
        private double[]? _itemHeights;
        private bool _lyricMetricsDirty = true;
        /// <summary>CurrentLyrics 集合被重建（Clear+Add）后容器全部重新生成，
        /// 即使行数相同旧缓存也已失效，由渲染循环检测此标记并重建。</summary>
        private bool _lyricContainersStale;
        /// <summary>下一次渲染帧把显示偏移直接吸附到目标（不做弹簧过渡）。
        /// 用于启动软件/换歌/歌词异步就绪后首次出图：此时内容还没量完、偏移仍是 0，
        /// 若走弹簧就会看到歌词从列表顶部"滑一下"再到当前行。</summary>
        private bool _lyricSnapPending = true;

        // 抢唱（相邻句时间重叠）支持：
        //  _lyricAnchorIdx = 当前居中行。它不会因为"下一句提前开唱"而前移，
        //                  只有在新一句开始时取"最早一句尚未唱完的行"才切换。
        //  _lyricStartIdx  = 上一次见到的"最新已开始行"索引，用于检测新句开始/seek 跳转。
        private int _lyricAnchorIdx = -1;
        private int _lyricStartIdx = -1;

        // 拖动/点击状态
        private bool _lyricDragging;
        private bool _lyricDragMoved;
        private double _lyricDragStartY;
        private double _lyricDragStartOffset;

        /// <summary>全屏过渡（歌曲列表列宽动画）进行中。此间歌词区宽度每帧变化，
        /// 若照常重建度量/重算滚动/推进逐字，会造成每帧重排 + 模糊特效重绘，明显掉帧。
        /// 因此过渡期间冻结歌词视觉更新并暂时移除模糊特效，动画结束后一次性重建对齐。</summary>
        private bool _lyricStabilizing;

        /// <summary>过渡期间被摘下的歌词区 OpacityMask（渐变遮罩会强制整块歌词区离屏合成）。</summary>
        private Brush? _lyricMaskSuspended;

        private const double LyricCenterRatio = 0.5;    // 当前行中心固定在视口垂直居中处
        private const double LyricTau = 0.167;           // 弹簧时间常数(秒)，约3*tau≈0.5秒收敛
        private DateTime _lyricLastDiag = DateTime.MinValue;

        /// <summary>视口尺寸变化：宽度变化会改变每项换行行数从而改变高度。
        /// 失效度量后等一个低优先级布局帧，再重建度量并用当前播放位置瞬时吸附，
        /// 不做弹簧动画，避免高亮行在 resize（含最大化/还原、全屏列宽动画）后漂移。</summary>
        private void LyricsBox_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateLyricsPadding();
            _lyricMetricsDirty = true;
            _lyricLastFrameTs = TimeSpan.Zero;
            // 全屏过渡中宽度每帧都会变：这里不再逐帧排程重建，等过渡结束统一处理。
            if (_lyricStabilizing) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateLyricsPadding();
                if (_lyricVisuals.Count != LyricsBox.Items.Count)
                    RebuildLyricVisualCache();
                SnapLyricOffsetToTarget();
            }), DispatcherPriority.Background);
        }

        /// <summary>布局更新（容器生成、换行重排）后若度量失效则重建；
        /// 重建成功即按当前时间瞬时对齐一次。正常播放时无布局发生，开销仅为一个 bool 判断。</summary>
        private void LyricsBox_LayoutUpdated(object? sender, EventArgs e)
        {
            // 全屏过渡期间歌词框宽度恒定（宽度用变换模拟），行高不会变，
            // 度量无需重建；统一在过渡结束后由 ResolveLyricAfterTransition 处理。
            if (_lyricStabilizing) return;
            if (!_lyricMetricsDirty || _lyricVisuals.Count == 0) return;
            if (RebuildItemMetrics() && !_lyricDragging)
                SnapLyricOffsetToTarget();
        }

        private void UpdateLyricsPadding()
        {
            var sv = FindVisualChild<System.Windows.Controls.ScrollViewer>(LyricsBox);
            var panel = FindVisualChild<System.Windows.Controls.StackPanel>(LyricsBox);
            if (sv == null || panel == null) return;
            _lyricViewportH = sv.ViewportHeight;
            // 上留白 = 视口 50%（首行中心可达垂直中线），下留白 = 50%（末行中心可达中线）。
            double topPad = _lyricViewportH * LyricCenterRatio;
            double botPad = _lyricViewportH * (1 - LyricCenterRatio);
            panel.Margin = new Thickness(0, topPad, 0, botPad);
        }

        /// <summary>间奏圆点直径（px），需与 XAML 中三个 Ellipse 的 Width/Height 保持一致。</summary>
        private const double InterludeDotDiameter = 9.0;

        private double _interludeDotsY = double.NaN;
        private double _interludeDotsLeft = double.NaN;

        /// <summary>按前后两句的<b>实际渲染坐标</b>求间隙中点，再把圆点摆到该处。
        /// 不依赖视口高/内边距/滚动偏移等推算值，因此无论布局或有隐藏偏移都必然对齐。
        /// 前一句已上移一行、后一句原位，两者中间即视觉间隙中心。</summary>
        private void PositionInterludeDotsToGap(int indexA)
        {
            if (indexA < 0 || indexA + 1 >= _lyricVisuals.Count) return;
            var a = _lyricVisuals[indexA].Content;
            var b = _lyricVisuals[indexA + 1].Content;
            if (a.ActualHeight <= 0 || b.ActualHeight <= 0) return;

            try
            {
                // 前一句底边与后一句顶边的中点（含缩放/位移变换与滚动偏移）。
                var aBottom = a.TranslatePoint(new Point(0, a.ActualHeight), InterludeOverlay);
                var bTop = b.TranslatePoint(new Point(0, 0), InterludeOverlay);
                double y = (aBottom.Y + bTop.Y) * 0.5;
                // 横向也按歌词的实际渲染位置求：间奏浮层铺满整张卡片，而全屏时歌词框
                // 靠左留出了封面宽度（LyricsBox.Margin），所以浮层原点并不等于歌词列左缘。
                // 取行容器的左缘（= 歌词内容左缘）+ 8px（模板 ContentPresenter 的 Padding）
                // - 6px（第一个圆点自带的外边距），圆点左缘即与歌词文字左缘对齐。
                double left = 0;
                if (_isLyricsFullscreen)
                {
                    var rowOrigin = _lyricVisuals[indexA].Container
                        .TranslatePoint(new Point(0, 0), InterludeOverlay);
                    left = rowOrigin.X + 2.0;
                }
                if (double.IsNaN(_interludeDotsY)
                    || Math.Abs(y - _interludeDotsY) > 0.5
                    || Math.Abs(left - _interludeDotsLeft) > 0.5)
                {
                    // 半直径上移，让圆点中心落在两句间隙的中点（尺寸与 XAML 里的 Ellipse 一致）。
                    InterludeDots.Margin = new Thickness(left, y - InterludeDotDiameter * 0.5, 0, 0);
                    _interludeDotsY = y;
                    _interludeDotsLeft = left;
                }
            }
            catch (InvalidOperationException)
            {
                // 可视化树尚未连接（初始化早期），下一帧重试。
            }
        }

        /// <summary>过渡期间摘下歌词区渐变遮罩：OpacityMask 会强制整个歌词区每帧离屏渲染
        /// 再做遮罩混合，是纯渲染浪费。过渡只有几百毫秒，去掉后仅上下渐隐边变硬，几乎无感。</summary>
        private void SuspendLyricMask()
        {
            if (_lyricMaskSuspended != null || LyricsBox.OpacityMask == null) return;
            _lyricMaskSuspended = LyricsBox.OpacityMask;
            LyricsBox.OpacityMask = null;
        }

        private void RestoreLyricMask()
        {
            if (_lyricMaskSuspended == null) return;
            LyricsBox.OpacityMask = _lyricMaskSuspended;
            _lyricMaskSuspended = null;
        }

        /// <summary>全屏过渡开始：临时移除所有行的模糊特效。高斯模糊在元素尺寸每帧变化时
        /// 都要重新栅格化，是过渡期掉帧的主要来源；过渡结束后由逐帧逻辑按距离自动恢复。</summary>
        private void SuspendLyricBlur()
        {
            foreach (var v in _lyricVisuals)
            {
                if (v.Blur == null) continue;
                v.Content.Effect = null;
                v.Blur = null;
                v.AppliedBlur = -1;   // 标记"已清除"，下一帧按新的距离重新判定
            }
        }

        /// <summary>全屏过渡结束：解除歌词冻结，等布局按最终宽度完成后重建度量并瞬时对齐。
        /// 同时清掉上一帧时间戳，避免恢复首帧用过渡期间的累计 dt 造成滚动跳变。</summary>
        private void ResolveLyricAfterTransition()
        {
            RestoreLyricMask();
            _lyricStabilizing = false;
            _lyricMetricsDirty = true;
            _lyricLastFrameTs = TimeSpan.Zero;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateLyricsPadding();
                if (_lyricContainersStale || _lyricVisuals.Count != LyricsBox.Items.Count)
                {
                    _lyricContainersStale = false;
                    RebuildLyricVisualCache();
                }
                if (RebuildItemMetrics())
                    SnapLyricOffsetToTarget();
            }), DispatcherPriority.Background);
        }

        /// <summary>选择变化仅用于维持 SelectedIndex 同步，滚动由逐帧循环接管。</summary>
        private void LyricsBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 滚动已由 CompositionTarget 循环驱动，这里无需额外处理。
        }

        // ---- 逐帧循环 ----

        private void StartLyricLoop()
        {
            if (_lyricLoopSubscribed) return;
            CompositionTarget.Rendering += OnLyricRendering;
            _lyricLoopSubscribed = true;
            _lyricLastFrameTs = TimeSpan.Zero;
        }

        private void StopLyricLoop()
        {
            if (_lyricLoopSubscribed)
            {
                CompositionTarget.Rendering -= OnLyricRendering;
                _lyricLoopSubscribed = false;
            }
        }

        private void OnLyricRendering(object? sender, EventArgs e)
        {
            // 只有完全没有播放曲目时才停止循环；
            // 歌词为空（网络歌曲歌词异步抓取中）时保持订阅空转等待，
            // 否则 HasLyrics 不变（true→true）时循环停止后将永远无法重启。
            if (_vm.CurrentTrack == null)
            {
                StopLyricLoop();
                return;
            }
            var lyrics = _vm.CurrentLyrics;
            if (lyrics == null || lyrics.Count == 0) return;

            // 歌词区不可见（切到其他页面 / 窗口最小化）时跳过全部逐帧工作。
            if (!LyricsBox.IsVisible) return;

            // 全屏过渡期间整体暂停：歌词框宽度已固定，画面只需位图级变换，
            // 逐字擦除、Clip 写入、度量重建全部跳过（过渡结束后统一恢复并对齐）。
            if (_lyricStabilizing) return;

            var sv = _lyricSv ??= FindVisualChild<System.Windows.Controls.ScrollViewer>(LyricsBox);
            if (sv == null) return;

            // 确保内容宿主的平移变换已挂载（挂在 ItemsHost/StackPanel 上，裁切槽固定不动）。
            if (_lyricHost == null)
            {
                _lyricHost = FindVisualChild<StackPanel>(sv) as FrameworkElement;
                if (_lyricHost != null)
                {
                    _lyricTransform = _lyricHost.RenderTransform as TranslateTransform ?? new TranslateTransform();
                    _lyricHost.RenderTransform = _lyricTransform;
                }
            }
            if (_lyricTransform == null) return;

            // 首帧对齐还没完成时先隐藏歌词内容：换歌/启动后容器可能在被测量之前就渲染出来，
            // 若直接显示，会先看到"列表顶部/上一位置"的歌词，下一帧才跳到当前行——
            // 这就是启动后开始播放时"滚动歌词有一个变化的瞬间"的来源。
            if (_lyricSnapPending && _lyricHost != null) _lyricHost.Opacity = 0;

            // 容器缓存按需重建（歌词数变化或集合被重建导致旧容器失效时）。
            if (_lyricContainersStale || _lyricVisuals.Count != lyrics.Count)
            {
                RebuildLyricVisualCache();
                _lyricContainersStale = false;
            }
            if (_lyricVisuals.Count == 0) return;

            // 换行重排后各项高度不等：度量缺失或失效时重建，未测量完则等下一帧。
            if ((_itemTops == null || _lyricMetricsDirty) && !RebuildItemMetrics())
                return;

            // 读取实时播放位置并计算居中行、下一次居中行切换点与过渡进度。
            double playLine = ComputeLyricPlayLine(out int anchorIdx, out int nextIdx, out double q);

            // 目标偏移：使居中行中心（跨行时按真实行高插值）落在视口垂直居中处。
            // 顶部留白 = 0.5 * 视口高（panel.Margin），故偏移 = -内容区中心Y。
            _lyricTargetY = -LyricCenterAt(playLine, anchorIdx, nextIdx);

            // 间奏期间强制把"前一句"锚定到视觉中心：抢唱时 anchor 可能停在更早的
            // 未唱完行上，按 anchor 求偏移会让圆点间隙偏离中心。这里直接接管目标偏移，
            // 等间奏收尾再用 0.35s 把视图滚到后一句，之后恢复正常跟随。
            double curSeconds = _playback.Position.TotalSeconds;
            var interlude = FindActiveInterlude(curSeconds);
            // 宽限期（End 之后 2s）只服务于位移收尾与圆点淡出，位置接管必须严格止于 End：
            // 若把宽限期也算进位置接管，间奏后那一句唱完时的换行会被压到宽限期结束，
            // 然后一帧内跳一整行、"快速追赶"，手感明显快于普通滚动。
            bool interludeLive = interlude != null && curSeconds <= interlude.End;
            if (interludeLive && interlude!.LineIndex >= 0
                && interlude.LineIndex + 1 < _lyricVisuals.Count)
            {
                double aCenter = LyricCenterY(interlude.LineIndex);
                double bCenter = LyricCenterY(interlude.LineIndex + 1);
                if (bCenter - aCenter > 0.5)
                {
                    const double rollLead = 0.35;
                    double rollStart = interlude.End - rollLead;
                    if (curSeconds < rollStart)
                    {
                        _lyricTargetY = -aCenter;
                        // 样式进度也钉在前一句：否则抢唱会让 playLine 停在别的行，
                        // 视觉尺寸与"居中行"对不上。
                        playLine = interlude.LineIndex;
                    }
                    else
                    {
                        double p = Math.Clamp((curSeconds - rollStart) / rollLead, 0, 1);
                        p = p * p * (3 - 2 * p);
                        _lyricTargetY = -aCenter + (aCenter - bCenter) * p;
                        // 位置滚动与字号/亮度缩放用同一条进度：后一句从下方滚入时
                        // 由小到大连续变化，不会先变小、再滚动、最后突然放大。
                        playLine = interlude.LineIndex + p;
                    }
                }
            }

            // 首次出图（启动软件后开始播放 / 换歌 / 歌词异步就绪）：直接吸附到当前行，
            // 不走弹簧，避免"先看到列表顶部或上一位置的歌词、再滑一下到当前行"的瞬间。
            if (_lyricSnapPending)
            {
                _lyricOffsetY = _lyricTargetY;
                _lyricSnapPending = false;
                // 与上面的"隐藏待对齐"配对：位置已就位，同帧恢复显示，不会看到中间态。
                if (_lyricHost != null) _lyricHost.Opacity = 1;
            }

            // 帧间隔 + 指数阻尼（弹簧）平滑逼近目标；拖动时跳过自动跟随。
            var ts = ((RenderingEventArgs)e).RenderingTime;
            if (_lyricLastFrameTs == TimeSpan.Zero) _lyricLastFrameTs = ts;
            double rawDt = (ts - _lyricLastFrameTs).TotalSeconds; // 单位：秒
            _lyricLastFrameTs = ts;
            // 渲染时钟异常保护：窗口长时间不可见（最小化/被遮挡）、DWM 重启或显示器切换后，
            // RenderingTime 可能回退或被重置，此时 rawDt 为负或 0；而弹簧权重
            // k = 1 - exp(-dt/tau) 在 dt=0 时恒为 0，歌词会永远停在旧偏移不再滚动。
            // 异常值一律按标称 60fps 帧间隔兜底，保证恢复播放后滚动能重新推进。
            double dt = rawDt > 0 && rawDt < 0.5 ? rawDt : 1.0 / 60.0;

            if (!_lyricDragging)
            {
                double k = 1 - Math.Exp(-dt / LyricTau); // 帧率无关
                _lyricOffsetY += (_lyricTargetY - _lyricOffsetY) * k;
                // 暂停时位移收敛后直接吸附到目标，避免静止画面继续逐帧微动。
                if (!_vm.IsPlaying && Math.Abs(_lyricTargetY - _lyricOffsetY) < 0.1)
                    _lyricOffsetY = _lyricTargetY;
            }

            // 诊断：每秒打印一次 currentTime 与当前/下一行 time，确认单位均为秒。
            if ((DateTime.Now - _lyricLastDiag).TotalSeconds >= 1.0)
            {
                _lyricLastDiag = DateTime.Now;
                var pos = _playback.Position;
                DiagLog.Log("Lyric",
                    $"currentTime={pos.TotalSeconds:F3}s  " +
                    $"anchor[{anchorIdx}].time={lyrics[anchorIdx].Time.TotalSeconds:F3}s  " +
                    $"next[{nextIdx}].time={lyrics[nextIdx].Time.TotalSeconds:F3}s  " +
                    $"q={q:F3} dt={dt * 1000:F1}ms");
            }

            // 固定 ScrollViewer 真实偏移为 0，所有位移由合成变换承担。
            if (Math.Abs(sv.VerticalOffset) > 0.01)
                sv.ScrollToVerticalOffset(0);

            // 偏移变化小于 0.02px 时不必写回合成变换（弹簧收敛后可以整段跳过）。
            if (double.IsNaN(_appliedTransformY) || Math.Abs(_lyricOffsetY - _appliedTransformY) > 0.02)
            {
                _lyricTransform.Y = _lyricOffsetY;
                _appliedTransformY = _lyricOffsetY;
            }

            // ---- 间奏等待：前一句上移一行、后一句原位不动，两句间隙中央显示呼吸圆点 ----
            int liftLastIdx = -1;
            double liftValue = 0;
            double liftRatio = 0;
            if (interludeLive && interlude!.LineIndex >= 0
                && interlude.LineIndex + 1 < _lyricVisuals.Count)
            {
                double aCenter = LyricCenterY(interlude.LineIndex);
                double bCenter = LyricCenterY(interlude.LineIndex + 1);
                double rowGap = bCenter - aCenter;
                if (rowGap > 0.5)
                {
                    // 阶段一：唱完后先静止 hold 秒（避免唱完立刻上滚），
                    // 再按"普通换行"的同一套运动上移一整行：0.35s 内 smoothstep 推进目标，
                    // 实际位移用同一个指数阻尼跟随（tau = LyricTau），所以起速、走位与收尾
                    // 和普通滚动完全一致。
                    // 阶段二（下一句开始前的滚动）：把"前一句及以上"固定在上一行，全局偏移从
                    // "前一句居中"滚到"后一句居中"，位移随之回正为 0；于是后一句独自滚入焦点。
                    GetInterludeTiming(interlude, out double hold, out double move);
                    double ramp = Math.Clamp((curSeconds - interlude.Start - hold) / move, 0, 1);
                    ramp = ramp * ramp * (3 - 2 * ramp);
                    double targetLift = -rowGap * ramp;
                    if (double.IsNaN(_interludeLift) || _lyricDragging)
                    {
                        // 刚进入间奏（或 seek 进来）：直接就位，避免从 0 追一段距离。
                        _interludeLift = targetLift;
                    }
                    else
                    {
                        _interludeLift += (targetLift - _interludeLift) * (1 - Math.Exp(-dt / LyricTau));
                        if (!_vm.IsPlaying && Math.Abs(targetLift - _interludeLift) < 0.1)
                            _interludeLift = targetLift;
                    }
                    liftValue = Math.Clamp(_interludeLift, -rowGap, 0);
                    // 拖动/seek 到别处时偏移可能远离前一句；位移限制在 [一行, 0] 内，
                    // 避免把这段列表反向推下去。
                    liftValue = Math.Max(liftValue, -aCenter - rowGap - _lyricOffsetY);
                    liftLastIdx = interlude.LineIndex;
                    liftRatio = Math.Min(1.0, Math.Abs(liftValue) / rowGap);
                }
            }
            else if (interlude != null && interlude.LineIndex >= 0
                && interlude.LineIndex + 1 < _lyricVisuals.Count)
            {
                // 已过 End（仍在宽限期内）：位置接管已经交回正常换行逻辑，这里只剩
                // "前一句及以上"的位移补偿自然回正——补偿量随弹簧把全局偏移推到后一句
                // 而趋于 0，全程连续、不会在 End 瞬间跳一下。
                // 一旦全局偏移越过 -bCenter（正常换行开始），补偿量变正，夹到 0，
                // 避免把前一句反向往下推。
                double aCenter = LyricCenterY(interlude.LineIndex);
                double bCenter = LyricCenterY(interlude.LineIndex + 1);
                double rowGap = bCenter - aCenter;
                if (rowGap > 0.5)
                {
                    liftValue = Math.Clamp(-aCenter - rowGap - _lyricOffsetY, -rowGap, 0);
                    liftLastIdx = interlude.LineIndex;
                    liftRatio = Math.Min(1.0, Math.Abs(liftValue) / rowGap);
                }
                _interludeLift = double.NaN;
            }
            else
            {
                // 不在间奏：清空阻尼状态，下一次间奏从静止开始。
                _interludeLift = double.NaN;
            }
            ApplyLyricLifts(liftLastIdx, liftValue);
            UpdateInterludeDots(curSeconds, interlude);

            // 逐行更新 opacity / blur / 前景色 / 逐字擦除（只改属性，不重建）。
            // 暂停时也要执行一次：启动后尚未播放时若完全跳过，距离模糊要等到开始播放
            // 才出现。做法是先让样式收敛若干帧（Emphasis/逐字冻结需要少量帧），
            // 之后暂停且位移静止就不再逐帧重算，省 CPU/GPU；seek 会改变 playLine，
            // 节流计数随之归零并自动恢复更新。
            // 全屏过渡期间跳过：歌词区宽度每帧变化会强制模糊特效与裁剪逐帧重绘（大开销），
            // 保持过渡前的样式即可；滚动跟随仍然保留，居中行不会偏移。
            if (!_lyricStabilizing)
            {
                bool pausedSettled = !_vm.IsPlaying && !_lyricDragging
                    && Math.Abs(_lyricTargetY - _lyricOffsetY) < 0.001;
                if (pausedSettled)
                {
                    if (Math.Abs(playLine - _lyricIdlePlayLine) > 0.002) _lyricIdleFrames = 0;
                    if (_lyricIdleFrames < 24)
                    {
                        _lyricIdleFrames++;
                        _lyricIdlePlayLine = playLine;
                        UpdateLyricLineStates(playLine, dt, anchorIdx, liftLastIdx, liftRatio, interlude);
                    }
                }
                else
                {
                    _lyricIdleFrames = 0;
                    UpdateLyricLineStates(playLine, dt, anchorIdx, liftLastIdx, liftRatio, interlude);
                }
            }
        }

        /// <summary>按每行与居中行的连续距离更新视觉属性。距离越大：变暗、模糊。
        /// 抢唱：邻近句子的时间可以重叠，"正在唱的句子"（可能多句）与居中行都保持
        /// 满不透明/无模糊，且逐字擦除同时对它们生效；等这些句子都唱完、
        /// 居中行前移后，它们才重新按距离变暗、变模糊。
        /// 性能约束：Gaussian Blur 的每帧重绘是 GPU 3D 占用的主要来源，因此
        /// 1) 只对播放头附近有限行数做逐帧更新；远处行一次性收敛为静态样式后跳过；
        /// 2) 模糊半径随行距线性增长并封顶（而不是超过若干行就清零）；
        /// 3) 每项缓存已应用值，仅在数值实际变化时才写入属性。</summary>
        private void UpdateLyricLineStates(double playLine, double dt, int anchorIdx,
            int liftLastIdx, double liftRatio, LyricInterlude? interlude)
        {
            int count = _lyricVisuals.Count;
            if (count == 0) return;

            var lyrics = _vm.CurrentLyrics;
            // 逐字擦除进度用的精确播放时间（只读一次属性）
            double curT = _playback.Position.TotalSeconds;

            // 逐帧窗口：播放头 ±activeRange，两端夹到行范围。窗口外的行只在
            // "离开窗口"的那一帧收敛一次静态样式，不再参与每帧计算。
            int lo = (int)Math.Floor(playLine) - LyricActiveRange;
            int hi = (int)Math.Ceiling(playLine) + LyricActiveRange;
            if (lo < 0) lo = 0;
            if (hi > count - 1) hi = count - 1;

            if (_stateLo <= _stateHi)
            {
                int oldHi = Math.Min(_stateHi, count - 1);
                for (int i = _stateLo; i <= oldHi && i < lo; i++) ConvergeStatic(i);
                for (int i = Math.Max(_stateLo, hi + 1); i <= oldHi; i++) ConvergeStatic(i);
            }
            _stateLo = lo;
            _stateHi = hi;

            for (int i = lo; i <= hi; i++)
            {
                var v = _lyricVisuals[i];
                if (v.Container == null) continue;

                // 行起止时间优先用预算表（重建歌词/尺寸时生成），避免每帧取 Time/EndTime。
                double lineStart = 0, lineEnd = double.MaxValue;
                if (_lineStarts != null && _lineEnds != null && i < _lineStarts.Length)
                {
                    lineStart = _lineStarts[i];
                    lineEnd = _lineEnds[i];
                }
                else if (i < lyrics.Count)
                {
                    lineStart = lyrics[i].Time.TotalSeconds;
                    lineEnd = LyricLineEndSeconds(lyrics, i);
                }
                bool singing = false;
                if (i < lyrics.Count)
                {
                    // 间奏期间前一句把"唱完"的时刻延后到静止期结束：唱完后先保持满亮
                    // 静止一会儿，等开始上移时再随位移平滑变暗，不会一亮一暗地突跳。
                    if (interlude != null && i == interlude.LineIndex)
                    {
                        GetInterludeTiming(interlude, out double aHold, out _);
                        lineEnd = Math.Min(lineEnd, interlude.Start + aHold);
                    }
                    // 该句此刻正在唱（抢唱时可能同时有多句为 true）
                    singing = curT >= lineStart && curT < lineEnd;
                }
                bool isAnchor = i == anchorIdx;

                // 逐字效果：句未唱完时每帧按时间推进；唱完后继续按"终态"收敛
                // （全亮+上浮），直到居中行离开它才复位，这样"抢唱时上一句保持亮色、
                // 微升不动"。不在唱完后加"冻结"闸门：那会让终态只写一次，若那一帧
                // 恰好有词还没完成布局（宽高未测量）或中途被重置，残留在擦除中途的
                // 渐变就再也补不上，表现为"概率性没刷完"。
                if (v.IsWordLine && i < lyrics.Count)
                {
                    double distToView = Math.Abs(i - playLine);
                    bool inWindow = singing || distToView <= LyricWordRange;
                    if (inWindow)
                    {
                        if (!v.WordsBuilt) BuildWordVisuals(v);
                        if (v.WordsBuilt)
                        {
                            bool beforeEnd = curT <= lineEnd + 0.05;
                            UpdateWordAnimations(v, curT, !beforeEnd);
                            v.WordActive = true;
                        }
                    }
                    else if (v.WordActive)
                    {
                        ResetWordVisuals(v);
                        v.WordActive = false;
                    }
                }

                double dist = i - playLine;
                // 间奏上移的行按"上移量/行距"折算成额外的行距：前一句从小数距离平滑
                // 过渡到距离 1（变暗、缩小），并在后一句滚入焦点的整个过程中保持距离 1，
                // 不会因为居中行前移而重新变亮。
                if (i <= liftLastIdx) dist -= liftRatio;
                double abs = dist < 0 ? -dist : dist;

                // 抢唱强调度：本句自身演唱区间（XML 的 start/end）内目标为满不透明，
                // 离开区间目标回 0。用帧率无关的指数平滑逼近，开唱/唱完都不会突变；
                // 居中行本身不加强调，仍按距离样式。没有时间重叠的对唱行时整段跳过。
                if (!_hasDuetLines)
                {
                    v.Emphasis = 0;
                }
                else
                {
                    double emphTarget = (singing && !isAnchor) ? 1.0 : 0.0;
                    if (abs > LyricActiveRange)
                    {
                        v.Emphasis = 0; // 远处直接收敛，不可见
                    }
                    else if (Math.Abs(emphTarget - v.Emphasis) < 0.005)
                    {
                        v.Emphasis = emphTarget;
                    }
                    else
                    {
                        double kEmph = 1 - Math.Exp(-dt / 0.16);
                        v.Emphasis += (emphTarget - v.Emphasis) * kEmph;
                    }
                }

                v.IsStatic = false;

                double opacity = 1 - abs * LyricOpacityStep;
                if (opacity < LyricOpacityMin) opacity = LyricOpacityMin;

                // 模糊半径随行距线性增长，封顶 blurMax。
                // 不能"超过 3.5 行就清零"：窗口拉高后可见行数变多，4 行以上的歌词虽然
                // 已经很淡，但仍会显示在视口里，一旦清零就变成边缘锐利的清晰文字，
                // 距离衰减看起来像是"断掉"了。
                double radius = abs * LyricBlurStep;
                if (radius > LyricBlurMax) radius = LyricBlurMax;

                // 强调度把距离样式平滑地混向"居中行样式"：正在唱的相邻句与居中行同亮度、无模糊。
                if (v.Emphasis > 0.001)
                {
                    opacity += (1 - opacity) * v.Emphasis;
                    radius *= 1 - v.Emphasis;
                }

                // 只有"正在演唱"的行必须保持强调色本色（满不透明、无模糊）。
                // 居中行距播放头通常还有 0.3~0.5 行的小数距离，按距离衰减后是 0.9 左右
                // 不透明度 + 亚像素模糊，已唱的字会明显偏离强调色，整句看起来"颜色不统一"。
                // 其余行（包括刚唱完的上一句）继续按距离衰减，保留视觉层次。
                // 唱完不硬切：视图会提前一段 LEAD 时间开始滚动，此刻这一行已离开中心，
                // 直接从满亮掉到 0.72 左右并突然模糊就是"颜色突变"。改为短促衰减过渡
                // （说明有句间隔、居中收尾时衰减全程几乎不可见；seek 跳远时立即收敛）。
                if (singing)
                {
                    // 抢唱句可能在离焦点一两行（甚至更远）的位置就开唱，此处若直接置 1，
                    // 模糊会在一帧内从数像素掉到 0，看起来就是"突然变清晰"。与唱完的
                    // 衰减共用同一时间常数，开唱也是一段短暂但连续的收敛过程。
                    if (v.SingBoost < 0.999)
                        v.SingBoost += (1.0 - v.SingBoost) * (1 - Math.Exp(-dt / 0.18));
                    else
                        v.SingBoost = 1.0;
                }
                else if (v.SingBoost > 0.001)
                {
                    v.SingBoost = abs > 1.5 ? 0 : v.SingBoost * Math.Exp(-dt / 0.18);
                }
                if (v.SingBoost > 0.001)
                {
                    opacity += (1 - opacity) * v.SingBoost;
                    radius *= 1 - v.SingBoost;
                }

                // 模糊半径量化到 0.5px：距离/强调连续变化时不再每帧改写 Radius，
                // 重新生成高斯模糊纹理的次数随之下降（GPU 3D 占用最明显的来源）。
                if (radius > 0.05)
                    radius = Math.Round(radius * 2, MidpointRounding.AwayFromZero) * 0.5;

                ApplyLyricOpacity(v, opacity);
                ApplyLyricBlur(v, radius);

                ApplyLyricActive(v, abs < 0.5 || v.Emphasis > 0.6);
            }
        }

        /// <summary>
        /// 缓存该行的词视觉对象（一次）。词容器尚未生成时保持未完成状态，下一帧重试。
        /// </summary>
        private void BuildWordVisuals(LyricItemVisual v)
        {
            v.Words.Clear();
            v.WordCursor = -1;
            v.SettledPrefix = 0;
            var host = v.WordsHost!;
            for (int i = 0; i < host.Items.Count; i++)
            {
                var container = host.ItemContainerGenerator.ContainerFromIndex(i);
                if (container == null) return;      // 布局未完成，下帧重试
                var w = BuildWordVisual(container);
                if (w == null) return;
                v.Words.Add(w);
            }
            v.WordsBuilt = true;
        }

        private LyricWordVisual? BuildWordVisual(DependencyObject container)
        {
            var seg = (container as FrameworkElement)?.DataContext as LyricWordSegment;
            if (seg == null) return null;

            var grid = FindVisualChild<Grid>(container);
            if (grid == null || grid.Children.Count < 1) return null;
            if (grid.Children[0] is not TextBlock text) return null;

            // WPF 会把 DataTemplate 内声明的 Freezable（几何/变换/画刷）自动冻结，冻结后
            // 写 TranslateTransform.Y / GradientStop.Offset 会抛 InvalidOperationException。
            // 因此这里保证用的是代码创建的未冻结实例：已存在且可写则复用，否则替换。
            if (grid.RenderTransform is not TranslateTransform lift || lift.IsFrozen)
            {
                lift = new TranslateTransform();
                grid.RenderTransform = lift;
            }
            text.Clip = null;
            text.OpacityMask = null;

            // 前景用四色标渐变（亮→亮→暗→暗）：前两个渐变点是"已唱"的强调色，
            // 后两个是"未唱"的暗色。逐帧只改写中间两个点的偏移来推进软边前沿；
            // 未唱/唱完时直接换成共享纯色画刷（见 UpdateWordErase），不依赖渐变重叠。
            var onStart = new GradientStop(_lyricActiveBrush.Color, 0);
            var onEnd = new GradientStop(_lyricActiveBrush.Color, 0);
            var offStart = new GradientStop(_lyricInactiveBrush.Color, 0);
            var offEnd = new GradientStop(_lyricInactiveBrush.Color, 1);
            var brush = new LinearGradientBrush
            {
                MappingMode = BrushMappingMode.RelativeToBoundingBox,
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0),
                GradientStops = new GradientStopCollection { onStart, onEnd, offStart, offEnd }
            };
            text.Foreground = _lyricInactiveBrush;

            return new LyricWordVisual
            {
                Root = grid,
                Text = text,
                Segment = seg,
                Lift = lift,
                StopOnStart = onStart,
                StopOnEnd = onEnd,
                StopOffStart = offStart,
                StopOffEnd = offEnd,
                Gradient = brush,
                ActiveBrush = _lyricActiveBrush,
                InactiveBrush = _lyricInactiveBrush,
                AppliedForeground = _lyricInactiveBrush
            };
        }

        /// <summary>
        /// 逐字 KTV 效果：单个词的渐变前景按词内进度从左到右推进软边前沿、
        /// 正在唱的词微微上浮。只有"还没唱完"或"上浮还没到位"的词才需要逐帧更新，
        /// 未唱与已稳定的词都停在终态，因此按时间二分出窗口两端，只遍历窗口内的词。
        /// </summary>
        private static void UpdateWordAnimations(LyricItemVisual v, double curT, bool complete = false)
        {
            if (v.Words.Count == 0) return;

            int lo, hi;
            if (complete)
            {
                // 整行已唱完：所有词都按终态（全亮）收敛。这个分支每帧都会跑到，
                // 因此任何一帧因为宽高未测量而没写上的词，下一帧都能补上。
                lo = 0;
                hi = v.Words.Count - 1;
            }
            else
            {
                lo = FirstWordToUpdate(v.Words, curT);
                hi = LastWordStarted(v.Words, curT);
            }

            // 回退/跳转后，上一帧已亮过、但本轮落在"未唱"区间的尾段词需要复位，
            // 否则它们会保持前一个播放位置的亮色。
            if (hi < v.WordCursor)
            {
                for (int i = Math.Max(hi + 1, 0); i <= v.WordCursor; i++)
                    ResetWordVisual(v.Words[i]);
            }
            v.WordCursor = hi;

            if (complete)
            {
                // 整行唱完：下面会遍历全部词写终态。
                v.SettledPrefix = v.Words.Count;
            }
            else if (lo > v.SettledPrefix)
            {
                // lo 之前的词已落定、本轮不再遍历。正常播放时它们早就亮过；
                // 但拖进度条跳到句子中间、或页面切换后词视觉重建时，这些词从没写过终态，
                // 会一直停在暗色（表现为"前面的词没高亮"）。这里把新增的前缀补写成全亮，
                // 正常播放时 lo 单调递增，只会补新落定的那几个词，开销可忽略。
                for (int i = v.SettledPrefix; i < lo; i++)
                    UpdateWordErase(v.Words[i], 1.0);
                v.SettledPrefix = lo;
            }
            else if (lo < v.SettledPrefix)
            {
                // 拖进度条回退到句子中间：原先已确认落定的词又回到未唱，先复位暗色，
                // 再交给下面的主循环按当前时间重算。
                for (int i = Math.Max(lo, 0); i < v.SettledPrefix; i++)
                    ResetWordVisual(v.Words[i]);
                v.SettledPrefix = lo;
            }

            for (int i = lo; i <= hi; i++)
            {
                var w = v.Words[i];

                var seg = w.Segment;
                double dur = seg.End - seg.Start;
                double progress;
                if (complete)
                {
                    // 整行已唱完：所有词直接进入最终状态。
                    progress = 1.0;
                }
                else
                {
                    progress = dur > 0.001
                        ? (curT - seg.Start) / dur
                        : (curT >= seg.End ? 1.0 : 0.0);
                    if (progress < 0) progress = 0;
                    else if (progress > 1) progress = 1;
                }

                // 1) 擦除。终态（p<=0/p>=1）落在纯色前景，与词宽无关，先写；
                //    中间状态才需要已知词宽，宽高还没测到时这一帧先跳过。
                UpdateWordErase(w, progress);

                // 词宽/高度首次布局完成后惰性缓存；尚未测量则跳过本帧（下一帧重试）。
                if (w.Width <= 0)
                {
                    w.Width = w.Root.ActualWidth;
                    if (w.Width <= 0) continue;
                    w.Height = Math.Max(w.Root.ActualHeight, 40);
                    // 把词根 Grid 的宽度固化为实测值：WrapPanel 在宽度动画期间每帧都用不同的
                    // 可用宽度测量子元素，TextBlock 会因此每帧重建文本布局（lrcx 全屏过渡掉帧的
                    // 主因）。固定宽度后子元素的测量约束恒定，文本布局可复用，只剩重排位置。
                    w.Root.Width = w.Width;
                }

                // 2) 微升：正在唱和已唱完的词都保持上浮，未唱的词保持原位。
                //    用 smootherstep（五次曲线）缓入缓出：起止的速度与加速度都为 0，
                //    比三次 smoothstep 更"软"，也比指数逼近"起步最猛、尾部拖沓"更自然。
                double ramp = LyricWordLiftRamp > 0
                    ? Math.Clamp((curT - seg.Start) / LyricWordLiftRamp, 0, 1)
                    : 1.0;
                double ease = ramp * ramp * ramp * (ramp * (ramp * 6 - 15) + 10);
                double lift = LyricWordLiftTarget * ease;
                if (double.IsNaN(w.AppliedLift) || Math.Abs(lift - w.AppliedLift) > 0.01)
                {
                    w.Lift.Y = lift;
                    w.AppliedLift = lift;
                }
            }
        }

        /// <summary>二分：第一个仍需逐帧更新的词（未唱完，或上浮尚未到位）。</summary>
        private static int FirstWordToUpdate(List<LyricWordVisual> words, double curT)
        {
            int lo = 0, hi = words.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                var s = words[mid].Segment;
                double settledAt = Math.Max(s.End, s.Start + LyricWordLiftRamp);
                if (settledAt > curT) hi = mid;
                else lo = mid + 1;
            }
            return lo;
        }

        /// <summary>二分：最后一个已经开始唱的词；返回 -1 表示歌词还没到第一个词。</summary>
        private static int LastWordStarted(List<LyricWordVisual> words, double curT)
        {
            int lo = 0, hi = words.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (words[mid].Segment.Start <= curT) lo = mid + 1;
                else hi = mid;
            }
            return lo - 1;
        }

        /// <summary>
        /// 更新单个词的软边前沿（只改前景渐变的两个中间点）：
        /// - p &lt;= 0：直接换回暗色纯色前景（整词暗色）；
        /// - p &gt;= 1：直接换成亮色纯色前景（整词亮色）；
        /// - 0 &lt; p &lt; 1：过渡带跨在前沿 X 两侧（±fade/2），前沿左侧亮色、右侧暗色。
        ///   fade 随前沿贴近字头/字尾而收窄，使 p→0 着色量趋于 0、p→1 趋于整词，
        ///   两端与静态状态完全衔接，不会出现"字尾突然变亮"。
        /// 终态用纯色而不是"把两个色标重合到 0/1"：渐变在极限进度下要靠色标重合
        /// 才完全同色，一旦那一帧的宽高还没测量、或被别的重置写回中间值，整词就会
        /// 永久停在"亮→暗"的半截渐变上（即"没刷完"）。纯色前景与进度、宽度都无关。
        /// </summary>
        private static void UpdateWordErase(LyricWordVisual w, double progress)
        {
            if (progress <= 0)
            {
                ApplyWordForeground(w, w.InactiveBrush);
                return;
            }
            if (progress >= 1)
            {
                ApplyWordForeground(w, w.ActiveBrush);
                return;
            }
            if (w.Width <= 0) return;
            ApplyWordForeground(w, w.Gradient);

            double wipe = w.Width * progress;
            // 过渡带宽度：按词宽自适应（约 45%，夹在 10~28px），中文单字保持清晰的边缘推进，
            // 长英文词则获得更宽的软边；对极窄词仍收敛到半词宽。
            double fade = Math.Min(Math.Clamp(w.Width * 0.45, 10.0, 28.0), w.Width * 0.5);
            if (fade > 2 * wipe) fade = 2 * wipe;
            double tail = w.Width - wipe;
            if (fade > 2 * tail) fade = 2 * tail;

            double inv = 1.0 / w.Width;
            double onEnd = Math.Clamp((wipe - fade * 0.5) * inv, 0.0, 1.0);
            double offStart = Math.Clamp((wipe + fade * 0.5) * inv, 0.0, 1.0);

            if (double.IsNaN(w.AppliedOnEnd) || Math.Abs(onEnd - w.AppliedOnEnd) > 0.001)
            {
                w.StopOnEnd.Offset = onEnd;
                w.AppliedOnEnd = onEnd;
            }
            if (double.IsNaN(w.AppliedOffStart) || Math.Abs(offStart - w.AppliedOffStart) > 0.001)
            {
                w.StopOffStart.Offset = offStart;
                w.AppliedOffStart = offStart;
            }
        }

        /// <summary>写入词的纯色前景（未变则跳过）。</summary>
        private static void ApplyWordForeground(LyricWordVisual w, Brush brush)
        {
            if (ReferenceEquals(w.AppliedForeground, brush)) return;
            w.Text.Foreground = brush;
            w.AppliedForeground = brush;
        }

        /// <summary>行离开播放位置时把词视觉一次性复位（擦除归零、上浮归零）。</summary>
        private static void ResetWordVisuals(LyricItemVisual v)
        {
            v.WordCursor = -1;
            v.SettledPrefix = 0;
            for (int i = 0; i < v.Words.Count; i++)
                ResetWordVisual(v.Words[i]);
        }

        private static void ResetWordVisual(LyricWordVisual w)
        {
            ApplyWordForeground(w, w.InactiveBrush);
            if (!double.IsNaN(w.AppliedOnEnd) && w.AppliedOnEnd > 0)
            {
                w.StopOnEnd.Offset = 0;
                w.AppliedOnEnd = 0;
            }
            if (!double.IsNaN(w.AppliedOffStart) && w.AppliedOffStart > 0)
            {
                w.StopOffStart.Offset = 0;
                w.AppliedOffStart = 0;
            }
            if (!double.IsNaN(w.AppliedLift))
            {
                if (Math.Abs(w.AppliedLift) > 0.001) w.Lift.Y = 0;
                w.AppliedLift = 0;
            }
        }

        private static void ApplyLyricOpacity(LyricItemVisual v, double opacity)
        {
            if (Math.Abs(opacity - v.AppliedOpacity) < 0.004) return;
            v.Container.Opacity = opacity;
            v.AppliedOpacity = opacity;
        }

        private static void ApplyLyricBlur(LyricItemVisual v, double radius)
        {
            if (radius < 0.05)
            {
                if (v.Blur != null) { v.Content.Effect = null; v.Blur = null; v.AppliedBlur = -1; }
                return;
            }
            if (v.Blur == null)
            {
                v.Blur = new BlurEffect
                {
                    KernelType = KernelType.Gaussian,
                    RenderingBias = RenderingBias.Performance
                };
                v.Content.Effect = v.Blur;
            }
            // 半径已在调用侧量化到 0.5px，这里用 0.2 的阈值避免抖动导致重复写入。
            if (Math.Abs(radius - v.AppliedBlur) < 0.2) return;
            v.Blur.Radius = radius;
            v.AppliedBlur = radius;
        }

        private void ApplyLyricActive(LyricItemVisual v, bool active)
        {
            // 逐字行由词自身分暗/亮两层着色，容器前景不参与：若这里把容器刷成强调色，
            // 词视觉尚未构建的那几帧整行会先闪一次强调色再进入擦除效果。
            if (v.IsWordLine) return;
            if (v.AppliedActiveSet && v.AppliedActive == active) return;
            v.Container.Foreground = active ? _lyricActiveBrush : _lyricInactiveBrush;
            v.AppliedActive = active;
            v.AppliedActiveSet = true;
        }

        /// <summary>重建容器视觉缓存：为每个已生成的 ListBoxItem 取到模板根元素与词级宿主，
        /// 并挂上逐项位移变换。歌词列表变化或窗口尺寸变化时调用。</summary>
        private void RebuildLyricVisualCache()
        {
            _lyricVisuals.Clear();
            _itemTops = null;
            _lyricMetricsDirty = true;
            _appliedTransformY = double.NaN;
            // 新容器的位移都从 0 开始，上移目标缓存必须失效，否则间奏中会漏写位移。
            _appliedLiftIndex = int.MinValue;
            RebuildLineTimingCache();
            int count = LyricsBox.Items.Count;
            for (int i = 0; i < count; i++)
            {
                if (LyricsBox.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container) continue;

                // DataTemplate 的根元素（模板根 Grid）：模糊与逐字都挂在这一层，
                // 逐字行才能整行统一处理。可视化树中最外层的 Grid 即模板根。
                var content = FindVisualChild<Grid>(container);
                if (content == null) continue;

                // 逐项位移变换（间奏期间前一句整体上移）；不再挂缩放变换，
                // 距离衰减只做变暗 + 模糊，与 Apple Music 一致。
                var translate = new TranslateTransform();
                container.RenderTransform = translate;

                var line = i < LyricsBox.Items.Count ? LyricsBox.Items[i] as LyricLine : null;
                var visual = new LyricItemVisual
                {
                    Container = container,
                    Translate = translate,
                    Content = content,
                    WordsHost = FindVisualChild<ItemsControl>(content),
                    IsWordLine = line?.HasSegments == true
                };
                if (visual.IsWordLine)
                {
                    // 逐字行容器统一给暗色前景：词视觉尚未生成的那几帧不会闪现强调色，
                    // 生成后由词自身上下层的 Foreground 覆盖。
                    container.Foreground = _lyricInactiveBrush;
                    visual.AppliedActive = false;
                    visual.AppliedActiveSet = true;
                }
                _lyricVisuals.Add(visual);
            }
        }

        /// <summary>预算每行的开始/结束时间与"是否存在对唱重叠"：逐帧循环直接查表，
        /// 不再每帧遍历取 Time/EndTime；没有对唱时还可整段跳过抢唱强调。</summary>
        private void RebuildLineTimingCache()
        {
            var lyrics = _vm.CurrentLyrics;
            int n = lyrics.Count;
            var starts = new double[n];
            var ends = new double[n];
            bool duet = false;
            for (int i = 0; i < n; i++)
            {
                starts[i] = lyrics[i].Time.TotalSeconds;
                ends[i] = LyricLineEndSeconds(lyrics, i);
                if (lyrics[i].IsDuetSecondary) duet = true;
            }
            _lineStarts = starts;
            _lineEnds = ends;
            _hasDuetLines = duet;
            // 行集合/词视觉都重建了，播放头窗口外侧的全部行需要重新收敛一次。
            _stateLo = 0;
            _stateHi = int.MaxValue;
        }

        /// <summary>把一行一次性收敛到"远离播放头"的静态样式（只在它离开逐帧窗口时调用一次）。</summary>
        private void ConvergeStatic(int i)
        {
            if (i < 0 || i >= _lyricVisuals.Count) return;
            var v = _lyricVisuals[i];
            if (v.IsStatic) return;
            v.IsStatic = true;
            v.Emphasis = 0;
            v.SingBoost = 0;
            if (v.WordActive)
            {
                ResetWordVisuals(v);
                v.WordActive = false;
            }
            if (v.Container == null) return;
            ApplyLyricOpacity(v, LyricOpacityMin);
            ApplyLyricBlur(v, LyricBlurMax);
            ApplyLyricActive(v, false);
        }

        /// <summary>重建每项的顶部偏移/高度缓存。容器 ActualHeight 已包含外层 Grid 的
        /// Margin.Top/Bottom，顶部按 StackPanel 排布逐项累加。任一项尚未完成测量则返回 false，
        /// 由渲染循环/LayoutUpdated 在下一帧重试。LayoutUpdated、SizeChanged、换歌后调用。</summary>
        private bool RebuildItemMetrics()
        {
            int count = _lyricVisuals.Count;
            if (count == 0) return false;

            var tops = new double[count];
            var heights = new double[count];
            double acc = 0;
            for (int i = 0; i < count; i++)
            {
                double h = _lyricVisuals[i].Container.ActualHeight;
                if (h <= 0) return false; // 还没布局完，保留 dirty，下一帧再建
                tops[i] = acc;
                heights[i] = h;
                acc += h;
            }
            _itemTops = tops;
            _itemHeights = heights;
            _lyricMetricsDirty = false;
            return true;
        }

        /// <summary>第 i 项中心相对 ItemsHost(StackPanel) 内容原点的 Y。
        /// 视口锚定由 panel 顶部留白(anchorRatio*视口高)承担，故 target=-CenterY。</summary>
        private double LyricCenterY(int i)
            => _itemTops![i] + _itemHeights![i] * 0.5;

        /// <summary>连续视图位置 viewIndex 处的中心 Y：在居中行与"下一次居中行"的真实中心间
        /// 线性插值。viewIndex 跨越多行时（抢唱导致居中行一次跳过多行）同样连续。</summary>
        private double LyricCenterAt(double viewIndex, int idx, int nextIdx)
        {
            if (nextIdx <= idx) return LyricCenterY(idx);
            double frac = (viewIndex - idx) / (nextIdx - idx); // == easedQ，范围 0..1
            return LyricCenterY(idx) + (LyricCenterY(nextIdx) - LyricCenterY(idx)) * frac;
        }

        private static int FindLyricIndex(IReadOnlyList<LyricLine> lyrics, TimeSpan position)
        {
            int lo = 0, hi = lyrics.Count - 1, result = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (lyrics[mid].Time <= position) { result = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return result;
        }

        /// <summary>某句"唱完"的时刻（秒）：逐字行取最后一个词的结束；整行行以下一句开始为界；
        /// 最后一行视为一直在唱。</summary>
        private static double LyricLineEndSeconds(IReadOnlyList<LyricLine> lyrics, int i)
        {
            var end = lyrics[i].EndTime;
            if (end.HasValue) return end.Value.TotalSeconds;
            if (i + 1 < lyrics.Count) return lyrics[i + 1].Time.TotalSeconds;
            return double.MaxValue;
        }

        /// <summary>间奏指示器的三个圆点（XAML 中固定叠在歌词视口正中）。</summary>
        private readonly double[] _interludeDotOpacity = { double.NaN, double.NaN, double.NaN };
        private bool _interludeDotsShown;

        // 间奏节奏：唱完后先静止，再上移一行，最后才浮现圆点。
        // 三者串行，避免"唱完的瞬间同时上滚并冒点"造成突兀。
        // 上移沿用普通换行的节奏：目标在 LyricMoveSeconds（= 普通换行的 lead 上限 0.35s）
        // 内 smoothstep 推进，再用同一个指数阻尼（LyricTau）跟随，手感与普通滚动一致。
        private const double InterludeHoldSeconds = 1.0;  // 唱完后的静止时间
        private const double InterludeMoveSeconds = 0.35; // 上移一行的目标推进时间
        private const double InterludeSettleSeconds = 0.45;// 上移的阻尼尾巴，圆点等它停稳后再浮现

        /// <summary>按间奏实际长度折算静止/上移时长：长间奏用标称值，
        /// 接近阈值的短间奏按比例压缩，保证上移能在下一句开始前完成。</summary>
        private static void GetInterludeTiming(LyricInterlude interlude, out double hold, out double move)
        {
            double duration = interlude.End - interlude.Start;
            hold = Math.Min(InterludeHoldSeconds, Math.Max(0, duration * 0.35));
            move = Math.Min(InterludeMoveSeconds, Math.Max(0.15, duration - hold - 0.3));
        }

        /// <summary>当前生效的间奏（含 End 之后 2s 宽限期）。宽限期只用于让上移补偿
        /// 与圆点自然收尾；位置接管（居中锚定）必须另用 <c>curT &lt;= End</c> 判定，
        /// 否则会压制正常换行、到期后集中追赶。</summary>
        private LyricInterlude? FindActiveInterlude(double t)
        {
            var list = _vm.Interludes;
            LyricInterlude? found = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (t < list[i].Start) break;   // 之后的间奏都还没开始
                found = list[i];
            }
            return found != null && t <= found.End + 2.0 ? found : null;
        }

        /// <summary>把索引 ≤ lastIndex 的行整体纵向位移到 lift（负值向上），其余行归零。
        /// 间奏期间这半部分列表刚性上移，后一句及以下保持原位。
        /// 目标值未变化（正常播放的大部分时间）时直接跳过整表遍历。</summary>
        private void ApplyLyricLifts(int lastIndex, double lift)
        {
            if (lastIndex == _appliedLiftIndex && Math.Abs(lift - _appliedLiftValue) < 0.001) return;
            _appliedLiftIndex = lastIndex;
            _appliedLiftValue = lift;
            for (int i = 0; i < _lyricVisuals.Count; i++)
            {
                var v = _lyricVisuals[i];
                double target = i <= lastIndex ? lift : 0;
                if (Math.Abs(target - v.AppliedLift) < 0.05) continue;
                v.Translate.Y = target;
                v.AppliedLift = target;
            }
        }

        /// <summary>间奏圆点：等上一句静止 + 上移完成（hold + move）后再用 0.5s 淡入，
        /// 结束前 0.35s 淡出；三个点按 1/3 周期错开相位，形成依次缓慢呼吸。
        /// 用播放时间驱动，暂停时冻结、seek 后状态确定。</summary>
        private void UpdateInterludeDots(double curT, LyricInterlude? interlude)
        {
            const double fadeDuration = 0.5;

            double fade = 0;
            double origin = 0;
            if (interlude != null)
            {
                // 圆点在"上移结束后"才浮现：位置依赖前后两句的真实渲染坐标，
                // 上移过程中出现会跟着前一句一起移动，看起来像在跳。上移走的是
                // 目标 + 阻尼，所以再留出一小段阻尼尾巴，等位移真正停稳。
                GetInterludeTiming(interlude, out double hold, out double move);
                double appearDelay = hold + move + InterludeSettleSeconds;
                origin = interlude.Start + appearDelay;
                if (curT >= interlude.Start && curT <= interlude.End)
                {
                    double fadeIn = Math.Clamp((curT - interlude.Start - appearDelay) / fadeDuration, 0, 1);
                    double fadeOut = Math.Clamp((interlude.End - curT) / 0.35, 0, 1);
                    fade = fadeIn * fadeOut;
                }
            }

            bool visible = fade > 0;
            if (visible != _interludeDotsShown)
            {
                InterludeDots.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                _interludeDotsShown = visible;
                for (int i = 0; i < _interludeDotOpacity.Length; i++)
                    _interludeDotOpacity[i] = double.NaN;
                _interludeDotsY = double.NaN;
                if (!visible) return;
            }
            if (!visible) return;

            // 每帧按两句真实渲染位置刷新区间中点（前一句正在上移，位置会变化）。
            if (interlude != null) PositionInterludeDotsToGap(interlude.LineIndex);

            const double period = 2.8;
            double phase0 = 2 * Math.PI * (curT - origin) / period;
            int count = Math.Min(_interludeDotOpacity.Length, InterludeDots.Children.Count);
            for (int i = 0; i < count; i++)
            {
                double phase = phase0 - i * (2 * Math.PI / 3);
                double pulse = 0.5 + 0.5 * Math.Sin(phase);
                double opacity = fade * (0.3 + 0.7 * pulse);
                if (double.IsNaN(_interludeDotOpacity[i])
                    || Math.Abs(opacity - _interludeDotOpacity[i]) > 0.01)
                {
                    ((UIElement)InterludeDots.Children[i]).Opacity = opacity;
                    _interludeDotOpacity[i] = opacity;
                }
            }
        }

        /// <summary>t 时刻最早一句"尚未唱完"的行（只看已开始的 0..lastStarted）。
        /// 抢唱时它就是应该居中的行；都已唱完则返回 lastStarted。</summary>
        private static int FirstUnfinishedLyric(IReadOnlyList<LyricLine> lyrics, double t, int lastStarted)
        {
            int max = Math.Min(lastStarted, lyrics.Count - 1);
            for (int i = 0; i <= max; i++)
                if (LyricLineEndSeconds(lyrics, i) > t) return i;
            return Math.Max(0, max);
        }

        /// <summary>根据当前播放位置计算歌词视图：居中行 anchorIdx、连续视图位置 playLine
        /// （= anchorIdx + easedQ）以及过渡进度 q。供渲染循环与尺寸变化后吸附共用。
        ///
        /// 抢唱处理：居中行不随"下一句提前开唱"前移，只在新一句开始时重新取
        /// "最早一句尚未唱完的行"。因此 A/B 重叠时保持 A 居中，等 B 唱完（新一句 C 开始）
        /// 才滚动到下一居中行；LEAD 提前量作用于这个"下一次居中行切换"的时刻。</summary>
        private double ComputeLyricPlayLine(out int anchorIdx, out int nextIdx, out double q)
        {
            var lyrics = _vm.CurrentLyrics;
            var pos = _playback.Position;
            double t = pos.TotalSeconds;

            // 最后一个 time <= currentTime 的行（即最新开始唱的一句）
            int started = FindLyricIndex(lyrics, pos);
            if (started < 0) started = 0;

            // 新句开始 / seek 改变了行号：重新决定居中行。
            if (started != _lyricStartIdx)
            {
                _lyricStartIdx = started;
                _lyricAnchorIdx = FirstUnfinishedLyric(lyrics, t, started);
            }
            if (_lyricAnchorIdx < 0) _lyricAnchorIdx = Math.Min(started, lyrics.Count - 1);
            else if (_lyricAnchorIdx >= lyrics.Count) _lyricAnchorIdx = lyrics.Count - 1;
            anchorIdx = _lyricAnchorIdx;

            // 预测"下一次居中行切换"：从下一句开始逐句试探，第一个会改变居中行的句子即切换点。
            nextIdx = anchorIdx;
            double nextT = 0;
            for (int j = started + 1; j < lyrics.Count && j <= started + 5; j++)
            {
                double sj = lyrics[j].Time.TotalSeconds;
                int pred = Math.Max(anchorIdx, FirstUnfinishedLyric(lyrics, sj, j));
                if (pred != anchorIdx) { nextIdx = pred; nextT = sj; break; }
            }

            // 绝对时间窗口：仅当距切换点 ≤ LEAD 秒时才开始过渡（与句间隔长度无关）；
            // LEAD 取间隔一半封顶，防止快歌过渡占比过长。
            q = 0;
            if (nextIdx != anchorIdx)
            {
                double anchorT = lyrics[anchorIdx].Time.TotalSeconds;
                double lead = Math.Min(0.35, Math.Max(0.05, (nextT - anchorT) * 0.5));
                double toNext = nextT - t;
                if (toNext <= lead) q = Math.Clamp((lead - toNext) / lead, 0, 1);
            }
            double easedQ = q * q * (3 - 2 * q); // smoothstep
            // 连续视图位置（行空间）：与 centerY 的插值使用同一 frac；居中行一次跨多行时
            // （抢唱跳句）该值也连续推进到 nextIdx，切换瞬间各行的距离/缩放不会突变。
            return anchorIdx + (nextIdx - anchorIdx) * easedQ;
        }

        /// <summary>把显示偏移直接吸附到目标位置（无弹簧过渡）。用于窗口尺寸变化、
        /// 换行重排后消除旧布局残留的偏移与弹簧滞后。</summary>
        private void SnapLyricOffsetToTarget()
        {
            var lyrics = _vm.CurrentLyrics;
            if (lyrics == null || lyrics.Count == 0) return;
            if (_lyricVisuals.Count == 0) RebuildLyricVisualCache();
            if (_lyricVisuals.Count == 0) return;
            // 容器尚未测量完成时放弃，LayoutUpdated/下一帧渲染循环会再次吸附。
            if ((_itemTops == null || _lyricMetricsDirty) && !RebuildItemMetrics())
                return;

            double playLine = ComputeLyricPlayLine(out int anchorIdx, out int nextIdx, out _);
            _lyricTargetY = -LyricCenterAt(playLine, anchorIdx, nextIdx);
            _lyricOffsetY = _lyricTargetY;
            // 确保 ScrollViewer 偏移归零，避免与合成变换叠加产生双重位移。
            var sv = _lyricSv ??= FindVisualChild<System.Windows.Controls.ScrollViewer>(LyricsBox);
            if (sv != null) sv.ScrollToVerticalOffset(0);
            if (_lyricTransform != null) _lyricTransform.Y = _lyricOffsetY;
        }

        // ---- 拖动 scrub / 点击 seek ----

        private void LyricsBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_vm.CurrentLyrics.Count == 0) return;
            _lyricDragging = true;
            _lyricDragMoved = false;
            _lyricDragStartY = e.GetPosition(LyricsBox).Y;
            _lyricDragStartOffset = _lyricOffsetY;
            LyricsBox.CaptureMouse();
            e.Handled = true;
        }

        private void LyricsBox_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_lyricDragging) return;
            double y = e.GetPosition(LyricsBox).Y;
            double dy = y - _lyricDragStartY;
            if (!_lyricDragMoved && Math.Abs(dy) > 4) _lyricDragMoved = true;
            // 拖动时手动控制偏移（向下拖 dy>0 → 内容下移 → offsetY 增大）。
            _lyricOffsetY = _lyricDragStartOffset + dy;
            e.Handled = true;
        }

        private void LyricsBox_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_lyricDragging) return;
            _lyricDragging = false;
            LyricsBox.ReleaseMouseCapture();

            if (!_lyricDragMoved)
            {
                // 视为点击：用位置命中测试找到所点行（鼠标捕获下 OriginalSource 不可靠）。
                var point = e.GetPosition(LyricsBox);
                var hit = LyricsBox.InputHitTest(point) as DependencyObject;
                var item = hit != null ? LyricsBox.ContainerFromElement(hit) as ListBoxItem : null;
                if (item != null)
                {
                    int idx = LyricsBox.ItemContainerGenerator.IndexFromContainer(item);
                    var lyrics = _vm.CurrentLyrics;
                    if (idx >= 0 && idx < lyrics.Count)
                        _vm.Seek(lyrics[idx].Time);
                }
            }
            // 拖动结束：不做额外处理，下一帧循环会用弹簧把偏移拉回当前时间行。
            e.Handled = true;
        }

        private void LyricsBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            // 禁用 ScrollViewer 自带滚动，所有位移由合成变换统一控制。
            e.Handled = true;
        }

        /// <summary>鼠标捕获被系统收回时（Alt+Tab / 窗口失焦 / 点击到其他窗口导致 MouseUp
        /// 收不到），必须复位拖动标记。否则 _lyricDragging 永远为 true，逐帧循环会一直
        /// 跳过自动跟随，歌词就停在原位置不再滚动。</summary>
        private void LyricsBox_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (!_lyricDragging) return;
            _lyricDragging = false;
            _lyricDragMoved = false;
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t) return t;
                var r = FindVisualChild<T>(child);
                if (r != null) return r;
            }
            return null;
        }

        // ---- Lyric delay input box ----

        /// <summary>True while we're programmatically syncing the box text to the
        /// current value; prevents our own update from being treated as user input.</summary>
        private bool _syncingDelayBox;

        private void LyricDelayBox_LostFocus(object sender, RoutedEventArgs e) => CommitDelayInput();

        private void LyricDelayBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                CommitDelayInput();
                // Move focus away so the box visually confirms commit.
                LyricDelayBox.MoveFocus(new System.Windows.Input.TraversalRequest(
                    System.Windows.Input.FocusNavigationDirection.Next));
            }
        }

        /// <summary>Parses the box text, clamps to ±5s, and pushes the value to the
        /// ViewModel. Falls back to the current value on invalid input.</summary>
        private void CommitDelayInput()
        {
            if (_syncingDelayBox) return;
            var text = LyricDelayBox.Text?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                SyncDelayBoxText();
                return;
            }
            // Accept formats like "1.5", "+1.5", "-2", "2s", "-0.3s"
            text = text.TrimEnd('s', 'S', '秒');
            if (double.TryParse(text, out double v))
            {
                double clamped = Math.Clamp(v, -5.0, 5.0);
                // Round to 0.1 to match the slider's snap granularity.
                clamped = Math.Round(clamped, 1);
                _vm.LyricDelaySeconds = clamped;
            }
            SyncDelayBoxText();
        }

        /// <summary>Refreshes the box text to reflect the current ViewModel value
        /// (also called when the slider moves and fires PropertyChanged).</summary>
        private void SyncDelayBoxText()
        {
            _syncingDelayBox = true;
            try
            {
                double v = _vm.LyricDelaySeconds;
                LyricDelayBox.Text = (v >= 0 ? "+" : "") + v.ToString("F1");
            }
            finally { _syncingDelayBox = false; }
        }

        // ==================== 网络音乐：导入 / 搜索 / 播放 ====================

        private void CustomSourceManage_Click(object sender, RoutedEventArgs e)
        {
            CustomSourceOverlay.Visibility = Visibility.Visible;
        }

        private void CustomSourceClose_Click(object sender, RoutedEventArgs e)
        {
            CustomSourceOverlay.Visibility = Visibility.Collapsed;
        }

        // ==================== 扩展模块（用户自配） ====================

        private void OpenExtensions_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(MusicPlayer.Services.Lx.LxExtensionManager.RootDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = MusicPlayer.Services.Lx.LxExtensionManager.RootDir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[Extensions] open dir failed: " + ex.Message);
            }
        }

        private void ReloadExtensions_Click(object sender, RoutedEventArgs e)
        {
            MusicPlayer.Services.Lx.LxExtensionManager.Instance.Reload();
            _vm.RefreshExtensions();
            UpdateOnlineAvailability();
        }

        private void ExtensionToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not CheckBox cb || cb.DataContext is not MusicPlayer.Services.Lx.LxExtensionItem item) return;
            bool enabled = cb.IsChecked == true;
            MusicPlayer.Services.Lx.LxExtensionManager.Instance.SetEnabled(item.ManifestPath, enabled);
            item.Enabled = enabled;
            _vm.RefreshExtensions();
            UpdateOnlineAvailability();
        }

        private async void ImportJsFile_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择自定义音源 JS 文件",
                Filter = "JavaScript 文件 (*.js)|*.js|所有文件 (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) == true)
            {
                string msg = await _vm.ImportSourceFileAsync(dlg.FileName);
                if (!msg.Contains("成功"))
                    await ShowMessageAsync("导入音源", msg);
            }
        }

        private async void ImportJsUrl_Click(object sender, RoutedEventArgs e)
        {
            string? url = await ShowImportUrlDialogAsync();
            if (string.IsNullOrWhiteSpace(url)) return;
            string msg = await _vm.ImportSourceUrlAsync(url.Trim());
            if (!msg.Contains("成功"))
                await ShowMessageAsync("远程导入音源", msg);
        }

        private async void RemoveSource_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string id)
            {
                var src = _vm.MusicSources.FirstOrDefault(s => s.Id == id);
                string name = src?.Name ?? "(该音源)";
                bool okToRemove = await ShowConfirmAsync("移除音源", $"确定要移除音源「{name}」吗？", "确定", "取消");
                if (okToRemove) _vm.RemoveSource(id);
            }
        }

        private async void OnlineSearch_Click(object sender, RoutedEventArgs e)
        {
            await _vm.SearchOnlineAsync();
        }

        private async void OnlineSearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter && !_vm.OnlineSearching)
            {
                await _vm.SearchOnlineAsync();
            }
        }

        /// <summary>平台选择按钮：按当前音源的平台列表动态生成下拉菜单并弹出。</summary>
        private void OnlinePlatformBtn_Click(object sender, RoutedEventArgs e)
        {
            OnlinePlatformMenu.Items.Clear();
            foreach (var p in _vm.AvailablePlatforms)
            {
                var platform = p;
                var item = new MenuItem
                {
                    Header = p.ReverseKey,
                    Style = (Style)FindResource("SortMenuItem"),
                    IsChecked = ReferenceEquals(p, _vm.SelectedPlatform)
                };
                item.Click += (_, _) =>
                {
                    _vm.SelectedPlatform = platform;
                    UpdatePlatformButton();
                };
                OnlinePlatformMenu.Items.Add(item);
            }
            if (OnlinePlatformMenu.Items.Count == 0) return;

            OnlinePlatformMenu.PlacementTarget = OnlinePlatformBtn;
            OnlinePlatformMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            OnlinePlatformMenu.IsOpen = true;
        }

        /// <summary>同步平台按钮文字（平台反码）与可用状态。</summary>
        private void UpdatePlatformButton()
        {
            if (OnlinePlatformText == null) return;
            OnlinePlatformText.Text = _vm.SelectedPlatform?.ReverseKey ?? "平台";
            OnlinePlatformBtn.IsEnabled = _vm.AvailablePlatforms.Count > 0;
        }

        private async void OnlineResult_MouseDoubleClick(object sender, RoutedEventArgs e)
        {
            if (OnlineResultList.SelectedItem is Services.OnlineMusicItem item)
                await _vm.PlayOnlineItemAsync(item);
        }

        private void SongTab_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton btn && btn.Tag is string tag)
            {
                if (tag == "Local") _vm.SongListTab = ViewModels.SongListTab.Local;
                else if (tag == "Network") _vm.SongListTab = ViewModels.SongListTab.Network;
            }
            SyncTabButtons();
        }

        private bool _tabThumbInit;

        /// <summary>按 VM 当前分页显式同步两个按钮的选中态，确保互斥；并驱动紫色滑块平移动画。</summary>
        private void SyncTabButtons()
        {
            bool isLocal = _vm.SongListTab == ViewModels.SongListTab.Local;
            LocalTabBtn.IsChecked = isLocal;
            NetworkTabBtn.IsChecked = !isLocal;
            AnimateTabThumb(isLocal);
        }

        /// <summary>滑块平移到选中按钮下方（本地=0，在线=按钮宽度）；首次直接定位避免启动时动画。</summary>
        private void AnimateTabThumb(bool toLocal)
        {
            if (SongTabThumbTt == null) return;
            double target = toLocal ? 0 : (LocalTabBtn.ActualWidth > 0 ? LocalTabBtn.ActualWidth : 52);
            if (!_tabThumbInit)
            {
                _tabThumbInit = true;
                SongTabThumbTt.X = target;
                return;
            }
            var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            SongTabThumbTt.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        private Models.Track? _contextTrack;

        /// <summary>向上查找右键命中的曲目行（右键不会改变选中项，必须用命中测试）。</summary>
        private static Models.Track? FindRowTrack(object originalSource)
        {
            var dep = originalSource as DependencyObject;
            while (dep != null && dep is not ListViewItem)
                dep = VisualTreeHelper.GetParent(dep);
            return dep is ListViewItem item ? item.DataContext as Models.Track : null;
        }

        /// <summary>歌曲列表（本地/在线分页）右键：弹出"插播"菜单；在线分页额外显示"删除"。</summary>
        private void Playlist_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            var track = FindRowTrack(e.OriginalSource);
            if (track == null) return;

            Playlist.SelectedItem = track;
            _contextTrack = track;
            ContextDeleteBtn.Visibility = _vm.SongListTab == ViewModels.SongListTab.Network
                ? Visibility.Visible : Visibility.Collapsed;
            ContextRevealBtn.Visibility = IsLocalFileTrack(track)
                ? Visibility.Visible : Visibility.Collapsed;
            TrackContextPopup.IsOpen = true;
        }

        /// <summary>本地文件曲目才支持"在资源管理器浏览"（网络曲目/直链没有本地路径）。</summary>
        private static bool IsLocalFileTrack(Models.Track? track)
            => track != null
               && track.SourceKind == Models.TrackSourceKind.LocalFile
               && !string.IsNullOrWhiteSpace(track.Path)
               && File.Exists(track.Path);

        /// <summary>歌单列表右键：仅弹出"插播"菜单。</summary>
        private void PlaylistDetail_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            var track = FindRowTrack(e.OriginalSource);
            if (track == null) return;

            PlaylistDetailList.SelectedItem = track;
            _contextTrack = track;
            ContextDeleteBtn.Visibility = Visibility.Collapsed;
            ContextRevealBtn.Visibility = IsLocalFileTrack(track)
                ? Visibility.Visible : Visibility.Collapsed;
            TrackContextPopup.IsOpen = true;
        }

        /// <summary>插播：把选中的曲目作为当前播放列表的下一首。</summary>
        private void ContextInsert_Click(object sender, RoutedEventArgs e)
        {
            TrackContextPopup.IsOpen = false;
            if (_contextTrack != null)
            {
                _vm.InsertNext(_contextTrack);
                _contextTrack = null;
            }
        }

        /// <summary>在资源管理器浏览：打开歌曲所在文件夹并自动选中该文件。</summary>
        private void ContextReveal_Click(object sender, RoutedEventArgs e)
        {
            TrackContextPopup.IsOpen = false;
            var track = _contextTrack;
            _contextTrack = null;
            if (!IsLocalFileTrack(track)) return;

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    // /select 后的路径必须整体加引号，否则含空格/中文的路径会被截断
                    Arguments = $"/select,\"{track!.Path}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法打开资源管理器：" + ex.Message, "在资源管理器浏览",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>设置页"关于"中的开发者博客：用系统默认浏览器打开。</summary>
        private void DeveloperBlog_Click(object sender, RoutedEventArgs e)
        {
            const string url = "https://grandkian123.top";
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "无法打开浏览器：" + ex.Message, "开发者博客",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ContextDelete_Click(object sender, RoutedEventArgs e)
        {
            TrackContextPopup.IsOpen = false;
            if (_contextTrack != null)
            {
                _vm.RemoveTrack(_contextTrack);
                _contextTrack = null;
            }
        }

        // ---- 播放列表弹窗 ----

        /// <summary>底部播放列表按钮：打开内置播放列表弹窗（先同步队列数据）。</summary>
        private void PlaylistBtn_Click(object sender, RoutedEventArgs e)
        {
            _vm.RefreshPlayQueue();
            _vm.EnsureQueueThumbnails();
            PlaylistOverlay.Visibility = Visibility.Visible;
        }

        private void PlaylistClose_Click(object sender, RoutedEventArgs e)
            => PlaylistOverlay.Visibility = Visibility.Collapsed;

        // ---- 通用确认弹窗（内置，非系统窗口）----

        private TaskCompletionSource<bool>? _confirmTcs;

        /// <summary>显示"此操作会覆盖当前播放列表"确认弹窗，返回用户选择。</summary>
        private Task<bool> ShowQueueOverwriteConfirmAsync()
            => ShowConfirmAsync("提示", "此操作会覆盖当前播放列表，是否继续？", "是", "否");

        /// <summary>显示通用确认弹窗，返回用户是否选择"是"。</summary>
        private Task<bool> ShowConfirmAsync(string title, string message, string yesText, string noText)
        {
            ConfirmTitle.Text = title;
            ConfirmMessage.Text = message;
            ConfirmYesBtn.Content = yesText;
            ConfirmNoBtn.Content = noText;
            ConfirmNoBtn.Visibility = Visibility.Visible;
            _confirmTcs = new TaskCompletionSource<bool>();
            ConfirmOverlay.Visibility = Visibility.Visible;
            return _confirmTcs.Task;
        }

        /// <summary>单按钮提示弹窗（替代系统 MessageBox）。</summary>
        private Task<bool> ShowMessageAsync(string title, string message)
        {
            ConfirmTitle.Text = title;
            ConfirmMessage.Text = message;
            ConfirmYesBtn.Content = "确定";
            ConfirmNoBtn.Visibility = Visibility.Collapsed;
            _confirmTcs = new TaskCompletionSource<bool>();
            ConfirmOverlay.Visibility = Visibility.Visible;
            return _confirmTcs.Task;
        }

        private void ConfirmYes_Click(object sender, RoutedEventArgs e) => CloseConfirm(true);
        private void ConfirmNo_Click(object sender, RoutedEventArgs e) => CloseConfirm(false);

        private void CloseConfirm(bool result)
        {
            ConfirmOverlay.Visibility = Visibility.Collapsed;
            ConfirmNoBtn.Visibility = Visibility.Visible; // 单按钮提示用完后恢复，避免影响后续确认弹窗
            var tcs = _confirmTcs;
            _confirmTcs = null;
            tcs?.TrySetResult(result);
        }

        // ---- 从 URL 导入音源弹窗（内置，非系统窗口）----

        private TaskCompletionSource<string?>? _importUrlTcs;

        /// <summary>显示 URL 输入弹窗，返回用户输入的直链；取消返回 null。</summary>
        private Task<string?> ShowImportUrlDialogAsync()
        {
            ImportUrlBox.Text = "";
            ImportUrlError.Visibility = Visibility.Collapsed;
            _importUrlTcs = new TaskCompletionSource<string?>();
            ImportUrlOverlay.Visibility = Visibility.Visible;
            // 布局完成后再聚焦，确保遮罩刚显示时输入框已可接收键盘输入
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ImportUrlBox.Focus();
            }), System.Windows.Threading.DispatcherPriority.Input);
            return _importUrlTcs.Task;
        }

        private void ImportUrlOk_Click(object sender, RoutedEventArgs e)
        {
            var url = ImportUrlBox.Text.Trim();
            if (url.Length == 0 || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                ImportUrlError.Text = "请输入以 http/https 开头的直链";
                ImportUrlError.Visibility = Visibility.Visible;
                return;
            }
            CloseImportUrl(url);
        }

        private void ImportUrlCancel_Click(object sender, RoutedEventArgs e) => CloseImportUrl(null);

        private void ImportUrlBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; ImportUrlOk_Click(sender, e); }
            else if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; CloseImportUrl(null); }
        }

        private void CloseImportUrl(string? value)
        {
            ImportUrlOverlay.Visibility = Visibility.Collapsed;
            var tcs = _importUrlTcs;
            _importUrlTcs = null;
            tcs?.TrySetResult(value);
        }

        // ---- 添加文件夹弹窗（内置，非系统窗口）----

        private TaskCompletionSource<(bool ok, string path, bool createPlaylist, string name)>? _addFolderTcs;
        private string _addFolderPath = "";

        /// <summary>显示添加文件夹弹窗，返回 (是否确定, 文件夹路径, 是否创建歌单, 歌单名)。</summary>
        private Task<(bool ok, string path, bool createPlaylist, string name)> ShowAddFolderDialogAsync()
        {
            _addFolderPath = "";
            AddFolderFolderText.Text = "未选择文件夹";
            AddFolderFolderText.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondary");
            AddFolderNameBox.Text = "";
            AddFolderCreateChk.IsChecked = false;
            AddFolderError.Visibility = Visibility.Collapsed;
            UpdateAddFolderPlaylistPanel();

            _addFolderTcs = new TaskCompletionSource<(bool, string, bool, string)>();
            AddFolderOverlay.Visibility = Visibility.Visible;
            return _addFolderTcs.Task;
        }

        private void AddFolderBrowse_Click(object sender, RoutedEventArgs e)
        {
            using var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "选择包含音乐文件（及同名 .lrc 歌词）的文件夹",
                ShowNewFolderButton = false
            };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            {
                _addFolderPath = dlg.SelectedPath;
                AddFolderFolderText.Text = _addFolderPath;
                AddFolderFolderText.Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary");
                // 默认歌单名用文件夹名
                if (string.IsNullOrWhiteSpace(AddFolderNameBox.Text))
                {
                    try
                    {
                        AddFolderNameBox.Text = System.IO.Path.GetFileName(
                            System.IO.Path.GetFullPath(_addFolderPath).TrimEnd(
                                System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
                    }
                    catch { /* ignore */ }
                }
            }
        }

        private void AddFolderCreate_Changed(object sender, RoutedEventArgs e) => UpdateAddFolderPlaylistPanel();

        private void UpdateAddFolderPlaylistPanel()
        {
            // 不创建歌单时隐藏歌单名称输入区
            AddFolderNamePanel.Visibility = AddFolderCreateChk.IsChecked == true
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AddFolderOk_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_addFolderPath))
            {
                AddFolderError.Text = "请先选择一个文件夹。";
                AddFolderError.Visibility = Visibility.Visible;
                return;
            }

            bool create = AddFolderCreateChk.IsChecked == true;
            string name = AddFolderNameBox.Text?.Trim() ?? "";
            if (create && string.IsNullOrWhiteSpace(name))
            {
                AddFolderError.Text = "请输入歌单名称。";
                AddFolderError.Visibility = Visibility.Visible;
                AddFolderNameBox.Focus();
                return;
            }

            CloseAddFolder((true, _addFolderPath, create, name));
        }

        private void AddFolderCancel_Click(object sender, RoutedEventArgs e)
            => CloseAddFolder((false, "", false, ""));

        private void CloseAddFolder((bool ok, string path, bool createPlaylist, string name) result)
        {
            AddFolderOverlay.Visibility = Visibility.Collapsed;
            var tcs = _addFolderTcs;
            _addFolderTcs = null;
            tcs?.TrySetResult(result);
        }

        // ---- 新建歌单弹窗（内置，非系统窗口）----

        /// <summary>下拉来源中代表"在线分页已加载歌曲"的伪条目。</summary>
        private const string OnlineSongsEntry = "在线歌曲";

        private void CreatePlaylist_Click(object sender, RoutedEventArgs e)
        {
            CreatePlaylistNameBox.Text = "";
            CreatePlaylistError.Visibility = Visibility.Collapsed;
            // 来源 = 已添加的文件夹 + 在线歌曲；默认选第一项（无文件夹时即在线歌曲）
            var sources = new List<string>(_vm.MusicFolders) { OnlineSongsEntry };
            CreatePlaylistFolderCombo.ItemsSource = sources;
            CreatePlaylistFolderCombo.SelectedIndex = 0;
            RefreshCreatePlaylistSongs();
            CreatePlaylistOverlay.Visibility = Visibility.Visible;
            CreatePlaylistNameBox.Focus();
        }

        private void CreatePlaylistFolder_Changed(object sender, SelectionChangedEventArgs e)
            => RefreshCreatePlaylistSongs();

        /// <summary>按所选来源列出歌曲：文件夹 → 该文件夹下的本地歌曲；在线歌曲 → 在线分页已加载的搜索结果。</summary>
        private void RefreshCreatePlaylistSongs()
        {
            if (CreatePlaylistSongList == null) return;
            CreatePlaylistSongList.SelectedItems.Clear();
            var source = CreatePlaylistFolderCombo.SelectedItem as string;

            if (string.Equals(source, OnlineSongsEntry, StringComparison.Ordinal))
            {
                // 在线分页展示的曲目：Tracks 中已解析播放链的网络歌曲（OnlineMusic / ResolvedStream）
                var online = _vm.Tracks.Where(t => t.SourceKind != Models.TrackSourceKind.LocalFile).ToList();
                CreatePlaylistSongList.ItemsSource = online;
                CreatePlaylistCountText.Text = online.Count == 0
                    ? "在线分页暂无已解析的歌曲"
                    : $"已选 0 首（共 {online.Count} 首）";
                return;
            }

            if (string.IsNullOrWhiteSpace(source))
            {
                CreatePlaylistSongList.ItemsSource = null;
                CreatePlaylistCountText.Text = "请选择来源";
                return;
            }

            string root = source.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
                          + System.IO.Path.DirectorySeparatorChar;
            var list = _vm.Tracks
                .Where(t => !string.IsNullOrEmpty(t.Path) && t.Path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                .ToList();
            CreatePlaylistSongList.ItemsSource = list;
            CreatePlaylistCountText.Text = list.Count == 0 ? "该文件夹下暂无歌曲" : $"已选 0 首（共 {list.Count} 首）";
        }

        private void CreatePlaylistSelection_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (CreatePlaylistCountText == null) return;
            CreatePlaylistCountText.Text = $"已选 {CreatePlaylistSongList.SelectedItems.Count} 首";
        }

        private void CreatePlaylistCancel_Click(object sender, RoutedEventArgs e)
            => CreatePlaylistOverlay.Visibility = Visibility.Collapsed;

        private void CreatePlaylistOk_Click(object sender, RoutedEventArgs e)
        {
            string name = CreatePlaylistNameBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(name))
            {
                CreatePlaylistError.Text = "请输入歌单名称。";
                CreatePlaylistError.Visibility = Visibility.Visible;
                CreatePlaylistNameBox.Focus();
                return;
            }

            // 列表项均为 Track（本地或已解析的在线歌曲），统一按路径创建
            var paths = CreatePlaylistSongList.SelectedItems.Cast<Models.Track>().Select(t => t.Path).ToList();
            var playlist = _vm.CreatePlaylist(name, paths);

            CreatePlaylistOverlay.Visibility = Visibility.Collapsed;
            // 创建后切到歌单页并选中新歌单
            _vm.CurrentPage = Models.AppPage.Playlists;
            _vm.SelectPlaylist(playlist);
        }

        // ---- 外观设置（主题 / 强调色 / 封面主色染色）----

        private Color? _coverColor;

        /// <summary>按当前外观设置刷新全局配色，并同步设置页控件状态。</summary>
        private void ApplyAppearance()
        {
            // 强调色用"实际生效色"：开启封面染色时取自封面次要色，否则为用户自定义色
            ThemeService.Apply(_vm.ThemeDark, _vm.EffectiveAccentHex);
            ThemeService.ApplyCoverTint(_coverColor, _vm.UseCoverColor);
            ApplyNowPlayingBackground();
            ApplyAccentToLocalBrushes();
            // 导航栏选中态是代码赋的本地值，ThemeService 会替换画刷实例，
            // 必须重新赋值，否则要等切换页面才更新
            UpdateNavButtons();
            SyncAppearanceControls();
        }

        /// <summary>
        /// 歌词对齐：普通模式全部居中；进入歌词全屏后，正文/逐字行左对齐、对唱行右对齐。
        /// 模板里全部用 DynamicResource 引用这组资源，切一次即对所有已生成/后续生成的行生效。
        /// </summary>
        private void ApplyLyricAlignment()
        {
            bool fullscreen = _isLyricsFullscreen;
            Resources["LyricTextAlignment"] = fullscreen ? TextAlignment.Left : TextAlignment.Center;
            Resources["LyricDuetTextAlignment"] = fullscreen ? TextAlignment.Right : TextAlignment.Center;
            Resources["LyricRowAlignment"] = fullscreen ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            Resources["LyricDuetRowAlignment"] = fullscreen ? HorizontalAlignment.Right : HorizontalAlignment.Center;
            // 逐字词块用自定义面板：普通模式整块居中；全屏让面板铺满歌词列，行内才能靠左/靠右。
            Resources["LyricWordsHostAlignment"] = fullscreen ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
            // 间奏等待圆点跟随歌词对齐：全屏歌词靠左时圆点也贴到歌词文字左缘（横向位置
            // 在逐帧定位里按行容器的实际坐标算出），普通模式仍居中。
            // 圆点的 Margin 由逐帧定位写入（含 Y 偏移），这里让位置缓存失效，下一帧按新对齐重写。
            InterludeDots.HorizontalAlignment = fullscreen ? HorizontalAlignment.Left : HorizontalAlignment.Center;
            _interludeDotsY = double.NaN;
            _interludeDotsLeft = double.NaN;
        }

        /// <summary>按设置页的"歌词大小"写回字号资源（模板与预览都用 DynamicResource，
        /// 只需改资源即全量联动，无需遍历视觉树）。</summary>
        private void ApplyLyricFontSize()
        {
            double size = _vm.LyricFontSize;
            // 行高固定为字号 1.2 倍，句间距 ≈ 行高 1.36 倍（与原 32.4 / 44 的比例一致）
            double lineHeight = Math.Round(size * 1.2, 1);
            Resources["LyricFontSize"] = size;
            Resources["LyricLineHeight"] = lineHeight;
            Resources["LyricMaxHeight"] = Math.Round(lineHeight * 6, 1);
            Resources["LyricLineMargin"] = new Thickness(0, 0, 0, Math.Round(lineHeight * 1.36));
            // 译文副行明显小于主歌词（约 66%）；不再限制高度与行数，长译文完整显示。
            double translationSize = Math.Round(size * 0.66, 1);
            Resources["LyricTranslationFontSize"] = translationSize;
            // 对唱行收缩到主歌词的 82%（行高同步收缩，见 LyricDuetLineHeight）。
            Resources["LyricDuetFontSize"] = Math.Round(size * 0.82, 1);
            Resources["LyricDuetLineHeight"] = Math.Round(lineHeight * 0.82, 1);
            Resources["LyricDuetTranslationFontSize"] = Math.Round(translationSize * 0.82, 1);

            // 字号变了，词视觉缓存里的实测宽高与已应用的擦除状态全部失效，
            // 清零后由下一帧按新字号重新测量、重写渐变前沿。
            InvalidateLyricTextMetrics();
        }

        /// <summary>按设置页的"歌词字重"切换主歌词字族（细 = Regular、正常 = Bold、粗 = Heavy）。
        /// 译文副行在模板里显式绑定 AppFontFamily，不受这里影响。</summary>
        private void ApplyLyricFontWeight()
        {
            string key = _vm.LyricFontWeight switch
            {
                0 => "LyricFontThin",
                2 => "LyricFontHeavy",
                _ => "LyricFontMedium",
            };
            if (TryFindResource(key) is FontFamily family)
                Resources["LyricFontFamily"] = family;

            if (LyricWeightThinBtn != null)
            {
                LyricWeightThinBtn.IsChecked = _vm.LyricFontWeight == 0;
                LyricWeightMediumBtn.IsChecked = _vm.LyricFontWeight == 1;
                LyricWeightHeavyBtn.IsChecked = _vm.LyricFontWeight == 2;
            }

            // 不同字重的字宽/行高略有差异，逐字宽高缓存与行高度量都要按新字形重建。
            InvalidateLyricTextMetrics();
        }

        /// <summary>歌词字号或字重变化后，让逐字宽高缓存与行高度量失效并重新吸附。
        /// 两者都会改变文字实际尺寸，处理方式相同。</summary>
        private void InvalidateLyricTextMetrics()
        {
            foreach (var v in _lyricVisuals)
            {
                foreach (var w in v.Words)
                {
                    // 旧字号/字重下算出的相对前沿与新字宽不匹配，先归零（整词暗色），
                    // 由下一帧 UpdateWordErase 按新字宽重新推进。
                    ApplyWordForeground(w, w.InactiveBrush);
                    w.StopOnEnd.Offset = 0;
                    w.StopOffStart.Offset = 0;
                    w.AppliedOnEnd = double.NaN;
                    w.AppliedOffStart = double.NaN;
                    w.Width = 0;
                    w.Height = 0;
                    // 固化的词宽是按旧字形测的，必须恢复自动宽度重新测量
                    w.Root.Width = double.NaN;
                }
                // 词视觉已全部回到暗色，前缀落定记录同步清零，下一帧才会补写全亮。
                v.SettledPrefix = 0;
            }

            // 每项高度随字号改变，行高度量缓存必须重建，否则居中行仍按旧高度算位置、
            // 歌词会整体偏离视口中心。放到布局完成后的后台优先级再重建并瞬时吸附
            // （与窗口尺寸变化同一套路：不做弹簧动画，避免高亮行漂移）。
            _lyricMetricsDirty = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                LyricsBox.UpdateLayout();
                if (_lyricVisuals.Count != LyricsBox.Items.Count)
                    RebuildLyricVisualCache();
                // 直接重建度量（不等 LayoutUpdated 判断），随后按新高度瞬时吸附
                if (RebuildItemMetrics())
                    SnapLyricOffsetToTarget();
            }), DispatcherPriority.Background);
        }

        /// <summary>强调色/主题变化后，刷新代码持有的本地画刷（shuffle/repeat 图标、歌词高亮）。</summary>
        private void ApplyAccentToLocalBrushes()
        {
            // 歌词高亮必须用强调色本身；AccentHoverBrush 是按钮悬浮用的加深色，
            // 直接拿来染歌词会让高亮字整体偏暗、与主题强调色不一致。
            if (TryFindResource("AccentBrush") is SolidColorBrush accent)
                _lyricActiveBrush.Color = accent.Color;
            if (TryFindResource("TextSecondary") is SolidColorBrush secondary)
            {
                // 歌词底层的"未唱"暗字比正文次级色再淡一档：向卡片背景混入 32%。
                // 浅色主题下更浅、深色主题下更暗（都更接近背景），始终明显淡于正在唱的字，
                // 逐字擦除的过渡带也不会显得对比过重。
                var bg = TryFindResource("CardBrush") is SolidColorBrush card
                    ? card.Color
                    : Colors.White;
                const double t = 0.32;
                var c = secondary.Color;
                _lyricInactiveBrush.Color = Color.FromRgb(
                    (byte)Math.Round(c.R + (bg.R - c.R) * t),
                    (byte)Math.Round(c.G + (bg.G - c.G) * t),
                    (byte)Math.Round(c.B + (bg.B - c.B) * t));
            }
            // 设置页的歌词预览沿用与歌词面板完全相同的亮/暗色
            PreviewActiveText.Foreground = _lyricActiveBrush;
            PreviewInactiveText.Foreground = _lyricInactiveBrush;
            // 已建好的逐字渐变刷子是独立实例（不跟随上面两个共享画刷），逐个刷新色标。
            foreach (var v in _lyricVisuals)
            {
                foreach (var w in v.Words)
                {
                    w.StopOnStart.Color = _lyricActiveBrush.Color;
                    w.StopOnEnd.Color = _lyricActiveBrush.Color;
                    w.StopOffStart.Color = _lyricInactiveBrush.Color;
                    w.StopOffEnd.Color = _lyricInactiveBrush.Color;
                }
            }
            UpdateModeButtons();
        }

        private void OnCoverColorChanged(Color? c)
        {
            _coverColor = c;
            // 换歌后封面次要色可能变化，强调色也需要跟随，故整轮刷新外观
            ApplyAppearance();
        }

        /// <summary>同步设置页外观控件（主题分段按钮、强调色十六进制输入框）。</summary>
        private void SyncAppearanceControls()
        {
            if (ThemeLightBtn == null) return;
            ThemeLightBtn.IsChecked = !_vm.ThemeDark;
            ThemeDarkBtn.IsChecked = _vm.ThemeDark;
            LyricWeightThinBtn.IsChecked = _vm.LyricFontWeight == 0;
            LyricWeightMediumBtn.IsChecked = _vm.LyricFontWeight == 1;
            LyricWeightHeavyBtn.IsChecked = _vm.LyricFontWeight == 2;
            if (!AccentHexBox.IsFocused)
                AccentHexBox.Text = NormalizeHex(_vm.AccentHex);
        }

        private static string NormalizeHex(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return ThemeService.DefaultAccentHex;
            var s = hex.Trim();
            if (!s.StartsWith("#")) s = "#" + s;
            return s.ToUpperInvariant();
        }

        private void ThemeLight_Click(object sender, RoutedEventArgs e) => _vm.ThemeDark = false;
        private void ThemeDark_Click(object sender, RoutedEventArgs e) => _vm.ThemeDark = true;

        private void LyricWeightThin_Click(object sender, RoutedEventArgs e) => _vm.LyricFontWeight = 0;
        private void LyricWeightMedium_Click(object sender, RoutedEventArgs e) => _vm.LyricFontWeight = 1;
        private void LyricWeightHeavy_Click(object sender, RoutedEventArgs e) => _vm.LyricFontWeight = 2;

        private void AccentSwatch_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string hex)
                _vm.AccentHex = hex;
        }

        private void AccentHexBox_LostFocus(object sender, RoutedEventArgs e) => CommitAccentHex();

        private void AccentHexBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitAccentHex();
                Keyboard.ClearFocus();
            }
        }

        /// <summary>提交十六进制强调色输入；非法输入回退为当前值。</summary>
        private void CommitAccentHex()
        {
            var text = AccentHexBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(text)) { SyncAppearanceControls(); return; }
            if (!text.StartsWith("#")) text = "#" + text;
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(text)!;
                _vm.AccentHex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            }
            catch { /* 非法输入：保留当前强调色 */ }
            SyncAppearanceControls();
        }

        // =====================================================================
    }

    /// <summary>WPF 没有内置的 GridLength 动画，此类用于对 ColumnDefinition.Width
    /// 等 GridLength 属性做插值动画（按目标值的单位类型输出）。</summary>
    public sealed class GridLengthAnimation : AnimationTimeline
    {
        public override Type TargetPropertyType => typeof(GridLength);
        protected override Freezable CreateInstanceCore() => new GridLengthAnimation();

        public static readonly DependencyProperty FromProperty =
            DependencyProperty.Register(nameof(From), typeof(GridLength), typeof(GridLengthAnimation),
                new PropertyMetadata(new GridLength(0, GridUnitType.Auto)));
        /// <summary>起始值；保持默认 Auto 时使用属性当前值。</summary>
        public GridLength From { get => (GridLength)GetValue(FromProperty); set => SetValue(FromProperty, value); }

        public static readonly DependencyProperty ToProperty =
            DependencyProperty.Register(nameof(To), typeof(GridLength), typeof(GridLengthAnimation),
                new PropertyMetadata(new GridLength(0, GridUnitType.Auto)));
        /// <summary>结束值；保持默认 Auto 时使用属性基础值。输出单位取自该值。</summary>
        public GridLength To { get => (GridLength)GetValue(ToProperty); set => SetValue(ToProperty, value); }

        public static readonly DependencyProperty EasingFunctionProperty =
            DependencyProperty.Register(nameof(EasingFunction), typeof(IEasingFunction), typeof(GridLengthAnimation));
        public IEasingFunction? EasingFunction { get => (IEasingFunction?)GetValue(EasingFunctionProperty); set => SetValue(EasingFunctionProperty, value); }

        public override object GetCurrentValue(object defaultOriginValue, object defaultDestinationValue, AnimationClock clock)
        {
            var from = From.GridUnitType == GridUnitType.Auto ? (GridLength)defaultOriginValue : From;
            var to = To.GridUnitType == GridUnitType.Auto ? (GridLength)defaultDestinationValue : To;
            double p = clock.CurrentProgress ?? 0;
            if (EasingFunction != null) p = EasingFunction.Ease(p);
            double value = from.Value + (to.Value - from.Value) * p;
            return new GridLength(Math.Max(0, value), to.GridUnitType);
        }
    }

}
