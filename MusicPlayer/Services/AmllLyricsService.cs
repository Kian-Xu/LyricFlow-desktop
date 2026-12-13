using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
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
    /// AMLL TTML Database（https://api.amll.dev）客户端：按歌名/歌手搜索并取回完整 TTML 歌词。
    /// 无需鉴权。查询与结果按"歌名+歌手+专辑"缓存：会话内避免重复请求，
    /// 磁盘上持久化（命中 30 天、未命中 4 天），减少启动后首次播放的等待。
    /// </summary>
    public static class AmllLyricsService
    {
        private const string BaseUrl = "https://api.amll.dev";

        private static readonly HttpClient Http = CreateHttp();

        // 会话内缓存：同一个"歌名+歌手+专辑"只请求一次；失败（超时/网络异常）不缓存。
        private static readonly ConcurrentDictionary<string, Lazy<Task<(string? Ttml, bool Online)>>> Cache = new();

        // 磁盘缓存目录：与歌单/媒体库的其他缓存放在一起。
        private static readonly string CacheDir = AppPaths.DirPath("amll");
        private static readonly TimeSpan TtmlTtl = TimeSpan.FromDays(30);
        private static readonly TimeSpan MissTtl = TimeSpan.FromDays(4);

        /// <summary>TTML 磁盘缓存目录。命令行工具需要它在离线时按歌名/歌手反查已缓存的歌词；
        /// 文件名是缓存键的 SHA256，反查只能靠读取文件内的 amll:meta。</summary>
        public static string CacheDirectory => CacheDir;

        private static HttpClient CreateHttp()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MusicPlayer/1.0");
            c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            return c;
        }

        /// <summary>按歌名（可带歌手、专辑）搜索 TTML 歌词；找不到返回 null。
        /// 歌手与专辑用于在候选列表里择优，不参与必填条件。</summary>
        public static async Task<string?> FindTtmlAsync(string title, string? artist, string? album = null)
        {
            title = title?.Trim() ?? "";
            artist = artist?.Trim();
            album = album?.Trim();
            if (title.Length == 0) return null;

            var key = BuildKey(title, artist, album);

            // 1) 磁盘命中：上次搜到的 TTML 直接复用，不再走网络。
            var cached = ReadCachedTtml(key);
            if (cached != null) return cached;
            // 2) 磁盘负缓存：近期确实搜过且没有结果，短时间（MissTtl）内不再重试，
            //    避免每首歌每次播放都为"确定没有"的曲目付出一次网络往返。
            if (IsNegativeCacheFresh(key)) return null;

            var lazy = Cache.GetOrAdd(key, _ => new Lazy<Task<(string? Ttml, bool Online)>>(
                () => FetchAsync(title, artist, album)));

            // 总体超时：AMLL 只是"优先"，不能因为网络慢长时间阻塞音源自带歌词的回退。
            var fetch = lazy.Value;
            var completed = await Task.WhenAny(fetch, Task.Delay(TimeSpan.FromSeconds(6)))
                .ConfigureAwait(false);
            if (completed != fetch)
            {
                // 超时不写负缓存：网络只是慢，下次还应该重试。
                Cache.TryRemove(key, out _);
                return null;
            }

            var (ttml, online) = await fetch.ConfigureAwait(false);
            if (ttml != null)
            {
                WriteCachedTtml(key, ttml);
                // 成功结果已落盘；内存里只保留进行中的请求，避免长会话按曲目累积 TTML 文本。
                Cache.TryRemove(key, out _);
                return ttml;
            }

            // 只有"网络正常但确实没搜到"才记负缓存；网络异常/超时同样留待下次重试。
            Cache.TryRemove(key, out _);
            if (online) WriteNegative(key);
            return null;
        }

        private static string BuildKey(string title, string? artist, string? album) =>
            title.ToLowerInvariant() + "\u0001" + (artist ?? "").ToLowerInvariant()
            + "\u0001" + (album ?? "").ToLowerInvariant();

        /// <summary>丢弃某次查询的内存与磁盘缓存（含"未命中"标记），供命令行工具强制重新搜索。</summary>
        public static void InvalidateCache(string title, string? artist, string? album = null)
        {
            title = title?.Trim() ?? "";
            if (title.Length == 0) return;
            var key = BuildKey(title, artist?.Trim(), album?.Trim());
            Cache.TryRemove(key, out _);
            try { var p = TtmlPath(key); if (File.Exists(p)) File.Delete(p); } catch { }
            try { var p = MissPath(key); if (File.Exists(p)) File.Delete(p); } catch { }
        }

        /// <summary>手动"重新搜索歌词"：按歌名返回原始候选列表（TTML）。</summary>
        public sealed record AmllSearchResult(string FileName, string Title, string Artist, string Album);

        public static async Task<IReadOnlyList<AmllSearchResult>> SearchAsync(
            string musicName, CancellationToken ct = default)
        {
            var results = new List<AmllSearchResult>();
            musicName = musicName?.Trim() ?? "";
            if (musicName.Length == 0) return results;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var url = $"{BaseUrl}/v1/lyrics/search?musicName={Uri.EscapeDataString(musicName)}&pageSize=20";
                var json = await GetJsonAsync(url, cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data) ||
                    data.ValueKind != JsonValueKind.Object)
                    return results;
                if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                    return results;

                foreach (var item in items.EnumerateArray())
                {
                    var file = ReadFirstString(item, "filename");
                    if (string.IsNullOrWhiteSpace(file)) continue;
                    results.Add(new AmllSearchResult(
                        file!,
                        JoinStrings(item, "musicNames"),
                        JoinStrings(item, "artistNames"),
                        JoinStrings(item, "albumNames")));
                }
            }
            catch { /* 搜索失败返回空列表 */ }
            return results;
        }

        /// <summary>按 AMLL 返回的 filename 取 TTML 文本。</summary>
        public static async Task<string?> GetTtmlByFileAsync(string filename, CancellationToken ct = default)
        {
            filename = filename?.Trim() ?? "";
            if (filename.Length == 0) return null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            try { return await GetLyricsAsync(filename, cts.Token).ConfigureAwait(false); }
            catch { return null; }
        }

        private static string JoinStrings(JsonElement item, string property)
        {
            if (!item.TryGetProperty(property, out var el)) return "";
            if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? "";
            if (el.ValueKind != JsonValueKind.Array) return "";
            var parts = new List<string>();
            foreach (var x in el.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.String) continue;
                var s = x.GetString();
                if (!string.IsNullOrWhiteSpace(s)) parts.Add(s.Trim());
                if (parts.Count >= 3) break;
            }
            return string.Join(" / ", parts);
        }

        private static async Task<(string? Ttml, bool Online)> FetchAsync(string title, string? artist, string? album)
        {
            bool online = false;
            // 调用方 6 秒后放弃等待；这里给底层 HTTP 一个同量级的上限并取消，
            // 避免慢网下请求在后台无限延续、堆积。
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                foreach (var (musicName, artistName) in BuildQueries(title, artist))
                {
                    // 查询参数里的歌手可能被省掉（仅按歌名搜），但校验时始终用曲目真实歌手：
                    // 候选必须歌名与歌手都模糊包含，否则视为"同名不同曲"，不采用。
                    cts.Token.ThrowIfCancellationRequested();
                    var filename = await SearchBestAsync(musicName, artistName, album, artist, cts.Token).ConfigureAwait(false);
                    // 走到这里说明 HTTP 往返成功（无论是否命中），负缓存才有意义。
                    online = true;
                    if (string.IsNullOrEmpty(filename)) continue;

                    var ttml = await GetLyricsAsync(filename, cts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(ttml)) return (ttml, true);
                }
            }
            catch (OperationCanceledException) { online = false; /* 超时/取消：不写负缓存 */ }
            catch { /* 网络/接口异常时静默回退到音源自带歌词 */ }
            return (null, online);
        }

        /// <summary>查询组合：先精确到歌手，再退回仅歌名；带括号后缀时再试去掉后缀的歌名。</summary>
        private static IEnumerable<(string MusicName, string? ArtistName)> BuildQueries(string title, string? artist)
        {
            if (!string.IsNullOrEmpty(artist)) yield return (title, artist);
            yield return (title, null);

            int cut = title.IndexOf(" (", StringComparison.Ordinal);
            if (cut <= 0) cut = title.IndexOf('（');
            if (cut > 0)
            {
                var baseTitle = title.Substring(0, cut).Trim();
                if (baseTitle.Length > 0 && !string.Equals(baseTitle, title, StringComparison.Ordinal))
                {
                    yield return (baseTitle, artist);
                    if (!string.IsNullOrEmpty(artist)) yield return (baseTitle, null);
                }
            }
        }

        /// <summary>取前 8 条候选，在"歌名与歌手都模糊包含"的候选里按相似度择优。
        /// 宁缺毋滥：任一条件不满足就丢弃该候选（例如 Light 不会命中 Lightly-陈奕迅），
        /// 全部候选都不满足时返回 null，由调用方回退到音源/本地歌词。</summary>
        private static async Task<string?> SearchBestAsync(string musicName, string? artistName, string? albumName,
            string? expectedArtist, CancellationToken ct)
        {
            var url = $"{BaseUrl}/v1/lyrics/search?musicName={Uri.EscapeDataString(musicName)}&pageSize=8";
            if (!string.IsNullOrEmpty(artistName))
                url += $"&artistName={Uri.EscapeDataString(artistName)}";

            var json = await GetJsonAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return null;
            if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
                || items.GetArrayLength() == 0)
                return null;

            string? titleNorm = Normalize(musicName);
            // 校验歌手用曲目真实歌手（expectedArtist），而不是本次查询是否带了歌手参数。
            string? artistNorm = Normalize(expectedArtist ?? artistName);
            string? albumNorm = Normalize(albumName);

            string? bestFile = null;
            int bestScore = -1;

            foreach (var item in items.EnumerateArray())
            {
                string? file = ReadFirstString(item, "filename");
                if (string.IsNullOrWhiteSpace(file)) continue;

                // 歌名必须模糊包含；曲目歌手已知时，候选歌手也必须模糊包含。
                if (!FuzzyContains(item, "musicNames", titleNorm)) continue;
                if (!string.IsNullOrEmpty(artistNorm)
                    && !FuzzyContains(item, "artistNames", artistNorm)) continue;

                int score = MatchScore(item, "musicNames", titleNorm, 6, 4)
                          + Math.Min(4, MatchScore(item, "artistNames", artistNorm, 4, 2))
                          + Math.Min(2, MatchScore(item, "albumNames", albumNorm, 2, 1));

                if (score > bestScore)
                {
                    bestScore = score;
                    bestFile = file;
                }
            }

            // 不再退回"接口第一条"：弱相关结果只会带来同名不同曲的错误歌词。
            return bestFile;
        }

        /// <summary>候选的指定数组字段里，是否有一项与目标在归一化后互相包含。</summary>
        private static bool FuzzyContains(JsonElement item, string property, string? target)
        {
            if (string.IsNullOrEmpty(target)) return false;
            if (!item.TryGetProperty(property, out var arr) || arr.ValueKind != JsonValueKind.Array) return false;

            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String) continue;
                string? norm = Normalize(el.GetString());
                if (string.IsNullOrEmpty(norm)) continue;

                if (string.Equals(norm, target, StringComparison.Ordinal)) return true;
                if (norm.Length > 1 && target.Length > 1
                    && (norm.Contains(target, StringComparison.Ordinal)
                        || target.Contains(norm, StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }

        private static string? ReadFirstString(JsonElement item, string property)
        {
            if (!item.TryGetProperty(property, out var el)) return null;
            if (el.ValueKind == JsonValueKind.String) return el.GetString();
            return null;
        }

        /// <summary>数组字段（musicNames/artistNames/albumNames）里取最高匹配分。</summary>
        private static int MatchScore(JsonElement item, string property, string? target, int exactScore, int containsScore)
        {
            if (string.IsNullOrEmpty(target)) return 0;
            if (!item.TryGetProperty(property, out var arr) || arr.ValueKind != JsonValueKind.Array) return 0;

            int best = 0;
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String) continue;
                string? norm = Normalize(el.GetString());
                if (string.IsNullOrEmpty(norm)) continue;

                if (string.Equals(norm, target, StringComparison.Ordinal))
                    best = Math.Max(best, exactScore);
                else if (norm.Length > 1 && target.Length > 1
                         && (norm.Contains(target, StringComparison.Ordinal)
                             || target.Contains(norm, StringComparison.Ordinal)))
                    best = Math.Max(best, containsScore);
            }
            return best;
        }

        /// <summary>归一化：小写、去掉空格与标点，只保留字母/数字/汉字，
        /// 让 “晴天 (Live)”、"Taylor's Version"、全角括号等变体仍可比较。</summary>
        private static string Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            return NonWordChars.Replace(value.Trim().ToLowerInvariant(), "");
        }

        private static readonly Regex NonWordChars = new(@"[\s\p{P}\p{S}]", RegexOptions.Compiled);

        private static async Task<string?> GetLyricsAsync(string filename, CancellationToken ct)
        {
            var url = $"{BaseUrl}/v1/lyrics/get?filename={Uri.EscapeDataString(filename)}";
            var json = await GetJsonAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return null;
            if (data.TryGetProperty("lyrics", out var lyrics) && lyrics.ValueKind == JsonValueKind.String)
                return lyrics.GetString();
            return null;
        }

        /// <summary>接口返回 application/json 但未声明 charset，显式按 UTF-8 解码，避免中文译文乱码。</summary>
        private static async Task<string> GetJsonAsync(string url, CancellationToken ct)
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }

        // ---- 磁盘缓存：&lt;hash&gt;.ttml 为命中的 TTML 原文，&lt;hash&gt;.miss 为未命中标记 ----
        // 文件名取缓存键的 SHA256（键里含歌名/歌手/专辑，中文与分隔符都不适合直接做文件名）。

        private static string CacheHash(string key)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(key));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        private static string TtmlPath(string key) => Path.Combine(CacheDir, CacheHash(key) + ".ttml");

        private static string MissPath(string key) => Path.Combine(CacheDir, CacheHash(key) + ".miss");

        private static string? ReadCachedTtml(string key)
        {
            try
            {
                var path = TtmlPath(key);
                if (!File.Exists(path)) return null;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TtmlTtl)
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

        private static void WriteCachedTtml(string key, string ttml)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(TtmlPath(key), ttml, Encoding.UTF8);
                // 已有结果，之前残留的未命中标记立即作废
                var miss = MissPath(key);
                if (File.Exists(miss)) File.Delete(miss);
            }
            catch { /* 缓存写失败不影响播放 */ }
        }

        private static void WriteNegative(string key)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(MissPath(key), DateTime.UtcNow.ToString("O"), Encoding.UTF8);
            }
            catch { /* 缓存写失败不影响播放 */ }
        }
    }
}
