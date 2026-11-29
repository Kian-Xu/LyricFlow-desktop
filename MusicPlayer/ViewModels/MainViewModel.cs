using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.Services.Lx;
using LyricsMode = MusicPlayer.Models.LyricsSourceMode;

namespace MusicPlayer.ViewModels
{
    /// <summary>歌曲列表的排序条件（Default = 添加/扫描顺序）。</summary>
    public enum TrackSortMode { Default, Title, Artist, Album, Duration }

    /// <summary>歌曲列表分页：本地歌曲 / 网络歌曲</summary>
    public enum SongListTab { Local, Network }

    public sealed class MainViewModel : INotifyPropertyChanged
    {
        private readonly PlaybackService _playback;
        private readonly LxMusicSourceService _musicSourceService = new();
        private static readonly HttpClient _sharedHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
        /// <summary>限制在线封面预加载并发：避免启动时同时发起上百个下载/解码任务。</summary>
        private static readonly System.Threading.SemaphoreSlim _coverPreloadGate = new(3);

        /// <summary>反序列化持久化的 RawMusicInfo（松散 JSON → Dictionary）。</summary>
        private static readonly JsonSerializerOptions _musicInfoJsonOpts = CreateMusicInfoJsonOpts();
        private static JsonSerializerOptions CreateMusicInfoJsonOpts()
        {
            var o = new JsonSerializerOptions();
            o.Converters.Add(new FlexibleObjectJsonConverter());
            return o;
        }

        private static string UiStatePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusicPlayer", "ui-state.json");

        private bool _uiStateRestored;
        private bool _uiStateDirty;
        private DispatcherTimer? _uiSaveTimer;

        public ObservableCollection<Track> Tracks { get; } = new();
        public ObservableCollection<Track> FilteredTracks { get; } = new();
        /// <summary>当前播放列表（播放队列）的快照，供播放列表弹窗展示。</summary>
        public ObservableCollection<Track> PlayQueue { get; } = new();
        public BulkObservableCollection<LyricLine> CurrentLyrics { get; } = new();
        public ObservableCollection<AlbumGroup> Albums { get; } = new();
        /// <summary>全部专辑（网格按页从 <see cref="Albums"/> 增量放出，避免一次性建满卡片）。</summary>
        private readonly List<AlbumGroup> _allAlbums = new();
        private const int AlbumPageSize = 60;
        public bool HasMoreAlbums => Albums.Count < _allAlbums.Count;
        public ObservableCollection<string> MusicFolders { get; } = new();

        /// <summary>软件版本号：运行时从程序集元数据读取，编译时由 publish 的 -p:Version 注入，无需手工维护。</summary>
        public string AppVersion { get; } = ReadAppVersion();

        private static string ReadAppVersion()
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? asm.GetName().Version?.ToString()
                ?? "未知";
        }

        // ---- 专辑详情 ----
        public ObservableCollection<Track> AlbumTracks { get; } = new();
        private AlbumGroup? _selectedAlbum;
        /// <summary>当前在专辑详情中查看的专辑；为 null 时显示专辑网格。</summary>
        public AlbumGroup? SelectedAlbum { get => _selectedAlbum; set => SetField(ref _selectedAlbum, value); }

        // ---- 歌单管理 ----
        private readonly PlaylistService _playlistService = new();
        public ObservableCollection<Playlist> Playlists { get; } = new();
        public ObservableCollection<Track> PlaylistTracks { get; } = new();
        private Playlist? _selectedPlaylist;
        public Playlist? SelectedPlaylist { get => _selectedPlaylist; set => SetField(ref _selectedPlaylist, value); }

        // ---- 排序 ----
        private TrackSortMode _songsSortMode = TrackSortMode.Default;
        /// <summary>歌曲列表（主页）当前的排序条件。</summary>
        public TrackSortMode SongsSortMode { get => _songsSortMode; set { if (SetField(ref _songsSortMode, value)) ApplySearch(); } }

        // ---- 歌曲列表分页（本地 / 网络）----
        private SongListTab _songListTab = SongListTab.Local;
        /// <summary>歌曲列表当前显示的分页：本地歌曲或网络歌曲。</summary>
        public SongListTab SongListTab
        {
            get => _songListTab;
            set { if (SetField(ref _songListTab, value)) ApplySearch(); }
        }
        public bool IsLocalTab => _songListTab == SongListTab.Local;
        public bool IsNetworkTab => _songListTab == SongListTab.Network;

        private TrackSortMode _playlistSortMode = TrackSortMode.Default;
        /// <summary>歌单详情列表当前的排序条件。</summary>
        public TrackSortMode PlaylistSortMode { get => _playlistSortMode; set { if (SetField(ref _playlistSortMode, value)) ResortPlaylistTracks(); } }

        // ---- 播放队列来源 / 插播状态 ----
        /// <summary>当前播放队列的来源列表标识（如 songs:local / songs:network / playlist:{id}）。
        /// 用于判断"点击其他不同列表的歌"是否需要弹窗确认覆盖。</summary>
        public string? QueueSourceKey { get; private set; }

        /// <summary>是否仍有插播曲目尚未播放。只有此时切到其他列表才需要确认覆盖；
        /// 插播曲目全部播放完毕后自动变为 false。</summary>
        public bool HasInsertedNext => _playback.HasPendingInserts;

        /// <summary>当前歌曲列表分页（本地/在线）对应的来源标识。</summary>
        public string SongListSourceKey =>
            _songListTab == SongListTab.Network ? "songs:network" : "songs:local";

        /// <summary>当前选中歌单对应的来源标识。</summary>
        public string PlaylistSourceKey => "playlist:" + (SelectedPlaylist?.Id ?? "");

        /// <summary>播放来自某个列表的歌曲时，是否需要先弹窗确认覆盖当前播放列表。</summary>
        public bool NeedsOverwriteConfirm(string newSourceKey) =>
            HasInsertedNext && !string.Equals(QueueSourceKey, newSourceKey, StringComparison.Ordinal);

