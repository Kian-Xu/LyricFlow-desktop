using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// 扩展模块管理器：扫描 %LocalAppData%\MusicPlayer\extensions 下的用户自配模块。
    /// 主程序不内置任何平台域名与平台接口——未安装扩展时，搜索兜底、元数据兜底、
    /// 播放直链兜底、封面高清化规则整条链路为空（功能由用户自行安装模块恢复）。
    /// 类型：search-backend（JSON 声明后端）、metadata（JS 脚本，经 lx.request 访问网络）。
    /// </summary>
    public sealed class LxExtensionManager
    {
        private static readonly Lazy<LxExtensionManager> _instance = new(() => new LxExtensionManager());
        public static LxExtensionManager Instance => _instance.Value;

        /// <summary>用户扩展目录（不存在时自动创建空目录，不含任何内置模块）</summary>
        public static string RootDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusicPlayer", "extensions");

        private const string DefaultApiPath = "/lx/api/";
        private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(10) };

        private static readonly JsonSerializerOptions ReadOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

        private readonly object _lock = new();
        private List<LoadedExtension> _loaded = new();

        private LxExtensionManager()
        {
            MigrateLegacyBackendConfig();
            Reload();
        }

        // ================= 扫描 / 重载 =================

        public void Reload()
        {
            List<LoadedExtension> old;
            lock (_lock)
            {
                try { Directory.CreateDirectory(RootDir); } catch { /* ignore */ }
                old = _loaded;
                _loaded = Scan();
            }
            foreach (var e in old) e.Dispose();
            DiagLog.Log("Extensions", $"extension reload: {_loaded.Count} module(s)");
        }

        private static List<LoadedExtension> Scan()
        {
            var list = new List<LoadedExtension>();
            try
            {
                if (!Directory.Exists(RootDir)) return list;
                foreach (var dir in Directory.GetDirectories(RootDir))
                {
                    var manifestPath = Path.Combine(dir, "manifest.json");
                    if (!File.Exists(manifestPath)) continue;
                    try
                    {
                        var m = JsonSerializer.Deserialize<LxExtensionManifest>(File.ReadAllText(manifestPath), ReadOpts);
                        if (m == null) continue;
                        if (string.IsNullOrWhiteSpace(m.Id)) m.Id = Path.GetFileName(dir);
                        if (string.IsNullOrWhiteSpace(m.Name)) m.Name = m.Id;
                        if (m.Domains == null) m.Domains = Array.Empty<string>();
                        if (m.Actions == null) m.Actions = Array.Empty<string>();
                        if (m.CoverRules == null) m.CoverRules = Array.Empty<LxCoverRule>();
                        list.Add(new LoadedExtension { Manifest = m, ManifestPath = manifestPath });
                        DiagLog.Log("Extensions", $"loaded {m.Type} '{m.Name}' enabled={m.Enabled}");
                    }
                    catch (Exception ex) { DiagLog.Log("Extensions", $"manifest 解析失败 {manifestPath}: {ex.Message}"); }
                }
            }
            catch (Exception ex) { DiagLog.Log("Extensions", "扫描扩展目录失败: " + ex.Message); }
            return list;
        }

        /// <summary>设置页展示用列表</summary>
        public List<LxExtensionItem> GetItems()
        {
            lock (_lock)
            {
                return _loaded.Select(e => new LxExtensionItem
                {
                    Id = e.Manifest.Id,
                    Name = e.Manifest.Name,
                    TypeText = e.Manifest.Type switch
                    {
                        "search-backend" => "搜索后端",
                        "metadata" => "元数据/直链",
                        _ => e.Manifest.Type
                    },
                    ManifestPath = e.ManifestPath,
                    Enabled = e.Manifest.Enabled
                }).ToList();
            }
        }

        /// <summary>切换启用状态并写回 manifest.json（无需重启，下一次调用即生效）</summary>
        public void SetEnabled(string manifestPath, bool enabled)
        {
            LoadedExtension? target;
            lock (_lock)
            {
                target = _loaded.FirstOrDefault(e => e.ManifestPath == manifestPath);
                if (target == null) return;
                target.Manifest.Enabled = enabled;
            }
            try { File.WriteAllText(manifestPath, JsonSerializer.Serialize(target.Manifest, WriteOpts)); }
            catch (Exception ex) { DiagLog.Log("Extensions", $"写回 enabled 失败 {manifestPath}: {ex.Message}"); }
        }

        /// <summary>是否至少安装了一个可用的搜索扩展（用于 UI 提示）</summary>
        public bool HasSearchBackend()
        {
            lock (_lock)
                return _loaded.Any(e => e.Manifest.Enabled &&
                    ((e.Manifest.Type == "search-backend" && e.Manifest.Domains.Length > 0) ||
                     (e.Manifest.Type == "metadata" && SupportsAction(e.Manifest, "search"))));
        }

        /// <summary>是否存在声明 search 动作的已启用扩展（决定是否展示“网络音乐”页与导航按钮）</summary>
        public bool HasSearchActionExtension()
        {
            lock (_lock)
                return _loaded.Any(e => e.Manifest.Enabled &&
                    e.Manifest.Type == "metadata" && SupportsAction(e.Manifest, "search"));
        }

        // ================= 搜索兜底 =================

        /// <summary>无扩展时返回 null（交给上层判定无结果）；有扩展则多域名并行竞速。</summary>
        internal async Task<List<OnlineMusicItem>?> SearchAsync(SearchContext ctx, CancellationToken ct)
        {
            // 1) JS 扩展（声明 search 动作）优先：脚本可返回逐项 sourceKey，便于跨平台兜底
            foreach (var p in SnapshotProviders("search"))
            {
                try
                {
                    var raw = await p.GetSearchAsync(ctx.SourceKey, ctx.Keyword, ctx.Page, ctx.Limit, ct).ConfigureAwait(false);
                    var list = LxSearchResultParser.ParseScriptResult(ctx.Source.Id, ctx.SourceKey, raw);
                    DiagLog.Log("LxSearch", $"extension js search -> {list.Count} results");
                    if (list.Count > 0) return list;
                }
                catch (Exception ex) { DiagLog.Log("LxSearch", "extension js search failed: " + ex.Message); }
            }

            // 2) JSON 声明的搜索后端（多域名并行竞速）
            var entries = SnapshotBackends(requireSearch: true);
            if (entries.Count == 0) return null;

            var tasks = entries.Select(t => SearchDomainAsync(t.ext, t.dom, ctx, ct)).ToList();
            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(finished);
                try
                {
                    var (dom, list) = await finished.ConfigureAwait(false);
                    if (list != null && list.Count > 0)
                    {
                        DiagLog.Log("LxSearch", $"extension backend {dom} -> {list.Count} results");
                        return list;
                    }
                }
                catch (Exception ex) { DiagLog.Log("LxSearch", "extension backend failed: " + ex.Message); }
            }
            return new List<OnlineMusicItem>();
        }

        private static async Task<(string dom, List<OnlineMusicItem>? list)> SearchDomainAsync(
            LoadedExtension ext, string dom, SearchContext ctx, CancellationToken ct)
        {
            var m = ext.Manifest;
            string backend = m.SourceMap != null && m.SourceMap.TryGetValue(ctx.SourceKey, out var bk) && !string.IsNullOrWhiteSpace(bk)
                ? bk! : ctx.SourceKey;
            var apiPath = string.IsNullOrWhiteSpace(m.ApiPath) ? DefaultApiPath : m.ApiPath;
            try
            {
                var url = $"https://{dom}{apiPath}?search={Uri.EscapeDataString(ctx.Keyword)}&source={Uri.EscapeDataString(backend)}&page={ctx.Page}&limit={ctx.Limit}";
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(8));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("lx-music");
                using var resp = await Shared.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return (dom, null);
                var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var parsed = LxSearchResultParser.ParseBackendJson(ctx.Source.Id, ctx.SourceKey, doc.RootElement);
                return (dom, parsed.Count > 0 ? parsed : null);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LxSearch] extension backend {dom}: {ex.Message}");
                return (dom, null);
            }
        }

        // ================= 播放直链兜底 =================

        /// <summary>脚本全音质失败后的后端直连兜底；无扩展返回空。</summary>
        public async Task<(string url, string? lyric, string? cover)> GetDirectMusicUrlAsync(
            string sourceKey, IDictionary<string, object>? musicInfo, string quality, CancellationToken ct)
        {
            var entries = SnapshotBackends(requireSearch: false);
            if (entries.Count == 0 || musicInfo == null) return ("", null, null);

            var tasks = entries.Select(t => DirectDomainAsync(t.ext, t.dom, sourceKey, musicInfo, quality, ct)).ToList();
            string? lyric = null, cover = null;
            while (tasks.Count > 0)
            {
                var finished = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(finished);
                try
                {
                    var r = await finished.ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(r.url)) return r;
                    if (lyric == null && !string.IsNullOrWhiteSpace(r.lyric)) lyric = r.lyric;
                    if (cover == null && !string.IsNullOrWhiteSpace(r.cover)) cover = r.cover;
                }
                catch (Exception ex) { DiagLog.Log("LxUrl", "extension direct failed: " + ex.Message); }
            }
            return ("", lyric, cover);
        }

        private static async Task<(string url, string? lyric, string? cover)> DirectDomainAsync(
            LoadedExtension ext, string dom, string sourceKey, IDictionary<string, object> musicInfo,
            string quality, CancellationToken ct)
        {
            var m = ext.Manifest;
            string backend = m.SourceMap != null && m.SourceMap.TryGetValue(sourceKey, out var bk) && !string.IsNullOrWhiteSpace(bk)
                ? bk! : sourceKey;
            string q = string.IsNullOrWhiteSpace(quality) ? "128k" : quality;
            var apiPath = string.IsNullOrWhiteSpace(m.ApiPath) ? DefaultApiPath : m.ApiPath;

            string ReadStr(params string[] keys)
            {
                foreach (var k in keys)
                {
                    if (!musicInfo.TryGetValue(k, out var v) || v == null) continue;
                    var s = Convert.ToString(v);
                    if (!string.IsNullOrWhiteSpace(s)) return s!;
                }
                return "";
            }

            string name = ReadStr("name", "songName", "title");
            string singer = ReadStr("singer", "artist", "artists");
            string songmid = ReadStr("songmid", "id", "hash", "musicId");
            string interval = ReadStr("interval", "duration");
            string albumName = ReadStr("albumName", "album");

            try
            {
                var url = $"https://{dom}{apiPath}?source={Uri.EscapeDataString(backend)}&name={Uri.EscapeDataString(name)}&singer={Uri.EscapeDataString(singer)}&songmid={Uri.EscapeDataString(songmid)}&interval={Uri.EscapeDataString(interval)}&albumName={Uri.EscapeDataString(albumName)}&quality={Uri.EscapeDataString(q)}";
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("lx-music");
                using var resp = await Shared.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return ("", null, null);
                var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                string? lyric = root.TryGetProperty("lrc", out var lrcEl) && lrcEl.ValueKind == JsonValueKind.String ? lrcEl.GetString() : null;
                string? cover = root.TryGetProperty("picture", out var picEl) && picEl.ValueKind == JsonValueKind.String ? picEl.GetString() : null;
                if (root.TryGetProperty("code", out var codeEl) && codeEl.GetRawText() == "200" &&
                    root.TryGetProperty("url", out var urlEl))
                {
                    var musicUrl = urlEl.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(musicUrl)) return (musicUrl, lyric, cover);
                }
                if (lyric != null || cover != null) return ("", lyric, cover);
            }
            catch (Exception ex) { Debug.WriteLine($"[LxUrl] extension direct {dom} failed: {ex.Message}"); }
            return ("", null, null);
        }

        // ================= 元数据兜底（JS 扩展） =================

        /// <summary>按顺序询问已启用的 metadata 扩展，取首个非空歌词/封面；无扩展返回 (null, null)。</summary>
        public async Task<(string? lyric, string? cover)> GetMetadataAsync(
            string sourceKey, IDictionary<string, object>? musicInfo, CancellationToken ct)
        {
            if (musicInfo == null) return (null, null);
            var providers = SnapshotProviders("metadata");
            if (providers.Count == 0) return (null, null);

            string? lyric = null, cover = null;
            foreach (var p in providers)
            {
                try
                {
                    var (l, c) = await p.GetMetadataAsync(sourceKey, musicInfo, ct).ConfigureAwait(false);
                    if (lyric == null && !string.IsNullOrWhiteSpace(l)) lyric = l;
                    if (cover == null && !string.IsNullOrWhiteSpace(c)) cover = c;
                    if (lyric != null && cover != null) break;
                }
                catch (Exception ex) { DiagLog.Log("Extensions", $"metadata 扩展调用失败: {ex.Message}"); }
            }
            return (lyric, cover);
        }

        /// <summary>脚本解析失败后的直链兜底（metadata 扩展声明 musicUrl 动作时提供）。</summary>
        public async Task<string?> GetPlaybackUrlAsync(
            string sourceKey, IDictionary<string, object>? musicInfo, string quality, CancellationToken ct)
        {
            if (musicInfo == null) return null;
            foreach (var p in SnapshotProviders("musicUrl"))
            {
                try
                {
                    var (url, _) = await p.GetMusicUrlAsync(sourceKey, musicInfo, quality, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(url)) return url;
                }
                catch (Exception ex) { DiagLog.Log("Extensions", $"musicUrl 扩展调用失败: {ex.Message}"); }
            }
            return null;
        }

        // ================= 封面高清化规则 =================

        /// <summary>按扩展提供的规则改写封面 URL；无规则时原样返回。</summary>
        public string UpgradeCover(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url ?? "";
            List<LxCoverRule> rules;
            lock (_lock)
                rules = _loaded.Where(e => e.Manifest.Enabled).SelectMany(e => e.Manifest.CoverRules).ToList();

            foreach (var rule in rules)
            {
                if (!string.IsNullOrWhiteSpace(rule.Contains) &&
                    !url.Contains(rule.Contains, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrWhiteSpace(rule.Pattern)) continue;
                try { return Regex.Replace(url, rule.Pattern, rule.Replacement, RegexOptions.IgnoreCase); }
                catch { return url; }
            }
            return url;
        }

        /// <summary>封面下载所需 Referer（由扩展规则提供），无匹配返回 null。</summary>
        public string? GetCoverReferer(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            List<LxCoverRule> rules;
            lock (_lock)
                rules = _loaded.Where(e => e.Manifest.Enabled).SelectMany(e => e.Manifest.CoverRules).ToList();

            foreach (var rule in rules)
            {
                if (string.IsNullOrWhiteSpace(rule.Referer)) continue;
                if (!string.IsNullOrWhiteSpace(rule.Contains) &&
                    !url.Contains(rule.Contains, StringComparison.OrdinalIgnoreCase)) continue;
                return rule.Referer;
            }
            return null;
        }

        // ================= 内部 =================

        private List<(LoadedExtension ext, string dom)> SnapshotBackends(bool requireSearch)
        {
            List<(LoadedExtension, string)> list = new();
            lock (_lock)
            {
                foreach (var e in _loaded)
                {
                    var m = e.Manifest;
                    if (!m.Enabled || m.Type != "search-backend") continue;
                    if (requireSearch && m.Domains.Length == 0) continue;
                    if (!requireSearch && !m.MusicUrlDirect) continue;
                    var doms = m.Domains.Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
                    if (!requireSearch) doms = doms.Count > 0 ? doms : new List<string>();
                    foreach (var d in doms) list.Add((e, d));
                }
            }
            return list;
        }

        private List<ExtensionMetadataProvider> SnapshotProviders(string action)
        {
            var result = new List<ExtensionMetadataProvider>();
            lock (_lock)
            {
                foreach (var e in _loaded)
                {
                    var m = e.Manifest;
                    if (!m.Enabled || m.Type != "metadata") continue;
                    if (!SupportsAction(m, action)) continue;
                    var p = e.GetMetadataProvider();
                    if (p != null) result.Add(p);
                }
            }
            return result;
        }

        private static bool SupportsAction(LxExtensionManifest m, string action)
        {
            if (m.Actions.Length == 0) return action == "metadata"; // 默认仅 metadata
            return m.Actions.Any(a => string.Equals(a, action, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>旧版 search-backends.json 迁移为本目录下的 search-backend 扩展，保留用户配置。</summary>
        private static void MigrateLegacyBackendConfig()
        {
            var legacy = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MusicPlayer", "search-backends.json");
            if (!File.Exists(legacy)) return;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(legacy));
                var root = doc.RootElement;
                var domains = new List<string>();
                if (root.TryGetProperty("Domains", out var dEl) && dEl.ValueKind == JsonValueKind.Array)
                    foreach (var x in dEl.EnumerateArray())
                        if (x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                            domains.Add(x.GetString()!);

                var apiPath = root.TryGetProperty("ApiPath", out var ap) && ap.ValueKind == JsonValueKind.String
                    ? ap.GetString() ?? "" : "";
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("SourceMap", out var sm) && sm.ValueKind == JsonValueKind.Object)
                    foreach (var p in sm.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String)
                            map[p.Name] = p.Value.GetString()!;

                var dir = Path.Combine(RootDir, "search-backend-legacy");
                Directory.CreateDirectory(dir);
                var manifest = new LxExtensionManifest
                {
                    Id = "search-backend-legacy",
                    Name = "旧版搜索后端配置",
                    Type = "search-backend",
                    Enabled = true,
                    Domains = domains.ToArray(),
                    ApiPath = apiPath,
                    SourceMap = map,
                    MusicUrlDirect = true
                };
                File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest, WriteOpts));
                File.Delete(legacy);
                DiagLog.Log("Extensions", $"migrated search-backends.json -> {dir}");
            }
            catch (Exception ex) { DiagLog.Log("Extensions", "旧配置迁移失败: " + ex.Message); }
        }
    }

    /// <summary>已加载的扩展实例（manifest + 惰性创建的 JS 运行时）</summary>
    internal sealed class LoadedExtension : IDisposable
    {
        public LxExtensionManifest Manifest = new();
        public string ManifestPath = "";
        public ExtensionMetadataProvider? Metadata;

        private bool _providerCreated;
        private readonly object _providerLock = new();

        public ExtensionMetadataProvider? GetMetadataProvider()
        {
            lock (_providerLock)
            {
                if (_providerCreated) return Metadata;
                _providerCreated = true;
                if (string.IsNullOrWhiteSpace(Manifest.Entry))
                {
                    DiagLog.Log("Extensions", $"metadata 扩展缺少 entry：{Manifest.Name}");
                    return null;
                }
                var entry = Path.Combine(Path.GetDirectoryName(ManifestPath)!, Manifest.Entry);
                if (!File.Exists(entry))
                {
                    DiagLog.Log("Extensions", $"metadata 入口不存在：{entry}");
                    return null;
                }
                Metadata = new ExtensionMetadataProvider(entry, Manifest.Name);
                return Metadata;
            }
        }

        public void Dispose()
        {
            lock (_providerLock)
            {
                Metadata?.Dispose();
                Metadata = null;
            }
        }
    }
}
