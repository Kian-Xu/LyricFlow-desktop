using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using Windows.Storage;

namespace MusicPlayer.Models
{
    /// <summary>Playback repeat behaviour.</summary>
    public enum RepeatMode { None, All, One }

    /// <summary>Top-level pages shown in the navigation sidebar.</summary>
    public enum AppPage { Songs, Playlists, Albums, Online, Wallpaper, Settings }

    /// <summary>指示 Track 的来源：本地文件 / 网络音乐（需要通过音源解析 URL）/ 已解析的直接网络流</summary>
    public enum TrackSourceKind { LocalFile, OnlineMusic, ResolvedStream }

    /// <summary>
    /// 可播放的音乐项：
    /// - 本地文件：Path 指向磁盘，File 是 StorageFile
    /// - 网络音乐（未解析）：SourceId + MusicId + Quality，播放时调用 LxMusicSourceService.GetMusicUrlAsync 解析
    /// - 已解析的直接 URL：ResolvedUrl 直接播放，可选 Headers 用于鉴权
    /// </summary>
    public sealed class Track : INotifyPropertyChanged
    {
        /// <summary>来源类型（决定播放逻辑分支）</summary>
        public TrackSourceKind SourceKind { get; }

        // --- 本地文件字段 ---
        public string Path { get; }
        /// <summary>缓存命中的曲目启动时为 null，首次使用时按路径重建并回填，避免重复 WinRT 调用。</summary>
        public StorageFile? File { get; internal set; }

        // --- 网络音乐字段（SourceKind == OnlineMusic 时使用）---
        public string? OnlineSourceId { get; }
        public string? OnlineSourceKey { get; }
        public string? OnlineMusicId { get; }
        public string? OnlineQuality { get; }
        public string? OnlinePicUrl { get; set; }
        public string? OnlineLyricUrl { get; }
        /// <summary>
        /// 保留搜索接口返回的原始 musicInfo（hash/songmid/_types 等）。
        /// 需要通过 LxMusicSourceService 正确还原给 JS 音源以获取真实直链。
        /// </summary>
        public object? OnlineMusicInfo { get; }

        // --- 已解析的直接 URL（SourceKind == ResolvedStream 时使用）---
        public string? ResolvedUrl { get; set; }
        public Dictionary<string, string>? RequestHeaders { get; set; }

        // --- 公共元数据 ---
        public string Title { get; set; }
        public string Artist { get; set; }
        public string Album { get; set; }
        public TimeSpan Duration { get; set; }

        /// <summary>本地 .lrc 歌词文件路径（本地曲目）。歌词改为懒加载：扫描时只存路径，
        /// 播放该曲目时才解析，避免几千首歌的歌词行对象全部驻留内存。</summary>
        public string? LyricPath { get; internal set; }

        private IReadOnlyList<LyricLine> _lyrics = Array.Empty<LyricLine>();
        /// <summary>Parsed lyrics for this track, sorted by time. 懒加载：播放时按 <see cref="LyricPath"/> 解析。</summary>
        public IReadOnlyList<LyricLine> Lyrics
        {
            get => _lyrics;
            set => _lyrics = value ?? Array.Empty<LyricLine>();
        }

        public bool HasLyrics => _lyrics.Count > 0 || !string.IsNullOrEmpty(LyricPath)
            || !string.IsNullOrEmpty(OnlineLyricUrl);

        public string LyricMark => HasLyrics ? "♪" : (SourceKind == TrackSourceKind.LocalFile ? "" : "∞");
        public string DurationText => Duration < TimeSpan.Zero ? "" : Format(Duration);
        private static string Format(TimeSpan t) => (int)t.TotalHours > 0 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");

        private BitmapImage? _thumbnail;
        /// <summary>Small cover-art thumbnail shown in the playlist grid. Loaded in the
        /// background after scanning; raises <see cref="PropertyChanged"/> when ready.</summary>
        public BitmapImage? Thumbnail
        {
            get => _thumbnail;
            set
            {
                if (!ReferenceEquals(_thumbnail, value))
                {
                    _thumbnail = value;
                    OnPropertyChanged();
                }
            }
        }

        private BitmapImage? _thumbnailLarge;
        /// <summary>Higher-resolution cover (loaded on demand) for the album grid where
        /// images are displayed much larger than in the playlist.</summary>
        public BitmapImage? ThumbnailLarge
        {
            get => _thumbnailLarge;
            set
            {
                if (!ReferenceEquals(_thumbnailLarge, value))
                {
                    _thumbnailLarge = value;
                    OnPropertyChanged();
                }
            }
        }

        // ---- Constructors ----

        /// <summary>本地文件构造（与旧代码兼容）</summary>
        public Track(string path, StorageFile? file, string title, string artist, string album, TimeSpan duration)
        {
            SourceKind = TrackSourceKind.LocalFile;
            Path = path;
            File = file;
            Title = string.IsNullOrWhiteSpace(title) ? System.IO.Path.GetFileNameWithoutExtension(path) : title;
            Artist = artist ?? string.Empty;
            Album = album ?? string.Empty;
            Duration = duration;
        }

        /// <summary>网络音乐构造（需通过音源服务解析 URL）</summary>
        public Track(string onlineSourceId, string sourceKey, string musicId, string title, string artist, string album,
            TimeSpan duration, string quality = "standard", string? picUrl = null, string? lyricUrl = null, object? musicInfo = null)
        {
            SourceKind = TrackSourceKind.OnlineMusic;
            Path = $"online://{onlineSourceId}/{sourceKey}/{musicId}"; // 用作去重键
            File = null;
            OnlineSourceId = onlineSourceId;
            OnlineSourceKey = sourceKey;
            OnlineMusicId = musicId;
            OnlineQuality = quality;
            OnlinePicUrl = picUrl;
            OnlineLyricUrl = lyricUrl;
            OnlineMusicInfo = musicInfo;
            Title = string.IsNullOrWhiteSpace(title) ? "(未知歌曲)" : title;
            Artist = artist ?? string.Empty;
            Album = album ?? string.Empty;
            Duration = duration;
        }

        /// <summary>旧签名兼容：省略 sourceKey/musicInfo 时默认填 "wy"。</summary>
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        public Track(string onlineSourceId, string musicId, string title, string artist, string album,
            TimeSpan duration, string quality = "standard", string? picUrl = null, string? lyricUrl = null)
            : this(onlineSourceId, "wy", musicId, title, artist, album, duration, quality, picUrl, lyricUrl, null) { }

        /// <summary>已解析 URL 的直接流构造</summary>
        public Track(string resolvedUrl, string title, string artist, string album, TimeSpan duration,
            Dictionary<string, string>? headers = null)
        {
            SourceKind = TrackSourceKind.ResolvedStream;
            Path = "stream://" + Guid.NewGuid().ToString("N");
            File = null;
            ResolvedUrl = resolvedUrl;
            RequestHeaders = headers;
            Title = string.IsNullOrWhiteSpace(title) ? "(网络歌曲)" : title;
            Artist = artist ?? string.Empty;
            Album = album ?? string.Empty;
            Duration = duration;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? p = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }
}