        /// <summary>按指定条件对曲目排序（稳定排序，Default 保持原始顺序）。</summary>
        internal static IEnumerable<Track> SortTracks(IEnumerable<Track> src, TrackSortMode mode) => mode switch
        {
            TrackSortMode.Title => src.OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase),
            TrackSortMode.Artist => src.OrderBy(t => t.Artist, StringComparer.OrdinalIgnoreCase)
                                       .ThenBy(t => t.Album, StringComparer.OrdinalIgnoreCase)
                                       .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase),
            TrackSortMode.Album => src.OrderBy(t => t.Album, StringComparer.OrdinalIgnoreCase)
                                      .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase),
            TrackSortMode.Duration => src.OrderBy(t => t.Duration),
            _ => src
        };

        private string _refreshStatusText = "";
        /// <summary>歌单刷新状态提示（显示在歌单页面标题行右侧，空字符串时隐藏）。</summary>
        public string RefreshStatusText { get => _refreshStatusText; set => SetField(ref _refreshStatusText, value); }

        // ---- 音源管理 ----
        public ObservableCollection<MusicSourceInfo> MusicSources { get; } = new();
        public ObservableCollection<OnlineMusicItem> OnlineSearchResults { get; } = new();
        /// <summary>搜索框输入时的预搜索结果（只查当前平台的前几条，用于下拉预览）。</summary>
        public ObservableCollection<OnlineMusicItem> OnlineSuggestions { get; } = new();
        public ObservableCollection<MusicSourcePlatform> AvailablePlatforms { get; } = new();

        // ---- 扩展模块（搜索后端 / 元数据兜底，用户自配，主程序不内置） ----
        public ObservableCollection<LxExtensionItem> ExtensionItems { get; } = new();
        public string ExtensionCountText => ExtensionItems.Count == 0
            ? "未安装扩展模块"
            : $"已检测 {ExtensionItems.Count} 个扩展模块";

        /// <summary>是否安装了可搜索的扩展（未安装时隐藏“网络音乐”页及其导航按钮）。</summary>
        public bool HasSearchExtension => LxExtensionManager.Instance.HasSearchActionExtension();

        public void RefreshExtensions()
        {
            ExtensionItems.Clear();
            foreach (var item in LxExtensionManager.Instance.GetItems()) ExtensionItems.Add(item);
            Raise(nameof(ExtensionCountText));
            Raise(nameof(HasSearchExtension));
        }

        private MusicSourceInfo? _selectedSource;
        public MusicSourceInfo? SelectedOnlineSource
        {
            get => _selectedSource;
            set
            {
                if (SetField(ref _selectedSource, value))
                {
                    RefreshAvailablePlatforms();
                    SaveUiState();
                }
            }
        }

        private MusicSourcePlatform? _selectedPlatform;
        public MusicSourcePlatform? SelectedPlatform
        {
            get => _selectedPlatform;
            set
            {
                if (SetField(ref _selectedPlatform, value))
                    SaveUiState();
            }
        }

        private void RefreshAvailablePlatforms()
        {
            AvailablePlatforms.Clear();
            if (SelectedOnlineSource?.Platforms != null)
                foreach (var p in SelectedOnlineSource.Platforms)
                    AvailablePlatforms.Add(p);
            if (SelectedPlatform == null || !AvailablePlatforms.Contains(SelectedPlatform))
                SelectedPlatform = AvailablePlatforms.FirstOrDefault();
        }

        private string _onlineSearchKeyword = "";
        public string OnlineSearchKeyword
        {
            get => _onlineSearchKeyword;
            set => SetField(ref _onlineSearchKeyword, value ?? "");
        }

        private bool _onlineSearching;
        public bool OnlineSearching { get => _onlineSearching; private set => SetField(ref _onlineSearching, value); }

        private bool _importingSource;
        public bool ImportingSource { get => _importingSource; private set => SetField(ref _importingSource, value); }

        private string _onlineStatusText = "请先导入自定义音源（JS 文件）";
        public string OnlineStatusText
        {
            get => _onlineStatusText;
            private set { if (SetField(ref _onlineStatusText, value)) Raise(nameof(TransportStatusText)); }
        }

        private string _onlinePlayStatusText = "";
        /// <summary>网络音乐播放/解析状态文本（"解析中/失败/无版权"等），显示在底部播放栏的标题位置。</summary>
        public string OnlinePlayStatusText
        {
            get => _onlinePlayStatusText;
            private set
            {
                if (SetField(ref _onlinePlayStatusText, value))
                {
                    Raise(nameof(OnlineTransportStatus));
                    Raise(nameof(HasOnlineTransportStatus));
                }
            }
        }

        private bool _onlineResolving;

        /// <summary>标记网络曲目解析/换源进行中：让底部标题位置即使在上一首是本地歌曲时也能显示提示。</summary>
        private void SetOnlineResolving(bool value)
        {
            if (_onlineResolving == value) return;
            _onlineResolving = value;
            Raise(nameof(OnlineTransportStatus));
            Raise(nameof(HasOnlineTransportStatus));
        }

        /// <summary>底部播放栏标题位置展示的网络解析状态：解析网络曲目进行中，或当前曲目为网络歌曲时返回，本地歌曲返回空串。</summary>
        public string OnlineTransportStatus =>
            (_onlineResolving || CurrentTrack is { SourceKind: TrackSourceKind.OnlineMusic }) ? _onlinePlayStatusText : "";

        /// <summary>是否存在需要占用底部标题位置的网络解析状态。</summary>
        public bool HasOnlineTransportStatus => OnlineTransportStatus.Length > 0;

        private string _sourceNoticeText = "";
        /// <summary>音源脚本 updateAlert 通知（显示在在线音乐页状态栏）。</summary>
        public string SourceNoticeText { get => _sourceNoticeText; private set => SetField(ref _sourceNoticeText, value); }

        private AppPage _currentPage = AppPage.Songs;
        /// <summary>Currently selected navigation page.</summary>
        public AppPage CurrentPage { get => _currentPage; set => SetField(ref _currentPage, value); }

        private Track? _currentTrack;
        public Track? CurrentTrack
        {
            get => _currentTrack;
            private set
            {
                if (SetField(ref _currentTrack, value))
                {
                    Raise(nameof(TrackDisplayText));
                    // 切换曲目后，底部解析状态的显隐依据（是否为网络歌曲）可能改变
                    Raise(nameof(OnlineTransportStatus));
                    Raise(nameof(HasOnlineTransportStatus));
                }
            }
        }

        /// <summary>底部播放栏显示文本："标题 - 艺术家"，无播放内容时为空。</summary>
        public string TrackDisplayText =>
            CurrentTrack == null ? "" : $"{CurrentTrack.Title} - {CurrentTrack.Artist}";

        /// <summary>底部播放栏在无歌曲可显示时展示的状态文本。
        /// 优先音乐库状态；仅当音乐库为空（未添加任何文件夹）时才回退显示网络音源状态。</summary>
        public string TransportStatusText
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(StatusText)) return StatusText;
                return MusicFolders.Count == 0 ? OnlineStatusText : "";
            }
        }

        private BitmapImage? _albumArt;
        public BitmapImage? AlbumArt
        {
            get => _albumArt;
            private set { if (SetField(ref _albumArt, value)) RaiseCoverColor(); }
        }

        private BitmapImage? _albumArtLarge;
        /// <summary>当前曲目封面高清图（按全屏封面最大尺寸×DPI×1.5 解码），仅供全屏封面显示；无图时为 null。</summary>
        public BitmapImage? AlbumArtLarge { get => _albumArtLarge; private set => SetField(ref _albumArtLarge, value); }

        private bool _isPlaying;
        public bool IsPlaying
        {
            get => _isPlaying;
            private set
            {
                if (SetField(ref _isPlaying, value))
                {
                    Raise(nameof(PlayPauseGlyph));
                    Raise(nameof(CanToggleLyricsFullscreen));
                }
            }
        }

        public string PlayPauseGlyph => IsPlaying ? "\u23F8" : "\u25B6"; // ⏸ / ▶

        private TimeSpan _position;
        private int _positionSecond = -1;
        public TimeSpan Position
        {
            get => _position;
            private set
            {
                if (!SetField(ref _position, value)) return;
                // 进度以 30Hz 更新，但时间文本只精确到秒：只在"秒数变化"时通知，
                // 把每秒 50 次的字符串格式化/绑定刷新降到 1 次。
                int sec = (int)value.TotalSeconds;
                if (sec == _positionSecond) return;
                _positionSecond = sec;
                Raise(nameof(PositionText));
                Raise(nameof(RemainingText));
            }
        }

        private TimeSpan _duration;
        public TimeSpan Duration { get => _duration; private set { if (SetField(ref _duration, value)) { Raise(nameof(DurationText)); Raise(nameof(DurationSeconds)); Raise(nameof(RemainingText)); } } }

        public double DurationSeconds => Duration.TotalSeconds;
        public string PositionText => FormatTime(Position);
        public string DurationText => FormatTime(Duration);
        /// <summary>剩余播放时间（总时长 - 当前位置），显示在进度条右侧。</summary>
        public string RemainingText => FormatTime(Duration - Position);

        private int _currentLyricIndex = -1;
        public int CurrentLyricIndex { get => _currentLyricIndex; private set => SetField(ref _currentLyricIndex, value); }

        private bool _hasLyrics;
        /// <summary>True when the current track has parsed lyrics; drives the
        /// lyrics-list / placeholder switch in the UI.</summary>
        public bool HasLyrics { get => _hasLyrics; private set => SetField(ref _hasLyrics, value); }

        private string? _currentLyricText;
        /// <summary>标题栏歌词预览。统一压成单行：双语歌词会被解析成含 "\n" 的一行，
        /// TextBlock 遇到内嵌换行必然折行，把 Auto 行高的标题栏撑高、顶得下方内容下移。</summary>
        public string? CurrentLyricText
        {
            get => _currentLyricText;
            private set => SetField(ref _currentLyricText,
                value?.Replace("\r", string.Empty).Replace('\n', ' '));
        }

        private bool _isLyricsFullscreen;
        /// <summary>歌词全屏模式：隐藏左侧歌曲列表，歌词组件占据整个歌曲页，
        /// 背景根据当前播放封面变色。由 MainWindow 代码后台驱动。</summary>
        public bool IsLyricsFullscreen { get => _isLyricsFullscreen; private set => SetField(ref _isLyricsFullscreen, value); }

        /// <summary>歌词行最大宽度：全屏模式下更宽以利用整个页面。</summary>
        public double LyricsMaxWidth => _isLyricsFullscreen ? 760 : 520;

        /// <summary>封面点击是否可用：始终可用（无论是否播放中，都可进入/退出全屏歌词模式）。</summary>
        public bool CanToggleLyricsFullscreen => true;

        /// <summary>切换歌词全屏模式（由 MainWindow 代码后台调用）。</summary>
        public void SetLyricsFullscreen(bool value)
        {
            if (SetField(ref _isLyricsFullscreen, value))
            {
                Raise(nameof(LyricsMaxWidth));
                Raise(nameof(CanToggleLyricsFullscreen));
            }
        }

        private bool _isNavExpanded = true;
        /// <summary>导航栏是否展开（图标+文字）；收起时仅显示图标。</summary>
        public bool IsNavExpanded { get => _isNavExpanded; set => SetField(ref _isNavExpanded, value); }

        private bool _isBusy;
        public bool IsBusy { get => _isBusy; private set => SetField(ref _isBusy, value); }

        /// <summary>播放曲目切换时触发（已在 UI 线程），供 UI 层执行播放过渡动画。</summary>
        public event Action? TrackSwitched;

        private string _statusText = "点击「添加文件夹」加载本地音乐";
        public string StatusText
        {
            get => _statusText;
            private set { if (SetField(ref _statusText, value)) Raise(nameof(TransportStatusText)); }
        }

        private bool _isShuffle;
        public bool IsShuffle { get => _isShuffle; private set => SetField(ref _isShuffle, value); }

        private RepeatMode _repeatMode = RepeatMode.None;
        public RepeatMode RepeatMode
        {
            get => _repeatMode;
            private set { if (SetField(ref _repeatMode, value)) Raise(nameof(RepeatGlyph)); }
        }

        /// <summary>Icon shown on the repeat button: 🔂 for one, 🔁 otherwise.</summary>
        public string RepeatGlyph => RepeatMode == RepeatMode.One ? "🔂" : "🔁";

        private int _currentIndex = -1;
        /// <summary>Index of the playing track in <see cref="Tracks"/>; drives the
        /// playlist selection highlight so the user can see what's playing.</summary>
        public int CurrentIndex { get => _currentIndex; private set => SetField(ref _currentIndex, value); }

        private int _filteredCurrentIndex = -1;
        /// <summary>Index of the playing track in <see cref="FilteredTracks"/>,
        /// used for selection highlight in the (possibly filtered) playlist.</summary>
        public int FilteredCurrentIndex { get => _filteredCurrentIndex; private set => SetField(ref _filteredCurrentIndex, value); }

        private string _searchText = string.Empty;
        /// <summary>Search query for filtering the song list. When empty, all tracks
        /// are shown; otherwise only tracks whose Title/Artist/Album contain the
        /// query (case-insensitive) are displayed.</summary>
        public string SearchText
        {
            get => _searchText;
            set { if (SetField(ref _searchText, value)) ApplySearch(); }
        }

        private double _lyricDelaySeconds;
        /// <summary>Manual lyric offset in seconds, bound to the delay slider.
        /// Range -5 (advance) … +5 (delay). Two-way so the slider can drive it.</summary>
        public double LyricDelaySeconds
        {
            get => _lyricDelaySeconds;
            set
            {
                if (SetField(ref _lyricDelaySeconds, value))
                {
                    _playback.LyricDelay = TimeSpan.FromSeconds(value);
                    Raise(nameof(LyricDelayText));
                }
            }
        }

        /// <summary>Human-readable delay label, e.g. "+1.5s" / "-3.0s" / "0.0s".</summary>
        public string LyricDelayText
        {
            get
            {
                var s = _lyricDelaySeconds;
                if (Math.Abs(s) < 0.05) return "0.0s";
                return (s > 0 ? "+" : "") + s.ToString("F1") + "s";
            }
        }

        public double Volume
        {
            get => _playback.Volume;
            set => _playback.Volume = value;
        }

        // ---- 外观：主题 / 强调色 / 封面主色染色 ----

        private AppThemeMode _themeMode = AppThemeMode.Light;
        private bool _themeDark;

        /// <summary>主题模式：浅色 / 深色 / 跟随系统。</summary>
        public AppThemeMode ThemeMode
        {
            get => _themeMode;
            set
            {
                if (!SetField(ref _themeMode, value)) return;
                ApplyThemeMode();
                // 模式变化即使最终明暗不变，也要让设置页按钮重新同步。
                AppearanceChanged?.Invoke();
                SaveUiState();
            }
        }

        /// <summary>当前实际生效的主题（System 模式下由系统解析得到）。</summary>
        public bool ThemeDark
        {
            get => _themeDark;
            set => ThemeMode = value ? AppThemeMode.Dark : AppThemeMode.Light;
        }

        private bool ApplyThemeMode()
        {
            bool dark = _themeMode switch
            {
                AppThemeMode.Dark => true,
                AppThemeMode.System => IsSystemDark(),
                _ => false
            };
            if (_themeDark == dark) return false;
            _themeDark = dark;
            Raise(nameof(ThemeDark));
            return true;
        }

        /// <summary>Windows 设置 → 个性化 → 颜色：AppsUseLightTheme=0 表示深色。</summary>
        private static bool IsSystemDark()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is int value && value == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>系统主题变化时，如果当前是“跟随系统”则重新解析。</summary>
        public void RefreshSystemTheme()
        {
            if (_themeMode != AppThemeMode.System) return;
            if (ApplyThemeMode()) AppearanceChanged?.Invoke();
        }

        private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.General &&
                e.Category != UserPreferenceCategory.VisualStyle)
                return;

            var app = Application.Current;
            if (app?.Dispatcher != null)
                app.Dispatcher.BeginInvoke(new Action(RefreshSystemTheme));
            else
                RefreshSystemTheme();
        }

        private string _accentHex = ThemeService.DefaultAccentHex;
        /// <summary>强调色（#RRGGBB），默认紫色。</summary>
        public string AccentHex
        {
            get => _accentHex;
            set
            {
                if (SetField(ref _accentHex, value))
                {
                    AppearanceChanged?.Invoke();
                    SaveUiState();
                }
            }
        }

        private string _backgroundStyle = "none";
        /// <summary>背景样式：none=纯色主题（无染色无图片）；cover=封面主色染色；image=自定义图片背景。
        /// 三种样式互斥，各自有不同的属性调整项。</summary>
        public string BackgroundStyle
        {
            get => _backgroundStyle;
            set
            {
                var v = value == "cover" || value == "image" ? value : "none";
                if (SetField(ref _backgroundStyle, v))
                {
                    Raise(nameof(CoverTintActive));
                    Raise(nameof(ImageBackdropActive));
                    RaiseCoverColor();
                    AppearanceChanged?.Invoke();
                    BackgroundImageChanged?.Invoke();
                    SaveUiState();
                }
            }
        }

        /// <summary>封面染色是否生效（背景样式=封面颜色）。</summary>
        public bool CoverTintActive => _backgroundStyle == "cover";

        /// <summary>图片背景是否生效（背景样式=图片背景）。</summary>
        public bool ImageBackdropActive => _backgroundStyle == "image";

        private string? _backgroundImagePath;
        /// <summary>自定义图片背景的文件路径；null/空 = 不启用图片背景。</summary>
        public string? BackgroundImagePath
        {
            get => _backgroundImagePath;
            set
            {
                var v = string.IsNullOrWhiteSpace(value) ? null : value;
                if (SetField(ref _backgroundImagePath, v))
                {
                    // 换图/移除图片都会改变"从图片自动选取的强调色"，重算生效色
                    RaiseCoverColor();
                    BackgroundImageChanged?.Invoke();
                    SaveUiState();
                }
            }
        }

        private double _backgroundOpacity = 0.5;
        /// <summary>图片背景整体透明度（0.1–1，默认 0.5）。</summary>
        public double BackgroundOpacity
        {
            get => _backgroundOpacity;
            set
            {
                double v = Math.Clamp(value, MinBackgroundOpacity, MaxBackgroundOpacity);
                if (Math.Abs(_backgroundOpacity - v) > 0.001)
                {
                    _backgroundOpacity = v;
                    Raise(nameof(BackgroundOpacity));
                    BackgroundImageChanged?.Invoke();
                    SaveUiState();
                }
            }
        }

        public const double MinBackgroundOpacity = 0.1;
        public const double MaxBackgroundOpacity = 1.0;

        private double _coverComponentOpacity = 0.8;
        /// <summary>封面颜色模式下组件背景的透明度（0.5–1，默认 0.8）。</summary>
        public double CoverComponentOpacity
        {
            get => _coverComponentOpacity;
            set
            {
                double v = Math.Clamp(value, MinCoverComponentOpacity, MaxCoverComponentOpacity);
                if (Math.Abs(_coverComponentOpacity - v) < 0.001) return;
                _coverComponentOpacity = v;
                Raise(nameof(CoverComponentOpacity));
                AppearanceChanged?.Invoke();
                SaveUiState();
            }
        }

        public const double MinCoverComponentOpacity = 0.5;
        public const double MaxCoverComponentOpacity = 1.0;

        private double _imageComponentOpacity = 0.8;
        /// <summary>图片背景模式下组件背景的透明度（独立于封面颜色模式）。</summary>
        public double ImageComponentOpacity
        {
            get => _imageComponentOpacity;
            set
            {
                double v = Math.Clamp(value, MinImageComponentOpacity, MaxImageComponentOpacity);
                if (Math.Abs(_imageComponentOpacity - v) < 0.001) return;
                _imageComponentOpacity = v;
                Raise(nameof(ImageComponentOpacity));
                AppearanceChanged?.Invoke();
                SaveUiState();
            }
        }

        public const double MinImageComponentOpacity = 0.2;
        public const double MaxImageComponentOpacity = 1.0;

        /// <summary>当前背景样式实际使用的组件透明度。</summary>
        public double EffectiveComponentOpacity =>
            _backgroundStyle == "image" ? _imageComponentOpacity : _coverComponentOpacity;

        /// <summary>图片背景（路径/透明度）变化时触发，UI 层据此重建背景画刷。</summary>
        public event Action? BackgroundImageChanged;

        private int _lyricFontSize = 27;
        /// <summary>歌词字号（px，25–45）。随窗口大小自动计算，不再手动调节、不持久化。</summary>
        public int LyricFontSize
        {
            get => _lyricFontSize;
            set
            {
                int v = Math.Clamp(value, MinLyricFontSize, MaxLyricFontSize);
                if (SetField(ref _lyricFontSize, v))
                    LyricFontSizeChanged?.Invoke();
            }
        }

        public const int MinLyricFontSize = 25;
        public const int MaxLyricFontSize = 200;

        /// <summary>歌词字号变化时触发（UI 层重写字号资源，即时生效含预览）。</summary>
        public event Action? LyricFontSizeChanged;

        private int _lyricFontWeight = 1;
        /// <summary>正在播放页歌词字重：0 = 细（Regular）、1 = 正常（Bold）、2 = 粗（Heavy）。
        /// 只作用于主歌词，译文副行始终用 Regular。</summary>
        public int LyricFontWeight
        {
            get => _lyricFontWeight;
            set
            {
                int v = Math.Clamp(value, 0, 2);
                if (SetField(ref _lyricFontWeight, v))
                {
                    LyricFontWeightChanged?.Invoke();
                    SaveUiState();
                }
            }
        }

        /// <summary>歌词字重变化时触发（UI 层切换字族资源）。</summary>
        public event Action? LyricFontWeightChanged;

        private bool _playNotificationEnabled = true;
        /// <summary>切歌时是否弹出系统播放通知（上一首/下一首、双击歌曲、自动续播均包含）。</summary>
        public bool PlayNotificationEnabled
        {
            get => _playNotificationEnabled;
            set
            {
                if (SetField(ref _playNotificationEnabled, value))
                    SaveUiState();
            }
        }

        // ---- 本地歌曲信息端口 ----

        private readonly NowPlayingShareState _shareState = new();
        private readonly NowPlayingServer _nowPlayingServer;

        public const int NowPlayingServerPort = NowPlayingServer.DefaultPort;

        /// <summary>本地歌曲信息端口的访问地址（仅本机可访问）。</summary>
        public string NowPlayingServerUrl => $"http://127.0.0.1:{NowPlayingServerPort}/";

        private bool _nowPlayingServerEnabled = true;
        /// <summary>是否在本机端口上共享当前歌曲信息（标题/艺术家/专辑/歌词），供壁纸等外部程序读取。</summary>
        public bool NowPlayingServerEnabled
        {
            get => _nowPlayingServerEnabled;
            set
            {
                if (!SetField(ref _nowPlayingServerEnabled, value)) return;
                SaveUiState();
                if (value)
                {
                    StartNowPlayingServer();
                }
                else
                {
                    _nowPlayingServer.Stop();
                    NowPlayingServerStatusText = "已关闭";
                }
            }
        }

        private string _nowPlayingServerStatusText = "";
        /// <summary>端口服务的运行状态（运行中 / 启动失败原因）。</summary>
        public string NowPlayingServerStatusText
        {
            get => _nowPlayingServerStatusText;
            private set => SetField(ref _nowPlayingServerStatusText, value);
        }

        private bool _smtcLyricsEnabled = true;
        /// <summary>是否在系统媒体播放控件（SMTC）上显示当前歌词行。关闭后 SMTC 显示真实艺术家。</summary>
        public bool SmtcLyricsEnabled
        {
            get => _smtcLyricsEnabled;
            set
            {
                if (SetField(ref _smtcLyricsEnabled, value))
                {
                    _playback.SmtcLyricsEnabled = value;
                    SaveUiState();
                }
            }
        }

        private bool _titleLyricEnabled = true;
        /// <summary>是否在标题栏（软件标题右侧）显示当前歌词行的纯文本。</summary>
        public bool TitleLyricEnabled
        {
            get => _titleLyricEnabled;
            set
            {
                if (SetField(ref _titleLyricEnabled, value))
                    SaveUiState();
            }
        }

        private LyricsMode _lyricsSourceMode = LyricsMode.OnlineFirst;
        /// <summary>歌词来源优先级。在线 TTML 优先：AMLL 在线 TTML > 本地 TTML/逐字歌词，
        /// LRCLIB 逐行 LRC 只在本地没有歌词或只有普通 LRC 时使用；
        /// 本地优先：本地有歌词时用本地，没有时才在线补全；仅本地：不请求在线歌词。
        /// 无时间轴的 plain 歌词不参与自动兜底。</summary>
        public LyricsMode LyricsSourceMode
        {
            get => _lyricsSourceMode;
            set
            {
                if (!SetField(ref _lyricsSourceMode, value)) return;
                SaveUiState();

                if (value == LyricsMode.OnlineFirst)
                {
                    // 切回在线优先：当前曲目立即补抓一次；其余曲目播放到时再抓。
                    var t = CurrentTrack;
                    if (t != null) _ = TryApplyOnlineLyricsAsync(t);
                    return;
                }

                // 本地优先/仅本地：先恢复被 AMLL 覆盖前的本地歌词，再按需补在线。
                RevertOnlineLyrics();
                if (value == LyricsMode.LocalFirst)
                {
                    var t = CurrentTrack;
                    if (t != null && ShouldUseOnlineLyrics(t))
                        _ = TryApplyOnlineLyricsAsync(t);
                }
            }
        }

        // AMLL/LRCLIB 在线歌词请求按 Track 实例去重：同一首歌只尝试一次（成功/失败都不再重复）。
        private readonly object _amllGate = new();
        private readonly HashSet<Track> _amllInFlight = new();
        private readonly HashSet<Track> _amllTried = new();
        private readonly HashSet<Track> _amllApplied = new();
        /// <summary>被 AMLL 歌词覆盖前各曲目的原歌词（_amllGate 保护）。
        /// 关闭"优先 TTML"时据此恢复到开启前的状态。</summary>
        private readonly Dictionary<Track, IReadOnlyList<LyricLine>> _amllOriginalLyrics = new();
        private readonly Queue<Track> _amllOriginalOrder = new();
        private const int AmllOriginalLyricsLimit = 128;

        // 本地歌词是“可重新解析”的缓存：只保留最近播放的若干首，避免长会话里
        // 整个曲库的 LyricLine 对象一直驻留。被淘汰的曲目下次播放时由
        // EnsureLyricsLoaded 从 .lrc/.lrcx/.ttml 重新解析。
        private readonly LinkedList<Track> _localLyricsLru = new();
        private readonly HashSet<Track> _localLyricsLruSet = new();
        private const int LocalLyricsCacheLimit = 16;

        /// <summary>主题/强调色/封面染色开关变化时触发，UI 层据此重刷配色。</summary>
        public event Action? AppearanceChanged;

        /// <summary>封面主色变化时触发（null = 清除染色）。</summary>
        public event Action<Color?>? CoverColorChanged;

        /// <summary>封面次要色（#RRGGBB）；开启染色时作为界面强调色，取不到为 null。</summary>
        private string? _coverAccentHex;
        /// <summary>当前封面属于黑白灰风格（取不到有意义的色相），强调色改用中性灰黑。</summary>
        private bool _coverAccentNeutral;

        /// <summary>上次关闭前的封面染色色（hex）。随外观状态持久化，启动时先行套用。</summary>
        private string? _coverTintHex;

        /// <summary>启动时用于先行套用的封面色（上次关闭前生效的那个），无记录或未开启染色时为 null。</summary>
        public Color? SavedCoverTint { get; private set; }

        /// <summary>实际生效的强调色：封面样式用封面次要色；图片样式用从图片自动选取的色；
        /// 黑白灰来源用中性灰黑（随主题反转，保证对比度）；无样式用用户自定义色。</summary>
        public string EffectiveAccentHex
        {
            get
            {
                if (_backgroundStyle == "cover")
                {
                    if (_coverAccentNeutral) return NeutralAccentHex(_themeDark);
                    return string.IsNullOrEmpty(_coverAccentHex) ? _accentHex : _coverAccentHex!;
                }
                if (_backgroundStyle == "image")
                {
                    if (_bgAccentNeutral) return NeutralAccentHex(_themeDark);
                    return string.IsNullOrEmpty(_bgAccentHex) ? _accentHex : _bgAccentHex!;
                }
                return _accentHex;
            }
        }

        private string? _bgAccentHex;
        private bool _bgAccentNeutral;

        /// <summary>UI 层从背景图采样出强调色后回填（hex=null 表示无图/采样失败，回退自定义色）。</summary>
        public void SetBackgroundAccent(string? hex, bool neutral)
        {
            if (_bgAccentHex == hex && _bgAccentNeutral == neutral) return;
            _bgAccentHex = hex;
            _bgAccentNeutral = neutral;
            Raise(nameof(EffectiveAccentHex));
            AppearanceChanged?.Invoke();
        }

        /// <summary>黑白灰封面的强调色：浅色主题取深灰黑，深色主题取浅灰（否则深色下不可见）。</summary>
        private static string NeutralAccentHex(bool dark) => dark ? "#D4D4D4" : "#3F3F3F";

        /// <summary>按当前设置计算封面主色/次要色并通知 UI。</summary>
        private void RaiseCoverColor()
        {
            Color? c = null;
            if (CoverTintActive)
            {
                if (_albumArt != null)
                {
                    // 与"全屏歌词背景"同源：取封面主色并与白色混合出柔和色调
                    var baseColor = ColorSampler.ExtractDominantColor(_albumArt);
                    c = MixWithWhite(baseColor, 0.55);
                    // 次要色（排除主色后最占优的鲜艳颜色）作为界面强调色
                    var secondary = ColorSampler.ExtractSecondaryColor(_albumArt, baseColor);
                    _coverAccentHex = secondary.HasValue
                        ? $"#{secondary.Value.R:X2}{secondary.Value.G:X2}{secondary.Value.B:X2}"
                        : null;
                    // 黑白灰封面：强调色改用中性灰黑，而不是退回自定义色
                    _coverAccentNeutral = !secondary.HasValue;
                }
                else
                {
                    // 封面尚未就绪（启动恢复、在线封面仍在下载、该曲无封面）：
                    // 沿用上次记住的染色，否则已显示的背景会先退回默认色、稍后又跳回来，
                    // 看起来就像"没记住上次的背景色"。
                    c = SavedCoverTint;
                }
            }
            else
            {
                _coverAccentHex = null;
                _coverAccentNeutral = false;
            }

            if (c.HasValue)
            {
                SavedCoverTint = c;
                // 记下当前封面色（已向白色混合的柔和色调），关闭时随外观状态一起持久化，
                // 下次启动先行套用，避免"先纯主题色、封面加载后才染色"的突兀跳变。
                _coverTintHex = $"#{c.Value.R:X2}{c.Value.G:X2}{c.Value.B:X2}";
            }
            else if (!CoverTintActive)
            {
                _coverTintHex = null;
            }

            Raise(nameof(EffectiveAccentHex));
            CoverColorChanged?.Invoke(c);
        }

        /// <summary>把颜色向白色线性混合（t=0 不变，t=1 为白）。</summary>
        private static Color MixWithWhite(Color a, double t) =>
            Color.FromRgb(
                (byte)Math.Round(a.R + (255 - a.R) * t),
                (byte)Math.Round(a.G + (255 - a.G) * t),
                (byte)Math.Round(a.B + (255 - a.B) * t));

        public MainViewModel(PlaybackService playback)
        {
            _playback = playback;
            _nowPlayingServer = new NowPlayingServer(_shareState);
            // 跟随系统主题：Windows 个性化颜色变化时刷新实际明暗。
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            // 内存归因诊断：把 ViewModel 侧的缓存规模提供给 MemDiag（每次切歌记一行日志）
            MemDiag.VmStatsProvider = () => new MemDiag.VmStats(
                _localLyricsLru.Count, _amllOriginalLyrics.Count, _amllTried.Count, _amllApplied.Count,
                _albumArt?.PixelWidth ?? 0, _albumArt?.PixelHeight ?? 0,
                _albumArtLarge?.PixelWidth ?? 0, _albumArtLarge?.PixelHeight ?? 0);

            RefreshExtensions();
            _playback.TrackChanged += OnTrackChanged;
            // 曲目成功开始：若本次为主动切歌则弹系统通知（自动续播不弹）
            _playback.TrackStarted += OnTrackStarted;
            _playback.IsPlayingChanged += OnIsPlayingChanged;
            _playback.PositionChanged += OnPositionChanged;
            _playback.LyricChanged += OnLyricChanged;
            _playback.ErrorOccurred += msg =>
            {
                StatusText = msg;
                // 同步显示到网络音乐页面的状态栏（覆盖解析中/播放中等临时文案）
                if (!string.IsNullOrWhiteSpace(msg))
                    OnlinePlayStatusText = msg;
                // 播放失败可能是缓存的签名 URL 过期：清除该项缓存，下次双击重新解析
                var failed = CurrentTrack;
                if (failed?.SourceKind == TrackSourceKind.OnlineMusic && failed.OnlineSourceId != null)
                    _musicSourceService.InvalidateResolvedUrl(failed.OnlineSourceId,
                        failed.OnlineSourceKey ?? "wy", failed.OnlineMusicInfo, failed.OnlineQuality ?? "128k");
            };
            _playback.PlaybackModeChanged += OnPlaybackModeChanged;

            // 播放队列内容变化时同步弹窗数据源（调度到 UI 线程）
            _playback.QueueChanged += () =>
            {
                var d = Application.Current?.Dispatcher;
                if (d == null) return;
                if (!d.CheckAccess()) d.BeginInvoke(new Action(RefreshPlayQueue));
                else RefreshPlayQueue();
            };

            // 缓存播放地址失效回调：播放服务检测到链接失败时清除对应缓存项
            _playback.InvalidateOnlineUrl = track =>
            {
                if (track.OnlineSourceId == null) return;
                _musicSourceService.InvalidateResolvedUrl(track.OnlineSourceId,
                    track.OnlineSourceKey ?? "wy", track.OnlineMusicInfo, track.OnlineQuality ?? "128k");
            };

            // 网络音乐：将音源解析器挂到播放服务
            _playback.OnlineUrlResolver = async track =>
            {
                if (track.OnlineSourceId == null)
                {
                    DiagLog.Log("Resolver", "track.OnlineSourceId is null");
                    OnlinePlayStatusText = "无法解析：缺少音源信息";
                    return ("", null);
                }
                var sourceKey = track.OnlineSourceKey ?? "wy";
                var quality = track.OnlineQuality ?? "128k";
                OnlinePlayStatusText = $"正在解析「{track.Title}」的播放链接…";
                SetOnlineResolving(true);
                DiagLog.Log("Resolver", $"resolving: sourceId={track.OnlineSourceId}, sourceKey={sourceKey}, quality={quality}, musicId={track.OnlineMusicId}");
                var durationSec = track.Duration > TimeSpan.Zero ? (int)track.Duration.TotalSeconds : 0;
                Action<string> onSwitchHint = msg =>
                {
                    var d = Application.Current?.Dispatcher;
                    if (d == null || d.CheckAccess()) OnlinePlayStatusText = msg;
                    else d.BeginInvoke(new Action(() => OnlinePlayStatusText = msg));
                };
                var (url, headers, lyric, cover, switchedKey) = await _musicSourceService.ResolveWithSwitchAsync(
                        track.OnlineSourceId,
                        sourceKey,
                        track.Title,
                        track.Artist,
                        durationSec,
                        track.OnlineMusicInfo ?? new Dictionary<string, object> { ["id"] = track.OnlineMusicId ?? "" },
                        quality,
                        onSwitchHint)
                    .ConfigureAwait(true);
                SetOnlineResolving(false);

                DiagLog.Log("Resolver", $"result: switchedTo={switchedKey ?? "none"}, url_len={url?.Length ?? 0}, hasHeaders={headers != null}, cover='{cover?.Substring(0, Math.Min(120, cover?.Length ?? 0)) ?? "null"}', lyric_len={lyric?.Length ?? 0}");

                if (string.IsNullOrWhiteSpace(url))
                {
                    OnlinePlayStatusText = $"播放失败：「{track.Title}」暂无可用音源（可能无版权或音源异常）";
                }
                else
                {
                    // 解析成功：清除临时状态，让底部回复显示"标题 - 艺术家"（标题本身已含歌名，无需重复提示）
                    OnlinePlayStatusText = "";
                }

                // 如果解析 URL 时返回了封面（模块 H：URL / dataURI / 纯 base64 三种格式 + 本地缓存）
                if (!string.IsNullOrWhiteSpace(cover))
                {
                    DiagLog.Log("Resolver", $"cover: type={(cover.StartsWith("http") ? "URL" : cover.StartsWith("data:") ? "dataURI" : "base64?")}, setting OnlinePicUrl");
                    ApplyCoverToTrack(track, cover, sourceKey, track.OnlineMusicId);
                }

                // 如果解析返回了歌词（模块 I：LRC 字符串 / {lyric,tlyric} 对象 / URL 包装）
                if (!string.IsNullOrWhiteSpace(lyric))
                {
                    DiagLog.Log("Resolver", $"lyric: type={(lyric.StartsWith("http") ? "URL" : "text")}, len={lyric.Length}");
                    ApplyLyricRaw(track, lyric);
                }
                else
                {
                    DiagLog.Log("Resolver", "lyric: null or empty, skipping");
                }

                return (url ?? "", headers);
            };

            // ---- 假音频（提示音）上报：标记本平台解析为假 + 清缓存，重试时自动跨平台换源 ----
            _playback.OnlineFakeAudioReporter = track =>
            {
                if (track.OnlineSourceId == null) return;
                _musicSourceService.MarkFakeAudio(track.OnlineSourceId,
                    track.OnlineSourceKey ?? "wy", track.OnlineMusicInfo, track.OnlineQuality ?? "128k");
            };

            // ---- 预解析下一首：结果直接进解析缓存，切歌时 UrlCache 命中秒开 ----
            _playback.OnlineUrlPreResolver = async track =>
            {
                if (track.OnlineSourceId == null) return;
                var sourceKey = track.OnlineSourceKey ?? "wy";
                var quality = track.OnlineQuality ?? "128k";
                var durationSec = track.Duration > TimeSpan.Zero ? (int)track.Duration.TotalSeconds : 0;
                try
                {
                    var (pUrl, _, _, _, pSwitched) = await _musicSourceService.ResolveWithSwitchAsync(
                        track.OnlineSourceId, sourceKey, track.Title, track.Artist, durationSec,
                        track.OnlineMusicInfo ?? new Dictionary<string, object> { ["id"] = track.OnlineMusicId ?? "" },
                        quality, null).ConfigureAwait(false);
                    DiagLog.Log("Resolver", $"pre-resolve next \"{track.Title}\": {(string.IsNullOrEmpty(pUrl) ? "failed" : "cached")}" +
                        (pSwitched != null ? $" switched={pSwitched}" : ""));
                }
                catch (Exception ex) { DiagLog.Log("Resolver", $"pre-resolve \"{track.Title}\" error: {ex.Message}"); }
            };

            // ---- 模块 G3：pic/lyric 异步补全结果到达后，匹配 track 并刷新 ----
            _musicSourceService.MetadataCompleted += (sourceId, sourceKey, musicInfo, lyric, cover) =>
            {
                try
                {
                    var track = FindOnlineTrack(sourceId, sourceKey, musicInfo);
                    if (track == null) return;
                    if (!string.IsNullOrWhiteSpace(cover))
                        ApplyCoverToTrack(track, cover, sourceKey, track.OnlineMusicId);
                    if (!string.IsNullOrWhiteSpace(lyric))
                        ApplyLyricRaw(track, lyric);
                }
                catch { /* ignore */ }
            };

            // ---- 模块 K：音源脚本 updateAlert 通知（不当错误处理） ----
            _musicSourceService.UpdateAlertReceived += (info, message) =>
            {
                _ = App.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    SourceNoticeText = $"音源 {info.Name} 提示更新：{message}";
                }));
            };

            // ---- 模块 H：封面应用（URL / dataURI / 纯 base64 / 反引号包装 + covers/ 本地缓存） ----
            void ApplyCoverToTrack(Track t, string coverValue, string? srcKey, string? trackId)
            {
                if (string.IsNullOrWhiteSpace(coverValue)) return;
                // 统一升级为高清链接后再回填/持久化
                string hdCover = coverValue.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? UpgradeCoverUrl(coverValue)
                    : coverValue;
                if (string.IsNullOrWhiteSpace(t.OnlinePicUrl) || UpgradeCoverUrl(t.OnlinePicUrl) != hdCover)
                {
                    t.OnlinePicUrl = hdCover;
                    // 封面 URL 回填后同步落盘，保证重启后恢复/播放时能直接拿到封面地址
                    var d = App.Current?.Dispatcher;
                    if (d != null && !d.CheckAccess()) d.BeginInvoke(new Action(SaveNetworkTracks));
                    else SaveNetworkTracks();
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        byte[] bytes;
                        var cached = CoverCache.TryGet(srcKey ?? "unknown", trackId ?? "unknown"); // 模块 H：先查缓存
                        if (cached != null)
                        {
                            bytes = await File.ReadAllBytesAsync(cached).ConfigureAwait(false);
                        }
                        else
                        {
                            var cv = LyricUtils.UnwrapBackticks(hdCover);
                            if (cv.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                                bytes = (await TryDownloadCoverAsync(cv).ConfigureAwait(false))!;
                            else if (cv.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                                bytes = Convert.FromBase64String(cv.Substring(cv.IndexOf(',') + 1));
                            else
                                bytes = Convert.FromBase64String(cv); // 纯 base64
                            CoverCache.Save(srcKey ?? "unknown", trackId ?? "unknown", bytes); // 模块 H：落盘缓存
                        }
                        // 列表缩略图 256px；大图只解码给"当前曲目"，并且播放服务已经解好全屏大图时
                        // 不再重复解（否则同一首歌同时驻留 1024 与 773 两张，见 MemDiag 的 art/large）。
                        var bmpSmall = BytesToBitmapImage(bytes, 256);
                        bool isCurrent = ReferenceEquals(t, CurrentTrack);
                        bool needLarge = isCurrent && (AlbumArtLarge == null || AlbumArtLarge.PixelWidth < 512);
                        var bmpLarge = needLarge ? BytesToBitmapImage(bytes, 1024) : null;
                        if (bmpSmall != null)
                        {
                            _ = App.Current?.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                t.Thumbnail = bmpSmall;
                                t.ThumbnailLarge = bmpSmall;
                                ApplyOnlineCoverToCurrent(t, bmpSmall, bmpLarge);
                            }));
                        }
                    }
                    catch { /* ignore */ }
                });
            }

            // ---- 模块 I：歌词入口（自动识别 URL / JSON 对象 / 纯 LRC；翻译合并） ----
            async void ApplyLyricRaw(Track t, string rawLyric)
            {
                try
                {
                    // 优先 AMLL TTML：命中并成功解析时忽略音源自带歌词；
                    // AMLL 已生效时也不再让后到的音源歌词覆盖逐字/译文。
                    if (t.SourceKind == TrackSourceKind.OnlineMusic && LyricsSourceMode != LyricsMode.LocalOnly)
                    {
                        if (IsOnlineLyricsApplied(t)) return;
                        if (await TryApplyOnlineLyricsAsync(t).ConfigureAwait(false)) return;
                    }

                    var s = LyricUtils.UnwrapBackticks(rawLyric);
                    if (LyricUtils.IsUrl(s))
                    {
                        var txt = await _sharedHttp.GetStringAsync(s).ConfigureAwait(false);
                        DiagLog.Log("Resolver", $"lyric: downloaded from URL, len={txt?.Length ?? 0}");
                        if (!string.IsNullOrWhiteSpace(txt)) await ApplyLyricTextAsync(t, txt).ConfigureAwait(false);
                    }
                    else if (LyricUtils.TryParseLyricObject(s, out var main, out var trans))
                    {
                        // { lyric, tlyric } 对象形态；主/翻译又可能是 URL（`http://...` 包装）
                        if (main != null && LyricUtils.IsUrl(main))
                        {
                            var m = await _sharedHttp.GetStringAsync(LyricUtils.UnwrapBackticks(main)).ConfigureAwait(false);
                            main = m;
                        }
                        if (trans != null && LyricUtils.IsUrl(trans))
                        {
                            var tr = await _sharedHttp.GetStringAsync(LyricUtils.UnwrapBackticks(trans)).ConfigureAwait(false);
                            trans = tr;
                        }
                        if (!string.IsNullOrWhiteSpace(main) && !string.IsNullOrWhiteSpace(trans))
                            await ApplyLyricTextAsync(t, LyricUtils.MergeTranslation(main, trans)).ConfigureAwait(false);
                        else if (!string.IsNullOrWhiteSpace(main))
                            await ApplyLyricTextAsync(t, main).ConfigureAwait(false);
                        else
                            DiagLog.Log("Resolver", "lyric: object form but no lyric text, skip");
                    }
                    else
                    {
                        await ApplyLyricTextAsync(t, s).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) { DiagLog.Log("Resolver", $"lyric: process error: {ex.Message}"); }
            }

            // ---- 模块 I：匹配 track —— 先按 musicInfo 引用，再按 id/hash/songmid 值 ----
            Track? FindOnlineTrack(string? sourceId, string? sourceKey, object? musicInfo)
            {
                var candidates = Tracks;
                if (musicInfo != null)
                {
                    var byRef = candidates.FirstOrDefault(t => ReferenceEquals(t.OnlineMusicInfo, musicInfo));
                    if (byRef != null) return byRef;
                }
                string? musicId = null;
                if (musicInfo is IDictionary<string, object> d)
                {
                    foreach (var k in new[] { "id", "songmid", "hash", "rid", "copyrightId", "album_audio_id", "musicId" })
                    {
                        if (d.TryGetValue(k, out var v) && v != null)
                        {
                            var s = Convert.ToString(v);
                            if (!string.IsNullOrWhiteSpace(s)) { musicId = s; break; }
                        }
                    }
                }
                if (string.IsNullOrWhiteSpace(musicId)) return null;
                return Tracks.FirstOrDefault(t => t.OnlineSourceId == sourceId && t.OnlineMusicId == musicId);
            }

            // 把 LRC 文本解析后设置到 track，并在 UI 线程刷新歌词显示
            async Task ApplyLyricTextAsync(Track t, string lrcText)
            {
                try
                {
                    DiagLog.Log("Resolver", $"ApplyLyrics: parsing lrcText len={lrcText.Length}, preview='{lrcText.Substring(0, Math.Min(80, lrcText.Length))}'");
                    var lines = LrcParser.Parse(lrcText);
                    DiagLog.Log("Resolver", $"ApplyLyrics: parsed {lines.Count} lines");
                    if (lines.Count > 0)
                    {
                        await App.Current?.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            t.Lyrics = lines;
                            // 如果 UI 当前播放的就是这首，刷新歌词面板。
                            // 注意用 VM 的 CurrentTrack（与界面一致）判断，不用播放服务内部字段：
                            // 并发播放（切歌引发的重试）曾使二者不一致，导致上一首的歌词覆盖新歌。
                            if (ReferenceEquals(CurrentTrack, t))
                            {
                                RebuildCurrentLyrics(lines);
                                HasLyrics = true;
                            }
                        }));
                    }
                }
                catch { /* ignore */ }
            }

            _playback.RemoteCoverLoader = async url =>
            {
                try
                {
                    // 升级为高清链接，供全屏封面按真实尺寸解码
                    url = UpgradeCoverUrl(url);
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                    var referer = MusicPlayer.Services.Lx.LxExtensionManager.Instance.GetCoverReferer(url);
                    if (referer != null) req.Headers.Referrer = new Uri(referer);
                    using var resp = await _sharedHttp.SendAsync(req).ConfigureAwait(true);
                    return resp.IsSuccessStatusCode
                        ? await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(true)
                        : null;
                }
                catch { return null; }
            };

            // 全屏封面高清解码的 DPI 来源（WPF 等价于 WinUI 的 XamlRoot.RasterizationScale）
            _playback.DpiScaleProvider = () =>
            {
                try
                {
                    var w = Application.Current?.MainWindow;
                    return w != null
                        ? System.Windows.Media.VisualTreeHelper.GetDpi(w).PixelsPerDip
                        : 1.0;
                }
                catch { return 1.0; }
            };

            // 全屏封面最大可能逻辑像素（窗口最大化时按布局公式推算），供大图解码宽度使用
            _playback.MaxCoverWidthProvider = () =>
            {
                try { return MainWindow.MaxPossibleCoverWidth(); }
                catch { return 400; }
            };

            // 音源变化：刷新列表（JS 引擎的事件可能在后台线程触发，切回 UI 线程更新集合）
            // 模块 J：启动时自动恢复所有已启用的持久化音源（SourcesChanged 回调会刷新 UI）
            _ = Task.Run(async () =>
            {
                try { await _musicSourceService.RestorePersistedAsync().ConfigureAwait(false); }
                catch (Exception ex) { DiagLog.Log("LxRepo", $"restore error: {ex.Message}"); }
                // 恢复上次播放过的网络歌曲列表（网络分页）
                RestoreNetworkTracks();
            });

            _musicSourceService.SourcesChanged += () =>
            {
                void refresh()
                {
                    MusicSources.Clear();
                    foreach (var kv in _musicSourceService.Sources) MusicSources.Add(kv.Value);
                    UpdateOnlineStatusText();
                    if (!_uiStateRestored) { _uiStateRestored = true; RestoreUiState(); }
                }
                if (Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess())
                    Application.Current.Dispatcher.BeginInvoke(new Action(refresh));
                else
                    refresh();
            };

            // 外观设置需要立即生效，故在构造时直接读取（音源来源的还原仍走 RestoreUiState）
            LoadAppearanceState();

            // 本地歌曲信息端口：默认随程序启动（设置中可关闭）
            if (_nowPlayingServerEnabled) StartNowPlayingServer();
            else NowPlayingServerStatusText = "已关闭";
        }

        /// <summary>启动本地端口服务；失败时把原因显示在设置页。</summary>
        private void StartNowPlayingServer()
        {
            try
            {
                _nowPlayingServer.Start(NowPlayingServerPort);
                NowPlayingServerStatusText = $"运行中 · 端口 {NowPlayingServerPort}";
            }
            catch (Exception ex)
            {
                NowPlayingServerStatusText = "启动失败：" + ex.Message;
                DiagLog.Log("Share", "now playing server start failed: " + ex);
            }
        }

        /// <summary>程序退出时停止端口服务。</summary>
        public void ShutdownNowPlayingServer()
        {
            try { _nowPlayingServer.Dispose(); } catch { /* 退出阶段忽略 */ }
        }

        private void UpdateOnlineStatusText()
        {
            int n = MusicSources.Count(s => s.IsLoaded);
            OnlineStatusText = n == 0
                ? "请先导入自定义音源（JS 文件）"
                : $"已加载 {n} 个音源，输入关键词开始搜索";
        }

        public async Task AddFolderAsync(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return;

            // Normalize path and check for duplicates
            string normalized = System.IO.Path.GetFullPath(folderPath).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (MusicFolders.Any(f => string.Equals(System.IO.Path.GetFullPath(f).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar), normalized, StringComparison.OrdinalIgnoreCase)))
            {
                StatusText = "该文件夹已添加";
                return;
            }

            IsBusy = true;
            StatusText = "正在扫描音乐文件…";
            try
            {
                var newTracks = await MediaLibraryService.ScanAsync(folderPath);

                // Deduplicate by file path against existing tracks
                var existingPaths = new HashSet<string>(Tracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
                int addedCount = 0;
                foreach (var t in newTracks)
                {
                    if (!existingPaths.Contains(t.Path))
                    {
                        Tracks.Add(t);
                        existingPaths.Add(t.Path);
                        addedCount++;
                    }
                }

                // Record the folder (only if we actually found at least one track,
                // or even if empty so the user can see/remove it — we'll record regardless)
                if (newTracks.Count > 0 || !MusicFolders.Any(f => string.Equals(f, folderPath, StringComparison.OrdinalIgnoreCase)))
                {
                    MusicFolders.Add(folderPath);
                    _playlistService.SaveFolders(MusicFolders); // 持久化，下次启动恢复
                }

                // Rebuild playback queue and album list with the combined set
                var allTracks = Tracks.ToList();
                _playback.SetQueue(allTracks);
                RebuildAlbums(allTracks);
                ApplySearch();

                int totalLyrics = allTracks.Count(t => t.HasLyrics);
                StatusText = newTracks.Count > 0
                    ? $"新增 {addedCount} 首曲目（共 {allTracks.Count} 首，含歌词 {totalLyrics} 首）"
                    : "未在所选文件夹找到支持的音乐文件";

                // Load thumbnails only for the newly-added tracks in background
                if (addedCount > 0)
                {
                    // newTracks contains all scanned files; filter to only those we actually added
                    var addedPaths = new HashSet<string>(existingPaths, StringComparer.OrdinalIgnoreCase);
                    // existingPaths now includes all paths, so we need the difference:
                    // since we added items from newTracks that were NOT in original existingPaths,
                    // we can just use all of newTracks (LoadThumbnailsAsync skips tracks that already have a thumbnail)
                    // LoadThumbnailsAsync 一次提取同时填充 Thumbnail 与 ThumbnailLarge，
                    // 不再需要额外的"专辑大图"加载流程
                    _ = Task.Run(() => MediaLibraryService.LoadThumbnailsAsync(newTracks));
                }
            }
            catch (Exception ex)
            {
                StatusText = "扫描失败：" + ex.Message;
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>刷新已添加的文件夹：重新扫描并添加新发现的曲目（按路径去重），
        /// 同步更新绑定该文件夹的歌单曲目列表。</summary>
        public async Task RefreshFolderAsync(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !System.IO.Directory.Exists(folderPath))
            {
                StatusText = "文件夹不存在或已被移动";
                return;
            }

            IsBusy = true;
            string folderName = System.IO.Path.GetFileName(folderPath);
            StatusText = $"正在刷新文件夹「{folderName}」…";
            RefreshStatusText = "正在刷新…";
            try
            {
                var scanned = await MediaLibraryService.ScanAsync(folderPath);

                string normalizedFolder = System.IO.Path.GetFullPath(folderPath)
                    .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                var scannedPaths = new HashSet<string>(scanned.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);

                // 检测已删除的文件：属于该文件夹、但本次扫描不存在的曲目
                var removedTracks = Tracks
                    .Where(t => IsPathUnderFolder(t.Path, normalizedFolder) && !scannedPaths.Contains(t.Path))
                    .ToList();
                foreach (var t in removedTracks)
                    Tracks.Remove(t);

                // 按路径去重，只添加新文件
                var existingPaths = new HashSet<string>(Tracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
                var addedTracks = new List<Track>();
                foreach (var t in scanned)
                {
                    if (!existingPaths.Contains(t.Path))
                    {
                        Tracks.Add(t);
                        existingPaths.Add(t.Path);
                        addedTracks.Add(t);
                    }
                }

                // 同步更新绑定该文件夹的歌单：追加新曲目、移除已删除的曲目
                bool playlistsChanged = false;
                foreach (var pl in Playlists)
                {
                    if (string.IsNullOrWhiteSpace(pl.FolderPath)) continue;
                    string plNorm = System.IO.Path.GetFullPath(pl.FolderPath)
                        .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                    if (string.Equals(plNorm, normalizedFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        var plSet = new HashSet<string>(pl.TrackPaths, StringComparer.OrdinalIgnoreCase);
                        foreach (var t in addedTracks)
                        {
                            if (plSet.Add(t.Path))
                            {
                                pl.TrackPaths.Add(t.Path);
                                playlistsChanged = true;
                            }
                        }
                        foreach (var t in removedTracks)
                        {
                            if (plSet.Remove(t.Path))
                            {
                                pl.TrackPaths.RemoveAll(p => string.Equals(p, t.Path, StringComparison.OrdinalIgnoreCase));
                                playlistsChanged = true;
                            }
                        }
                    }
                }
                if (playlistsChanged)
                    _playlistService.SaveAll(Playlists);

                // 重建播放队列、专辑列表和搜索结果
                var allTracks = Tracks.ToList();
                _playback.SetQueue(allTracks);
                RebuildAlbums(allTracks);
                ApplySearch();

                // 刷新当前选中歌单的歌曲列表
                if (SelectedPlaylist != null)
                    SelectPlaylist(SelectedPlaylist);

                // 完成提示：新增 / 移除数量
                if (addedTracks.Count > 0 && removedTracks.Count > 0)
                {
                    StatusText = $"刷新完成：新增 {addedTracks.Count} 首，移除 {removedTracks.Count} 首（共 {allTracks.Count} 首）";
                    RefreshStatusText = $"刷新完成：新增 {addedTracks.Count} 首，移除 {removedTracks.Count} 首";
                }
                else if (addedTracks.Count > 0)
                {
                    StatusText = $"刷新完成：新增 {addedTracks.Count} 首歌曲（共 {allTracks.Count} 首）";
                    RefreshStatusText = $"刷新完成：新增 {addedTracks.Count} 首歌曲";
                }
                else if (removedTracks.Count > 0)
                {
                    StatusText = $"刷新完成：移除 {removedTracks.Count} 首歌曲（共 {allTracks.Count} 首）";
                    RefreshStatusText = $"刷新完成：移除 {removedTracks.Count} 首歌曲";
                }
                else
                {
                    StatusText = $"刷新完成：没有变化（共 {allTracks.Count} 首）";
                    RefreshStatusText = "刷新完成：没有变化";
                }

                // 后台加载新曲目的缩略图（同时填充列表小图与专辑/播放栏封面）
                if (addedTracks.Count > 0)
                    _ = Task.Run(() => MediaLibraryService.LoadThumbnailsAsync(addedTracks));
            }
            catch (Exception ex)
            {
                StatusText = "刷新失败：" + ex.Message;
                RefreshStatusText = "刷新失败：" + ex.Message;
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>判断文件路径是否位于指定文件夹之下（大小写不敏感）。</summary>
        private static bool IsPathUnderFolder(string filePath, string normalizedFolderPath)
        {
            try
            {
                string normalizedFile = System.IO.Path.GetFullPath(filePath)
                    .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                return normalizedFile.StartsWith(normalizedFolderPath + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedFile, normalizedFolderPath, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>Removes a folder from the library. All tracks whose file path
        /// is under the folder (recursive) are removed from the playlist.</summary>
        public void RemoveFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return;

            string normalizedFolder = System.IO.Path.GetFullPath(folderPath)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

            // Find matching folder entry in MusicFolders (case-insensitive comparison)
            var folderMatch = MusicFolders.FirstOrDefault(f =>
                string.Equals(
                    System.IO.Path.GetFullPath(f).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar),
                    normalizedFolder,
                    StringComparison.OrdinalIgnoreCase));
            if (folderMatch != null)
            {
                MusicFolders.Remove(folderMatch);
                _playlistService.SaveFolders(MusicFolders); // 同步持久化
            }

            // Remove tracks whose Path starts with the folder + directory separator
            // (to avoid false matches like "C:\Music" matching "C:\MusicArchive")
            int removedCount = 0;
            for (int i = Tracks.Count - 1; i >= 0; i--)
            {
                var trackDir = System.IO.Path.GetDirectoryName(Tracks[i].Path);
                if (string.IsNullOrWhiteSpace(trackDir)) continue;
                string normalizedTrackDir = System.IO.Path.GetFullPath(trackDir)
                    .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                // Track is under the folder OR exactly equal to it
                if (normalizedTrackDir.StartsWith(normalizedFolder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedTrackDir, normalizedFolder, StringComparison.OrdinalIgnoreCase))
                {
                    // If this is the currently playing track, stop playback first
                    if (CurrentTrack != null && Tracks[i] == CurrentTrack)
                    {
                        _playback.SetQueue(new List<Track>());
                        CurrentTrack = null;
                        AlbumArt = null;
                        CurrentLyrics.Clear();
                        HasLyrics = false;
                        CurrentLyricText = null;
                        CurrentLyricIndex = -1;
                        CurrentIndex = -1;
                    }
                    Tracks.RemoveAt(i);
                    removedCount++;
                }
            }

            // Rebuild state
            var remaining = Tracks.ToList();
            _playback.SetQueue(remaining);
            RebuildAlbums(remaining);
            ApplySearch();

            // 同步删除与该文件夹关联的歌单（避免留下空壳歌单）
            var linkedPlaylists = Playlists.Where(pl =>
                !string.IsNullOrWhiteSpace(pl.FolderPath) &&
                string.Equals(
                    System.IO.Path.GetFullPath(pl.FolderPath).TrimEnd(
                        System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar),
                    normalizedFolder,
                    StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var pl in linkedPlaylists)
            {
                Playlists.Remove(pl);
                if (SelectedPlaylist == pl)
                {
                    SelectedPlaylist = null;
                    PlaylistTracks.Clear();
                }
            }
            if (linkedPlaylists.Count > 0)
                _playlistService.SaveAll(Playlists);

            StatusText = removedCount > 0
                ? $"已移除文件夹「{folderPath}」，共删除 {removedCount} 首曲目（剩余 {remaining.Count} 首）"
                : $"已移除文件夹「{folderPath}」";
        }

        // ---- 歌单管理 ----

        /// <summary>启动时恢复上次保存的文件夹列表与歌单，并自动重新扫描文件夹加载曲目。</summary>
        public async Task LoadPlaylistsAsync()
        {
            // 1. 恢复歌单列表
            var saved = _playlistService.LoadAll();
            Playlists.Clear();
            foreach (var pl in saved) Playlists.Add(pl);

            // 2. 恢复上次添加的文件夹列表（设置页"已添加的文件夹"）
            var savedFolders = _playlistService.LoadFolders();
            MusicFolders.Clear();
            foreach (var f in savedFolders) MusicFolders.Add(f);

            // 底部播放栏提示：仅当没有任何已添加文件夹时才显示引导文案，否则保持空白
            StatusText = MusicFolders.Count == 0 ? "点击「添加文件夹」加载本地音乐" : "";

            // 3. 汇总需要扫描的文件夹（已添加文件夹 + 歌单关联文件夹），按路径去重
            var foldersToScan = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddUnique(string? path)
            {
                if (string.IsNullOrWhiteSpace(path) || !System.IO.Directory.Exists(path)) return;
                try
                {
                    var norm = System.IO.Path.GetFullPath(path).TrimEnd(
                        System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                    if (seen.Add(norm)) foldersToScan.Add(path);
                }
                catch { /* ignore */ }
            }
            foreach (var f in MusicFolders) AddUnique(f);
            foreach (var pl in Playlists) AddUnique(pl.FolderPath);

            // 4. 逐个扫描，把曲目加入 Tracks；歌单关联的文件夹同步更新 TrackPaths
            // 去重集合提到循环外，避免每个文件夹都重新遍历 Tracks（O(N²)）
            var existingPaths = new HashSet<string>(Tracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var folder in foldersToScan)
            {
                try
                {
                    var scanned = await MediaLibraryService.ScanAsync(folder).ConfigureAwait(true);
                    foreach (var t in scanned)
                    {
                        if (existingPaths.Add(t.Path))
                            Tracks.Add(t);
                    }
                    // 更新绑定该文件夹的歌单的曲目列表
                    string normFolder = System.IO.Path.GetFullPath(folder).TrimEnd(
                        System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                    foreach (var pl in Playlists)
                    {
                        if (string.IsNullOrWhiteSpace(pl.FolderPath)) continue;
                        string plNorm = System.IO.Path.GetFullPath(pl.FolderPath).TrimEnd(
                            System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                        if (string.Equals(plNorm, normFolder, StringComparison.OrdinalIgnoreCase))
                            pl.TrackPaths = scanned.Select(t => t.Path).ToList();
                    }
                    // 缩略图不在每个文件夹扫描后各自加载：多文件夹并行排队会互相抢占
                    // 并发额度，反而让列表首屏的封面排在后面。这里统一在扫描结束后
                    // 按列表显示顺序启动一次加载（见下方 ApplySearch 之后）。
                }
                catch { /* ignore */ }
            }

            var all = Tracks.ToList();
            _playback.SetQueue(all);
            RebuildAlbums(all);
            ApplySearch();
            // 缩略图加载不在这里启动：启动时列表会滚动到"上次播放的曲目"，
            // 可视区并不是列表开头。等会话恢复、确定当前曲目后由 StartThumbnailLoading
            // 按「当前曲目附近 → 列表开头 → 整库」的顺序装载。
            _playlistService.SaveAll(Playlists);
        }

        /// <summary>
        /// 启动后只装载“当前播放曲目附近 + 首屏”的封面；其余曲目由列表虚拟化后的
        /// 行容器在 Loaded 时按需请求，避免启动即遍历整个曲库、加载成千上万张封面。
        /// 两段必须串行 await：封面解码是串行瓶颈，先保证可视区先出图。
        /// </summary>
        public void StartThumbnailLoading()
        {
            var visible = FilteredTracks.ToList();
            if (visible.Count == 0) return;

            var near = new List<Track>();
            int idx = FilteredCurrentIndex;
            if (idx >= 0 && idx < visible.Count)
            {
                const int radius = 16;
                int from = Math.Max(0, idx - radius);
                int to = Math.Min(visible.Count - 1, idx + radius);
                near = visible.GetRange(from, to - from + 1);
            }
            var head = visible.Take(24).ToList();

            _ = Task.Run(async () =>
            {
                try
                {
                    if (near.Count > 0)
                        await MediaLibraryService.LoadThumbnailsAsync(near).ConfigureAwait(false);
                    await MediaLibraryService.LoadThumbnailsAsync(head).ConfigureAwait(false);
                }
                catch { /* 封面失败不影响使用 */ }
            });
        }

        /// <summary>列表行/专辑卡片真正进入可视树时按需加载一张封面。</summary>
        public void EnsureThumbnail(Track? track)
        {
            if (track == null || track.Thumbnail != null) return;
            _ = Task.Run(() => MediaLibraryService.LoadThumbnailsAsync(new[] { track }));
        }

        /// <summary>专辑卡片进入可视树时加载该专辑首曲的封面。</summary>
        public void EnsureAlbumCover(AlbumGroup? album) => EnsureThumbnail(album?.FirstTrack);

        /// <summary>页面切回歌曲列表、或列表滚到指定位置后，为可见区间补一次封面请求。
        /// 曲库封面有内存预算（MediaLibraryService.ThumbBytesBudget），被淘汰的行回到可视区时
        /// DataContextChanged 不一定触发，这里按索引窗口兜底重新请求。</summary>
        public void EnsureThumbnailsAround(int index, int radius = 24)
        {
            var list = FilteredTracks;
            if (list.Count == 0) return;
            if (index < 0) index = 0;
            int from = Math.Max(0, index - radius);
            int to = Math.Min(list.Count - 1, index + radius);

            List<Track>? need = null;
            for (int i = from; i <= to; i++)
            {
                if (list[i].Thumbnail == null) (need ??= new List<Track>()).Add(list[i]);
            }
            if (need == null) return;
            _ = Task.Run(() => MediaLibraryService.LoadThumbnailsAsync(need));
        }

        /// <summary>扫描文件夹并创建歌单。歌单保存曲目路径列表并持久化。</summary>
        public async Task<Playlist?> AddFolderWithPlaylistAsync(string folderPath, string playlistName)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return null;

            string normalized = System.IO.Path.GetFullPath(folderPath)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

            IsBusy = true;
            StatusText = "正在扫描音乐文件…";
            try
            {
                var newTracks = await MediaLibraryService.ScanAsync(folderPath);
                var existingPaths = new HashSet<string>(Tracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
                var playlistPaths = new List<string>();
                int addedCount = 0;
                foreach (var t in newTracks)
                {
                    if (!existingPaths.Contains(t.Path))
                    {
                        Tracks.Add(t);
                        existingPaths.Add(t.Path);
                        addedCount++;
                    }
                    playlistPaths.Add(t.Path);
                }

                // 记录文件夹
                if (!MusicFolders.Any(f => string.Equals(f, folderPath, StringComparison.OrdinalIgnoreCase)))
                {
                    MusicFolders.Add(folderPath);
                    _playlistService.SaveFolders(MusicFolders); // 持久化，下次启动恢复
                }

                // 创建歌单
                var playlist = new Playlist
                {
                    Name = string.IsNullOrWhiteSpace(playlistName)
                        ? System.IO.Path.GetFileName(normalized)
                        : playlistName.Trim(),
                    FolderPath = folderPath,
                    TrackPaths = playlistPaths
                };
                Playlists.Add(playlist);
                _playlistService.SaveAll(Playlists);

                var allTracks = Tracks.ToList();
                _playback.SetQueue(allTracks);
                RebuildAlbums(allTracks);
                ApplySearch();

                int totalLyrics = allTracks.Count(t => t.HasLyrics);
                StatusText = newTracks.Count > 0
                    ? $"歌单「{playlist.Name}」已创建，新增 {addedCount} 首曲目（共 {allTracks.Count} 首）"
                    : "未在所选文件夹找到支持的音乐文件";

                if (addedCount > 0)
                    _ = Task.Run(() => MediaLibraryService.LoadThumbnailsAsync(newTracks));

                return playlist;
            }
            catch (Exception ex)
            {
                StatusText = "扫描失败：" + ex.Message;
                return null;
            }
            finally { IsBusy = false; }
        }

        /// <summary>手动创建歌单：名称 + 从本地歌曲库中挑选的曲目路径（不关联文件夹，纯手动歌单）。</summary>
        public Playlist CreatePlaylist(string name, IEnumerable<string> trackPaths)
        {
            var localPaths = new HashSet<string>(Tracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
            var picked = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in trackPaths)
            {
                if (string.IsNullOrWhiteSpace(p) || !localPaths.Contains(p) || !seen.Add(p)) continue;
                picked.Add(p);
            }

            var playlist = new Playlist
            {
                Name = string.IsNullOrWhiteSpace(name) ? "新建歌单" : name.Trim(),
                FolderPath = "",
                TrackPaths = picked
            };
            Playlists.Add(playlist);
            _playlistService.SaveAll(Playlists);
            StatusText = $"歌单「{playlist.Name}」已创建（{picked.Count} 首）";
            return playlist;
        }

        /// <summary>把在线搜索结果项转换为可播放的 Track（网络音乐）。</summary>
        private static Track TrackFromOnlineItem(OnlineMusicItem item) =>
            new Track(
                item.SourceId,
                item.SourceKey,
                item.MusicId,
                item.Title,
                item.Artist,
                item.Album,
                TimeSpan.FromSeconds(Math.Max(0, item.DurationSeconds)),
                quality: item.AvailableQualities.FirstOrDefault() ?? "128k",
                picUrl: item.PicUrl,
                lyricUrl: item.LyricUrl,
                musicInfo: item.RawMusicInfo);

        /// <summary>选中某个歌单，把其曲目加载到 PlaylistTracks（通过路径匹配 Tracks）。</summary>
        public void SelectPlaylist(Playlist? playlist)
        {
            SelectedPlaylist = playlist;
            PlaylistTracks.Clear();
            if (playlist == null) return;
            var pathSet = new HashSet<string>(playlist.TrackPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var t in SortTracks(Tracks.Where(t => pathSet.Contains(t.Path)), PlaylistSortMode))
                PlaylistTracks.Add(t);
        }

        /// <summary>排序条件变化后重建歌单详情列表。</summary>
        private void ResortPlaylistTracks()
        {
            if (SelectedPlaylist == null) return;
            SelectPlaylist(SelectedPlaylist);
        }

        /// <summary>删除歌单。若歌单关联了文件夹（FolderPath 在 MusicFolders 中），
        /// 同步移除该文件夹及其曲目，避免还需到设置页再删一次。</summary>
        public void DeletePlaylist(Playlist? playlist)
        {
            if (playlist == null) return;
            string linkedFolder = playlist.FolderPath;
            Playlists.Remove(playlist);
            _playlistService.SaveAll(Playlists);
            if (SelectedPlaylist == playlist)
            {
                SelectedPlaylist = null;
                PlaylistTracks.Clear();
            }

            // 反向同步：关联文件夹存在时，走 RemoveFolder 一并清理文件夹、曲目和歌单
            // （此时歌单已删，RemoveFolder 的歌单清理不会再命中）
            if (!string.IsNullOrWhiteSpace(linkedFolder) &&
                MusicFolders.Any(f => string.Equals(f, linkedFolder, StringComparison.OrdinalIgnoreCase)))
            {
                RemoveFolder(linkedFolder);
                return; // RemoveFolder 已设置 StatusText
            }

            StatusText = $"已删除歌单「{playlist.Name}」";
        }

        /// <summary>播放歌单中的指定曲目：把歌单曲目设为播放队列。</summary>
        public Task PlayPlaylistTrackAsync(Track track)
            => PlayFromListAsync(PlaylistTracks, track, PlaylistSourceKey);

        /// <summary>歌单工具栏：开始播放（shuffle=false，从第一首起）或随机播放
        /// （shuffle=true，开启随机模式并随机选一首作为起点）整张歌单。</summary>
        public Task PlayCurrentPlaylistAsync(bool shuffle)
        {
            var list = PlaylistTracks.ToList();
            if (list.Count == 0) return Task.CompletedTask;

            QueueSourceKey = PlaylistSourceKey;
            if (shuffle) _playback.IsShuffle = true;

            int start = shuffle ? Random.Shared.Next(list.Count) : 0;
            _playback.SetQueue(list, start);
            return _playback.PlayAtAsync(start);
        }

        /// <summary>播放歌曲列表（当前分页）中的曲目：把该分页显示的曲目设为播放队列。</summary>
        public Task PlaySongListItemAsync(Track track)
            => PlayFromListAsync(FilteredTracks, track, SongListSourceKey);

        /// <summary>播放来自某个列表的曲目：把该列表设为播放队列并记录来源标识。</summary>
        public Task PlayFromListAsync(IList<Track> list, Track track, string sourceKey)
        {
            if (track == null) return Task.CompletedTask;

            QueueSourceKey = sourceKey;

            int idx = list.IndexOf(track);
            if (idx < 0)
            {
                _playback.SetQueue(list);
                return _playback.PlayTrackAsync(track);
            }
            _playback.SetQueue(list, idx);
            return _playback.PlayAtAsync(idx);
        }

        /// <summary>插播：把曲目加入当前播放列表，作为下一首播放（不追加到队尾）。</summary>
        public void InsertNext(Track track)
        {
            if (track == null) return;
            _playback.InsertNext(track);
        }

        /// <summary>把播放队列同步到 <see cref="PlayQueue"/>（播放列表弹窗数据源）。
        /// 顺序由播放服务给出：当前播放曲目恒为第一首，其后按实际播放顺序
        /// （随机播放开启时为混洗顺序，关闭时为队列原顺序）。</summary>
        public void RefreshPlayQueue()
        {
            PlayQueue.Clear();
            var queue = _playback.Queue;
            foreach (int idx in _playback.GetDisplayOrder())
            {
                if (idx >= 0 && idx < queue.Count) PlayQueue.Add(queue[idx]);
            }
        }

        /// <summary>Rebuilds <see cref="FilteredTracks"/> based on <see cref="SearchText"/>.
        /// Called whenever the search text changes or tracks are added/removed.</summary>
        public void ApplySearch()
        {
            string query = _searchText?.Trim() ?? string.Empty;
            // 按分页过滤：本地页只显示本地文件，网络页显示在线曲目（OnlineMusic + ResolvedStream）
            bool wantNetwork = _songListTab == SongListTab.Network;
            IEnumerable<Track> baseList = Tracks.Where(t =>
                wantNetwork
                    ? t.SourceKind != TrackSourceKind.LocalFile
                    : t.SourceKind == TrackSourceKind.LocalFile);
            IEnumerable<Track> matched;
            if (string.IsNullOrEmpty(query))
            {
                matched = baseList;
            }
            else
            {
                matched = baseList.Where(t =>
                    (t.Title?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (t.Artist?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (t.Album?.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
            }
            FilteredTracks.Clear();
            foreach (var t in SortTracks(matched, SongsSortMode)) FilteredTracks.Add(t);
            UpdateFilteredCurrentIndex();
        }

        /// <summary>Updates <see cref="FilteredCurrentIndex"/> to point to the
        /// currently playing track within FilteredTracks (or -1 if not found).</summary>
        private void UpdateFilteredCurrentIndex()
        {
            FilteredCurrentIndex = _currentTrack != null ? IndexOfTrack(FilteredTracks, _currentTrack) : -1;
        }

        /// <summary>在列表中定位曲目：先按引用匹配（正常播放路径）；再按 Path 匹配，
        /// 因为启动时的会话恢复会把曲目重建为新的 Track 实例，引用不同但 Path 相同。</summary>
        internal static int IndexOfTrack(IList<Track> list, Track? track)
        {
            if (track == null) return -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], track)) return i;
            }

            if (string.IsNullOrEmpty(track.Path)) return -1;
            for (int i = 0; i < list.Count; i++)
            {
                var path = list[i].Path;
                if (!string.IsNullOrEmpty(path) &&
                    string.Equals(path, track.Path, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        public Task PlayTrackAsync(Track track)
        {
            int idx = Tracks.IndexOf(track);
            if (idx >= 0)
            {
                // The playback queue may have been replaced by an album subset via
                // PlayAlbumAsync; restore the full track list so idx is valid and
                // next/previous walk the whole library again.
                _playback.SetQueue(Tracks);
                return _playback.PlayAtAsync(idx);
            }
            return _playback.PlayTrackAsync(track);
        }

        /// <summary>Groups all loaded tracks by album and refreshes the Albums collection.</summary>
        private void RebuildAlbums(IReadOnlyList<Track> tracks)
        {
            _allAlbums.Clear();
            foreach (var g in tracks
                         .GroupBy(t => t.Album, System.StringComparer.OrdinalIgnoreCase)
                         .OrderBy(g => g.Key, System.StringComparer.OrdinalIgnoreCase))
            {
                _allAlbums.Add(new AlbumGroup(g.Key, g));
            }

            // 只放出首屏：专辑网格是普通 WrapPanel（无 UI 虚拟化），
            // 一次性生成上千个卡片容器会让首次进入专辑页明显卡顿。
            Albums.Clear();
            LoadMoreAlbums();
            // 专辑网格绑定 FirstTrack.ThumbnailLarge，而缩略图加载会同时填充
            // Thumbnail 与 ThumbnailLarge（同一份冻结位图），所以这里无需再单独加载大图。
        }

        /// <summary>把下一批专辑追加到网格（滚动接近底部时调用）。返回本次新增数量。</summary>
        public int LoadMoreAlbums()
        {
            int added = 0;
            while (added < AlbumPageSize && Albums.Count < _allAlbums.Count)
            {
                Albums.Add(_allAlbums[Albums.Count]);
                added++;
            }
            return added;
        }

        /// <summary>选中某个专辑，把其曲目加载到 AlbumTracks 以便在详情视图中展示。</summary>
        public void SelectAlbum(AlbumGroup? album)
        {
            SelectedAlbum = album;
            AlbumTracks.Clear();
            if (album == null) return;
            foreach (var t in album.Tracks) AlbumTracks.Add(t);
        }

        /// <summary>播放专辑中的指定曲目：把专辑曲目设为播放队列。</summary>
        public async Task PlayAlbumTrackAsync(Track track)
        {
            var list = AlbumTracks.ToList();
            if (list.Count == 0) return;
            _playback.SetQueue(list);
            await PlayTrackAsync(track);
        }

        /// <summary>Sets the queue to the given album's tracks and starts playback.</summary>
        public Task PlayAlbumAsync(AlbumGroup album)
        {
            if (album == null || album.Tracks.Count == 0) return Task.CompletedTask;
            var list = album.Tracks.ToList();
            _playback.SetQueue(list);
            return _playback.PlayAtAsync(0);
        }

        /// <summary>Navigation helper invoked by the sidebar buttons.</summary>
        public void Navigate(AppPage page)
        {
            CurrentPage = page;
            // 曲库封面有内存预算：切回专辑页时给被淘汰的卡片补一次请求（否则卡片会一直空白）
            if (page == AppPage.Albums)
            {
                foreach (var a in Albums)
                    if (a.FirstTrack?.Thumbnail == null) EnsureAlbumCover(a);
            }
        }

        public void TogglePlayPause() => _playback.TogglePlayPause();

        public void Next() => _playback.Next();

        public void Previous() => _playback.Previous();

        public void Seek(TimeSpan position) => _playback.Seek(position);

        /// <summary>Toggles shuffle on/off.</summary>
        public void ToggleShuffle()
        {
            _playback.IsShuffle = !_playback.IsShuffle;
            SaveUiState();
        }

        /// <summary>Cycles repeat mode: None → All → One → None.</summary>
        public void CycleRepeat()
        {
            _playback.Repeat = _playback.Repeat switch
            {
                RepeatMode.None => RepeatMode.All,
                RepeatMode.All  => RepeatMode.One,
                _               => RepeatMode.None
            };
            SaveUiState();
        }

        // ---- PlaybackService event handlers (all raised on the UI thread) ----

        private void OnPlaybackModeChanged()
        {
            IsShuffle = _playback.IsShuffle;
            RepeatMode = _playback.Repeat;
        }

        private void OnTrackChanged(Track? track, BitmapImage? art, BitmapImage? artLarge)
        {
            CurrentTrack = track;
            _shareState.SetTrack(track);
            UpdateShareCover(track, track != null ? (artLarge ?? art) : null);
            // 曲库封面预算：当前播放曲目的封面永不淘汰（见 MediaLibraryService.RegisterThumb）
            MediaLibraryService.CurrentTrackForThumbBudget = track;
            // Index in the full Tracks list (what the playlist binds to), NOT the
            // playback queue index — they differ when playback started from an
            // album, whose queue is a subset. Reference equality is fine: AlbumGroup
            // and the playback queue hold the same Track instances as Tracks.
            CurrentIndex = track != null ? Tracks.IndexOf(track) : -1;
            UpdateFilteredCurrentIndex();
            // 大图先赋值：AlbumArt 的 PropertyChanged 处理里会读取 AlbumArtLarge
            AlbumArtLarge = artLarge;
            AlbumArt = art;
            if (track != null)
            {
                // 先加载本地歌词（本地 TTML / 增强 LRC / 普通 LRC），保证立即有内容显示；
                // 随后异步尝试 AMLL 在线 TTML，命中则覆盖本地歌词（在线 TTML 优先级最高）。
                EnsureLyricsLoaded(track);
                TouchLocalLyrics(track);
                _ = TryApplyOnlineLyricsAsync(track);
            }
            RebuildCurrentLyrics(track?.Lyrics ?? Array.Empty<LyricLine>());
            CurrentLyricIndex = -1;
            CurrentLyricText = track?.Artist;
            HasLyrics = track != null && track.HasLyrics;
            Duration = track?.Duration ?? TimeSpan.Zero;
            Position = TimeSpan.Zero;

            TrackSwitched?.Invoke();

            // 内存归因采样点：此时新曲目的地址解析/封面/歌词都已就绪，与上一行的差值
            // 就是"切这一首歌"的真实增量（见 Services/MemDiag.cs）。
            MemDiag.TrackSwitch(track, Tracks);
        }

        /// <summary>
        /// 为端口服务准备封面字节，编码/读取都放到后台线程，避免切歌时阻塞 UI；
        /// 期间若又切了歌，结果会因曲目 ID 不匹配而自动丢弃。
        ///
        /// 来源规则（外部程序拿到的是原图，而不是界面按屏幕尺寸解码后的图）：
        ///   本地音频 → 文件内嵌封面（ID3 APIC / FLAC PICTURE / MP4 covr）；
        ///   在线歌曲 → 音源原图（优先取 covers/ 已落盘的原图，未命中再下载原图 URL）。
        /// 原图为 JPEG/PNG/WebP 时字节原样输出，其他格式才转 JPEG；
        /// 两者都取不到时退回界面已解码的大图。
        /// </summary>
        private void UpdateShareCover(Track? track, BitmapImage? fallback)
        {
            int trackId = _shareState.Current.TrackId;
            if (track == null && fallback == null) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var (bytes, type) = await LoadShareCoverAsync(track).ConfigureAwait(false);
                    if (bytes is { Length: > 0 })
                    {
                        _shareState.SetCoverForTrack(trackId, bytes, type);
                        return;
                    }
                    _shareState.SetCoverForTrack(trackId, EncodeJpeg(fallback, 88), "image/jpeg");
                }
                catch { _shareState.SetCoverForTrack(trackId, null); }
            });
        }

        /// <summary>
        /// 取封面原图字节：本地音频读内嵌封面，在线歌曲取音源原图。
        /// 返回的 Type 是图片实际格式；取不到时返回 (null, "image/jpeg")。
        /// </summary>
        private async Task<(byte[]? Bytes, string Type)> LoadShareCoverAsync(Track? track)
        {
            byte[]? raw = null;
            try
            {
                if (track?.SourceKind == TrackSourceKind.LocalFile)
                {
                    // 纯托管读取标签，不经过 Shell 缩略图管线，拿到的就是原始图片字节
                    raw = EmbeddedArtReader.TryReadArt(track.Path);
                }
                else if (track != null)
                {
                    var srcKey = string.IsNullOrWhiteSpace(track.OnlineSourceKey) ? "wy" : track.OnlineSourceKey!;
                    var musicId = string.IsNullOrWhiteSpace(track.OnlineMusicId) ? "unknown" : track.OnlineMusicId!;
                    var cachedPath = CoverCache.TryGet(srcKey, musicId);
                    if (cachedPath != null)
                    {
                        try { raw = await File.ReadAllBytesAsync(cachedPath).ConfigureAwait(false); }
                        catch { raw = null; }
                    }
                    if (raw is not { Length: > 0 } && !string.IsNullOrWhiteSpace(track.OnlinePicUrl))
                        raw = await TryDownloadCoverAsync(track.OnlinePicUrl!).ConfigureAwait(false);
                }
            }
            catch { raw = null; }

            if (raw is { Length: > 0 })
            {
                var mime = SniffCoverMime(raw);
                if (mime != null) return (raw, mime);
                var jpeg = ConvertCoverToJpeg(raw);
                if (jpeg is { Length: > 0 }) return (jpeg, "image/jpeg");
            }
            return (null, "image/jpeg");
        }

        /// <summary>
        /// 按文件头嗅探封面格式：只认浏览器能直接显示的 JPEG / PNG / WebP。
        /// 返回 null 表示需要转码（GIF/BMP/其它）。
        /// </summary>
        private static string? SniffCoverMime(byte[] bytes)
        {
            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                return "image/jpeg";
            if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return "image/png";
            if (bytes.Length >= 12
                && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
                && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
                return "image/webp";
            return null;
        }

        /// <summary>
        /// 非 JPEG/PNG/WebP 的封面（GIF/BMP 等）转成 JPEG。
        /// 保留原分辨率，只在超长边超过安全上限时缩小，避免超大图解码占满内存。
        /// </summary>
        private static byte[]? ConvertCoverToJpeg(byte[] raw)
        {
            const int MaxEdge = 4096;
            try
            {
                int width, height;
                using (var probe = new MemoryStream(raw, writable: false))
                {
                    var frame = BitmapDecoder.Create(probe, BitmapCreateOptions.DelayCreation,
                        BitmapCacheOption.None).Frames[0];
                    width = frame.PixelWidth;
                    height = frame.PixelHeight;
                }
                if (width <= 0 || height <= 0) return null;

                int longest = Math.Max(width, height);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                if (longest > MaxEdge)
                    bmp.DecodePixelWidth = Math.Max(1, (int)Math.Round(width * (double)MaxEdge / longest));
                using (var ms = new MemoryStream(raw, writable: false))
                {
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                }
                bmp.Freeze();
                return EncodeJpeg(bmp, 92);
            }
            catch { return null; }
        }

        /// <summary>位图编码成 JPEG（后台线程使用，传入的位图必须已冻结或本线程创建）。</summary>
        private static byte[]? EncodeJpeg(BitmapSource? source, int quality)
        {
            if (source == null) return null;
            try
            {
                var encoder = new JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(BitmapFrame.Create(source));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                return ms.ToArray();
            }
            catch { return null; }
        }

        // 抑制重复通知：网络直链失效时播放服务会在看门狗（4s）超时后自愈重试同一首，
        // 重试会再次报告"曲目已开始"，若不抑制会对同一首歌连弹两次通知。
        private const long NotifyDuplicateWindowMs = 15000;
        private Track? _lastNotifiedTrack;
        private long _lastNotifyTicks;

        /// <summary>播放服务报告新曲目已开始（含自动续播）：按开关弹出系统播放通知。</summary>
        private void OnTrackStarted(Track track, BitmapImage? cover)
        {
            if (!PlayNotificationEnabled) return;

            // 同一曲目（同一实例）在抑制窗口内再次开始，视为自愈重试，跳过重复通知。
            if (ReferenceEquals(track, _lastNotifiedTrack)
                && Environment.TickCount64 - _lastNotifyTicks < NotifyDuplicateWindowMs)
                return;

            _lastNotifiedTrack = track;
            _lastNotifyTicks = Environment.TickCount64;
            PlayNotificationService.Show(track, cover);
        }

        /// <summary>
        /// 歌词懒加载：扫描时只保存 .lrc 路径，播放到该曲目时才解析（单文件几十 KB，毫秒级）。
        /// 避免几千首歌的歌词行对象在整个会话期间常驻内存。
        /// </summary>
        private static void EnsureLyricsLoaded(Track track)
        {
            if (track.Lyrics.Count > 0) return;
            if (string.IsNullOrEmpty(track.LyricPath)) return;
            try
            {
                if (System.IO.File.Exists(track.LyricPath))
                    track.Lyrics = LrcParser.ParseFile(track.LyricPath);
            }
            catch { /* 歌词解析失败不影响播放 */ }
        }

        /// <summary>把本地曲目放入歌词 LRU；超出上限时释放最久未播放曲目的歌词对象。</summary>
        private void TouchLocalLyrics(Track track)
        {
            if (track.SourceKind != TrackSourceKind.LocalFile) return;

            if (_localLyricsLruSet.Add(track))
            {
                _localLyricsLru.AddLast(track);
            }
            else
            {
                var node = _localLyricsLru.Find(track);
                if (node != null)
                {
                    _localLyricsLru.Remove(node);
                    _localLyricsLru.AddLast(node);
                }
            }

            while (_localLyricsLru.Count > LocalLyricsCacheLimit)
            {
                var oldest = _localLyricsLru.First;
                if (oldest == null) break;
                // 正在播放的曲目不淘汰；把它移到队尾后继续处理下一个。
                if (ReferenceEquals(oldest.Value, CurrentTrack))
                {
                    _localLyricsLru.RemoveFirst();
                    _localLyricsLru.AddLast(oldest.Value);
                    continue;
                }
                _localLyricsLru.RemoveFirst();
                _localLyricsLruSet.Remove(oldest.Value);
                EvictLocalLyrics(oldest.Value);
            }
        }

        /// <summary>释放非当前曲目的歌词；下次播放会按 LyricPath 重新解析。</summary>
        private void EvictLocalLyrics(Track track)
        {
            if (ReferenceEquals(track, CurrentTrack))
                return;

            track.Lyrics = Array.Empty<LyricLine>();
            lock (_amllGate)
            {
                _amllApplied.Remove(track);
                _amllTried.Remove(track);
                _amllOriginalLyrics.Remove(track);
            }
        }

        private bool IsOnlineLyricsApplied(Track track)
        {
            lock (_amllGate) return _amllApplied.Contains(track);
        }

        /// <summary>
        /// 在线歌词解析：在线优先模式下 AMLL TTML 优先，未命中时尝试 LRCLIB 的同步 LRC；
        /// 只接受有时间轴的歌词，plain/无时间歌词不参与自动兜底。
        /// 同一 Track 实例只会尝试一次；命中后标记为已应用，避免后到的音源歌词覆盖。
        /// </summary>
        private enum LocalLyricQuality
        {
            None,
            LineLevel,
            WordLevel,
            Ttml
        }

        /// <summary>判断本地歌词的能力等级：TTML / 逐字 LRCX / 普通 LRC。</summary>
        private static LocalLyricQuality GetLocalLyricQuality(Track track)
        {
            if (track.SourceKind != TrackSourceKind.LocalFile || track.Lyrics.Count == 0)
                return LocalLyricQuality.None;

            if (!string.IsNullOrEmpty(track.LyricPath) &&
                string.Equals(Path.GetExtension(track.LyricPath), ".ttml", StringComparison.OrdinalIgnoreCase))
                return LocalLyricQuality.Ttml;

            if (track.Lyrics.Any(l => l.HasSegments || l.HasBackgroundSegments))
                return LocalLyricQuality.WordLevel;

            return LocalLyricQuality.LineLevel;
        }

        /// <summary>当前来源模式下是否应请求在线歌词。本地优先时，本地已有歌词就不再请求。</summary>
        private bool ShouldUseOnlineLyrics(Track track)
        {
            if (LyricsSourceMode == LyricsMode.LocalOnly) return false;
            if (LyricsSourceMode == LyricsMode.LocalFirst &&
                track.SourceKind == TrackSourceKind.LocalFile &&
                track.Lyrics.Count > 0)
                return false;
            return true;
        }

        private async Task<bool> TryApplyOnlineLyricsAsync(Track track)
        {
            if (!ShouldUseOnlineLyrics(track))
                return false;

            var localQuality = GetLocalLyricQuality(track);

            lock (_amllGate)
            {
                if (_amllApplied.Contains(track) || _amllInFlight.Contains(track) || _amllTried.Contains(track))
                    return false;
                _amllInFlight.Add(track);
            }

            bool applied = false;
            try
            {
                IReadOnlyList<LyricLine>? lines = null;
                string source = "";

                var ttml = await AmllLyricsService.FindTtmlAsync(track.Title, track.Artist, track.Album)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(ttml))
                {
                    var parsed = LrcParser.Parse(ttml);
                    if (parsed.Count > 0)
                    {
                        lines = parsed;
                        source = "AMLL";
                    }
                }

                if (lines == null)
                {
                    // 在线优先下，LRCLIB 的逐行 LRC 不能覆盖本地 TTML / 逐字 LRCX。
                    // 只有本地是普通 LRC 或没有本地歌词时，才允许在线 LRC 兜底。
                    if (LyricsSourceMode == LyricsMode.OnlineFirst &&
                        localQuality >= LocalLyricQuality.WordLevel)
                        return false;

                    // LRCLIB 只取 syncedLyrics；plainLyrics 不参与自动兜底。
                    var lrc = await LrclibLyricsService.FindSyncedLyricsAsync(
                        track.Title, track.Artist, track.Album, track.Duration.TotalSeconds).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(lrc))
                    {
                        var parsed = LrcParser.Parse(lrc);
                        if (parsed.Count > 0)
                        {
                            lines = parsed;
                            source = "LRCLIB";
                        }
                    }
                }

                if (lines == null) return false;
                var selectedLines = lines;

                void apply()
                {
                    // 抓取返回前来源模式可能已切换：不再覆盖，保持恢复逻辑留下的原歌词。
                    if (!ShouldUseOnlineLyrics(track)) return;
                    lock (_amllGate)
                    {
                        // 记录覆盖前的歌词，关闭在线优先时据此恢复。
                        if (!_amllOriginalLyrics.ContainsKey(track))
                        {
                            _amllOriginalLyrics[track] = track.Lyrics;
                            _amllOriginalOrder.Enqueue(track);
                            while (_amllOriginalOrder.Count > AmllOriginalLyricsLimit)
                            {
                                var oldest = _amllOriginalOrder.Dequeue();
                                if (!ReferenceEquals(oldest, CurrentTrack))
                                    _amllOriginalLyrics.Remove(oldest);
                            }
                        }
                    }
                    track.Lyrics = selectedLines;
                    TouchLocalLyrics(track);
                    if (ReferenceEquals(CurrentTrack, track))
                    {
                        RebuildCurrentLyrics(selectedLines);
                        HasLyrics = true;
                    }
                    applied = true;
                }

                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                    await dispatcher.BeginInvoke(new Action(apply));
                else
                    apply();

                if (!applied) return false;
                lock (_amllGate) _amllApplied.Add(track);
                DiagLog.Log("Online", $"{source} applied: '{track.Title}' - '{track.Artist}', lines={selectedLines.Count}");
                return true;
            }
            catch (Exception ex)
            {
                DiagLog.Log("Online", $"fetch failed: '{track.Title}' - '{track.Artist}': {ex.Message}");
                return false;
            }
            finally
            {
                lock (_amllGate)
                {
                    _amllInFlight.Remove(track);
                    // 抓取期间模式被切到仅本地且未应用时不计入"已尝试"，重新切回后还能再抓。
                    if (applied || ShouldUseOnlineLyrics(track)) _amllTried.Add(track);
                }
            }
        }

        /// <summary>关闭在线优先时调用：把被在线歌词覆盖过的曲目恢复为覆盖前的歌词
        /// （即开启前的状态），并清空应用/尝试记录，使重新开启后可以再次抓取。
        /// 在 UI 线程调用（设置下拉框由绑定写入触发）。</summary>
        private void RevertOnlineLyrics()
        {
            KeyValuePair<Track, IReadOnlyList<LyricLine>>[] restore;
            lock (_amllGate)
            {
                restore = _amllOriginalLyrics.ToArray();
                _amllOriginalLyrics.Clear();
                _amllOriginalOrder.Clear();
                _amllApplied.Clear();
                // 清掉"已尝试"：重新开启时允许再次抓取（含此前未命中的曲目）。
                _amllTried.Clear();
            }

            foreach (var kv in restore)
            {
                var track = kv.Key;
                track.Lyrics = kv.Value;
                if (ReferenceEquals(CurrentTrack, track))
                {
                    RebuildCurrentLyrics(kv.Value);
                    HasLyrics = track.HasLyrics;
                }
            }
        }

        /// <summary>显示层的长间奏区间（索引对齐 <see cref="CurrentLyrics"/>）。渲染层据此
        /// 把前一句上移一行、保持后一句原位，并在两句间隙显示呼吸圆点。</summary>
        public IReadOnlyList<LyricInterlude> Interludes { get; private set; } = Array.Empty<LyricInterlude>();

        /// <summary>构建歌词面板的显示集合。除真实歌词外，记录长静默间隔对应的间奏区间。
        /// 只影响 CurrentLyrics / Interludes，不改 Track.Lyrics，避免系统媒体控件/标题歌词被污染。</summary>
        private void RebuildCurrentLyrics(IReadOnlyList<LyricLine> lines)
        {
            _shareState.SetLyrics(lines);
            if (lines.Count == 0)
            {
                Interludes = Array.Empty<LyricInterlude>();
                CurrentLyrics.ReplaceAll(Array.Empty<LyricLine>());
                return;
            }

            MarkDuetSecondary(lines);

            // 先算间奏区间（只依赖 lines，不依赖 CurrentLyrics）：渲染层靠 CollectionChanged
            // 触发 SetLyrics，若 Interludes 在逐行 Add 之后才赋值，推送时拿到的是空数组，
            // 间奏等待效果（上移 + 呼吸圆点）就会整体消失。
            Interludes = BuildInterludes(lines);

            // 一次性替换并只发一次 Reset：避免每行一次 CollectionChanged，
            // 让 Skia 视图对每行都重建时间轴、复制整份歌词。
            var display = new List<LyricLine>(lines.Count + 1)
            {
                // 首行占位：播放开始前也让歌词区保持一行高度。
                new LyricLine(TimeSpan.Zero, "......")
            };
            display.AddRange(lines);
            CurrentLyrics.ReplaceAll(display);
        }

        /// <summary>从逐字歌词计算"异常长"的间奏区间（索引对齐 CurrentLyrics，占位行 +1）。</summary>
        private static IReadOnlyList<LyricInterlude> BuildInterludes(IReadOnlyList<LyricLine> lines)
        {
            int gapCount = lines.Count - 1;
            if (gapCount <= 0) return Array.Empty<LyricInterlude>();

            // 只有逐字歌词才有精确的句末时间。普通 LRC 的句末是估算值，强行启用会让
            // 歌词刚滚动到下一句就冒出一个间奏，因此只以逐字行作为间奏起点。
            var gaps = new List<double>(gapCount);
            var gapIndexes = new List<int>(gapCount);
            for (int i = 0; i < gapCount; i++)
            {
                var end = lines[i].EndTime;
                if (!end.HasValue) continue;
                double gap = lines[i + 1].Time.TotalSeconds - end.Value.TotalSeconds;
                if (gap <= 0) continue;   // 抢唱：前一句还没唱完下一句就开始了
                gaps.Add(gap);
                gapIndexes.Add(i);
            }
            if (gaps.Count == 0) return Array.Empty<LyricInterlude>();

            // 用本曲自身的间隔分布识别"异常长的间奏"。
            double threshold = ComputeInterludeThreshold(gaps);

            var interludes = new List<LyricInterlude>();
            for (int k = 0; k < gaps.Count; k++)
            {
                if (gaps[k] <= threshold) continue;

                int i = gapIndexes[k];
                double endSec = lines[i].EndTime!.Value.TotalSeconds;
                // CurrentLyrics[0] 是占位行，因此真实第 i 行的显示索引是 i + 1。
                interludes.Add(new LyricInterlude(
                    i + 1, TimeSpan.FromSeconds(endSec), lines[i + 1].Time));
            }
            return interludes;
        }

        /// <summary>
        /// 标记对唱行：与更早的、不同 ttm:agent 的一行时间重叠时，把后开始的一行标记为对唱行。
        /// 仅影响显示字号（更小），行的独立性、滚动、抢唱和间奏判定都不变。
        /// </summary>
        /// <summary>
        /// 标记对唱副行：优先把非主角色（少数 agent）的所有歌词都视为对唱副行，
        /// 这样两个角色先后接唱、即使时间不重叠，也能左右分列；仍保留时间重叠检测。
        /// </summary>
        /// <summary>
        /// Apple Music / AMLL 的对唱排列：按 agent 交替决定左右侧，而不是固定按出现次数。
        /// - 第一次遇到 other（背景/对唱）从右侧开始，person 从左侧开始；
        /// - 同一 agent 连续行保持同侧；
        /// - 切换到不同 agent 时翻转左右侧；
        /// - group（合唱）始终按主行，且不打断 person/other 的交替。
        /// </summary>
        private static void MarkDuetSecondary(IReadOnlyList<LyricLine> lines)
        {
            string? lastAgentId = null;
            bool lastIsDuet = false;

            foreach (var line in lines)
            {
                string agentId = string.IsNullOrEmpty(line.Agent) ? "v1" : line.Agent;
                string? agentType = line.AgentType?.Trim().ToLowerInvariant();
                bool isGroup = agentType == "group";
                bool isOther = agentType == "other";

                bool isDuet;
                if (isGroup)
                {
                    // 合唱不属于对唱，也不参与 person/other 的左右交替。
                    isDuet = false;
                }
                else if (lastAgentId == null)
                {
                    isDuet = isOther;
                    lastAgentId = agentId;
                    lastIsDuet = isDuet;
                }
                else if (string.Equals(lastAgentId, agentId, StringComparison.Ordinal))
                {
                    isDuet = lastIsDuet;
                }
                else
                {
                    isDuet = !lastIsDuet;
                    lastAgentId = agentId;
                    lastIsDuet = isDuet;
                }

                line.IsDuetSecondary = isDuet;
            }
        }

        /// <summary>自动间奏阈值：基础 10s + 本曲间隔的鲁棒异常检测（中位数 + 6×MAD）。
        /// 行数不足 6 时退回固定 20s，避免统计不可靠。</summary>
        private static double ComputeInterludeThreshold(IReadOnlyList<double> gaps)
        {
            const double FloorSeconds = 10.0;
            const double FallbackSeconds = 20.0;
            if (gaps.Count < 6) return FallbackSeconds;

            var sorted = gaps.OrderBy(g => g).ToArray();
            double median = Median(sorted);
            var deviations = sorted.Select(g => Math.Abs(g - median)).OrderBy(v => v).ToArray();
            double mad = Median(deviations);
            return Math.Max(FloorSeconds, median + 6.0 * mad);
        }

        private static double Median(double[] sorted)
        {
            int n = sorted.Length;
            if (n == 0) return 0;
            int mid = n / 2;
            return n % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) * 0.5;
        }

        private void OnIsPlayingChanged(bool isPlaying)
        {
            IsPlaying = isPlaying;
            _shareState.SetPlaying(isPlaying);
        }

        private void OnPositionChanged(TimeSpan pos, TimeSpan dur)
        {
            Position = pos;
            _shareState.SetPosition(pos, dur);
            if (dur > TimeSpan.Zero && dur != Duration) Duration = dur;
        }

        private void OnLyricChanged(int index, string text)
        {
            CurrentLyricIndex = index;
            _shareState.SetLyric(index, text);
            // 标题栏歌词的单行化在 CurrentLyricText 的 setter 里统一处理；
            // 壁纸歌词仍沿用原始文本（双语歌词保留两行排版）。
            CurrentLyricText = text;
        }

        /// <summary>把秒数格式化为 mm:ss（超过 1 小时为 h:mm:ss）。进度条悬浮提示复用同一格式。</summary>
        internal static string FormatTime(TimeSpan t) =>
            t < TimeSpan.Zero ? "00:00" : ((int)t.TotalHours > 0
                ? t.ToString(@"h\:mm\:ss")
                : t.ToString(@"mm\:ss"));

        // ==================== 音源导入 / 网络音乐 API ====================

        /// <summary>导入本地 JS 音源文件</summary>
        public async Task<string> ImportSourceFileAsync(string jsPath)
        {
            ImportingSource = true;
            try
            {
                var info = await _musicSourceService.ImportLocalFileAsync(jsPath);
                return info.IsLoaded
                    ? $"音源「{info.Name}」导入成功"
                    : $"音源导入失败：{info.LoadError}";
            }
            catch (Exception ex)
            {
                return "音源导入异常：" + ex.Message;
            }
            finally { ImportingSource = false; }
        }

        /// <summary>从远程 URL 导入 JS 音源</summary>
        public async Task<string> ImportSourceUrlAsync(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "请输入 URL";
            ImportingSource = true;
            try
            {
                var info = await _musicSourceService.ImportFromUrlAsync(url);
                return info.IsLoaded
                    ? $"远程音源「{info.Name}」导入成功"
                    : $"远程音源导入失败：{info.LoadError}";
            }
            catch (Exception ex)
            {
                return "远程音源导入异常：" + ex.Message;
            }
            finally { ImportingSource = false; }
        }

        /// <summary>移除已导入的音源</summary>
        public void RemoveSource(string sourceId)
        {
            _musicSourceService.RemoveSource(sourceId);
        }

        /// <summary>
        /// 搜索网络音乐：如果 SelectedOnlineSource + SelectedPlatform 都选了则只搜指定平台；
        /// 如果只选了 Source 没选 Platform，则该 Source 全平台搜；否则全量搜索。
        /// </summary>
        public async Task SearchOnlineAsync()
        {
            var kw = (OnlineSearchKeyword ?? "").Trim();
            if (string.IsNullOrEmpty(kw))
            {
                OnlineStatusText = "请输入搜索关键词";
                return;
            }
            int loaded = MusicSources.Count(s => s.IsLoaded);
            if (loaded == 0)
            {
                OnlineStatusText = "还没有可用音源，请先导入自定义 JS 音源";
                return;
            }
            OnlineSearching = true;
            OnlineStatusText = $"正在搜索「{kw}」…";
            OnlineSearchResults.Clear();

            // 收集所有 (sourceId, platformKey) 搜索任务
            var tasks = new List<Task<List<OnlineMusicItem>>>();
            if (SelectedOnlineSource != null && SelectedOnlineSource.IsLoaded)
            {
                if (SelectedPlatform != null && !string.IsNullOrWhiteSpace(SelectedPlatform.SourceKey))
                {
                    tasks.Add(SearchOneSafeAsync(SelectedOnlineSource.Id, SelectedPlatform.SourceKey, kw));
                }
                else
                {
                    foreach (var p in SelectedOnlineSource.Platforms)
                        tasks.Add(SearchOneSafeAsync(SelectedOnlineSource.Id, p.SourceKey, kw));
                }
            }
            else
            {
                foreach (var src in MusicSources.Where(s => s.IsLoaded))
                    foreach (var p in src.Platforms)
                        tasks.Add(SearchOneSafeAsync(src.Id, p.SourceKey, kw));
            }

            try
            {
                // 扩展到多平台兜底时会返回同一批结果（逐项 sourceKey 相同），这里按平台+歌曲 ID 去重
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // 并行执行：每完成一个任务就把结果追加到列表，让用户尽早看到部分结果
                while (tasks.Count > 0)
                {
                    var finished = await Task.WhenAny(tasks).ConfigureAwait(true);
                    tasks.Remove(finished);
                    try
                    {
                        var r = await finished.ConfigureAwait(true);
                        foreach (var item in r)
                        {
                            var key = string.IsNullOrWhiteSpace(item.MusicId)
                                ? $"{item.SourceKey}|{item.Title}|{item.Artist}"
                                : $"{item.SourceKey}|{item.MusicId}";
                            if (!seen.Add(key)) continue;
                            OnlineSearchResults.Add(item);
                        }
                        if (OnlineSearchResults.Count > 0)
                            OnlineStatusText = $"已找到 {OnlineSearchResults.Count} 条结果，仍在搜索…";
                    }
                    catch { /* skip failing platform */ }
                }

                OnlineStatusText = OnlineSearchResults.Count == 0
                    ? (LxExtensionManager.Instance.HasSearchBackend()
                        ? $"没有找到与「{kw}」相关的结果"
                        : "没有找到结果：当前音源未声明搜索，且未安装可用的搜索扩展")
                    : $"找到 {OnlineSearchResults.Count} 条结果";
            }
            catch (Exception ex)
            {
                OnlineStatusText = "搜索失败：" + ex.Message;
            }
            finally { OnlineSearching = false; }
        }

        /// <summary>单个平台搜索的包装方法：内部吞掉异常，确保 Task.WhenAny 不会因单个失败而中断。</summary>
        private async Task<List<OnlineMusicItem>> SearchOneSafeAsync(string sourceId, string sourceKey, string keyword)
        {
            try { return await _musicSourceService.SearchAsync(sourceId, sourceKey, keyword).ConfigureAwait(false); }
            catch { return new List<OnlineMusicItem>(); }
        }

        /// <summary>
        /// 搜索框输入的预搜索：只查当前选中的平台（未选平台时用首个平台），取前几条。
        /// 不动正式搜索结果与状态栏，仅用于搜索框下方的下拉预览。
        /// </summary>
        public async Task<List<OnlineMusicItem>> LoadSuggestionsAsync(string keyword)
        {
            var kw = (keyword ?? "").Trim();
            if (kw.Length == 0) return new List<OnlineMusicItem>();

            var source = SelectedOnlineSource is { IsLoaded: true } sel
                ? sel
                : MusicSources.FirstOrDefault(s => s.IsLoaded);
            if (source == null) return new List<OnlineMusicItem>();

            string? sourceKey = ReferenceEquals(source, SelectedOnlineSource) ? SelectedPlatform?.SourceKey : null;
            sourceKey ??= source.Platforms.FirstOrDefault()?.SourceKey;
            if (string.IsNullOrWhiteSpace(sourceKey)) return new List<OnlineMusicItem>();

            try
            {
                // 候选池目标 100 条（遍历更多结果供同名排除）；
                // tx/kg 等平台接口对单页超过 30 会报错或返回空，
                // 大批量拿不到时退回 30 条安全页大小，保证下拉不空白。
                var list = await _musicSourceService.SearchAsync(source.Id, sourceKey, kw, limit: 100).ConfigureAwait(false);
                if (list.Count == 0)
                    list = await _musicSourceService.SearchAsync(source.Id, sourceKey, kw, limit: 30).ConfigureAwait(false);
                // 去掉与关键词无关的模糊结果；全是模糊结果时保留原列表，避免下拉空白
                var relevant = list
                    .Where(i => (i.Title ?? "").Contains(kw, StringComparison.OrdinalIgnoreCase)
                             || (i.Artist ?? "").Contains(kw, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return RankSuggestions(relevant.Count > 0 ? relevant : list, kw, 10);
            }
            catch { return new List<OnlineMusicItem>(); }
        }

        /// <summary>
        /// 预搜索候选排序：歌名命中关键词的优先（完全命中 &gt; 开头命中 &gt; 包含），
        /// Live 版整体后移，避免占据下拉首行；
        /// 若结果显示更像是在搜歌手（歌手命中多于歌名命中），保持音源原顺序。
        /// 排序后遍历全部候选，歌名相同（不论歌手/版本）的只保留一条，
        /// 再取前 count 条显示。
        /// </summary>
        public static List<OnlineMusicItem> RankSuggestions(IEnumerable<OnlineMusicItem> source, string keyword, int count)
        {
            var kw = (keyword ?? "").Trim();
            var list = source.ToList();
            if (kw.Length == 0 || list.Count == 0) return list.Take(count).ToList();

            // 歌名匹配键做强规范化：NFKC 归一（全角/兼容字符折叠）+ 剔除空白与
            // 格式/控制类不可见字符（零宽空格、Word Joiner、BOM 等 Unicode Cf/Cc 类）
            // + 小写——平台数据里同名条目常带肉眼不可见的字节差异，直接比较会漏网。
            static string NormTitle(string? s)
            {
                if (string.IsNullOrEmpty(s)) return "";
                string normalized;
                try { normalized = s.Normalize(NormalizationForm.FormKC); }
                catch { normalized = s; }
                var sb = new StringBuilder(normalized.Length);
                foreach (var ch in normalized)
                {
                    if (char.IsWhiteSpace(ch)) continue;
                    var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
                    if (cat == UnicodeCategory.Format || cat == UnicodeCategory.Control) continue;
                    sb.Append(char.ToLowerInvariant(ch));
                }
                return sb.ToString();
            }
            // 同名合并：歌名相同（不论歌手/版本）的条目只保留排序最靠前的一条，
            // 其余剔除；短歌名同样合并，不做豁免。
            static List<OnlineMusicItem> DedupByTitle(List<OnlineMusicItem> ordered)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var result = new List<OnlineMusicItem>(ordered.Count);
                foreach (var item in ordered)
                {
                    if (!seen.Add(NormTitle(item.Title))) continue;
                    result.Add(item);
                }
                return result;
            }

            int TitleScore(OnlineMusicItem item)
            {
                var title = item.Title ?? "";
                if (title.Equals(kw, StringComparison.OrdinalIgnoreCase)) return 3;
                if (title.StartsWith(kw, StringComparison.OrdinalIgnoreCase)) return 2;
                if (title.Contains(kw, StringComparison.OrdinalIgnoreCase)) return 1;
                return 0;
            }

            // Live 版本（含现场版/演唱会版）识别，用于降权到列表后面
            bool IsLive(OnlineMusicItem item)
            {
                var text = $"{item.Title} {item.Artist} {item.Album}";
                return text.Contains("live", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("现场")
                    || text.Contains("演唱会");
            }

            int titleHits = list.Count(i => TitleScore(i) > 0);
            int artistHits = list.Count(i => (i.Artist ?? "").Contains(kw, StringComparison.OrdinalIgnoreCase));

            var scored = list
                .Select((item, index) => (item, index, score: TitleScore(item), live: IsLive(item) ? 1 : 0))
                .ToList();

            // 搜的就是歌手：组内保持音源相关度顺序，只把 Live 版挪到后面
            if (artistHits > titleHits)
                return DedupByTitle(scored
                    .OrderBy(x => x.live)
                    .ThenBy(x => x.index)
                    .Select(x => x.item)
                    .ToList())
                    .Take(count)
                    .ToList();

            return DedupByTitle(scored
                .OrderBy(x => x.live)
                .ThenByDescending(x => x.score)
                .ThenBy(x => x.index)
                .Select(x => x.item)
                .ToList())
                .Take(count)
                .ToList();
        }

        /// <summary>正在解析直链的在线曲目（按去重键），用于吞掉同一首的重复双击。</summary>
        private readonly HashSet<string> _onlineResolveInflight = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>双击搜索结果：播放该曲目，并在成功解析出播放链接后才加入在线歌曲分页。
        /// 解析失败（无版权/音源异常，含跨平台换源失败）的条目只提示原因、不入列表——
        /// 否则每双击一次就会往列表里多堆一条放不出来的歌。</summary>
        public async Task PlayOnlineItemAsync(OnlineMusicItem item)
        {
            if (item == null) return;
            var track = TrackFromOnlineItem(item);

            // 已在在线分页列表里：直接播放，不重复添加，也不挪动它的原有位置
            var target = FindExistingOnlineTrack(track);
            bool added = false;

            if (target == null)
            {
                // 同一首正在解析时忽略重复双击，避免并发解析、并发入列表
                if (!_onlineResolveInflight.Add(OnlineTrackKey(track))) return;
                try
                {
                    // 关键：先解析播放链接，解析成功才允许入列表
                    if (!await _playback.TryResolveOnlineUrlAsync(track))
                    {
                        // 解析失败：只提示，不入列表。网络音乐页的状态栏是用户双击后视线所在，
                        // 必须写到这里（底部播放栏只在解析中/当前为网络歌曲时才显示这段文字）
                        string msg = $"「{track.Title}」未解析出可用播放链接（可能无版权或音源异常），未加入在线列表";
                        OnlineStatusText = msg;
                        StatusText = msg;
                        OnlinePlayStatusText = msg;
                        return;
                    }

                    // 解析是异步的：期间可能已有同一首入列表（连点双击），拿到结果后再查一次
                    target = FindExistingOnlineTrack(track);
                    if (target == null)
                    {
                        target = track;
                        Tracks.Add(track);
                        SaveNetworkTracks();
                        added = true;
                    }
                }
                finally
                {
                    _onlineResolveInflight.Remove(OnlineTrackKey(track));
                }
            }

            // 用本次结果覆盖状态栏，避免上一次解析失败的提示残留在页面上
            OnlineStatusText = added
                ? $"已加入在线列表：{target.Title}"
                : $"已在在线列表中：{target.Title}";

            // 预加载远程封面缩略图（异步，不阻塞播放；先查 covers/ 磁盘缓存）
            _ = PreloadOnlineCoverAsync(target);

            // 播放网络歌曲时切换到网络分页
            SongListTab = SongListTab.Network;

            // 列表确实有变化才重建（重复双击同一首时不再做无谓的专辑聚合/过滤刷新）
            if (added)
            {
                RebuildAlbums(Tracks.ToList());
                ApplySearch();
            }

            // 将播放队列重置为所有 Tracks，然后播放这首
            _playback.SetQueue(Tracks);
            await _playback.PlayTrackAsync(target);
        }

        /// <summary>在线曲目的去重键：平台 key + 歌曲 id（id 缺失时退回 online:// Path）。</summary>
        private static string OnlineTrackKey(Track t) =>
            string.IsNullOrEmpty(t.OnlineMusicId)
                ? t.Path
                : $"{t.OnlineSourceKey ?? "wy"}/{t.OnlineMusicId}";

        /// <summary>查找在线分页中与给定曲目相同的条目（找不到返回 null）。
        /// 优先按"平台 key + 歌曲 id"匹配：音源重新导入后 Id 会变，
        /// 只按 online:// Path 比较会把同一首歌当成新歌重复入列表。</summary>
        private Track? FindExistingOnlineTrack(Track track)
        {
            string key = OnlineTrackKey(track);
            foreach (var t in Tracks)
            {
                if (t.SourceKind != TrackSourceKind.OnlineMusic) continue;
                if (string.Equals(OnlineTrackKey(t), key, StringComparison.OrdinalIgnoreCase)) return t;
            }
            return null;
        }

        /// <summary>从歌曲列表中删除一条（网络歌曲右键删除）。若是当前播放曲目则停止播放。</summary>
        public void RemoveTrack(Track track)
        {
            if (track == null) return;
            bool wasCurrent = ReferenceEquals(CurrentTrack, track);
            Tracks.Remove(track);
            SaveNetworkTracks();
            if (wasCurrent)
            {
                _playback.Pause();
                CurrentTrack = null;
            }
            RebuildAlbums(Tracks.ToList());
            ApplySearch();
        }

        /// <summary>后台预加载网络曲目封面。搜索返回的封面链接可能拼错或已失效（实测网易云
        /// 搜索 pic 字段会用歌曲 id 拼出 404 链接），故按三级回退：
        /// 1) covers/ 磁盘缓存 → 2) 已有 PicUrl 下载（带 Referer/UA）→
        /// 3) 公共元数据 API 重新取真实封面 URL 再下载。成功后落盘并修正 PicUrl。</summary>
        private async Task PreloadOnlineCoverAsync(Track track)
        {
            await _coverPreloadGate.WaitAsync().ConfigureAwait(false);
            try
            {
                string srcKey = track.OnlineSourceKey ?? "unknown";
                string trackId = track.OnlineMusicId ?? "unknown";
                byte[]? bytes = null;
                DiagLog.Log("Cover", $"preload start: {srcKey}/{trackId}, picUrl={(string.IsNullOrWhiteSpace(track.OnlinePicUrl) ? "(empty)" : "yes")}, hasMusicInfo={track.OnlineMusicInfo != null}");

                var cached = CoverCache.TryGet(srcKey, trackId);
                if (cached != null)
                {
                    bytes = await File.ReadAllBytesAsync(cached).ConfigureAwait(false);
                    DiagLog.Log("Cover", $"  cache hit: {cached}");
                }

                if (bytes == null && !string.IsNullOrWhiteSpace(track.OnlinePicUrl))
                {
                    bytes = await TryDownloadCoverAsync(track.OnlinePicUrl!);
                    DiagLog.Log("Cover", $"  picUrl download: {(bytes == null ? "FAILED" : bytes.Length + " bytes")}");
                }

                // 链接失效/拼错：按 musicInfo 重新取真实封面地址
                if (bytes == null && track.OnlineMusicInfo is IDictionary<string, object> mi)
                {
                    var (_, cover) = await MusicPlayer.Services.Lx.LxExtensionManager.Instance.GetMetadataAsync(srcKey, mi, default).ConfigureAwait(false);
                    DiagLog.Log("Cover", $"  metadata api cover: {(string.IsNullOrWhiteSpace(cover) ? "(none)" : cover)}");
                    if (!string.IsNullOrWhiteSpace(cover))
                    {
                        bytes = await TryDownloadCoverAsync(cover!);
                        if (bytes != null)
                        {
                            track.OnlinePicUrl = UpgradeCoverUrl(cover);
                            var d0 = App.Current?.Dispatcher;
                            if (d0 != null && !d0.CheckAccess()) d0.BeginInvoke(new Action(SaveNetworkTracks));
                        }
                    }
                }

                if (bytes == null || bytes.Length == 0)
                {
                    DiagLog.Log("Cover", $"  preload FAILED for {trackId}");
                    return;
                }
                CoverCache.Save(srcKey, trackId, bytes);
                // 列表缩略图 256px；大图只在播放服务没给出全屏封面时兜底解码（见 ApplyOnlineCoverToCurrent）
                var bmpSmall = BytesToBitmapImage(bytes, 256);
                bool isCurrent = ReferenceEquals(track, CurrentTrack);
                bool needLarge = isCurrent && (AlbumArtLarge == null || AlbumArtLarge.PixelWidth < 512);
                var bmpLarge = needLarge ? BytesToBitmapImage(bytes, 1024) : null;
                if (bmpSmall != null)
                {
                    _ = App.Current?.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        track.Thumbnail = bmpSmall;
                        track.ThumbnailLarge = bmpSmall;
                        ApplyOnlineCoverToCurrent(track, bmpSmall, bmpLarge);
                    }));
                }
            }
            catch { /* 封面加载失败不影响主流程 */ }
            finally { _coverPreloadGate.Release(); }
        }

        /// <summary>下载封面字节，失败（含 404/403）返回 null。
        /// 封面高清化与 Referer 规则由用户安装的 cover 扩展提供；未安装时按原 URL 下载。</summary>
        private static async Task<byte[]?> TryDownloadCoverAsync(string url)
        {
            try
            {
                url = UpgradeCoverUrl(url);
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                var referer = MusicPlayer.Services.Lx.LxExtensionManager.Instance.GetCoverReferer(url);
                if (referer != null) req.Headers.Referrer = new Uri(referer);
                using var resp = await _sharedHttp.SendAsync(req).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;
                var bytes = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                return bytes.Length > 0 ? bytes : null;
            }
            catch { return null; }
        }

        /// <summary>封面高清化：规则来自用户安装的扩展模块（coverRules），无扩展时原样返回。</summary>
        public static string UpgradeCoverUrl(string? url)
            => MusicPlayer.Services.Lx.LxExtensionManager.Instance.UpgradeCover(url);

        /// <summary>把当前网络歌曲分页的曲目持久化到磁盘（下次启动恢复）。</summary>
        private void SaveNetworkTracks()
        {
            try
            {
                var items = new List<NetworkTracksStore.Item>();
                foreach (var t in Tracks)
                {
                    if (t.SourceKind != TrackSourceKind.OnlineMusic) continue;
                    string? musicInfoJson = null;
                    if (t.OnlineMusicInfo != null)
                    {
                        try { musicInfoJson = JsonSerializer.Serialize(t.OnlineMusicInfo); }
                        catch { /* 序列化失败则放弃该字段 */ }
                    }
                    items.Add(new NetworkTracksStore.Item
                    {
                        SourceId = t.OnlineSourceId ?? "",
                        SourceKey = t.OnlineSourceKey ?? "",
                        MusicId = t.OnlineMusicId ?? "",
                        Title = t.Title ?? "",
                        Artist = t.Artist ?? "",
                        Album = t.Album ?? "",
                        DurationSeconds = (int)Math.Max(0, t.Duration.TotalSeconds),
                        Quality = t.OnlineQuality ?? "128k",
                        PicUrl = UpgradeCoverUrl(t.OnlinePicUrl ?? ""),
                        LyricUrl = t.OnlineLyricUrl ?? "",
                        MusicInfoJson = musicInfoJson,
                    });
                }
                NetworkTracksStore.Save(items);
            }
            catch { /* 持久化失败不影响主流程 */ }
        }

        /// <summary>启动时恢复上次播放过的网络歌曲列表（封面后台重载，优先磁盘缓存）。</summary>
        private void RestoreNetworkTracks()
        {
            try
            {
                var items = NetworkTracksStore.Load();
                if (items == null || items.Count == 0) return;

                _ = App.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    var existing = new HashSet<string>(Tracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
                    foreach (var it in items)
                    {
                        object? musicInfo = null;
                        if (!string.IsNullOrWhiteSpace(it.MusicInfoJson))
                        {
                            try { musicInfo = JsonSerializer.Deserialize<Dictionary<string, object?>>(it.MusicInfoJson, _musicInfoJsonOpts); }
                            catch { /* 单条 musicInfo 损坏不影响其他条目 */ }
                        }
                        var track = new Track(
                            it.SourceId, it.SourceKey, it.MusicId,
                            it.Title, it.Artist, it.Album,
                            TimeSpan.FromSeconds(Math.Max(0, it.DurationSeconds)),
                            quality: it.Quality,
                            picUrl: it.PicUrl,
                            lyricUrl: it.LyricUrl,
                            musicInfo: musicInfo);
                        if (existing.Add(track.Path))
                        {
                            Tracks.Add(track);
                            _ = PreloadOnlineCoverAsync(track);
                        }
                    }
                    RebuildAlbums(Tracks.ToList());
                    ApplySearch();
                }));
            }
            catch { /* 持久化数据损坏时静默忽略 */ }
        }

        /// <summary>把当前播放队列与当前曲目写入会话文件（关闭窗口时调用）。</summary>
        public void SaveSession()
        {
            // 关窗时立即把挂起的 UI 状态写盘，避免防抖计时器来不及触发。
            FlushUiState();
            try
            {
                var items = new List<SessionStore.TrackItem>();
                foreach (var t in _playback.Queue)
                {
                    var item = ToSessionItem(t);
                    if (item != null) items.Add(item);
                }
                if (items.Count == 0) return;

                SessionStore.Save(new SessionStore.State
                {
                    Queue = items,
                    CurrentPath = _playback.CurrentTrack?.Path,
                    QueueSourceKey = QueueSourceKey,
                });
            }
            catch { /* 持久化失败不影响退出 */ }
        }

        /// <summary>曲目 → 会话存储项；直链流会过期，不保存。</summary>
        private SessionStore.TrackItem? ToSessionItem(Track t)
        {
            if (t.SourceKind == TrackSourceKind.ResolvedStream) return null;

            var item = new SessionStore.TrackItem
            {
                Kind = t.SourceKind == TrackSourceKind.LocalFile ? "local" : "online",
                Path = t.Path,
                Title = t.Title ?? "",
                Artist = t.Artist ?? "",
                Album = t.Album ?? "",
                DurationSeconds = (int)Math.Max(0, t.Duration.TotalSeconds),
                LyricPath = t.LyricPath,
            };
            if (t.SourceKind != TrackSourceKind.LocalFile)
            {
                item.SourceId = t.OnlineSourceId ?? "";
                item.SourceKey = t.OnlineSourceKey ?? "";
                item.MusicId = t.OnlineMusicId ?? "";
                item.Quality = t.OnlineQuality ?? "128k";
                item.PicUrl = t.OnlinePicUrl ?? "";
                item.LyricUrl = t.OnlineLyricUrl ?? "";
                if (t.OnlineMusicInfo != null)
                {
                    try { item.MusicInfoJson = JsonSerializer.Serialize(t.OnlineMusicInfo); }
                    catch { /* 序列化失败则放弃该字段 */ }
                }
            }
            return item;
        }

        /// <summary>会话存储项 → 曲目；本地文件已不存在时返回 null。</summary>
        private Track? FromSessionItem(SessionStore.TrackItem it)
        {
            var duration = TimeSpan.FromSeconds(Math.Max(0, it.DurationSeconds));
            if (it.Kind == "online")
            {
                object? musicInfo = null;
                if (!string.IsNullOrWhiteSpace(it.MusicInfoJson))
                {
                    try { musicInfo = JsonSerializer.Deserialize<Dictionary<string, object?>>(it.MusicInfoJson, _musicInfoJsonOpts); }
                    catch { /* 该条 musicInfo 损坏则退化为按 id 解析 */ }
                }
                return new Track(it.SourceId, it.SourceKey, it.MusicId, it.Title, it.Artist, it.Album,
                    duration, quality: it.Quality, picUrl: it.PicUrl, lyricUrl: it.LyricUrl, musicInfo: musicInfo);
            }
            if (string.IsNullOrWhiteSpace(it.Path) || !File.Exists(it.Path)) return null;
            return new Track(it.Path, null, it.Title, it.Artist, it.Album, duration) { LyricPath = it.LyricPath };
        }

        /// <summary>启动时恢复上次关闭前的播放列表与当前曲目（只恢复显示，不自动播放）。</summary>
        public async Task RestoreSessionAsync()
        {
            try
            {
                var state = SessionStore.Load();
                if (state == null) return;
                // 用户已经开始播放（启动扫描期间点了歌）：不覆盖现有播放状态
                if (_playback.CurrentTrack != null) return;

                var queue = new List<Track>();
                int currentIndex = 0;
                foreach (var it in state.Queue)
                {
                    var t = FromSessionItem(it);
                    if (t == null) continue;
                    if (state.CurrentPath != null &&
                        string.Equals(t.Path, state.CurrentPath, StringComparison.OrdinalIgnoreCase))
                        currentIndex = queue.Count;
                    queue.Add(t);
                }
                if (queue.Count == 0) return;

                QueueSourceKey = state.QueueSourceKey;
                _playback.SetQueue(queue, currentIndex);
                await _playback.RestoreCurrentAsync(queue[currentIndex]).ConfigureAwait(true);
                // 队列封面由播放列表弹窗中的行在 Loaded 时按需加载。
            }
            catch { /* 会话数据损坏时静默忽略 */ }
        }

        /// <summary>持久化当前选中的音源与平台。</summary>
        private void SaveUiState()
        {
            _uiStateDirty = true;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
            {
                WriteUiState();
                return;
            }
            if (!dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(SaveUiState));
                return;
            }

            if (_uiSaveTimer == null)
            {
                _uiSaveTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
                {
                    Interval = TimeSpan.FromMilliseconds(400)
                };
                _uiSaveTimer.Tick += (_, _) =>
                {
                    _uiSaveTimer!.Stop();
                    WriteUiState();
                };
            }
            _uiSaveTimer.Stop();
            _uiSaveTimer.Start();
        }

        /// <summary>立即写出挂起的 UI 状态（关窗、切歌等需要确保落盘的时机）。</summary>
        public void FlushUiState()
        {
            _uiSaveTimer?.Stop();
            if (_uiStateDirty)
                WriteUiState();
        }

        private void WriteUiState()
        {
            _uiStateDirty = false;
            try
            {
                var state = new Dictionary<string, string?>
                {
                    ["sourceId"] = _selectedSource?.Id,
                    ["platformKey"] = _selectedPlatform?.SourceKey,
                    ["themeMode"] = _themeMode.ToString(),
                    ["themeDark"] = _themeDark ? "1" : "0",
                    ["accentHex"] = _accentHex,
                    ["bgStyle"] = _backgroundStyle,
                    // 上次生效的封面色与封面强调色：下次启动先套用，避免配色突然跳变
                    ["coverTint"] = _coverTintHex,
                    ["coverAccent"] = _coverAccentHex,
                    ["coverAccentNeutral"] = _coverAccentNeutral ? "1" : "0",
                    ["bgImagePath"] = _backgroundImagePath,
                    ["bgImageOpacity"] = _backgroundOpacity.ToString("0.###", CultureInfo.InvariantCulture),
                    ["coverComponentOpacity"] = _coverComponentOpacity.ToString("0.###", CultureInfo.InvariantCulture),
                    ["imageComponentOpacity"] = _imageComponentOpacity.ToString("0.###", CultureInfo.InvariantCulture),
                    ["componentOpacity"] = _coverComponentOpacity.ToString("0.###", CultureInfo.InvariantCulture),
                    ["lyricFontWeight"] = _lyricFontWeight.ToString(),
                    ["playNotification"] = _playNotificationEnabled ? "1" : "0",
                    ["smtcLyrics"] = _smtcLyricsEnabled ? "1" : "0",
                    ["titleLyric"] = _titleLyricEnabled ? "1" : "0",
                    ["nowPlayingServer"] = _nowPlayingServerEnabled ? "1" : "0",
                    ["preferTtmlLyrics"] = _lyricsSourceMode == LyricsMode.OnlineFirst ? "1" : "0",
                    ["lyricsSourceMode"] = _lyricsSourceMode.ToString(),
                    ["shuffle"] = _playback.IsShuffle ? "1" : "0",
                    ["repeat"] = _playback.Repeat.ToString(),
                    // 音量：下次启动恢复到关闭前的大小
                    ["volume"] = _playback.Volume.ToString("0.###", CultureInfo.InvariantCulture),
                };
                AtomicFile.WriteAllText(UiStatePath, JsonSerializer.Serialize(state));
            }
            catch { /* 持久化失败不影响主流程 */ }
        }

        /// <summary>启动时立即读取外观设置（主题/强调色/封面染色），使配色在窗口显示前就位。</summary>
        private void LoadAppearanceState()
        {
            try
            {
                if (!File.Exists(UiStatePath)) return;
                var json = File.ReadAllText(UiStatePath);
                var state = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
                if (state == null) return;
                if (state.TryGetValue("themeMode", out var tm) &&
                    Enum.TryParse<AppThemeMode>(tm, out var savedMode))
                    _themeMode = savedMode;
                else if (state.TryGetValue("themeDark", out var d) && d == "1")
                    _themeMode = AppThemeMode.Dark;
                _themeDark = _themeMode switch
                {
                    AppThemeMode.Dark => true,
                    AppThemeMode.System => IsSystemDark(),
                    _ => false
                };
                if (state.TryGetValue("accentHex", out var a) && !string.IsNullOrWhiteSpace(a)) _accentHex = a!;
                if (state.TryGetValue("bgImagePath", out var bgp) && !string.IsNullOrWhiteSpace(bgp))
                    _backgroundImagePath = bgp;
                // 背景样式：新键优先；旧版（useCoverColor + bgImagePath）迁移
                if (state.TryGetValue("bgStyle", out var bs) &&
                    (bs == "none" || bs == "cover" || bs == "image"))
                    _backgroundStyle = bs!;
                else if (!string.IsNullOrWhiteSpace(_backgroundImagePath))
                    _backgroundStyle = "image";
                else if (state.TryGetValue("useCoverColor", out var u) && u == "1")
                    _backgroundStyle = "cover";
                // 上次关闭前生效的封面色与强调色：启动即套用
                //（真正封面加载后算出的还是同一颜色，配色不再跳变）
                if (state.TryGetValue("coverTint", out var ct) && TryParseColor(ct, out var tint))
                {
                    _coverTintHex = ct;
                    SavedCoverTint = tint;
                }
                if (state.TryGetValue("coverAccent", out var ca) && !string.IsNullOrWhiteSpace(ca))
                {
                    _coverAccentHex = ca;
                    // 兼容旧版本保存的过亮强调色：启动恢复时同样压暗一次
                    if (TryParseColor(ca, out var savedAccent))
                    {
                        var tuned = ColorSampler.ToneAccentForReadability(savedAccent);
                        _coverAccentHex = $"#{tuned.R:X2}{tuned.G:X2}{tuned.B:X2}";
                    }
                }
                if (state.TryGetValue("coverAccentNeutral", out var cn))
                    _coverAccentNeutral = cn == "1";
                if (state.TryGetValue("bgImagePath", out var bgi) && !string.IsNullOrWhiteSpace(bgi))
                    _backgroundImagePath = bgi;
                if (state.TryGetValue("bgImageOpacity", out var bgo) &&
                    double.TryParse(bgo, NumberStyles.Float, CultureInfo.InvariantCulture, out var bgoValue))
                    _backgroundOpacity = Math.Clamp(bgoValue, MinBackgroundOpacity, MaxBackgroundOpacity);
                string? coverOpacityText = null;
                if (!state.TryGetValue("coverComponentOpacity", out coverOpacityText))
                    state.TryGetValue("componentOpacity", out coverOpacityText);
                if (!string.IsNullOrWhiteSpace(coverOpacityText) &&
                    double.TryParse(coverOpacityText, NumberStyles.Float, CultureInfo.InvariantCulture, out var coverOpacityValue))
                    _coverComponentOpacity = Math.Clamp(coverOpacityValue, MinCoverComponentOpacity, MaxCoverComponentOpacity);
                if (state.TryGetValue("imageComponentOpacity", out var imageOpacityText) &&
                    double.TryParse(imageOpacityText, NumberStyles.Float, CultureInfo.InvariantCulture, out var imageOpacityValue))
                    _imageComponentOpacity = Math.Clamp(imageOpacityValue, MinImageComponentOpacity, MaxImageComponentOpacity);
                if (state.TryGetValue("lyricFontWeight", out var lw) &&
                    int.TryParse(lw, out var lwValue))
                    _lyricFontWeight = Math.Clamp(lwValue, 0, 2);
                // 缺省（无该键）时保持默认开启
                if (state.TryGetValue("playNotification", out var pn)) _playNotificationEnabled = pn != "0";
                if (state.TryGetValue("smtcLyrics", out var sl))
                {
                    _smtcLyricsEnabled = sl != "0";
                    _playback.SmtcLyricsEnabled = _smtcLyricsEnabled;
                }
                if (state.TryGetValue("titleLyric", out var tl)) _titleLyricEnabled = tl != "0";
                if (state.TryGetValue("nowPlayingServer", out var nps)) _nowPlayingServerEnabled = nps != "0";
                if (state.TryGetValue("lyricsSourceMode", out var lsm) &&
                    Enum.TryParse<LyricsMode>(lsm, out var sourceMode))
                {
                    _lyricsSourceMode = sourceMode;
                }
                else if (state.TryGetValue("preferTtmlLyrics", out var pt))
                {
                    // 兼容旧版本：开 = 在线优先，关 = 仅本地。
                    _lyricsSourceMode = pt != "0" ? LyricsMode.OnlineFirst : LyricsMode.LocalOnly;
                }
                // 随机播放/循环播放状态：还原到播放服务（缺省为不随机 + 不循环）
                if (state.TryGetValue("shuffle", out var sh))
                    _playback.IsShuffle = sh == "1";
                if (state.TryGetValue("repeat", out var rp) &&
                    Enum.TryParse<RepeatMode>(rp, out var rm))
                    _playback.Repeat = rm;
                // 音量：窗口显示前就恢复到上次关闭前的大小
                if (state.TryGetValue("volume", out var vol) &&
                    double.TryParse(vol, NumberStyles.Float, CultureInfo.InvariantCulture, out var volume))
                    _playback.Volume = Math.Clamp(volume, 0, 1);

            }
            catch { /* 损坏则忽略，使用默认外观 */ }
        }

        private static bool TryParseColor(string? hex, out Color color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(hex)) return false;
            try
            {
                var s = hex.Trim();
                if (!s.StartsWith("#")) s = "#" + s;
                color = (Color)ColorConverter.ConvertFromString(s)!;
                return true;
            }
            catch { return false; }
        }

        /// <summary>启动时还原上次选中的音源与平台（需在音源列表填充后调用）。</summary>
        private void RestoreUiState()
        {
            try
            {
                if (!File.Exists(UiStatePath)) return;
                var json = File.ReadAllText(UiStatePath);
                var state = JsonSerializer.Deserialize<Dictionary<string, string?>>(json);
                if (state == null) return;

                string? srcId = state.TryGetValue("sourceId", out var s) ? s : null;
                string? platKey = state.TryGetValue("platformKey", out var p) ? p : null;

                if (!string.IsNullOrEmpty(srcId))
                {
                    var src = MusicSources.FirstOrDefault(s => s.Id == srcId);
                    if (src != null)
                    {
                        _selectedSource = src; // 直接赋字段避免触发 SaveUiState 回写
                        Raise(nameof(SelectedOnlineSource));
                        RefreshAvailablePlatforms();
                    }
                }
                if (!string.IsNullOrEmpty(platKey) && _selectedSource != null)
                {
                    var plat = _selectedSource.Platforms?.FirstOrDefault(p => p.SourceKey == platKey);
                    if (plat != null)
                    {
                        _selectedPlatform = plat;
                        Raise(nameof(SelectedPlatform));
                    }
                }
            }
            catch { /* 损坏则忽略 */ }
        }

        /// <summary>
        /// 在线封面补全后的落地：只填空缺，不覆盖播放服务已经解码好的封面。
        /// 之前这里把 1024px 大图同时塞进 <see cref="AlbumArt"/> 与 <see cref="AlbumArtLarge"/>，
        /// 于是同一首歌同时驻留 1024 与 773 两张（MemDiag 的 tick 行长期是
        /// `art 1024x1024 large 1024x1024`）。播放栏/歌词页只需 ≤320px，
        /// 全屏封面由 PlaybackService 按全屏尺寸（约 773px）解码。
        /// </summary>
        private void ApplyOnlineCoverToCurrent(Track target, BitmapImage? small, BitmapImage? large)
        {
            if (target == null || !ReferenceEquals(target, CurrentTrack)) return;

            // 全屏大图：已经有一张 ≥512px 的就不动（那是播放服务按全屏尺寸解码的）
            if (large != null && (AlbumArtLarge == null || AlbumArtLarge.PixelWidth < 512))
                AlbumArtLarge = large;

            // 播放栏/歌词页小图：已有 ≥256px 的就不降级
            if (small != null && (AlbumArt == null || AlbumArt.PixelWidth < 256))
                AlbumArt = small;
        }

        private static BitmapImage? BytesToBitmapImage(byte[]? bytes, int decodeWidth = 256)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                // 在线封面原图常达 500~1500px（单张解码后 1~9MB 非托管内存），
                // 界面最大仅显示 84~144px，封顶 256px 解码即可，杜绝大图常驻。
                bmp.DecodePixelWidth = decodeWidth;
                bmp.StreamSource = new System.IO.MemoryStream(bytes);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        // ---- INotifyPropertyChanged ----

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Raise([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? p = null)
        {
            if (Equals(field, value)) return false;
            field = value;
            Raise(p);
            return true;
        }
    }
}
