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
using System.Windows.Media.Imaging;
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

        // ---- 歌词全屏过渡的"宽度障眼法" ----
        // 过渡期间歌词框宽度固定为终态，只让下面两个合成变换以左缘为锚还原起始几何，
        // 歌词的换行/行高/文本裁剪全程只算一次（原来是列宽+边距逐帧变化，Skia 每帧都要重排版）。
        private readonly ScaleTransform _lyricsIllusionScale = new(1, 1);
        private readonly TranslateTransform _lyricsIllusionTranslate = new(0, 0);
        private readonly TransformGroup _lyricsIllusionGroup = new();

        // 全屏封面布局：进入/退出过渡动画完成后才响应尺寸变化重定位，
        // 防止过渡动画期间被 SizeChanged 打断
        private bool _coverLayoutReady;
        // 封面动画代次令牌，快速反向时旧动画结束回调自动失效
        private int _coverAnimToken;
        // 全屏封面双图叠层中当前显示的那张（另一张作为下一次换歌的淡入层）
        private System.Windows.Controls.Image? _fullCoverActive;
        // 飞入/飞出期间是否正在逐帧补偿封面圆角（仅在过渡动画期间订阅，结束即退订）
        private bool _coverRadiusSync;

        // ---- 网络音乐搜索框的预搜索结果 ----
        private readonly DispatcherTimer _suggestionTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
        // 代次令牌：输入变化后丢弃过期的预搜索响应
        private int _suggestionGeneration;
        // 当前下拉内容对应的关键词（用于判断网络无结果时能否保留本地候选）
        private string? _suggestionShownKeyword;
        // 点击预搜索结果时同步搜索框文本，避免触发新一轮预搜索
        private bool _suppressSuggestion;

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
            // Skia 歌词视图宿主委托：控件自带逐帧循环，这里只提供播放位置/播放状态/seek 回调
            LyricsView.PositionSeconds = () => _playback.Position.TotalSeconds;
            LyricsView.IsPlaying = () => _vm.IsPlaying;
            LyricsView.SeekToSeconds = t => _vm.Seek(TimeSpan.FromSeconds(t));
            // 内存归因诊断：歌词控件侧缓存规模（行位图/辉光字形/文本路径）随切歌日志一起记录
            MemDiag.SkiaStatsProvider = () =>
            {
                var s = LyricsView.CacheStats;
                return new MemDiag.SkiaStats(s.Lines, s.Bytes, s.Glow, s.Paths);
            };
            // 进度条：点击任意位置跳转、按住拖动跟随、悬浮时间提示（见下方 Seek_* 处理器）
            SeekSlider.PreviewMouseLeftButtonDown += Seek_PreviewMouseDown;
            SeekSlider.PreviewMouseMove += Seek_PreviewMouseMove;
            SeekSlider.PreviewMouseLeftButtonUp += Seek_PreviewMouseUp;
            SeekSlider.MouseLeave += Seek_MouseLeave;
            SeekSlider.LostMouseCapture += Seek_LostMouseCapture;
            // 外观：主题/强调色/封面染色变化时刷新全局配色
            _vm.AppearanceChanged += ApplyAppearance;
            _vm.CoverColorChanged += OnCoverColorChanged;
            _vm.BackgroundImageChanged += OnBackgroundImageChanged;
            _vm.LyricFontSizeChanged += ApplyLyricFontSize;
            _vm.LyricFontWeightChanged += ApplyLyricFontWeight;
            // 歌词字号随窗口大小自动调节（不再手动设置）。
            // 经防抖计时器合并连续 SizeChanged：最大化/还原动画期间会连发多次尺寸事件，
            // 逐次重算会触发歌词全量重排+逐字渐变重建，造成还原瞬间的可见卡顿。
            SizeChanged += (_, _) =>
            {
                if (_lyricAutoSizeTimer == null)
                {
                    _lyricAutoSizeTimer = new DispatcherTimer(DispatcherPriority.Background)
                    {
                        Interval = TimeSpan.FromMilliseconds(150)
                    };
                    _lyricAutoSizeTimer.Tick += (_, _) =>
                    {
                        _lyricAutoSizeTimer!.Stop();
                        UpdateAutoLyricFontSize();
                    };
                }
                _lyricAutoSizeTimer.Stop();
                _lyricAutoSizeTimer.Start();
            };
            // 上次关闭前生效的封面色先套用：窗口一出来就是上次的背景色，
            // 等封面真正加载算出的颜色与它一致，避免"先素白、再突然染色"的跳变。
            _coverColor = _vm.SavedCoverTint;
            ApplyAppearance();
            ApplyBackgroundImage();
            ApplyLyricFontSize();
            ApplyLyricFontWeight();
            ApplyLyricAlignment();
            // 歌词障眼法的变换组：按"先缩放、后平移"应用（x' = ScaleX·x + TranslateX），
            // 原点固定在歌词框左缘，过渡期间只改这两个值。
            _lyricsIllusionGroup.Children.Add(_lyricsIllusionScale);
            _lyricsIllusionGroup.Children.Add(_lyricsIllusionTranslate);
            // 网络音乐搜索框：停止输入约 0.3s 后拉取预搜索结果，在输入框下方下拉展示
            _suggestionTimer.Tick += async (_, _) =>
            {
                _suggestionTimer.Stop();
                await RefreshOnlineSuggestionsAsync();
            };
            OnlineSearchBox.TextChanged += OnlineSearchBox_TextChanged;
            OnlineSuggestPopup.PlacementTarget = OnlineSearchBorder;
            // 歌词集合被清空重建后，把新歌词与间奏数据整体推给 Skia 歌词视图
            _vm.CurrentLyrics.CollectionChanged += (_, _) => LyricsView.SetLyrics(_vm.CurrentLyrics, _vm.Interludes);
            // 播放队列有内容时才占用系统媒体键；队列为空时释放，避免抢占其他应用的媒体键
            _playback.QueueChanged += UpdateMediaKeyRegistration;
            Closed += (_, _) =>
            {
                // 记住上次关闭前的播放列表与当前歌曲（下次启动恢复）
                _vm.SaveSession();
                UnregisterMediaKeys();
                _vm.ShutdownNowPlayingServer();
                _playback.Dispose();
            };
            // 非全局快捷键（窗口获得焦点时生效；输入框内不拦截）
            PreviewKeyDown += Window_PreviewKeyDown;
            // 全屏歌词模式下窗口尺寸变化时，封面位置即时重算
            NowPlayingCard.SizeChanged += NowPlayingCard_SizeChanged;
            // 渐隐覆盖层按卡片坐标系映射配色，其矩形变化（含全屏过渡、窗口缩放）后需重建
            LyricsFadeOverlay.SizeChanged += (_, _) => UpdateLyricsFadeOverlayFill();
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
            // 设置页目录：页面显示后按当前滚动位置刷新选中项
            PageSettings.IsVisibleChanged += SettingsPage_IsVisibleChanged;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // 首帧按实际窗口高度确定自动歌词字号
            UpdateAutoLyricFontSize();
            // Initial volume reflects the player default.
            VolumeSlider.Value = _playback.Volume;
            UpdateModeButtons();
            UpdatePlatformButton();
            UpdateNavButtons();
            UpdateOnlineAvailability();
            SyncTabButtons();
            SyncDelayBoxText();
            UpdateSettingsTocSelection(SettingsTocAppearance);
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
            // 首次启动的用户协议（确认过一次后不再出现）
            ShowAgreementIfNeeded();
            // 内存归因基线：启动完成后记一行；随后每 10 秒按工作集变化补采样，
            // 这样"滚曲库/进全屏"这类不切歌的操作也能在日志里看到。
            MemDiag.Mark("startup", _vm.Tracks);
            MemDiag.StartPeriodicSampling(() => _vm.Tracks);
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
            MemDiag.Mark("closing", _vm.Tracks);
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

        // 页面过渡的代次令牌：每次显示页面（带动画或不带动画）都递增。
        // 旧的 Storyboard.Completed 回调发现代次过期后直接返回，不再改动页面可见性。
        // 修复前，快速连点导航时旧过渡的淡出回调会把新一轮正在淡入的页面 Collapse，
        // 最终所有页面都被隐藏，内容区只剩空白。
        private int _pageTransitionVersion;
        private Storyboard? _pageTransitionStoryboard;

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
            // 曲库封面有内存预算，被淘汰的行滚回可视区时不一定触发 DataContextChanged：
            // 按索引窗口兜底补一次封面请求。
            _vm.EnsureThumbnailsAround(idx);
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
                (NavSettingsBtn, AppPage.Settings, PageSettings)
            })
            {
                bool active = cur == page;
                btn.Foreground = active ? accent : dim;
                btn.Background = active ? accentSoft : Brushes.Transparent;
                if (active && border != null) toShow = border;
            }

            if (toShow == null) return;
            if (animatePages)
                AnimatePageSwitch(toShow);
            else
                ShowPageWithoutAnimation(toShow);
        }

        /// <summary>不带动画地显示目标页，并让所有未完成的过渡失效。</summary>
        private void ShowPageWithoutAnimation(Border targetPage)
        {
            // 先递增代次再停旧动画：Stop 可能同步触发旧 Storyboard 的 Completed，
            // 其回调会因代次不匹配直接返回，不会再把刚显示的目标页隐藏。
            ++_pageTransitionVersion;
            StopPageTransition();

            foreach (var page in new[] { PageSongs, PagePlaylists, PageAlbums, PageOnline, PageSettings })
            {
                ClearPageAnimation(page);
                bool active = ReferenceEquals(page, targetPage);
                page.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                page.Opacity = active ? 1 : 0;
                if (page.RenderTransform is TranslateTransform tt)
                    tt.X = active ? 0 : -10;
            }
        }

        /// <summary>停掉正在运行的页面过渡动画；其结束回调会因代次过期而被忽略。</summary>
        private void StopPageTransition()
        {
            var sb = _pageTransitionStoryboard;
            _pageTransitionStoryboard = null;
            sb?.Stop(this);
        }

        /// <summary>清掉页面属性上可能残留的动画时钟（FillBehavior.HoldEnd 的时钟会压过本地值）。</summary>
        private static void ClearPageAnimation(UIElement page)
        {
            page.BeginAnimation(UIElement.OpacityProperty, null);
            if (page.RenderTransform is TranslateTransform tt)
                tt.BeginAnimation(TranslateTransform.XProperty, null);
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

        // ---- 渐变动画工具 ----
        private static readonly TimeSpan PageFadeInDur = TimeSpan.FromMilliseconds(280);
        private static readonly TimeSpan PageFadeOutDur = TimeSpan.FromMilliseconds(180);
        private static readonly TimeSpan ContentFadeDur = TimeSpan.FromMilliseconds(240);

        /// <summary>页面切换渐变：旧页淡出+右滑 + 新页淡入+左滑。</summary>
        private void AnimatePageSwitch(Border? targetPage)
        {
            if (targetPage == null) return;

            var allPages = new[] { PageSongs, PagePlaylists, PageAlbums, PageOnline, PageSettings };

            // 1) 先记录每页当前的透明度/位移（可能正被上一轮过渡驱动），再停掉旧动画。
            //    停掉后把快照写回本地值，避免页面"跳"回初始值造成闪烁。
            var snapshot = new Dictionary<Border, (double Opacity, double X)>();
            foreach (var page in allPages)
                snapshot[page] = (page.Opacity, GetPageOffsetX(page));

            // 2) 递增代次令牌：旧过渡（含 Stop 同步触发的 Completed）从此失效，
            //    不会再把这一轮要显示的页面 Collapse。
            ++_pageTransitionVersion;
            StopPageTransition();

            foreach (var page in allPages)
            {
                ClearPageAnimation(page);
                page.Opacity = snapshot[page].Opacity;
                if (page.RenderTransform is TranslateTransform tt)
                    tt.X = snapshot[page].X;
            }

            var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
            var sb = new Storyboard();
            bool anyHiding = false;

            // 3) 旧页：淡出 + 向右滑出。动画结束后由 Completed 统一 Collapse。
            foreach (var page in allPages)
            {
                if (ReferenceEquals(page, targetPage)) continue;

                if (page.Visibility != Visibility.Visible)
                {
                    page.Opacity = 0;
                    if (page.RenderTransform is TranslateTransform hiddenTt)
                        hiddenTt.X = -10;
                    continue;
                }

                anyHiding = true;
                AddPageFade(sb, page, snapshot[page].Opacity, 0, PageFadeOutDur, easeIn, TimeSpan.Zero);
                AddPageSlide(sb, page, snapshot[page].X, 8, PageFadeOutDur, easeIn, TimeSpan.Zero);
            }

            // 4) 新页：在旧页淡出一半时开始淡入。
            //    BeginTime 延迟期间属性使用本地值（= 开始时的快照），因此不会先闪一下。
            var targetTt = GetOrCreateTranslate(targetPage);
            if (targetPage.Visibility != Visibility.Visible)
            {
                targetPage.Opacity = 0;
                targetTt.X = -10;
                snapshot[targetPage] = (0, -10);
            }
            targetPage.Visibility = Visibility.Visible;

            TimeSpan begin = anyHiding ? TimeSpan.FromMilliseconds(80) : TimeSpan.Zero;
            AddPageFade(sb, targetPage, snapshot[targetPage].Opacity, 1, PageFadeInDur, easeOut, begin);
            AddPageSlide(sb, targetPage, snapshot[targetPage].X, 0, TimeSpan.FromMilliseconds(340), easeOut, begin);

            // 5) 结束回调只认最新一次过渡：清掉 HoldEnd 时钟并把最终状态写成本地值，
            //    保证目标页可见、其余页隐藏，不会出现"全部隐藏"的空白。
            int version = _pageTransitionVersion;
            sb.Completed += (_, __) =>
            {
                if (version != _pageTransitionVersion) return;

                if (ReferenceEquals(_pageTransitionStoryboard, sb))
                    _pageTransitionStoryboard = null;

                foreach (var page in allPages)
                {
                    ClearPageAnimation(page);
                    bool active = ReferenceEquals(page, targetPage);
                    page.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                    page.Opacity = active ? 1 : 0;
                    if (page.RenderTransform is TranslateTransform tt)
                        tt.X = active ? 0 : -10;
                }
            };

            _pageTransitionStoryboard = sb;
            sb.Begin(this, true);
        }

        private static double GetPageOffsetX(UIElement page) =>
            page.RenderTransform is TranslateTransform tt ? tt.X : 0;

        /// <summary>给页面加一段透明度动画（HoldEnd，结束时由 Completed 统一落定）。</summary>
        private static void AddPageFade(Storyboard sb, UIElement target, double from, double to,
            TimeSpan duration, IEasingFunction easing, TimeSpan beginTime)
        {
            var anim = new DoubleAnimation
            {
                From = from, To = to, Duration = duration, BeginTime = beginTime,
                EasingFunction = easing, FillBehavior = FillBehavior.HoldEnd
            };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, new PropertyPath(UIElement.OpacityProperty));
            sb.Children.Add(anim);
        }

        /// <summary>给页面加一段水平位移动画（HoldEnd，结束时由 Completed 统一落定）。</summary>
        private static void AddPageSlide(Storyboard sb, UIElement target, double from, double to,
            TimeSpan duration, IEasingFunction easing, TimeSpan beginTime)
        {
            var anim = new DoubleAnimation
            {
                From = from, To = to, Duration = duration, BeginTime = beginTime,
                EasingFunction = easing, FillBehavior = FillBehavior.HoldEnd
            };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, new PropertyPath("RenderTransform.(TranslateTransform.X)"));
            sb.Children.Add(anim);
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
            else if (e.PropertyName == nameof(MainViewModel.CurrentTrack))
            {
                // 新曲目：歌词列表在 OnTrackChanged 中重建，歌词视图重置滚动状态即可。
                // 播放列表弹窗若正打开，同步刷新：当前曲目恒为第一首（自动续播/切歌同样生效）。
                if (PlaylistOverlay.IsVisible) _vm.RefreshPlayQueue();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    LyricsView.ResetScroll();
                }), DispatcherPriority.Loaded);
                // 布局稳定后重建歌词渐隐覆盖层配色：无歌词→有歌词切换时覆盖层从 Collapsed
                // 恢复可见，几何/颜色都可能停留在上一首，这里兜底强制刷新一次。
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _lyricsFadeGeom = default; // 重置几何标记，绕过"几何未变即跳过"的提前返回
                    UpdateLyricsFadeOverlayFill();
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
        /// 整个歌曲页）；卡片沿用与其它组件相同的半透明 CardBrush 表面，退出时全部还原。</summary>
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

            // 过渡期间临时隐藏渐隐覆盖层（几百毫秒，仅上下渐隐边临时变硬）；
            // 过渡结束后恢复——覆盖层配色已按卡片坐标系对齐，全屏无需再隐藏。
            SuspendLyricMask();

            if (fullscreen) SongsListColumn.MinWidth = 0;

            // 若上一次动画尚未结束，先把当前视觉值固化为基础值，避免反向动画跳变。
            FreezeColumnValue(SongsListColumn);
            FreezeColumnValue(SongsSeparatorColumn);
            var leftFrom = SongsListColumn.Width;
            var sepFrom = SongsSeparatorColumn.Width;
            double minFrom = SongsListColumn.MinWidth;

            // 歌词框当前可视几何（卡片坐标系，已计入正在进行的障眼法变换）
            var (lyrFromLead, lyrFromWidth) = CaptureLyricsVisualRect();

            // 封面飞入/飞出（纯变换动画，不触发布局），并返回歌词框的目标边距
            var marginTo = AnimateCoverFullscreen(fullscreen);
            int token = _coverAnimToken;

            // 终态几何：临时切到终态强制一次 UpdateLayout 读出目标左缘/宽度，
            // 随后立刻恢复起始列宽——读取与恢复都在同一个事件里完成，不会产生中间画面，
            // 也不需要手工推算 1*/1.1* 的分配。
            var (lyrToLead, lyrToWidth) = MeasureLyricsTarget(fullscreen, marginTo, leftFrom, sepFrom, minFrom);

            // 宽度障眼法：歌词框宽度固定为终态、左对齐，用 [缩放 × 平移] 以左缘为锚把起始几何
            // 还原出来，终值收敛到 Scale=1 / Translate=0。420ms 内只有合成变换在动，
            // 歌词的换行/行高/文本裁剪一次都不重算。
            StartLyricsIllusion(lyrFromLead, lyrFromWidth, lyrToLead, lyrToWidth, marginTo,
                dur, new LyricsIllusionEase(ease, 1.35, fullscreen), () => token == _coverAnimToken);

            // 列宽 + 占位文字边距由同一 Storyboard 推进；歌词边距已瞬时写为终值（见 StartLyricsIllusion），
            // 不再参与逐帧动画，否则每帧都会改变歌词框尺寸、触发 Skia 全量重排版。
            var marginAnimPlaceholder = new ThicknessAnimation(marginTo, dur) { EasingFunction = ease };
            var storyboard = new Storyboard();
            AddStoryboardAnimation(storyboard, leftAnim, SongsListColumn, ColumnDefinition.WidthProperty);
            AddStoryboardAnimation(storyboard, sepAnim, SongsSeparatorColumn, ColumnDefinition.WidthProperty);
            AddStoryboardAnimation(storyboard, marginAnimPlaceholder, PlaceholderText, FrameworkElement.MarginProperty);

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
                PlaceholderText.BeginAnimation(FrameworkElement.MarginProperty, null);
                PlaceholderText.Margin = marginTo;

                // 撤掉固定宽度/左对齐/变换，恢复 Width=NaN + Stretch：
                // 终态宽度与动画期间一致，换行不会重算。
                EndLyricsIllusion(marginTo);

                // 过渡结束：恢复渐隐覆盖层（进出全屏都恢复）；下一布局回合（此时终态边距
                // 已完成排布）再按真实几何重算配色映射，避免用到过渡中的旧坐标。
                RestoreLyricMask();
                Dispatcher.BeginInvoke(new Action(UpdateLyricsFadeOverlayFill), DispatcherPriority.Loaded);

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
            };

            storyboard.Begin(this);
        }

        /// <summary>读歌词框当前在卡片坐标系里的可视左缘与宽度（已计入正在进行的障眼法变换）。</summary>
        private (double Lead, double Width) CaptureLyricsVisualRect()
        {
            double w = LyricsView.ActualWidth;
            if (w <= 0) return (0, 0);
            bool transformed = ReferenceEquals(LyricsView.RenderTransform, _lyricsIllusionGroup);
            double lead = LyricsView.Margin.Left + (transformed ? _lyricsIllusionTranslate.X : 0);
            double width = transformed ? w * _lyricsIllusionScale.ScaleX : w;
            return (lead, width);
        }

        /// <summary>量测歌词框在终态布局下的左缘/宽度（卡片坐标系）：临时把列宽与边距切到终态、
        /// 强制一次 UpdateLayout 读数，再立刻把列宽恢复为动画当前值——读取与恢复在同一个事件里
        /// 完成，不会渲染出中间画面，也无需手工推算 1*/1.1* 的分配。</summary>
        private (double Lead, double Width) MeasureLyricsTarget(bool fullscreen, Thickness marginTo,
            GridLength leftFrom, GridLength sepFrom, double minFrom)
        {
            // 基座先回到"无固定宽度、无变换"的自然拉伸状态
            EndLyricsIllusion(marginTo);

            SongsListColumn.MinWidth = fullscreen ? 0 : 300;
            SongsListColumn.Width = fullscreen ? new GridLength(0, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
            SongsSeparatorColumn.Width = new GridLength(fullscreen ? 0 : 20, GridUnitType.Pixel);
            UpdateLayout();

            var result = CaptureLyricsVisualRect();

            // 恢复动画起点：列宽回到固化后的当前值，歌词框随后由 StartLyricsIllusion 接管
            SongsListColumn.Width = leftFrom;
            SongsListColumn.MinWidth = minFrom;
            SongsSeparatorColumn.Width = sepFrom;
            return result;
        }

        /// <summary>歌词框宽度障眼法：过渡期间把宽度固定为终态、左对齐，用 [缩放, 平移]（原点在左缘）
        /// 把起始几何还原出来，并随列宽动画一起收敛到 Scale=1 / Translate=0。
        /// 全程只有合成变换，歌词的换行/行高/文本裁剪一次都不重算。</summary>
        private void StartLyricsIllusion(double fromLead, double fromWidth, double toLead, double toWidth,
            Thickness marginTo, TimeSpan dur, IEasingFunction ease, Func<bool> isValid)
        {
            // 卡片尚未布局、量不出几何时退化为直接应用终态
            if (toWidth <= 0.5 || fromWidth <= 0.5)
            {
                EndLyricsIllusion(marginTo);
                return;
            }

            LyricsView.BeginAnimation(FrameworkElement.MarginProperty, null);
            LyricsView.Margin = marginTo;
            LyricsView.Width = toWidth;
            LyricsView.HorizontalAlignment = HorizontalAlignment.Left;
            LyricsView.RenderTransformOrigin = new Point(0, 0);
            LyricsView.RenderTransform = _lyricsIllusionGroup;

            double scaleFrom = Math.Clamp(fromWidth / toWidth, 0.05, 20);
            SetTransformInstant(_lyricsIllusionScale, ScaleTransform.ScaleXProperty, scaleFrom);
            SetTransformInstant(_lyricsIllusionTranslate, TranslateTransform.XProperty, fromLead - toLead);

            AnimateTransformProp(_lyricsIllusionScale, ScaleTransform.ScaleXProperty, 1, dur, ease, isValid: isValid);
            AnimateTransformProp(_lyricsIllusionTranslate, TranslateTransform.XProperty, 0, dur, ease, isValid: isValid);
        }

        /// <summary>结束障眼法：撤掉固定宽度/左对齐/变换，恢复 Width=NaN + Stretch 自适应
        /// （终态宽度与动画期间一致，换行不会重算）。</summary>
        private void EndLyricsIllusion(Thickness margin)
        {
            LyricsView.BeginAnimation(FrameworkElement.WidthProperty, null);
            LyricsView.ClearValue(FrameworkElement.WidthProperty);
            LyricsView.HorizontalAlignment = HorizontalAlignment.Stretch;
            LyricsView.BeginAnimation(FrameworkElement.MarginProperty, null);
            LyricsView.Margin = margin;
            _lyricsIllusionScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _lyricsIllusionTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            LyricsView.RenderTransform = null;
        }

        /// <summary>障眼法的进度曲线：在标准缓动（与列宽动画同一条）之后再叠加幂函数，
        /// 让歌词的横向变换略滞后/领先于列宽的 Star 分配。Star 列转成像素是非线性的——
        /// 卡片前半程扩缩得更快，若两者同速插值，歌词可视右缘会在中途冲出卡片被裁掉。</summary>
        private sealed class LyricsIllusionEase : IEasingFunction
        {
            private readonly IEasingFunction _base;
            private readonly double _power;
            private readonly bool _entering;

            public LyricsIllusionEase(IEasingFunction baseEase, double power, bool entering)
            {
                _base = baseEase;
                _power = power;
                _entering = entering;
            }

            public double Ease(double normalizedTime)
            {
                double p = Math.Clamp(_base.Ease(normalizedTime), 0, 1);
                // 进入：先慢后快（滞后于卡片扩张）；退出：先快后慢（提前把右缘收回来）
                return _entering ? Math.Pow(p, _power) : 1 - Math.Pow(1 - p, _power);
            }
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

                // 非全屏终态：左右各 12px 外边距 + 行容器 8px 内边距 = 歌词距卡片边缘 20px
                marginTo = new Thickness(12, 0, 12, 4);
                FadeExitButton(false);
            }

            // 歌词框边距不再单独起动画：由调用方把它并入同一个 Storyboard，
            // 与列宽共用时钟，避免两套动画分别触发布局。
            // 歌词框与"聆听好音乐"占位文字（无歌词曲目）互斥显示，同步应用同一偏移，
            // 保证无歌词曲目进入全屏后文字也移到封面右侧的对应位置。
            return marginTo;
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
            UpdateLyricsFadeOverlayFill();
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
            LyricsView.BeginAnimation(MarginProperty, null);
            LyricsView.Margin = margin;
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

        /// <summary>歌词卡片使用与其它组件相同的 CardBrush 表面（透明度统一由「组件透明度」控制）。
        /// 透明度/页面底色变化后重算歌词区渐隐覆盖层，保证它始终等于卡片实际显示的颜色。</summary>
        private void RefreshLyricsFadeOverlay()
        {
            _lyricsFadeGeom = default;
            UpdateLyricsFadeOverlayFill();
        }

        // ---- 歌词区顶/底渐隐覆盖层（LyricsFadeOverlay）的配色 ----
        // 覆盖层与歌词框同矩形，用不透明的“卡片最终颜色”盖住上下边缘的歌词。
        // 卡片本身是半透明的：最终颜色 = CardBrush over 卡片下方页面底色。
        // 页面底色按窗口坐标取（纯色页面 / 封面渐变 / 图片背景），避免上下渐隐边出现色差带。
        private LinearGradientBrush? _lyricsFadeBrush;
        private (double X, double Y, double W, double H) _lyricsFadeGeom;

        private void UpdateLyricsFadeOverlayFill()
        {
            if (LyricsFadeOverlay == null) return;
            // 折叠/尚未布局时没有有效矩形，保持上一次的画刷即可
            if (LyricsFadeOverlay.ActualWidth <= 0 || LyricsFadeOverlay.ActualHeight <= 0) return;

            // 背景层与页面共用 BackdropRoot 坐标系，用它换算覆盖层在窗口中的真实位置
            Point overlayOrigin;
            try { overlayOrigin = LyricsFadeOverlay.TransformToAncestor(BackdropRoot).Transform(new Point(0, 0)); }
            catch (InvalidOperationException) { return; } // 尚未接入视觉树

            var key = (Math.Round(overlayOrigin.X, 2), Math.Round(overlayOrigin.Y, 2),
                       Math.Round(LyricsFadeOverlay.ActualWidth, 2),
                       Math.Round(LyricsFadeOverlay.ActualHeight, 2));
            if (_lyricsFadeBrush != null && _lyricsFadeGeom == key) return;
            _lyricsFadeGeom = key;

            var card = TryFindResource("CardBrush") is SolidColorBrush cb ? cb.Color : Colors.White;
            double cx = overlayOrigin.X + LyricsFadeOverlay.ActualWidth / 2;
            var pageTop = GetPageBackdropColor(new Point(cx, overlayOrigin.Y));
            var pageBottom = GetPageBackdropColor(
                new Point(cx, overlayOrigin.Y + LyricsFadeOverlay.ActualHeight));

            var brush = _lyricsFadeBrush ??= new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            brush.GradientStops.Clear();
            brush.GradientStops.Add(new GradientStop(CompositeOver(card, pageTop), 0));
            brush.GradientStops.Add(new GradientStop(CompositeOver(card, pageBottom), 1));
            LyricsFadeOverlay.Fill = brush;
        }

        /// <summary>卡片是半透明的：计算窗口坐标处、卡片下方实际可见的页面底色
        /// （纯色页面 / 封面双色渐变 / 图片背景），供渐隐覆盖层把半透明卡片背景
        /// 合成成不透明同色值，避免上下渐隐边出现色差带。</summary>
        private Color GetPageBackdropColor(Point backdropPoint)
        {
            var page = TryFindResource("PageBrush") is SolidColorBrush pb ? pb.Color : Colors.White;
            double w = BackdropRoot.ActualWidth, h = BackdropRoot.ActualHeight;
            if (w <= 1 || h <= 1) return page;

            // 封面颜色背景：直接取 CoverGradientLayer 上真实生效的 A→B 对角渐变
            if (_vm.CoverTintActive && CoverGradientLayer.Visibility == Visibility.Visible &&
                CoverGradientLayer.Background is LinearGradientBrush coverBrush &&
                coverBrush.GradientStops.Count >= 2)
            {
                var gs = coverBrush.StartPoint;
                var ge = coverBrush.EndPoint;
                double dx = (ge.X - gs.X) * w, dy = (ge.Y - gs.Y) * h;
                double denom = dx * dx + dy * dy;
                double t = denom > 0
                    ? ((backdropPoint.X - gs.X * w) * dx + (backdropPoint.Y - gs.Y * h) * dy) / denom
                    : 0;
                t = Math.Clamp(t, 0, 1);
                var first = coverBrush.GradientStops[0].Color;
                var last = coverBrush.GradientStops[coverBrush.GradientStops.Count - 1].Color;
                return Blend(first, last, t);
            }

            // 图片背景：按 ImageBrush(UniformToFill) 的映射取局部平均色，
            // 再按图层透明度压在页面纯色上
            if (_vm.ImageBackdropActive && BgImageLayer.Visibility == Visibility.Visible &&
                _bgImage != null && BgImageLayer.Opacity > 0)
            {
                var sample = SampleBackgroundImageColor(backdropPoint);
                return Blend(page, sample, Math.Clamp(BgImageLayer.Opacity, 0, 1));
            }

            return page;
        }

        /// <summary>图片背景模式下，取窗口坐标处图片（UniformToFill 居中铺满）的局部平均色。</summary>
        private Color SampleBackgroundImageColor(Point backdropPoint)
        {
            var image = _bgImage;
            double w = BackdropRoot.ActualWidth, h = BackdropRoot.ActualHeight;
            if (image == null || w <= 1 || h <= 1 || image.PixelWidth <= 0 || image.PixelHeight <= 0)
                return TryFindResource("PageBrush") is SolidColorBrush pb ? pb.Color : Colors.White;

            double scale = Math.Max(w / image.PixelWidth, h / image.PixelHeight);
            double offsetX = (w - image.PixelWidth * scale) / 2;
            double offsetY = (h - image.PixelHeight * scale) / 2;
            int cx = (int)Math.Clamp((backdropPoint.X - offsetX) / scale, 0, image.PixelWidth - 1);
            int cy = (int)Math.Clamp((backdropPoint.Y - offsetY) / scale, 0, image.PixelHeight - 1);

            const int Radius = 8; // 16×16 源像素，避免单像素噪点/极端值
            int x = Math.Max(0, cx - Radius);
            int y = Math.Max(0, cy - Radius);
            int rw = Math.Min(Radius * 2, image.PixelWidth - x);
            int rh = Math.Min(Radius * 2, image.PixelHeight - y);
            return ColorSampler.AverageColor(image, new Int32Rect(x, y, rw, rh));
        }

        /// <summary>按比例把 b 混入 a（t=0 返回 a，t=1 返回 b）。</summary>
        private static Color Blend(Color a, Color b, double t)
        {
            t = Math.Clamp(t, 0, 1);
            return Color.FromRgb(
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        /// <summary>把带 alpha 的卡片表面色压到其下方实际可见的页面底色上，得到渐隐覆盖层需要的不透明同色值。</summary>
        private static Color CompositeOver(Color over, Color below)
        {
            double a = over.A / 255.0;
            return Color.FromArgb(255,
                (byte)Math.Round(over.R * a + below.R * (1 - a)),
                (byte)Math.Round(over.G * a + below.G * (1 - a)),
                (byte)Math.Round(over.B * a + below.B * (1 - a)));
        }

        /// <summary>过渡期间是否暂挂了歌词区渐隐覆盖层（原为摘除 OpacityMask，现改为隐藏覆盖层）。</summary>
        private bool _lyricMaskSuspended;

        /// <summary>过渡期间隐藏歌词区渐隐覆盖层：过渡只有几百毫秒，隐藏后仅上下渐隐边变硬，
        /// 几乎无感。过渡结束（进出全屏都）必须调用 <see cref="RestoreLyricMask"/> 恢复，
        /// 否则上下渐隐消失，歌词顶部会出现硬边界。</summary>
        private void SuspendLyricMask()
        {
            if (_lyricMaskSuspended) return;
            _lyricMaskSuspended = true;
            LyricsFadeOverlay.Visibility = Visibility.Hidden;
        }

        private void RestoreLyricMask()
        {
            if (!_lyricMaskSuspended) return;
            // 清除本地值而非写 Visible：让 HasLyrics=False 的 Collapsed 触发器继续生效。
            LyricsFadeOverlay.ClearValue(UIElement.VisibilityProperty);
            _lyricMaskSuspended = false;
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

        /// <summary>按可视化树顺序收集全部 T 子元素（用于区分同一模板内的多个 ItemsControl）。
        /// 命中后不再向下递归：目标控件之间是兄弟关系，其内部不会再有需要收集的同类型宿主。</summary>
        private static List<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            var list = new List<T>();
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t) { list.Add(t); continue; }
                list.AddRange(FindVisualChildren<T>(child));
            }
            return list;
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
            CloseOnlineSuggestions();
            await _vm.SearchOnlineAsync();
        }

        private async void OnlineSearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // 预搜索结果下拉打开时：上下键选择、回车用选中项搜索完整结果、Esc 关闭
            if (OnlineSuggestPopup.IsOpen && _vm.OnlineSuggestions.Count > 0)
            {
                if (e.Key == Key.Down || e.Key == Key.Up)
                {
                    int count = _vm.OnlineSuggestions.Count;
                    int idx = OnlineSuggestList.SelectedIndex;
                    idx = e.Key == Key.Down ? Math.Min(count - 1, idx + 1) : Math.Max(0, idx - 1);
                    OnlineSuggestList.SelectedIndex = idx;
                    OnlineSuggestList.ScrollIntoView(OnlineSuggestList.SelectedItem);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Escape)
                {
                    CloseOnlineSuggestions();
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Enter && OnlineSuggestList.SelectedIndex >= 0)
                {
                    e.Handled = true;
                    await SearchSelectedSuggestionAsync();
                    return;
                }
            }

            if (e.Key == Key.Enter && !_vm.OnlineSearching)
            {
                CloseOnlineSuggestions();
                await _vm.SearchOnlineAsync();
            }
        }

        /// <summary>输入变化：先用已有搜索结果做本地匹配立即出候选，再防抖拉取网络预搜索。</summary>
        private void OnlineSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressSuggestion) return;
            _suggestionTimer.Stop();
            var kw = OnlineSearchBox.Text.Trim();
            if (kw.Length == 0)
            {
                CloseOnlineSuggestions();
                return;
            }
            ShowLocalSuggestions(kw);
            _suggestionTimer.Start();
        }

        /// <summary>从上次的完整搜索结果里本地过滤，输入后无需等待网络即可看到候选。</summary>
        private void ShowLocalSuggestions(string kw)
        {
            var local = _vm.OnlineSearchResults
                .Where(i => (i.Title ?? "").Contains(kw, StringComparison.OrdinalIgnoreCase)
                         || (i.Artist ?? "").Contains(kw, StringComparison.OrdinalIgnoreCase));
            var ranked = MainViewModel.RankSuggestions(local, kw, 10);
            if (ranked.Count == 0) return;

            _vm.OnlineSuggestions.Clear();
            foreach (var item in ranked) _vm.OnlineSuggestions.Add(item);
            OnlineSuggestList.SelectedIndex = -1;
            OnlineSuggestPopup.PlacementTarget = OnlineSearchBorder;
            _suggestionShownKeyword = kw;
            OnlineSuggestPopup.IsOpen = true;
        }

        /// <summary>拉取当前平台的前几条结果并弹出下拉。响应回来时会校验关键词与代次，过期结果直接丢弃。</summary>
        private async Task RefreshOnlineSuggestionsAsync()
        {
            var kw = OnlineSearchBox.Text.Trim();
            if (kw.Length == 0)
            {
                CloseOnlineSuggestions();
                return;
            }

            int gen = ++_suggestionGeneration;
            var items = await _vm.LoadSuggestionsAsync(kw);
            if (gen != _suggestionGeneration || !OnlineSearchBox.IsKeyboardFocusWithin) return;
            if (!string.Equals(OnlineSearchBox.Text.Trim(), kw, StringComparison.Ordinal)) return;

            // 网络没结果时，仅当已显示的是同关键词的本地候选才保留，避免展示过期内容；
            // 且必须重新过一遍排序去重——本地候选里可能含同名重复，
            // 不能因为"保留"就跳过宿主端筛选。
            if (items.Count == 0)
            {
                if (string.Equals(_suggestionShownKeyword, kw, StringComparison.Ordinal)
                    && _vm.OnlineSuggestions.Count > 0)
                {
                    var deduped = MainViewModel.RankSuggestions(_vm.OnlineSuggestions.ToList(), kw, 10);
                    _vm.OnlineSuggestions.Clear();
                    foreach (var item in deduped) _vm.OnlineSuggestions.Add(item);
                    OnlineSuggestPopup.IsOpen = true;
                }
                else CloseOnlineSuggestions();
                return;
            }

            _vm.OnlineSuggestions.Clear();
            foreach (var item in items) _vm.OnlineSuggestions.Add(item);

            OnlineSuggestList.SelectedIndex = -1;
            OnlineSuggestPopup.PlacementTarget = OnlineSearchBorder;
            _suggestionShownKeyword = kw;
            OnlineSuggestPopup.IsOpen = true;
        }

        private void CloseOnlineSuggestions()
        {
            _suggestionTimer.Stop();
            _suggestionGeneration++;   // 让在途请求的结果失效
            _suggestionShownKeyword = null;
            OnlineSuggestPopup.IsOpen = false;
            _vm.OnlineSuggestions.Clear();
        }

        private async void OnlineSuggestList_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (ItemsControl.ContainerFromElement(OnlineSuggestList, e.OriginalSource as DependencyObject) is not ListBoxItem row)
                return;
            OnlineSuggestList.SelectedItem = row.DataContext;
            await SearchSelectedSuggestionAsync();
        }

        /// <summary>用下拉中选中项的歌名回填搜索框，再重新搜索完整结果（不直接播放）。</summary>
        private async Task SearchSelectedSuggestionAsync()
        {
            if (OnlineSuggestList.SelectedItem is not Services.OnlineMusicItem item) return;
            CloseOnlineSuggestions();
            // 只回填歌名作为关键词（带歌手会让搜索过度精确、漏掉同名不同演绎版本），
            // 再走正常的完整搜索；这次赋值不触发新的预搜索
            var keyword = item.Title;
            _suppressSuggestion = true;
            try { _vm.OnlineSearchKeyword = keyword; }
            finally { _suppressSuggestion = false; }
            await _vm.SearchOnlineAsync();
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

        private void TrackThumbnail_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: MusicPlayer.Models.Track track })
                _vm.EnsureThumbnail(track);
        }

        /// <summary>列表行使用回收式虚拟化：滚动复用容器时只会改变 DataContext，
        /// 不会再触发 Loaded。这里在绑定到新曲目时补一次封面请求，否则滚出首屏
        /// （或被回收过的行）会一直显示空白封面。</summary>
        private void TrackThumbnail_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: MusicPlayer.Models.Track track })
                _vm.EnsureThumbnail(track);
        }

        private void AlbumCover_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: AlbumGroup album })
                _vm.EnsureAlbumCover(album);
        }

        private void AlbumCover_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: AlbumGroup album })
                _vm.EnsureAlbumCover(album);
        }

        private void AddFolderBrowse_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择包含音乐文件（及同名 .lrc 歌词）的文件夹",
                Multiselect = false
            };
            if (dlg.ShowDialog(this) == true)
            {
                _addFolderPath = dlg.FolderName;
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
            ThemeService.SetComponentOpacity(_vm.EffectiveComponentOpacity);
            ThemeService.Apply(_vm.ThemeDark, _vm.EffectiveAccentHex);
            // 图片背景启用时染色不生效（CoverTintActive=false），界面回到纯主题色
            ThemeService.ApplyCoverTint(_coverColor, _vm.CoverTintActive);
            UpdateCoverGradient();
            RefreshLyricsFadeOverlay();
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
            LyricsView.SetFullscreen(_isLyricsFullscreen);
        }

        /// <summary>歌词字号随窗口长宽自动调节：分别按高度 4.5%、宽度 2.5% 计算，
        /// 取较小值以同时适配两个方向（默认 1440×870 ≈36px，最小 1060×700 ≈26px），
        /// 不设上限。窗口缩放时经 VM.LyricFontSize 触发 ApplyLyricFontSize 全量联动。</summary>
        private void UpdateAutoLyricFontSize()
        {
            double h = ActualHeight > 1 ? ActualHeight : Height;
            double w = ActualWidth > 1 ? ActualWidth : Width;
            if (h <= 1 || w <= 1) return;
            double size = Math.Min(h * 0.045, w * 0.025);
            _vm.LyricFontSize = (int)Math.Clamp(Math.Round(size),
                MainViewModel.MinLyricFontSize, MainViewModel.MaxLyricFontSize);
        }

        /// <summary>按当前生效的歌词字号写回字号资源（模板与预览都用 DynamicResource，
        /// 只需改资源即全量联动，无需遍历视觉树）。字号由 UpdateAutoLyricFontSize 自动计算。</summary>
        private void ApplyLyricFontSize()
        {
            double size = _vm.LyricFontSize;
            // 行高固定为字号 1.2 倍，句间距 = 行高 1.20 倍（与 SkiaLyricsView.LineSpacingRatio 一致）
            double lineHeight = Math.Round(size * 1.2, 1);
            Resources["LyricFontSize"] = size;
            Resources["LyricLineHeight"] = lineHeight;
            Resources["LyricMaxHeight"] = Math.Round(lineHeight * 6, 1);
            Resources["LyricLineMargin"] = new Thickness(0, 0, 0, Math.Round(lineHeight * 1.20));
            // 译文副行明显小于主歌词（约 40%）；不再限制高度与行数，长译文完整显示。
            double translationSize = Math.Round(size * 0.40, 1);
            Resources["LyricTranslationFontSize"] = translationSize;
            // 对唱行收缩到主歌词的 82%（行高同步收缩，见 LyricDuetLineHeight）。
            Resources["LyricDuetFontSize"] = Math.Round(size * 0.82, 1);
            Resources["LyricDuetLineHeight"] = Math.Round(lineHeight * 0.82, 1);
            Resources["LyricDuetTranslationFontSize"] = Math.Round(translationSize * 0.82, 1);
            // 和声副行约为主歌词的 62%，行高按自身字号 1.2 倍收缩。
            double backgroundSize = Math.Round(size * 0.62, 1);
            Resources["LyricBackgroundFontSize"] = backgroundSize;
            Resources["LyricBackgroundLineHeight"] = Math.Round(backgroundSize * 1.2, 1);

            LyricsView.SetFont(_vm.LyricFontSize, _vm.LyricFontWeight);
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

            LyricsView.SetFont(_vm.LyricFontSize, _vm.LyricFontWeight);
        }

        /// <summary>强调色/主题变化后，刷新 Skia 歌词视图的歌词颜色
        /// （高亮 = 强调色；未唱与译文 = 次级文字色向卡片背景淡化混入）。</summary>
        private void ApplyAccentToLocalBrushes()
        {
            // 歌词高亮必须用强调色本身；AccentHoverBrush 是按钮悬浮用的加深色，
            // 直接拿来染歌词会让高亮字整体偏暗、与主题强调色不一致。
            var accentColor = Color.FromRgb(0x4F, 0x46, 0xE5);
            if (TryFindResource("AccentBrush") is SolidColorBrush accent)
                accentColor = accent.Color;
            var inactiveColor = Color.FromRgb(0x9A, 0xA0, 0xA6);
            if (TryFindResource("TextSecondary") is SolidColorBrush secondary)
            {
                // 歌词底层的"未唱"暗字比正文次级色再淡一档：向卡片背景混入。
                // 浅色主题下要更淡（55%），深色主题保持 32%，避免高亮字与底字对比过强。
                var bg = TryFindResource("CardBrush") is SolidColorBrush card
                    ? card.Color
                    : Colors.White;
                double t = _vm.ThemeDark ? 0.32 : 0.55;
                var c = secondary.Color;
                inactiveColor = Color.FromRgb(
                    (byte)Math.Round(c.R + (bg.R - c.R) * t),
                    (byte)Math.Round(c.G + (bg.G - c.G) * t),
                    (byte)Math.Round(c.B + (bg.B - c.B) * t));
            }
            LyricsView.SetColors(accentColor, inactiveColor, inactiveColor);
            UpdateModeButtons();
        }

        private void OnCoverColorChanged(Color? c)
        {
            _coverColor = c;
            // 换歌后封面次要色可能变化，强调色也需要跟随，故整轮刷新外观
            ApplyAppearance();
        }

        // ---- 自定义图片背景 ----

        /// <summary>
        /// "封面颜色"背景：颜色 A 取当前生效的页面封面色（保持原有取色），
        /// 颜色 B 按设计稿规律由 A 推导并区分主题：
        /// 浅色主题同色相、S=100%、L=80%；深色主题同色相、S=80%、L=25%。
        /// 两者组成从左上到右下的双色渐变。PageBrush 已由 ThemeService
        /// 按深浅主题混合过，因此这里不再额外区分主题。
        /// </summary>
        private void UpdateCoverGradient()
        {
            if (CoverGradientLayer == null) return;

            if (!_vm.CoverTintActive || _coverColor == null ||
                TryFindResource("PageBrush") is not SolidColorBrush pageBrush)
            {
                CoverGradientLayer.Visibility = Visibility.Collapsed;
                CoverGradientLayer.Background = null;
                return;
            }

            var start = pageBrush.Color;
            var end = ColorSampler.MakeCoverGradientEnd(start, _vm.ThemeDark);
            var brush = new LinearGradientBrush(start, end, new Point(0, 0), new Point(1, 1));
            brush.Freeze();

            CoverGradientLayer.Background = brush;
            CoverGradientLayer.Visibility = Visibility.Visible;
        }

        private BitmapSource? _bgImage;
        private string? _bgImageLoadedPath;
        private string? _bgAccentKey; // 已采样强调色对应的图片路径（切回样式时触发重采样）
        private DispatcherTimer? _lyricAutoSizeTimer; // 歌词字号自适应防抖（合并连续 SizeChanged）

        /// <summary>图片路径/图片透明度变化：刷新图片层后，歌词卡片下方透出的页面底色也会变，
        /// 需要让渐隐覆盖层重新取色（卡片本身是半透明的）。</summary>
        private void OnBackgroundImageChanged()
        {
            ApplyBackgroundImage();
            RefreshLyricsFadeOverlay();
        }

        /// <summary>按当前设置刷新图片背景层：仅"图片背景"样式生效；路径与整体透明度。
        /// ImageBrush 按图片纵横比 UniformToFill 铺满整窗；换图后从图片自动采样强调色。</summary>
        private void ApplyBackgroundImage()
        {
            if (BgImageLayer == null) return;

            string? path = _vm.ImageBackdropActive ? _vm.BackgroundImagePath : null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                BgImageLayer.Visibility = Visibility.Collapsed;
                BgImageLayer.Background = null;
                _bgAccentKey = null; // 切走样式/移除图片会清掉采样色，切回时需重新采样
                _vm.SetBackgroundAccent(null, false);
                SyncBackgroundControls();
                return;
            }

            // 仅换图时才从磁盘解码（缓存原图，滑块拖动时不重复 IO）
            if (_bgImageLoadedPath != path)
            {
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    bmp.UriSource = new Uri(path, UriKind.Absolute);
                    bmp.EndInit();
                    bmp.Freeze();
                    _bgImage = bmp;
                    _bgImageLoadedPath = path;
                }
                catch
                {
                    // 图片损坏/被占用：视为未设置，回退纯色背景
                    _bgImage = null;
                    _bgImageLoadedPath = null;
                    BgImageLayer.Visibility = Visibility.Collapsed;
                    BgImageLayer.Background = null;
                    _bgAccentKey = null;
                    _vm.SetBackgroundAccent(null, false);
                    SyncBackgroundControls();
                    return;
                }
            }

            // 强调色自动从图片选取：主色之外的次要色；黑白灰图用中性灰黑（随主题反转）。
            // 从其他背景样式切回时解码被缓存跳过，靠采样键判断需重新回填，避免强调色丢失。
            if (_bgImage != null && _bgAccentKey != path)
            {
                var dom = ColorSampler.ExtractDominantColor(_bgImage);
                var sec = ColorSampler.ExtractSecondaryColor(_bgImage, dom);
                _vm.SetBackgroundAccent(
                    sec.HasValue ? $"#{sec.Value.R:X2}{sec.Value.G:X2}{sec.Value.B:X2}" : null,
                    !sec.HasValue);
                _bgAccentKey = path;
            }

            if (_bgImage == null)
            {
                BgImageLayer.Visibility = Visibility.Collapsed;
                BgImageLayer.Background = null;
                SyncBackgroundControls();
                return;
            }

            // 拖动“图片透明度”时图片本身没变：只更新 Opacity，避免每次 Tick
            // 都新建 ImageBrush、重设 Background 并触发整层重绘。
            if (BgImageLayer.Background is ImageBrush currentBrush &&
                ReferenceEquals(currentBrush.ImageSource, _bgImage))
            {
                BgImageLayer.Opacity = _vm.BackgroundOpacity;
                BgImageLayer.Visibility = Visibility.Visible;
                SyncBackgroundControls();
                return;
            }

            var ib = new ImageBrush(_bgImage)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };
            ib.Freeze();

            BgImageLayer.Opacity = _vm.BackgroundOpacity;
            BgImageLayer.Background = ib;
            BgImageLayer.Visibility = Visibility.Visible;
            SyncBackgroundControls();
        }

        /// <summary>同步设置页"图片背景"控件状态：路径文本、移除按钮、两个滑块的显隐。</summary>
        private void SyncBackgroundControls()
        {
            if (BgImagePickBtn == null) return;
            bool has = _vm.ImageBackdropActive
                       && !string.IsNullOrWhiteSpace(_vm.BackgroundImagePath) && File.Exists(_vm.BackgroundImagePath);
            BgImagePathText.Text = has ? Path.GetFileName(_vm.BackgroundImagePath!) : "";
            BgImageClearBtn.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BgImagePick_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择背景图片",
                Filter = "图片文件 (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp|所有文件 (*.*)|*.*",
            };
            if (!string.IsNullOrWhiteSpace(_vm.BackgroundImagePath))
            {
                try { dlg.InitialDirectory = Path.GetDirectoryName(_vm.BackgroundImagePath); } catch { /* 忽略 */ }
            }
            if (dlg.ShowDialog(this) == true)
                _vm.BackgroundImagePath = dlg.FileName;
        }

        private void BgImageClear_Click(object sender, RoutedEventArgs e) => _vm.BackgroundImagePath = null;

        /// <summary>背景样式下拉切换：无 / 封面颜色 / 图片背景。</summary>
        private void BgStyle_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_vm == null) return;
            if (sender is ComboBox cb && cb.SelectedItem is ComboBoxItem it && it.Tag is string tag)
                _vm.BackgroundStyle = tag;
        }

        /// <summary>同步设置页外观控件（主题分段按钮、强调色十六进制输入框）。</summary>
        private void SyncAppearanceControls()
        {
            if (ThemeLightBtn == null) return;
            ThemeLightBtn.IsChecked = _vm.ThemeMode == AppThemeMode.Light;
            ThemeDarkBtn.IsChecked = _vm.ThemeMode == AppThemeMode.Dark;
            ThemeSystemBtn.IsChecked = _vm.ThemeMode == AppThemeMode.System;
            LyricWeightThinBtn.IsChecked = _vm.LyricFontWeight == 0;
            LyricWeightMediumBtn.IsChecked = _vm.LyricFontWeight == 1;
            LyricWeightHeavyBtn.IsChecked = _vm.LyricFontWeight == 2;
            if (!AccentHexBox.IsFocused)
                AccentHexBox.Text = NormalizeHex(_vm.AccentHex);
            BgStyleCombo.SelectedIndex = _vm.BackgroundStyle switch { "cover" => 1, "image" => 2, _ => 0 };
        }

        private static string NormalizeHex(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return ThemeService.DefaultAccentHex;
            var s = hex.Trim();
            if (!s.StartsWith("#")) s = "#" + s;
            return s.ToUpperInvariant();
        }

        // ---- 设置页左侧目录 ----

        private Button? _settingsTocActive;
        // 点击目录触发的程序化滚动会引发 ScrollChanged；抑制一次，避免高亮被
        // “当前视口顶部所在分区”覆盖（例如内容末尾的分区无法滚到顶部）。
        private bool _suppressSettingsTocScrollSpy;

        /// <summary>设置页目录点击：滚动到对应分区；"外观"回到页面顶部。</summary>
        private void SettingsToc_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || SettingsScroll == null) return;

            FrameworkElement? target = (btn.Tag as string) switch
            {
                "library" => SettingsSectionLibrary,
                "sources" => SettingsSectionSources,
                "extensions" => SettingsSectionExtensions,
                "smtc" => SettingsSectionSmtc,
                "share" => SettingsSectionShare,
                "about" => SettingsSectionAbout,
                _ => null // appearance：没有独立分区标题，直接回顶部
            };

            SuppressSettingsTocScrollSpy();

            if (target == null)
            {
                SettingsScroll.ScrollToTop();
                UpdateSettingsTocSelection(SettingsTocAppearance);
                return;
            }

            try
            {
                SettingsScroll.UpdateLayout();
                Point pos = target.TransformToAncestor(SettingsScroll).Transform(new Point(0, 0));
                double offset = SettingsScroll.VerticalOffset + pos.Y - 12;
                SettingsScroll.ScrollToVerticalOffset(
                    Math.Clamp(offset, 0, Math.Max(0, SettingsScroll.ScrollableHeight)));
            }
            catch
            {
                target.BringIntoView();
            }
            UpdateSettingsTocSelection(btn);
        }

        /// <summary>阻止随后的 ScrollChanged 覆盖本次点击的选中项（下一次滚动时恢复）。</summary>
        private void SuppressSettingsTocScrollSpy()
        {
            _suppressSettingsTocScrollSpy = true;
            Dispatcher.BeginInvoke(new Action(() => _suppressSettingsTocScrollSpy = false),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private void SettingsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_suppressSettingsTocScrollSpy) return;
            if (e.VerticalChange == 0 && e.ExtentHeightChange == 0) return;
            UpdateSettingsTocFromScroll();
        }

        private void SettingsPage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!PageSettings.IsVisible) return;
            // 页面刚显示时布局尚未完成，延后到 Loaded 优先级再计算高亮。
            Dispatcher.BeginInvoke(new Action(UpdateSettingsTocFromScroll),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>按当前滚动位置高亮目录中对应的分区。</summary>
        private void UpdateSettingsTocFromScroll()
        {
            if (SettingsScroll == null || !PageSettings.IsVisible) return;

            var sections = new (Button Btn, FrameworkElement? Anchor)[]
            {
                (SettingsTocAppearance, SettingsPageTitle),
                (SettingsTocLibrary, SettingsSectionLibrary),
                (SettingsTocSources, SettingsSectionSources),
                (SettingsTocExtensions, SettingsSectionExtensions),
                (SettingsTocSmtc, SettingsSectionSmtc),
                (SettingsTocShare, SettingsSectionShare),
                (SettingsTocAbout, SettingsSectionAbout)
            };

            Button active = SettingsTocAppearance;
            // 滚到底部时最后几个分区无法滚到视口顶部，直接高亮最后一项。
            if (SettingsScroll.ScrollableHeight > 0 &&
                SettingsScroll.VerticalOffset >= SettingsScroll.ScrollableHeight - 0.5)
            {
                UpdateSettingsTocSelection(SettingsTocAbout);
                return;
            }

            double threshold = SettingsScroll.VerticalOffset + 48;
            foreach (var (sectionBtn, anchor) in sections)
            {
                if (anchor == null) continue;
                try
                {
                    double y = anchor.TransformToAncestor(SettingsScroll).Transform(new Point(0, 0)).Y
                               + SettingsScroll.VerticalOffset;
                    if (y <= threshold) active = sectionBtn;
                }
                catch { /* 尚未参与布局时忽略 */ }
            }
            UpdateSettingsTocSelection(active);
        }

        /// <summary>目录选中态：强调色文字 + 浅强调色底。
        /// 用动态资源引用而不是缓存画刷实例：封面染色/图片背景采样色/深浅主题切换时，
        /// ThemeService 会替换或改色这些资源，动态引用才能立即跟随。</summary>
        private void UpdateSettingsTocSelection(Button active)
        {
            if (ReferenceEquals(_settingsTocActive, active)) return;
            _settingsTocActive = active;

            foreach (var b in new[] { SettingsTocAppearance, SettingsTocLibrary, SettingsTocSources,
                                      SettingsTocExtensions, SettingsTocSmtc, SettingsTocShare, SettingsTocAbout })
            {
                if (ReferenceEquals(b, active))
                {
                    b.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
                    b.SetResourceReference(Control.BackgroundProperty, "AccentSoftBrush");
                }
                else
                {
                    b.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
                    b.Background = Brushes.Transparent;
                }
            }
        }

        private void ThemeLight_Click(object sender, RoutedEventArgs e)
        {
            _vm.ThemeMode = AppThemeMode.Light;
            SyncAppearanceControls();
        }

        private void ThemeDark_Click(object sender, RoutedEventArgs e)
        {
            _vm.ThemeMode = AppThemeMode.Dark;
            SyncAppearanceControls();
        }

        private void ThemeSystem_Click(object sender, RoutedEventArgs e)
        {
            _vm.ThemeMode = AppThemeMode.System;
            SyncAppearanceControls();
        }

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
