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
        private DesktopLyricsWindow? _desktopLyrics;
        private bool _isDragging;
        private bool _isLyricsFullscreen;
        // 沉浸式全屏交叉淡入淡出：切换前画面快照，覆盖在新布局上淡出
        private Image? _transitionSnapshot;
        // 当前全屏使用的呈现方式：fill=填充（旧版），immersive=沉浸式
        private string _activeFullscreenMode = "immersive";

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
            InitializeVmPropertyHandlers();
            // Skia 歌词视图宿主委托：控件自带逐帧循环，这里只提供播放位置/播放状态/seek 回调
            LyricsView.PositionSeconds = () => _playback.Position.TotalSeconds - _vm.LyricsViewDelaySeconds;
            LyricsView.IsPlaying = () => _vm.IsPlaying;
            LyricsView.SeekToSeconds = t => _vm.Seek(TimeSpan.FromSeconds(t + _vm.LyricsViewDelaySeconds));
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
            UpdateDesktopLyricsVisibility();
        }

        // ---- 首次启动的用户协议 ----

        /// <summary>倒计时秒数：到点前确认按钮始终禁用。</summary>
        private const int AgreementCountdownSeconds = 10;

        /// <summary>确认标记文件；存在即代表已同意，后续启动不再弹窗。</summary>
        private static string AgreementFlagPath => AppPaths.FilePath("agreement-accepted.txt");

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

        /// <summary>沉浸式全屏顶部悬浮区：移入时淡入窗口三键，移出时淡出。</summary>
        private void ImmersiveTopBar_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
            => FadeImmersiveWindowButtons(1);

        private void ImmersiveTopBar_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
            => FadeImmersiveWindowButtons(0);

        private void FadeImmersiveWindowButtons(double to)
        {
            // 淡出时立即取消点击，避免看不见的按钮仍响应点击；淡入时恢复。
            ImmersiveWindowButtons.IsHitTestVisible = to > 0;
            var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
            };
            ImmersiveWindowButtons.BeginAnimation(OpacityProperty, anim);
        }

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
                case Key.Escape when _isLyricsFullscreen:
                    SetLyricsFullscreen(false);
                    e.Handled = true;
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
            {
                // 与歌单/歌曲列表一致：插播未播完时切换队列需确认覆盖，避免丢失插播曲目。
                if (_vm.NeedsOverwriteConfirm(_vm.AlbumSourceKey)
                    && !await ShowQueueOverwriteConfirmAsync())
                    return;
                await _vm.PlayAlbumTrackAsync(track);
            }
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

        // ViewModel 属性 → 视图动作的分发表：新增联动属性只需加一行，避免再维护 if/else 长链。
        private readonly Dictionary<string, Action> _vmPropertyHandlers = new(StringComparer.Ordinal);

        private void InitializeVmPropertyHandlers()
        {
            _vmPropertyHandlers[nameof(MainViewModel.SongListTab)] = SyncTabButtons;
            // 播放/暂停切换、或网络解析状态占用/让出标题位置时，重新判定跑马灯。
            _vmPropertyHandlers[nameof(MainViewModel.IsPlaying)] = UpdateMarquee;
            _vmPropertyHandlers[nameof(MainViewModel.HasOnlineTransportStatus)] = UpdateMarquee;
            // 音源/平台变化后同步搜索栏的平台按钮文字与可用状态。
            _vmPropertyHandlers[nameof(MainViewModel.SelectedPlatform)] = UpdatePlatformButton;
            _vmPropertyHandlers[nameof(MainViewModel.SelectedOnlineSource)] = UpdatePlatformButton;
            _vmPropertyHandlers[nameof(MainViewModel.Position)] = HandlePositionChanged;
            _vmPropertyHandlers[nameof(MainViewModel.AlbumArt)] = HandleAlbumArtChanged;
            _vmPropertyHandlers[nameof(MainViewModel.IsShuffle)] = HandlePlaybackModeChanged;
            _vmPropertyHandlers[nameof(MainViewModel.RepeatMode)] = HandlePlaybackModeChanged;
            _vmPropertyHandlers[nameof(MainViewModel.CurrentIndex)] = HandleCurrentIndexChanged;
            _vmPropertyHandlers[nameof(MainViewModel.LyricDelaySeconds)] = HandleLyricDelayChanged;
            _vmPropertyHandlers[nameof(MainViewModel.DesktopLyricsEnabled)] = UpdateDesktopLyricsVisibility;
            _vmPropertyHandlers[nameof(MainViewModel.DesktopLyricsLocked)] =
                () => _desktopLyrics?.SetLocked(_vm.DesktopLyricsLocked);
            _vmPropertyHandlers[nameof(MainViewModel.CurrentTrack)] = HandleCurrentTrackChanged;
        }

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is { } name && _vmPropertyHandlers.TryGetValue(name, out var handler))
                handler();
        }

        /// <summary>进度条跟随播放位置；拖动中不覆盖用户的手动位置。</summary>
        private void HandlePositionChanged()
        {
            if (_isDragging) return;
            double max = SeekSlider.Maximum;
            double val = _vm.Position.TotalSeconds;
            if (max > 0 && val <= max) SeekSlider.Value = val;
        }

        private void HandleAlbumArtChanged()
        {
            ArtImage.Source = _vm.AlbumArt;
            // 全屏模式下换歌：封面交叉渐变 + 背景跟随新封面变色；
            // 非全屏时进入全屏会同步当前封面，这里无需处理。
            if (_isLyricsFullscreen)
                SwapFullscreenCover(_vm.AlbumArtLarge ?? _vm.AlbumArt, true);
        }

        private void HandlePlaybackModeChanged()
        {
            UpdateModeButtons();
            // 随机播放开关会改变播放列表的展示顺序（打乱/恢复）
            if (PlaylistOverlay.IsVisible) _vm.RefreshPlayQueue();
        }

        /// <summary>把播放行滚入可视区；延后到 Background，让 ListView 先应用新的 SelectedIndex。</summary>
        private void HandleCurrentIndexChanged() =>
            Dispatcher.BeginInvoke(new Action(ScrollPlaylistToCurrent), DispatcherPriority.Background);

        private void HandleLyricDelayChanged()
        {
            // 滑块驱动时同步输入框文本（用户正在输入时不打断）。
            if (!LyricDelayBox.IsFocused) SyncDelayBoxText();
        }

        private void HandleCurrentTrackChanged()
        {
            // 新曲目：歌词列表在 OnTrackChanged 中重建，歌词视图重置滚动状态即可。
            // 播放列表弹窗若正打开，同步刷新：当前曲目恒为第一首（自动续播/切歌同样生效）。
            if (PlaylistOverlay.IsVisible) _vm.RefreshPlayQueue();
            Dispatcher.BeginInvoke(new Action(LyricsView.ResetScroll), DispatcherPriority.Loaded);
            // 布局稳定后重建歌词渐隐覆盖层配色：无歌词→有歌词切换时覆盖层从 Collapsed
            // 恢复可见，几何/颜色都可能停留在上一首，这里兜底强制刷新一次。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _lyricsFadeGeom = default; // 重置几何标记，绕过"几何未变即跳过"的提前返回
                UpdateLyricsFadeOverlayFill();
            }), DispatcherPriority.Loaded);
        }

        // ==================== 歌词全屏模式（实现见 MainWindow.FullscreenLyrics.cs） ====================


        // ---- 歌词区右键菜单：单曲显示延迟 / 单曲歌词来源 ----

        private void LyricsContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            LyricsDelayHeaderItem.Header = $"歌词延迟：{_vm.LyricsViewDelayText}";

            // 在线分页的歌曲没有本地歌词，固定在线 TTML：整组来源选择直接隐藏。
            bool online = _vm.CurrentTrack?.SourceKind == TrackSourceKind.OnlineMusic;
            var srcVis = online ? Visibility.Collapsed : Visibility.Visible;
            LyricsSourceSeparator.Visibility = srcVis;
            LyricsSourceHeaderItem.Visibility = srcVis;
            LyricsSourceAutoItem.Visibility = srcVis;
            LyricsSourceOnlineItem.Visibility = srcVis;
            LyricsSourceLocalFirstItem.Visibility = srcVis;
            LyricsSourceLocalOnlyItem.Visibility = srcVis;

            var mode = _vm.TrackLyricsMode;
            LyricsSourceAutoItem.IsChecked = mode == null;
            LyricsSourceOnlineItem.IsChecked = mode == LyricsSourceMode.OnlineFirst;
            LyricsSourceLocalFirstItem.IsChecked = mode == LyricsSourceMode.LocalFirst;
            LyricsSourceLocalOnlyItem.IsChecked = mode == LyricsSourceMode.LocalOnly;

            LyricsDesktopShowItem.IsChecked = _vm.DesktopLyricsEnabled;
            LyricsDesktopLockItem.IsChecked = _vm.DesktopLyricsLocked;
            LyricsDesktopLockItem.IsEnabled = _vm.DesktopLyricsEnabled;
        }

        private void LyricsDesktopShow_Click(object sender, RoutedEventArgs e)
        {
            _vm.DesktopLyricsEnabled = LyricsDesktopShowItem.IsChecked;
        }

        private void LyricsDesktopLock_Click(object sender, RoutedEventArgs e)
        {
            _vm.DesktopLyricsLocked = LyricsDesktopLockItem.IsChecked;
        }

        private void LyricsDelayAdvance01_Click(object sender, RoutedEventArgs e) =>
            _vm.AdjustLyricViewDelay(-0.1);

        private void LyricsDelayDelay01_Click(object sender, RoutedEventArgs e) =>
            _vm.AdjustLyricViewDelay(0.1);

        private void LyricsDelayAdvance_Click(object sender, RoutedEventArgs e) =>
            _vm.AdjustLyricViewDelay(-0.5);

        private void LyricsDelayDelay_Click(object sender, RoutedEventArgs e) =>
            _vm.AdjustLyricViewDelay(0.5);

        private void LyricsDelayReset_Click(object sender, RoutedEventArgs e) =>
            _vm.ResetLyricViewDelay();

        private void LyricsResearch_Click(object sender, RoutedEventArgs e) => ShowLyricsSearch();

        private void LyricsSource_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: string tag }) return;
            LyricsSourceMode? mode = tag switch
            {
                "OnlineFirst" => LyricsSourceMode.OnlineFirst,
                "LocalFirst" => LyricsSourceMode.LocalFirst,
                "LocalOnly" => LyricsSourceMode.LocalOnly,
                _ => null
            };
            _vm.SetTrackLyricsMode(mode);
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

        // ==================== 设置页外观/背景/目录（实现见 MainWindow.Settings.cs） ====================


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
