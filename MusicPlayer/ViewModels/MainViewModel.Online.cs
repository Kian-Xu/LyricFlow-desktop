using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.Services.Lx;
using LyricsMode = MusicPlayer.Models.LyricsSourceMode;

namespace MusicPlayer.ViewModels
{
    /// <summary>在线音乐：音源导入、搜索、在线曲目播放/封面/持久化。</summary>
    public sealed partial class MainViewModel
    {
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
                RefreshLibraryViews(resetQueue: false);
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
            RefreshLibraryViews(resetQueue: false);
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
                var bmpSmall = ImageUtil.FromBytes(bytes, 256);
                bool isCurrent = ReferenceEquals(track, CurrentTrack);
                bool needLarge = isCurrent && (AlbumArtLarge == null || AlbumArtLarge.PixelWidth < 512);
                var bmpLarge = needLarge ? ImageUtil.FromBytes(bytes, 1024) : null;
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
                    RefreshLibraryViews(resetQueue: false);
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
                    ["lyricsScreenMode"] = _lyricsScreenMode,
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
                if (state.TryGetValue("lyricsScreenMode", out var lsmode) &&
                    (lsmode == "fill" || lsmode == "immersive"))
                    _lyricsScreenMode = lsmode;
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
    }
}
