using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using MusicPlayer.Models;

namespace MusicPlayer.Services
{
    /// <summary>
    /// Scans a local folder for supported audio files, reads their music tags,
    /// and pairs each track with a sibling .lrc lyrics file (same base name).
    /// 启动加速策略：
    /// 1. 元数据缓存（%LOCALAPPDATA%\LyricFlow\track_cache.json）：文件未变化时直接用缓存，
    ///    不再调用 WinRT 读取标签（这是启动慢的主因）。
    /// 2. 歌词查找改用 System.IO.File.Exists（同步、无 WinRT 开销）。
    /// 3. 新文件/变更文件并行读取标签（有界并发）。
    /// </summary>
    public static class MediaLibraryService
    {
        // Formats Windows.Media.Playback.MediaPlayer decodes natively (no extra codecs).
        private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".m4a", ".aac", ".flac", ".wav", ".wma", ".3gp", ".3g2", ".adt", ".asf"
        };

        public static bool IsSupportedAudio(string path) =>
            AudioExtensions.Contains(Path.GetExtension(path));

        // ---- 元数据持久化缓存 ----

        private static readonly string CacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricFlow");
        private static readonly string CacheFile = Path.Combine(CacheDir, "track_cache.json");

        private sealed class CachedMeta
        {
            public long MTimeUtcTicks { get; set; }
            public string Title { get; set; } = "";
            public string Artist { get; set; } = "";
            public string Album { get; set; } = "";
            public double DurationMs { get; set; }
            public string? LyricPath { get; set; }
        }

        private static readonly JsonSerializerOptions CacheJsonOpts = new() { WriteIndented = false };

        private static Dictionary<string, CachedMeta> LoadCache()
        {
            try
            {
                if (!File.Exists(CacheFile)) return new Dictionary<string, CachedMeta>(StringComparer.OrdinalIgnoreCase);
                var json = File.ReadAllText(CacheFile);
                return JsonSerializer.Deserialize<Dictionary<string, CachedMeta>>(json, CacheJsonOpts)
                       ?? new Dictionary<string, CachedMeta>(StringComparer.OrdinalIgnoreCase);
            }
            catch { return new Dictionary<string, CachedMeta>(StringComparer.OrdinalIgnoreCase); }
        }

