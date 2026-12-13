using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Services
{
    /// <summary>
    /// LRCLIB（https://lrclib.net）客户端：按歌名/歌手/专辑/时长匹配，只接受带时间轴的
    /// syncedLyrics。plainLyrics 不参与自动兜底，避免无时间歌词覆盖本地/在线同步歌词。
    ///
    /// 请求遵守 LRCLIB 的客户端标识、串行与限速要求；结果按曲目签名缓存到磁盘。
    /// </summary>
    public static class LrclibLyricsService
    {
        private const string BaseUrl = "https://lrclib.net";
        private const string UserAgent = "LyricFlow/1.0 (https://github.com/GRandXZJ/LyricFlowApp)";

        private static readonly HttpClient Http = CreateHttp();
        private static readonly SemaphoreSlim RequestGate = new(1, 1);
        private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(300);
        private static DateTime _lastRequestUtc = DateTime.MinValue;
        private static DateTime _cooldownUntilUtc = DateTime.MinValue;

        // 同一个曲目只发起一次查询；网络失败不写负缓存。
        private static readonly ConcurrentDictionary<string, Lazy<Task<(string? Lrc, bool Online)>>> Cache = new();

        private static readonly string CacheDir = AppPaths.DirPath("lrclib");
        private static readonly TimeSpan LrcTtl = TimeSpan.FromDays(30);
        private static readonly TimeSpan MissTtl = TimeSpan.FromDays(4);
        private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(6);

        public static string CacheDirectory => CacheDir;

        private static HttpClient CreateHttp()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            return c;
        }

        /// <summary>按曲目签名查找同步歌词；只返回 non-instrumental 的 syncedLyrics。</summary>
        public static async Task<string?> FindSyncedLyricsAsync(
            string title, string? artist, string? album, double durationSeconds)
        {
            title = title?.Trim() ?? "";
            artist = artist?.Trim();
            album = album?.Trim();
            if (title.Length == 0) return null;

            int duration = durationSeconds >= 1 && durationSeconds <= 3600
                ? (int)Math.Round(durationSeconds)
                : 0;
            var key = BuildKey(title, artist, album, duration);

            var cached = ReadCachedLrc(key);
            if (cached != null) return cached;
            if (IsNegativeCacheFresh(key)) return null;
            // 限速冷却期内不再发请求；缓存仍可命中，冷却结束再重试。
            if (DateTime.UtcNow < _cooldownUntilUtc) return null;

            var lazy = Cache.GetOrAdd(key, _ => new Lazy<Task<(string? Lrc, bool Online)>>(
                () => FetchAsync(title, artist, album, duration)));

            var fetch = lazy.Value;
            var completed = await Task.WhenAny(fetch, Task.Delay(FetchTimeout)).ConfigureAwait(false);
            if (completed != fetch)
            {
                Cache.TryRemove(key, out _);
                return null;
            }

            var (lrc, online) = await fetch.ConfigureAwait(false);
            Cache.TryRemove(key, out _);
            if (!string.IsNullOrWhiteSpace(lrc))
            {
                WriteCachedLrc(key, lrc);
                return lrc;
            }

            if (online) WriteNegative(key);
            return null;
        }

        private static async Task<(string? Lrc, bool Online)> FetchAsync(
            string title, string? artist, string? album, int duration)
        {
            bool online = false;
            using var cts = new CancellationTokenSource(FetchTimeout);
            try
            {
                // 1) 精确签名：LRCLIB /api/get 对时长有 ±2s 约束，命中质量最高。
                if (!string.IsNullOrEmpty(artist))
                {
                    var exact = await GetExactAsync(title, artist, album, duration, cts.Token).ConfigureAwait(false);
                    if (exact.Reached) online = true;
                    if (!string.IsNullOrWhiteSpace(exact.Lrc)) return (exact.Lrc, true);

                    var baseTitle = BaseTitle(title);
                    if (!string.Equals(baseTitle, title, StringComparison.Ordinal))
                    {
                        var baseExact = await GetExactAsync(baseTitle, artist, album, duration, cts.Token)
                            .ConfigureAwait(false);
                        if (baseExact.Reached) online = true;
                        if (!string.IsNullOrWhiteSpace(baseExact.Lrc)) return (baseExact.Lrc, true);
                    }
                }

                // 2) 搜索兜底：按标题/歌手过滤，再用时长和专辑择优；明确拒绝 plain。
                foreach (var (searchTitle, searchArtist) in BuildSearchQueries(title, artist))
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var result = await SearchBestAsync(searchTitle, searchArtist, album, title, artist, duration,
                        cts.Token).ConfigureAwait(false);
                    if (result.Reached) online = true;
                    if (!string.IsNullOrWhiteSpace(result.Lrc)) return (result.Lrc, true);
                }
            }
            catch (OperationCanceledException) { online = false; }
            catch { /* 网络/接口异常静默回退到下一歌词来源 */ }
            return (null, online);
        }

        private static async Task<(string? Lrc, bool Reached)> GetExactAsync(
            string title, string artist, string? album, int duration, CancellationToken ct)
        {
            var url = $"{BaseUrl}/api/get?track_name={Uri.EscapeDataString(title)}" +
                      $"&artist_name={Uri.EscapeDataString(artist)}";
            if (!string.IsNullOrWhiteSpace(album))
                url += $"&album_name={Uri.EscapeDataString(album)}";
            if (duration > 0)
                url += $"&duration={duration.ToString(CultureInfo.InvariantCulture)}";

            var response = await GetJsonAsync(url, ct).ConfigureAwait(false);
            if (!response.Reached || response.StatusCode == HttpStatusCode.NotFound || response.Json == null)
                return (null, response.Reached);

            using var doc = response.Json!;
            var record = ParseRecord(doc.RootElement);
            return (record != null ? SyncedOf(record) : null, true);
        }

        private static async Task<(string? Lrc, bool Reached)> SearchBestAsync(
            string title, string? artist, string? album,
            string expectedTitle, string? expectedArtist, int duration, CancellationToken ct)
        {
            var url = $"{BaseUrl}/api/search?track_name={Uri.EscapeDataString(title)}";
            if (!string.IsNullOrEmpty(artist))
                url += $"&artist_name={Uri.EscapeDataString(artist)}";

            var response = await GetJsonAsync(url, ct).ConfigureAwait(false);
            if (!response.Reached || response.Json == null)
                return (null, response.Reached);

            using var doc = response.Json!;
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return (null, true);

            var records = new List<LrclibRecord>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var record = ParseRecord(item);
                if (record != null) records.Add(record);
            }

            var best = PickBest(records, expectedTitle, expectedArtist, album, duration);
            return (best != null ? SyncedOf(best) : null, true);
        }

        private static string? SyncedOf(LrclibRecord record)
        {
            if (record.Instrumental) return null;
            return string.IsNullOrWhiteSpace(record.SyncedLyrics) ? null : record.SyncedLyrics;
        }

        private static LrclibRecord? PickBest(
            IReadOnlyList<LrclibRecord> records, string title, string? artist, string? album, int duration)
        {
            string targetTitle = Normalize(title);
            string targetBase = Normalize(BaseTitle(title));
            string? targetArtist = string.IsNullOrWhiteSpace(artist) ? null : Normalize(artist);
            string? targetAlbum = string.IsNullOrWhiteSpace(album) ? null : Normalize(album);

            LrclibRecord? best = null;
            int bestScore = int.MinValue;

            foreach (var record in records)
            {
                if (record.Instrumental || string.IsNullOrWhiteSpace(record.SyncedLyrics)) continue;

                int titleScore = ScoreTitle(record.TrackName, targetTitle, targetBase);
                if (titleScore <= 0) continue;

                if (targetArtist != null)
                {
                    if (string.IsNullOrWhiteSpace(record.ArtistName)) continue;
                    int artistScore = ScoreText(record.ArtistName, targetArtist, 4, 2);
                    if (artistScore <= 0) continue;
                }

                if (targetArtist != null && duration > 0 && record.Duration > 0)
                {
                    double diff = Math.Abs(record.Duration - duration);
                    if (diff > 3.0) continue;
                }

                int albumScore = targetAlbum != null && !string.IsNullOrWhiteSpace(record.AlbumName)
                    ? ScoreText(record.AlbumName, targetAlbum, 2, 1)
                    : 0;
                int durationScore = 0;
                if (duration > 0 && record.Duration > 0)
                {
                    double diff = Math.Abs(record.Duration - duration);
                    durationScore = diff <= 1 ? 2 : diff <= 2 ? 1 : 0;
                }

                int score = titleScore + (targetArtist != null ? ScoreText(record.ArtistName, targetArtist, 4, 2) : 0)
                            + albumScore + durationScore;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = record;
                }
            }
            return best;
        }

        private static int ScoreTitle(string? candidate, string target, string targetBase)
        {
            string norm = Normalize(candidate);
            if (norm.Length == 0) return 0;
            if (string.Equals(norm, target, StringComparison.Ordinal)) return 6;
            if (targetBase.Length > 0 && string.Equals(norm, targetBase, StringComparison.Ordinal)) return 5;
            if (target.Length > 1 && (norm.Contains(target, StringComparison.Ordinal)
                                     || target.Contains(norm, StringComparison.Ordinal))) return 3;
            if (targetBase.Length > 1 && (norm.Contains(targetBase, StringComparison.Ordinal)
                                          || targetBase.Contains(norm, StringComparison.Ordinal))) return 2;
            return 0;
        }

        private static int ScoreText(string? candidate, string target, int exactScore, int containsScore)
        {
            string norm = Normalize(candidate);
            if (norm.Length == 0) return 0;
            if (string.Equals(norm, target, StringComparison.Ordinal)) return exactScore;
            if (target.Length > 1 && norm.Length > 1 &&
                (norm.Contains(target, StringComparison.Ordinal) || target.Contains(norm, StringComparison.Ordinal)))
                return containsScore;
            return 0;
        }

        private static string? Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            return NonWordChars.Replace(value.Trim().ToLowerInvariant(), "");
        }

        private static readonly Regex NonWordChars = new(@"[\s\p{P}\p{S}]", RegexOptions.Compiled);

        private static string BaseTitle(string title)
        {
            int cut = title.IndexOf(" (", StringComparison.Ordinal);
            if (cut <= 0) cut = title.IndexOf('（');
            if (cut <= 0) cut = title.IndexOf(" - ", StringComparison.Ordinal);
            return cut > 0 ? title.Substring(0, cut).Trim() : title.Trim();
        }

        private static IEnumerable<(string Title, string? Artist)> BuildSearchQueries(string title, string? artist)
        {
            string baseTitle = BaseTitle(title);

            if (!string.IsNullOrEmpty(artist))
            {
                yield return (title, artist);
                if (!string.Equals(baseTitle, title, StringComparison.Ordinal)) yield return (baseTitle, artist);
            }
            yield return (title, null);
            if (!string.IsNullOrEmpty(artist) && !string.Equals(baseTitle, title, StringComparison.Ordinal))
                yield return (baseTitle, null);
        }

        private static string BuildKey(string title, string? artist, string? album, int duration) =>
            (Normalize(title) ?? "") + "\u0001" + (Normalize(artist) ?? "") + "\u0001"
            + (Normalize(album) ?? "") + "\u0001" + duration.ToString(CultureInfo.InvariantCulture);

        /// <summary>手动"重新搜索歌词"：按歌名返回原始候选列表（只保留带 syncedLyrics 的 LRC）。</summary>
        public sealed record LrclibSearchResult(string Title, string Artist, string Album, string SyncedLyrics);

        public static async Task<IReadOnlyList<LrclibSearchResult>> SearchAsync(
            string query, CancellationToken ct = default)
        {
            var results = new List<LrclibSearchResult>();
            query = query?.Trim() ?? "";
            if (query.Length == 0) return results;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var url = $"{BaseUrl}/api/search?track_name={Uri.EscapeDataString(query)}";
                var response = await GetJsonAsync(url, cts.Token).ConfigureAwait(false);
                if (!response.Reached || response.Json == null) return results;
                using var doc = response.Json;
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    var record = ParseRecord(item);
                    if (record == null || string.IsNullOrWhiteSpace(record.SyncedLyrics)) continue;
                    results.Add(new LrclibSearchResult(
                        record.TrackName ?? "",
                        record.ArtistName ?? "",
                        record.AlbumName ?? "",
                        record.SyncedLyrics!));
                    if (results.Count >= 20) break;
                }
            }
            catch { /* 搜索失败返回空列表 */ }
            return results;
        }

        private static LrclibRecord? ParseRecord(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            return new LrclibRecord
            {
                TrackName = ReadString(item, "trackName"),
                ArtistName = ReadString(item, "artistName"),
                AlbumName = ReadString(item, "albumName"),
                Duration = ReadDouble(item, "duration"),
                Instrumental = ReadBool(item, "instrumental"),
                SyncedLyrics = ReadString(item, "syncedLyrics")
            };
        }

        private static string? ReadString(JsonElement item, string name) =>
            item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

        private static double ReadDouble(JsonElement item, string name) =>
            item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number
                ? el.GetDouble()
                : 0;

        private static bool ReadBool(JsonElement item, string name) =>
            item.TryGetProperty(name, out var el) &&
            (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False) && el.GetBoolean();

        private readonly record struct JsonResponse(bool Reached, HttpStatusCode StatusCode, JsonDocument? Json);

        private static async Task<JsonResponse> GetJsonAsync(string url, CancellationToken ct)
        {
            await RequestGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (DateTime.UtcNow < _cooldownUntilUtc)
                    return new JsonResponse(false, default, null);

                var wait = MinRequestInterval - (DateTime.UtcNow - _lastRequestUtc);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                _lastRequestUtc = DateTime.UtcNow;

                using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                // 429 是限速，不是"没有这首歌"：按 Retry-After 进入冷却，不写负缓存。
                if ((int)resp.StatusCode == 429)
                {
                    SetCooldown(resp.Headers.RetryAfter);
                    return new JsonResponse(false, resp.StatusCode, null);
                }
                if (resp.StatusCode == HttpStatusCode.NotFound)
                    return new JsonResponse(true, resp.StatusCode, null);
                if (!resp.IsSuccessStatusCode)
                    return new JsonResponse(false, resp.StatusCode, null);

                try
                {
                    var doc = JsonDocument.Parse(bytes);
                    return new JsonResponse(true, resp.StatusCode, doc);
                }
                catch (JsonException)
                {
                    return new JsonResponse(false, resp.StatusCode, null);
                }
            }
            catch (OperationCanceledException) { return new JsonResponse(false, default, null); }
            catch { return new JsonResponse(false, default, null); }
            finally
            {
                RequestGate.Release();
            }
        }

        private static void SetCooldown(System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter)
        {
            double seconds = 5;
            if (retryAfter?.Delta is { } delta)
                seconds = delta.TotalSeconds;
            else if (retryAfter?.Date is { } date)
                seconds = (date - DateTimeOffset.UtcNow).TotalSeconds;

            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 1) seconds = 1;
            // 加最多 30% 抖动，避免多个客户端同一时刻重试。
            seconds += Random.Shared.NextDouble() * Math.Min(seconds * 0.3, 10);
            _cooldownUntilUtc = DateTime.UtcNow.AddSeconds(Math.Min(seconds, 120));
        }

        private static string CacheHash(string key)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(key));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        private static string LrcPath(string key) => Path.Combine(CacheDir, CacheHash(key) + ".lrc");
        private static string MissPath(string key) => Path.Combine(CacheDir, CacheHash(key) + ".miss");

        private static string? ReadCachedLrc(string key)
        {
            try
            {
                var path = LrcPath(key);
                if (!File.Exists(path)) return null;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > LrcTtl)
                {
                    File.Delete(path);
                    return null;
                }
                var text = File.ReadAllText(path, Encoding.UTF8);
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            catch { return null; }
        }

        private static bool IsNegativeCacheFresh(string key)
        {
            try
            {
                var path = MissPath(key);
                if (!File.Exists(path)) return false;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > MissTtl)
                {
                    File.Delete(path);
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

        private static void WriteCachedLrc(string key, string lrc)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(LrcPath(key), lrc, Encoding.UTF8);
                var miss = MissPath(key);
                if (File.Exists(miss)) File.Delete(miss);
            }
            catch { }
        }

        private static void WriteNegative(string key)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(MissPath(key), DateTime.UtcNow.ToString("O"), Encoding.UTF8);
            }
            catch { }
        }

        private sealed class LrclibRecord
        {
            public string? TrackName { get; init; }
            public string? ArtistName { get; init; }
            public string? AlbumName { get; init; }
            public double Duration { get; init; }
            public bool Instrumental { get; init; }
            public string? SyncedLyrics { get; init; }
        }
    }
}