        private static void SaveCache(Dictionary<string, CachedMeta> cache)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                var json = JsonSerializer.Serialize(cache, CacheJsonOpts);
                File.WriteAllText(CacheFile, json);
            }
            catch { /* 缓存写入失败不影响功能 */ }
        }

        /// <summary>Enumerates audio files under <paramref name="folderPath"/> (recursive) and builds tracks.</summary>
        public static Task<List<Track>> ScanAsync(string folderPath) =>
            Task.Run(() => ScanFolderCoreAsync(folderPath));

        private static async Task<List<Track>> ScanFolderCoreAsync(string folderPath)
        {
            var tracks = new List<Track>();
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return tracks;

            // 1. 纯 .NET 递归枚举（比 WinRT 查询快且容错）
            var files = new List<string>();
            var dirStack = new Stack<string>();
            dirStack.Push(folderPath);
            while (dirStack.Count > 0)
            {
                var dir = dirStack.Pop();
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir))
                        if (IsSupportedAudio(f)) files.Add(f);
                    foreach (var d in Directory.EnumerateDirectories(dir))
                        dirStack.Push(d);
                }
                catch { /* 无权限的目录直接跳过 */ }
            }
            if (files.Count == 0) return tracks;

            // 2. 加载缓存，按"路径 + 修改时间"判断是否可复用
            var cache = LoadCache();
            var fresh = new List<string>(); // 缓存未命中的文件（新增或已修改）
            foreach (var path in files)
            {
                long mtime = GetMTimeUtcTicks(path);
                if (mtime == 0) continue; // 文件可能刚被删除

                if (cache.TryGetValue(path, out var m) && m.MTimeUtcTicks == mtime)
                    tracks.Add(TrackFromCache(path, m, folderPath));
                else
                    fresh.Add(path);
            }

            // 3. 缓存未命中的文件并行读取标签（有界并发，标签读取是 I/O 密集型）
            if (fresh.Count > 0)
            {
                using var gate = new SemaphoreSlim(6);
                var tasks = fresh.Select(path => Task.Run(async () =>
                {
                    try
                    {
                        await gate.WaitAsync().ConfigureAwait(false);
                        var item = await BuildTrackFromPathAsync(path, folderPath).ConfigureAwait(false);
                        if (item != null)
                        {
                            lock (tracks) tracks.Add(item.Track);
                            // 标签读取失败时不写缓存，下次启动重试
                            if (item.TagReadSucceeded)
                            {
                                // cache 是普通 Dictionary，多个文件任务并行写入必须串行化。
                                lock (cache)
                                {
                                    cache[path] = new CachedMeta
                                    {
                                        MTimeUtcTicks = GetMTimeUtcTicks(path),
                                        Title = item.Track.Title,
                                        Artist = item.Track.Artist,
                                        Album = item.Track.Album,
                                        DurationMs = item.Track.Duration.TotalMilliseconds,
                                        LyricPath = item.LyricPath
                                    };
                                }
                            }
                        }
                    }
                    catch { /* 单个文件失败不影响整体 */ }
                    finally { gate.Release(); }
                })).ToList();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            // 4. 有新增/变更时持久化缓存
            if (fresh.Count > 0) SaveCache(cache);

            return tracks
                .OrderBy(t => t.Album, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static long GetMTimeUtcTicks(string path)
        {
            try { return File.GetLastWriteTimeUtc(path).Ticks; }
            catch { return 0; }
        }

        private sealed record ScanItem(Track Track, bool TagReadSucceeded, string? LyricPath);

        /// <summary>用缓存的元数据直接构建 Track（零 WinRT 调用）。歌词只记录路径，播放时才懒解析。
        /// 每次都重新按优先级查找：用户可能在音频之后才补上/新增 .ttml 或 .lrcx，
        /// 而这类文件的新增不会改变音频 mtime，旧缓存会一直指向低优先级的 .lrc 或空路径。</summary>
        private static Track TrackFromCache(string path, CachedMeta m, string rootFolder)
        {
            var lyricPath = FindLyricsFast(path, rootFolder)
                ?? (!string.IsNullOrEmpty(m.LyricPath) && File.Exists(m.LyricPath) ? m.LyricPath : null);
            return new Track(path, null, m.Title, m.Artist, m.Album, TimeSpan.FromMilliseconds(m.DurationMs))
            {
                LyricPath = lyricPath
            };
        }

        /// <summary>
        /// 构建单个 Track：读取音乐标签 + 查找歌词。
        /// 标签读取失败时 TagReadSucceeded = false（不写缓存，下次重试）。
        /// </summary>
        private static async Task<ScanItem?> BuildTrackFromPathAsync(string path, string rootFolder)
        {
            string title = Path.GetFileNameWithoutExtension(path);
            string artist = string.Empty;
            string album = string.Empty;
            var duration = TimeSpan.Zero;
            bool tagOk = false;

            try
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                var props = await file.Properties.GetMusicPropertiesAsync();
                if (!string.IsNullOrWhiteSpace(props.Title)) title = props.Title;
                artist = props.Artist;
                album = props.Album;
                duration = props.Duration;
                tagOk = true;
            }
            catch
            {
                // Tag read failed; keep filename-derived defaults.
            }

            var lyricPath = FindLyricsFast(path, rootFolder);

            return new ScanItem(
                new Track(path, null, title, artist, album, duration) { LyricPath = lyricPath },
                tagOk, lyricPath);
        }

        /// <summary>
        /// 快速歌词查找：音频同目录下 &lt;baseName&gt;.ttml / .lrcx / .lrc，其次扫描根目录下的同名文件。
        /// 查找顺序即优先级：TTML（逐字 + 译文）→ 增强 LRC（.lrcx / 词级）→ 普通 LRC。
        /// 只返回路径（不解析），歌词内容播放时按需读取，避免几千份歌词对象常驻内存。
        /// 全部使用 System.IO（同步、快），不再走 WinRT 的 GetParentAsync/TryGetItemAsync。
        /// </summary>
        private static string? FindLyricsFast(string audioPath, string rootFolder)
        {
            try
            {
                var baseName = Path.GetFileNameWithoutExtension(audioPath);
                var dir = Path.GetDirectoryName(audioPath);

                if (!string.IsNullOrEmpty(dir))
                {
                    string p = Path.Combine(dir, baseName + ".ttml");
                    if (File.Exists(p)) return p;
                    p = Path.Combine(dir, baseName + ".lrcx");
                    if (File.Exists(p)) return p;
                    p = Path.Combine(dir, baseName + ".lrc");
                    if (File.Exists(p)) return p;
                }
                // 兼容旧行为：歌词统一放在扫描根目录的情况
                string rootP = Path.Combine(rootFolder, baseName + ".ttml");
                if (File.Exists(rootP)) return rootP;
                rootP = Path.Combine(rootFolder, baseName + ".lrc");
                if (File.Exists(rootP)) return rootP;
            }
            catch { /* ignore */ }
            return null;
        }

        // 缩略图加载并发控制。封面提取里的 WPF 位图解码实际上被内部解码器串行化，
        // 并发开太大只会打乱"先加载靠前曲目"的队列顺序（首屏反而更晚出图），
        // 因此这里保持较小的并发度，让队列近似按入队顺序推进。
        private static readonly SemaphoreSlim SmallGate = new(6);

        // 按文件路径共享同一份封面加载任务。
        // 同一首歌可能对应多个 Track 实例（启动时整库扫描出的实例、会话恢复后按路径重建的
        // 队列实例）。旧实现只按路径"去重"：后来者命中在途标记就直接返回自己实例的 Thumbnail，
        // 于是先开始的实例拿到位图，另一个实例永远为 null —— 表现为启动后歌曲列表"随机丢封面"。
        // 共享 Task 后，所有实例等单位图解码结果，再各自写回自己的 Track。
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<BitmapImage?>> CoverLoads =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Loads a small cover-art thumbnail for each track in the background.
        /// 一次提取同时填充 <see cref="Track.Thumbnail"/>（列表）与
        /// <see cref="Track.ThumbnailLarge"/>（专辑网格/播放栏）——两者引用同一份冻结位图，
        /// 因此不再需要单独的"大图"加载流程，避免同一文件被重复读取两次。
        /// </summary>
        public static Task LoadThumbnailsAsync(IEnumerable<Track> tracks, int size = 56) =>
            LoadThumbnailsCoreAsync(tracks, size);

        private static async Task LoadThumbnailsCoreAsync(IEnumerable<Track> tracks, int size)
        {
            var pending = tracks.Where(t => t.Thumbnail == null).ToList();
            if (pending.Count == 0) return;

            // 按"目录 + 专辑名"分组：同专辑的曲目共享同一份冻结位图。
            // 一张专辑通常含多首歌，共享后小图内存与 WinRT 调用数都降到"专辑数"量级
            // （几千首歌、几百张专辑时可省掉上百 MB 非托管位图内存）。
            var groups = new Dictionary<string, List<Track>>(StringComparer.OrdinalIgnoreCase);
            var singles = new List<Track>();
            foreach (var t in pending)
            {
                var key = AlbumShareKey(t);
                if (key == null) { singles.Add(t); continue; }
                if (!groups.TryGetValue(key, out var list)) { list = new List<Track>(); groups[key] = list; }
                list.Add(t);
            }

            var tasks = new List<Task>(groups.Count + singles.Count);
            foreach (var g in groups.Values)
                tasks.Add(LoadAndShareAsync(g, size));
            foreach (var t in singles)
                tasks.Add(LoadOneThumbnailAsync(t, size));
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        /// <summary>把解码好的封面写回 Track。位图在后台线程解码，属性写回放到 UI 线程：
        /// 用 DataBind 优先级（高于 Render），保证写回能立刻触发列表行重绘；
        /// 用 Background 会排在 Render/WFI 之后，UI 持续刷新时可能被拖后数秒，
        /// 表现为"封面早就算好了却迟迟不显示"。</summary>
        private static void AssignThumbnail(Track track, BitmapImage? bmp)
        {
            if (bmp == null)
            {
                track.Thumbnail = null;
                track.ThumbnailLarge = null;
                return;
            }
            var app = System.Windows.Application.Current;
            if (app == null || app.Dispatcher.CheckAccess())
            {
                track.Thumbnail = bmp;
                track.ThumbnailLarge = bmp;
            }
            else
            {
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    track.Thumbnail = bmp;
                    track.ThumbnailLarge = bmp;
                }), System.Windows.Threading.DispatcherPriority.DataBind);
            }
        }

        /// <summary>同专辑分组加载：只让第一首去读缩略图，其余曲目共享同一冻结位图。</summary>
        private static async Task LoadAndShareAsync(List<Track> group, int size)
        {
            var bmp = await LoadOneThumbnailAsync(group[0], size).ConfigureAwait(false);
            if (bmp != null)
            {
                foreach (var t in group.Skip(1))
                {
                    AssignThumbnail(t, bmp);
                }
                return;
            }

            // 组首的封面已在别的加载路径上进行中（如扫描内的提前加载），本次拿不到位图。
            // 其余曲目各自去加载（LoadOneThumbnailAsync 内部已按路径去重），
            // 避免共享键失效后这些曲目的封面永远为空。
            await Task.WhenAll(group.Skip(1).Select(t => LoadOneThumbnailAsync(t, size)))
                .ConfigureAwait(false);
        }

        /// <summary>共享键：同目录 + 同专辑名视为同一专辑；未知专辑（空名）不合并。</summary>
        private static string? AlbumShareKey(Track t)
        {
            if (string.IsNullOrWhiteSpace(t.Album)) return null;
            try { return (Path.GetDirectoryName(t.Path) ?? "") + "|" + t.Album; }
            catch { return null; }
        }

        private static async Task<BitmapImage?> LoadOneThumbnailAsync(Track track, int size)
        {
            // 网络曲目封面由下载流程负责，这里不处理
            if (track.SourceKind != TrackSourceKind.LocalFile) return null;
            // 本实例已有封面直接返回
            if (track.Thumbnail != null) return track.Thumbnail;

            // 同一路径只解码一次；其它 Track 实例（会话恢复重建的队列项等）复用同一 Task
            var task = CoverLoads.GetOrAdd(track.Path, _ => LoadCoverCoreAsync(track, size));
            BitmapImage? bmp;
            try
            {
                bmp = await task.ConfigureAwait(false);
            }
            catch
            {
                bmp = null;
            }

            if (bmp != null)
            {
                // 每个实例各自写回（Track.Thumbnail 是实例字段）
                AssignThumbnail(track, bmp);
                return bmp;
            }

            // 没取到位图（无内嵌封面且 Shell 缩略图也失败）时移除记录，
            // 后续补充加载仍可重试，避免一次瞬时失败就永久空白。
            if (CoverLoads.TryGetValue(track.Path, out var cur) && cur == task)
                CoverLoads.TryRemove(track.Path, out _);
            return null;
        }

        /// <summary>真正的解码：内嵌封面优先，失败再走 WinRT Shell 缩略图。
        /// 只负责产出位图，不写回 Track（由各调用方写回自己的实例）。</summary>
        private static async Task<BitmapImage?> LoadCoverCoreAsync(Track track, int size)
        {
            try
            {
                await SmallGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    // 优先纯托管提取内嵌封面（速度快、内存可控，绕开 Shell 缩略图管线）
                    // 统一解码到 240px：列表 40px、专辑卡片 144px、播放栏 84px 均足够清晰
                    var artBytes = EmbeddedArtReader.TryReadArt(track.Path);
                    if (artBytes != null)
                    {
                        var embedded = BitmapFromBytes(artBytes, 240);
                        if (embedded != null) return embedded;
                    }

                    // 回退：WinRT Shell 缩略图（WMA 等无法解析内嵌标签的格式）
                    var file = await GetOrCreateStorageFileAsync(track).ConfigureAwait(false);
                    return await LoadSmallThumbnailAsync(file, size).ConfigureAwait(false);
                }
                finally
                {
                    SmallGate.Release();
                }
            }
            catch { return null; /* 跳过这首曲目 */ }
        }

        /// <summary>由图片字节构建冻结位图，<paramref name="decodeWidth"/> 封顶解码尺寸以控制非托管内存。</summary>
        private static BitmapImage? BitmapFromBytes(byte[] bytes, int decodeWidth)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = decodeWidth;
                using (var ms = new MemoryStream(bytes))
                {
                    bmp.StreamSource = ms;
                    bmp.EndInit(); // OnLoad：EndInit 期间同步解码，之后流即可释放
                }
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        /// <summary>缓存命中的 Track 没有预创建 StorageFile，这里按需从路径重建并回填。</summary>
        private static async Task<StorageFile?> GetOrCreateStorageFileAsync(Track track)
        {
            if (track.File != null) return track.File;
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(track.Path);
                track.File = file;
                return file;
            }
            catch { return null; }
        }

        private static async Task<BitmapImage?> LoadSmallThumbnailAsync(StorageFile? file, int size)
        {
            if (file == null) return null;
            try
            {
                var thumb = await file.GetThumbnailAsync(ThumbnailMode.MusicView, (uint)size, ThumbnailOptions.UseCurrentScale);
                if (thumb == null) return null;
                using (thumb)
                {
                    using var reader = new DataReader(thumb);
                    await reader.LoadAsync((uint)thumb.Size);
                    var bytes = new byte[(int)thumb.Size];
                    reader.ReadBytes(bytes);

                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    // 解码尺寸硬封顶：即使 GetThumbnailAsync 返回的是完整分辨率封面流
                    // （系统缩略图服务异常/忽略尺寸提示时），位图内存也不会超过目标尺寸 ×2。
                    // 只设宽度：等比缩放，避免非方形封面被拉伸变形
                    bmp.DecodePixelWidth = size * 2;
                    bmp.StreamSource = new MemoryStream(bytes);
                    bmp.EndInit();
                    bmp.Freeze(); // cross-thread safe
                    return bmp;
                }
            }
            catch { return null; }
        }
    }
}
