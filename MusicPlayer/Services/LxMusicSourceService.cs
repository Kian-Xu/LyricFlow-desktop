using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MusicPlayer.Services.Lx;

namespace MusicPlayer.Services
{
    /// <summary>单个音源声明的平台（sourceKey）及元信息</summary>
    public sealed class MusicSourcePlatform
    {
        public string SourceKey { get; set; } = "";   // 如 "wy" "tx" "kg" "kw" "mg"
        /// <summary>平台代码反转显示（wy→yw、tx→xt…），界面避免直接暴露平台代码</summary>
        public string ReverseKey => new string((SourceKey ?? "").Reverse().ToArray());
        public string DisplayName { get; set; } = ""; // 如 "网易云音乐"
        public string Type { get; set; } = "music";
        public List<string> Actions { get; set; } = new();
        public List<string> Qualities { get; set; } = new();
    }

    /// <summary>已加载的音乐源脚本元数据（一个 JS 文件 = 一个 MusicSourceInfo，可以声明多个平台）</summary>
    public sealed class MusicSourceInfo
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "未知音源";
        public string Author { get; set; } = "";
        public string Version { get; set; } = "";
        public string Description { get; set; } = "";
        public string Homepage { get; set; } = "";
        public string SourceFilePath { get; set; } = "";
        /// <summary>上次加载的脚本源码（重建运行时刷新 token 时复用，避免重复读盘/网络）</summary>
        public string SourceCode { get; set; } = "";
        public bool IsLoaded { get; set; }
        public string LoadError { get; set; } = "";
        /// <summary>是否启用（持久化：禁用的源重启后不恢复加载）</summary>
        public bool Enabled { get; set; } = true;
        /// <summary>延迟加载标记（inited 超时但沙箱保留，下次搜索时重试探测）</summary>
        public bool DelayedLoad { get; set; }
        /// <summary>头部声明的账号字段（@netease/@tencent/@kugou/@kuwo/@migu），脚本未带 Cookie 时附加</summary>
        public Dictionary<string, string> SourceMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<MusicSourcePlatform> Platforms { get; set; } = new();
    }

    /// <summary>搜索结果条目（网络音乐页面列表项）</summary>
    public sealed class OnlineMusicItem
    {
        public string SourceId { get; set; } = "";      // MusicSourceInfo.Id
        public string SourceKey { get; set; } = "";     // 平台 key，如 wy/tx/kg/kw/mg
        public string MusicId { get; set; } = "";
        public string Title { get; set; } = "";
        public string Artist { get; set; } = "";
        public string Album { get; set; } = "";
        public int DurationSeconds { get; set; }
        public string DurationText => FormatDuration(DurationSeconds);
        public string PicUrl { get; set; } = "";
        public string LyricUrl { get; set; } = "";
        public List<string> AvailableQualities { get; set; } = new();

        /// <summary>传给脚本 info.musicInfo 的原始对象（保留 hash/songmid/interval/singer/_types 等字段）</summary>
        public object? RawMusicInfo { get; set; }

        private static string FormatDuration(int sec)
        {
            if (sec <= 0) return "";
            int m = sec / 60, s = sec % 60;
            return sec >= 3600
                ? $"{sec / 3600}:{(sec % 3600) / 60:00}:{s:00}"
                : $"{m}:{s:00}";
        }
    }

    /// <summary>
    /// 自定义音源业务封装：导入/恢复/删除音源，搜索，解析播放链，歌词封面补全。
    /// 每个音源脚本运行在独立的 <see cref="LxScriptRuntime"/>（引擎专属线程 actor）中，
    /// 协议层对齐 lx-music-desktop（见 Services/Lx/LxProtocol.cs）。
    /// 调用顺序保证：musicUrl 优先于 lyric/pic（脚本内部缓存依赖）。
    /// </summary>
    public sealed class LxMusicSourceService
    {
        private readonly Dictionary<string, LxScriptRuntime> _runtimes = new();
        private readonly Dictionary<string, MusicSourceInfo> _sources = new();
        /// <summary>运行时重建锁（同一音源并发播放时串行重建，避免多份脚本同时初始化）</summary>
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _rebuildLocks = new();
        private readonly SourceRepository _repository = new();

        /// <summary>搜索策略链：脚本 search → 用户自配搜索后端扩展（主程序不内置平台接口）</summary>
        private readonly List<ILxSearchProvider> _searchProviders;

        public IReadOnlyDictionary<string, MusicSourceInfo> Sources => _sources;

        public event Action? SourcesChanged;
        public event Action<MusicSourceInfo, string>? UpdateAlertReceived;
        /// <summary>pic/lyric 异步补全完成（sourceId, sourceKey, musicInfo, lyric, cover）</summary>
        public event Action<string, string, object?, string?, string?>? MetadataCompleted;

        public LxMusicSourceService()
        {
            _searchProviders = new List<ILxSearchProvider>
            {
                new ScriptSearchProvider(),
                new ExtensionSearchProvider(),
            };
        }

        // ----------------- 播放地址缓存（双击秒播） -----------------

        /// <summary>已解析播放地址缓存条目。AES 加密持久落盘，不设短过期——
        /// 首次解析后永久复用；签名 URL 失效时由播放失败回调清除并自动重解析重试。</summary>
        private sealed class ResolvedUrlCacheEntry
        {
            public string Url { get; set; } = "";
            public Dictionary<string, string>? Headers { get; set; }
            public DateTime SavedAtUtc { get; set; }
        }

        /// <summary>key = sourceId|sourceKey|musicId|quality。命中后双击播放跳过脚本解析直接出地址。</summary>
        private readonly Dictionary<string, ResolvedUrlCacheEntry> _resolvedUrlCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _urlCacheLock = new();
        private bool _urlCacheLoaded;
        private const int UrlCacheMaxEntries = 500;

        private static string UrlCacheDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicPlayer");
        private static string UrlCachePath => Path.Combine(UrlCacheDir, "resolved-urls.bin");

        /// <summary>假音频负缓存（会话级）：某平台解析出的地址实际播放为"提示音"
        /// （实际时长与元数据严重不符，如酷我"请到手机端播放"的固定 MP3）时标记。
        /// 命中后同曲目同平台解析直接判失败，交由跨平台换源兜底。</summary>
        private readonly ConcurrentDictionary<string, byte> _fakeAudioKeys = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>把某曲目的本平台解析标记为假音频（提示音），并清掉其已缓存地址。</summary>
        public void MarkFakeAudio(string sourceId, string sourceKey, object? musicInfo, string quality)
        {
            _fakeAudioKeys.TryAdd(BuildUrlCacheKey(sourceId, sourceKey, musicInfo, quality), 0);
            InvalidateResolvedUrl(sourceId, sourceKey, musicInfo, quality);
        }

        /// <summary>AES-256 密钥：固定口令 + 固定盐经 PBKDF2 派生（防明文直读播放地址）。</summary>
        private static byte[] DeriveUrlCacheKey()
        {
            const string pass = "MusicPlayer.ResolvedUrlCache.v1";
            byte[] salt = { 0x4D, 0x75, 0x53, 0x69, 0x43, 0x61, 0x63, 0x68, 0x65, 0x21, 0x9A, 0x3B, 0x7E, 0x11, 0x5C, 0xF0 };
            using var kdf = new Rfc2898DeriveBytes(pass, salt, 50_000, HashAlgorithmName.SHA256);
            return kdf.GetBytes(32);
        }

        private void EnsureUrlCacheLoaded()
        {
            lock (_urlCacheLock)
            {
                if (_urlCacheLoaded) return;
                _urlCacheLoaded = true;
                try
                {
                    // 旧版明文 JSON 缓存已废弃，直接删除
                    var legacy = Path.Combine(UrlCacheDir, "resolved-urls.json");
                    if (File.Exists(legacy)) File.Delete(legacy);

                    if (!File.Exists(UrlCachePath)) return;
                    var blob = File.ReadAllBytes(UrlCachePath);
                    if (blob.Length <= 16) return;
                    using var aes = Aes.Create();
                    aes.Key = DeriveUrlCacheKey();
                    aes.IV = blob[..16]; // 前 16 字节为随机 IV
                    using var dec = aes.CreateDecryptor();
                    var plain = dec.TransformFinalBlock(blob, 16, blob.Length - 16);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, ResolvedUrlCacheEntry>>(plain);
                    if (dict == null) return;
                    foreach (var kv in dict)
                        if (!string.IsNullOrWhiteSpace(kv.Value.Url))
                            _resolvedUrlCache[kv.Key] = kv.Value;
                    DiagLog.Log("UrlCache", $"loaded {_resolvedUrlCache.Count} entries (encrypted)");
                }
                catch (Exception ex) { DiagLog.Log("UrlCache", "load failed: " + ex.Message); }
            }
        }

        private bool TryGetCachedUrl(string key, out ResolvedUrlCacheEntry? entry)
        {
            EnsureUrlCacheLoaded();
            lock (_urlCacheLock)
            {
                if (_resolvedUrlCache.TryGetValue(key, out entry) && !string.IsNullOrWhiteSpace(entry.Url))
                    return true;
                entry = null;
                return false;
            }
        }

        private void CacheResolvedUrl(string key, string url, Dictionary<string, string>? headers)
        {
            lock (_urlCacheLock)
            {
                _resolvedUrlCache[key] = new ResolvedUrlCacheEntry
                {
                    Url = url,
                    Headers = headers,
                    SavedAtUtc = DateTime.UtcNow
                };
                try
                {
                    Directory.CreateDirectory(UrlCacheDir);
                    // 上限裁剪：只保留最近 500 条，防止文件无限膨胀
                    Dictionary<string, ResolvedUrlCacheEntry> toSave = _resolvedUrlCache;
                    if (_resolvedUrlCache.Count > UrlCacheMaxEntries)
                    {
                        toSave = _resolvedUrlCache.OrderByDescending(kv => kv.Value.SavedAtUtc)
                            .Take(UrlCacheMaxEntries)
                            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                        foreach (var k in _resolvedUrlCache.Keys.Where(k => !toSave.ContainsKey(k)).ToList())
                            _resolvedUrlCache.Remove(k);
                    }
                    using var aes = Aes.Create();
                    aes.Key = DeriveUrlCacheKey();
                    aes.GenerateIV();
                    var plain = JsonSerializer.SerializeToUtf8Bytes(toSave);
                    using var enc = aes.CreateEncryptor();
                    var cipher = enc.TransformFinalBlock(plain, 0, plain.Length);
                    var tmp = UrlCachePath + ".tmp";
                    using (var fs = File.Create(tmp))
                    {
                        fs.Write(aes.IV, 0, 16);
                        fs.Write(cipher, 0, cipher.Length);
                    }
                    if (File.Exists(UrlCachePath)) File.Delete(UrlCachePath);
                    File.Move(tmp, UrlCachePath);
                }
                catch (Exception ex) { DiagLog.Log("UrlCache", "save failed: " + ex.Message); }
            }
        }

        private static string BuildUrlCacheKey(string sourceId, string sourceKey, object? musicInfo, string quality)
        {
            string id = "";
            if (musicInfo is IDictionary<string, object> d)
            {
                foreach (var k in new[] { "songmid", "id", "hash", "musicId", "mid" })
                {
                    if (d.TryGetValue(k, out var v) && v != null)
                    {
                        var s = Convert.ToString(v);
                        if (!string.IsNullOrWhiteSpace(s)) { id = s; break; }
                    }
                }
            }
            return $"{sourceId}|{sourceKey}|{id}|{quality}";
        }

        /// <summary>清除某曲目的已解析地址缓存（签名 URL 过期导致播放失败时调用，下次双击会重新解析）。</summary>
        public void InvalidateResolvedUrl(string sourceId, string sourceKey, object? musicInfo, string quality)
        {
            string key = BuildUrlCacheKey(sourceId, sourceKey, musicInfo, quality);
            lock (_urlCacheLock)
            {
                if (_resolvedUrlCache.Remove(key))
                    DiagLog.Log("UrlCache", $"invalidate: {sourceKey} (stale signed url)");
            }
        }

        // ----------------- 导入 / 恢复 / 删除 -----------------

        public async Task<MusicSourceInfo> ImportLocalFileAsync(string jsPath)
        {
            var info = new MusicSourceInfo
            {
                Name = Path.GetFileNameWithoutExtension(jsPath),
                SourceFilePath = jsPath
            };
            try
            {
                string code = await File.ReadAllTextAsync(jsPath).ConfigureAwait(false);
                await LoadSourceCode(info, code).ConfigureAwait(false);
                _repository.Save(info, code);
            }
            catch (Exception ex)
            {
                info.IsLoaded = false;
                info.LoadError = ex is AggregateException ae ? (ae.InnerException?.ToString() ?? ae.ToString()) : ex.ToString();
                _sources[info.Id] = info;
                SourcesChanged?.Invoke();
                throw new Exception("音源导入失败: " + info.LoadError, ex);
            }
            _sources[info.Id] = info;
            SourcesChanged?.Invoke();
            return info;
        }

        public async Task<MusicSourceInfo> ImportFromUrlAsync(string url)
        {
            using var client = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            string code = await client.GetStringAsync(url).ConfigureAwait(false);
            var info = new MusicSourceInfo { Name = url, SourceFilePath = url };
            await LoadSourceCode(info, code).ConfigureAwait(false);
            _sources[info.Id] = info;
            _repository.Save(info, code, url);
            SourcesChanged?.Invoke();
            return info;
        }

        /// <summary>启动时自动恢复所有已启用的持久化音源（运行时对象按 Id 重建）</summary>
        public async Task RestorePersistedAsync()
        {
            var stored = _repository.LoadAll();
            DiagLog.Log("LxRepo", $"RestorePersistedAsync: {stored.Count} stored source(s)");
            foreach (var s in stored)
            {
                if (!s.Enabled) continue;
                try
                {
                    var code = _repository.ReadCode(s);
                    if (string.IsNullOrWhiteSpace(code)) continue;
                    if (_sources.Keys.Contains(s.Id)) continue;
                    var info = new MusicSourceInfo
                    {
                        Id = s.Id,
                        Name = string.IsNullOrWhiteSpace(s.Name) ? s.Id : s.Name,
                        Author = s.Author,
                        Version = s.Version,
                        Description = s.Description,
                        Homepage = s.Homepage,
                        SourceFilePath = string.IsNullOrWhiteSpace(s.OriginalUrl) ? s.OriginalPath : s.OriginalUrl,
                        Enabled = s.Enabled,
                        SourceMetadata = new Dictionary<string, string>(s.SourceMetadata, StringComparer.OrdinalIgnoreCase)
                    };
                    await LoadSourceCode(info, code).ConfigureAwait(false);
                    _sources[info.Id] = info;
                    DiagLog.Log("LxRepo", $"  restored: {info.Name}, platforms={info.Platforms.Count}, isLoaded={info.IsLoaded}");
                }
                catch (Exception ex)
                {
                    DiagLog.Log("LxRepo", $"  restore failed for {s.Name}: {ex.Message}");
                }
            }
            SourcesChanged?.Invoke();
        }

        private async Task LoadSourceCode(MusicSourceInfo info, string code)
        {
            var initSw = Stopwatch.StartNew();
            DiagLog.Log("LxInit", $"[{info.Name}] LoadSourceCode started, codeLen={code.Length}");

            info.SourceCode = code;
            ParseHeaderCommentMeta(info, code);

            var runtime = new LxScriptRuntime();
            await runtime.Ready.ConfigureAwait(false);
            runtime.SetDefaultCookie(string.Join("; ", info.SourceMetadata.Values));

            var initedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            runtime.ScriptMessage += (ev, payload) =>
            {
                DiagLog.Log("LxInit", $"[{info.Name}] ScriptMessage: ev='{ev}', payloadLen={payload?.Length ?? 0}");
                if (ev == LxProtocol.EventInited)
                {
                    var changed = ApplySourceInitedJson(info, payload ?? "{}");
                    foreach (var p in info.Platforms)
                        DiagLog.Log("LxInit", $"[{info.Name}]   platform: key={p.SourceKey}, actions=[{string.Join(",", p.Actions)}], qualities=[{string.Join(",", p.Qualities)}]");
                    if (changed) initedTcs.TrySetResult(true);
                }
                else if (ev == LxProtocol.EventUpdateAlert)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(payload ?? "{}");
                        string? msg = null;
                        if (doc.RootElement.TryGetProperty("log", out var logEl) && logEl.ValueKind == JsonValueKind.String)
                            msg = logEl.GetString();
                        else if (doc.RootElement.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                            msg = tEl.GetString();
                        if (!string.IsNullOrWhiteSpace(msg)) UpdateAlertReceived?.Invoke(info, msg!);
                    }
                    catch { /* ignore */ }
                }
            };

            var scriptInfoJson = JsonSerializer.Serialize(new
            {
                name = info.Name,
                description = info.Description,
                version = info.Version,
                author = info.Author,
                homepage = info.Homepage
            });

            try
            {
                await runtime.ExecuteScriptAsync(code, scriptInfoJson, code).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                info.LoadError = "脚本执行异常：" + ex;
                info.IsLoaded = false;
                _runtimes[info.Id] = runtime;
                DiagLog.Log("LxInit", $"[{info.Name}] ExecuteScript FAILED: {ex.Message}");
                throw new InvalidOperationException(info.LoadError, ex);
            }

            // inited 等待：脚本发过 lx.request（联网初始化握手）则延长
            var deadline = LxProtocol.InitedWaitNormal;
            while (!initedTcs.Task.IsCompleted && initSw.Elapsed < deadline)
            {
                if (runtime.ScriptRequestCount > 0 && deadline < LxProtocol.InitedWaitExtended)
                {
                    deadline = LxProtocol.InitedWaitExtended;
                    DiagLog.Log("LxInit", $"[{info.Name}] script made {runtime.ScriptRequestCount} lx.request call(s), extended inited wait to 30s");
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
            initSw.Stop();

            _runtimes[info.Id] = runtime;
            DiagLog.Log("LxInit", $"[{info.Name}] init finished: elapsed={initSw.ElapsedMilliseconds}ms, platforms={info.Platforms.Count}, lxRequests={runtime.ScriptRequestCount}, inited={initedTcs.Task.IsCompleted}");

            if (info.Platforms.Count == 0 && string.IsNullOrWhiteSpace(info.LoadError))
                await TryReadFallbackSourceInfo(runtime, info).ConfigureAwait(false);

            if (string.IsNullOrEmpty(info.LoadError) && info.Platforms.Count > 0)
                info.IsLoaded = true;
            else if (info.Platforms.Count == 0)
            {
                info.DelayedLoad = true;
                info.LoadError = (info.LoadError ?? "") + "；初始化超时（已标记延迟加载，搜索时自动重试）";
            }
        }

        public void RemoveSource(string sourceId)
        {
            _repository.Remove(sourceId);
            if (_sources.Remove(sourceId) && _runtimes.Remove(sourceId, out var rt))
            {
                try { rt.Dispose(); } catch { }
            }
            SourcesChanged?.Invoke();
        }

        // ----------------- 头部注释与能力声明解析 -----------------

        private static readonly System.Text.RegularExpressions.Regex HeaderBlockRegex =
            new(@"^\s*/\*![\s\S]*?\*/", System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Text.RegularExpressions.Regex AtFieldRegex =
            new(@"@(?<k>name|description|version|Update|author|homepage|lastUpdate|md5|netease|tencent|kugou|kuwo|migu)\s+(?<v>.*)", System.Text.RegularExpressions.RegexOptions.Compiled);

        private static void ParseHeaderCommentMeta(MusicSourceInfo info, string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return;
            var m = HeaderBlockRegex.Match(code);
            if (!m.Success) return;
            foreach (var line in m.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var mm = AtFieldRegex.Match(line);
                if (!mm.Success) continue;
                var key = mm.Groups["k"].Value;
                var val = mm.Groups["v"].Value.Trim();
                switch (key)
                {
                    case "name": if (!string.IsNullOrWhiteSpace(val)) info.Name = val; break;
                    case "version": if (!string.IsNullOrWhiteSpace(val)) info.Version = val; break;
                    case "author": if (!string.IsNullOrWhiteSpace(val)) info.Author = val; break;
                    case "description": if (!string.IsNullOrWhiteSpace(val)) info.Description = val; break;
                    case "homepage": if (!string.IsNullOrWhiteSpace(val)) info.Homepage = val; break;
                    case "netease":
                    case "tencent":
                    case "kugou":
                    case "kuwo":
                    case "migu":
                        if (!string.IsNullOrWhiteSpace(val)) info.SourceMetadata[key] = val;
                        break;
                }
            }
        }

        /// <summary>应用脚本 inited 声明的 sources（经 LxProtocol 白名单过滤）</summary>
        private static bool ApplySourceInitedJson(MusicSourceInfo info, string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var el = doc.RootElement;
                if (el.ValueKind != JsonValueKind.Object) return false;

                if (el.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.False)
                {
                    info.LoadError = "脚本返回初始化失败 status=false";
                    return false;
                }

                var changed = false;
                if (el.TryGetProperty("sources", out var srcsEl) && srcsEl.ValueKind == JsonValueKind.Object)
                {
                    info.Platforms.Clear();
                    foreach (var p in srcsEl.EnumerateObject())
                    {
                        if (p.Value.ValueKind != JsonValueKind.Object) continue;
                        var platform = new MusicSourcePlatform { SourceKey = p.Name };
                        if (p.Value.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String)
                            platform.DisplayName = nm.GetString() ?? "";
                        if (p.Value.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String)
                            platform.Type = tp.GetString() ?? "music";
                        if (platform.Type != "music") continue;
                        platform.Actions = LxProtocol.FilterActions(p.Name, ReadStringCollection(p.Value, "actions"));
                        platform.Qualities = LxProtocol.FilterQualitys(p.Name, ReadStringCollection(p.Value, "qualitys"));
                        info.Platforms.Add(platform);
                        changed = true;
                    }
                }
                if (el.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(info.Name))
                    info.Name = nameEl.GetString() ?? info.Name;
                return changed;
            }
            catch { return false; }
        }

        /// <summary>读取 actions/qualitys（兼容数组与对象两种形态）</summary>
        private static IEnumerable<string> ReadStringCollection(JsonElement parent, string prop)
        {
            var result = new List<string>();
            if (!parent.TryGetProperty(prop, out var el)) return result;
            if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in el.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                        result.Add(x.GetString()!);
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in el.EnumerateObject())
                    if (IsTruthyActionValue(kv.Value)) result.Add(kv.Name);
            }
            return result;
        }

        private static bool IsTruthyActionValue(JsonElement v) => v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(v.GetString()) && v.GetString() != "false",
            JsonValueKind.Object => true,
            JsonValueKind.Array => v.GetArrayLength() > 0,
            JsonValueKind.Number => v.GetDouble() != 0,
            _ => false
        };

        /// <summary>inited 超时后的降级探测：lx.sources → SERVER_SCRIPT_CONFIG → lx.source</summary>
        private static async Task TryReadFallbackSourceInfo(LxScriptRuntime runtime, MusicSourceInfo info)
        {
            // 1) lx.sources 快照
            var sourcesJson = await runtime.EvaluateStringAsync(
                "JSON.stringify(globalThis.lx && globalThis.lx.sources ? globalThis.lx.sources : null)").ConfigureAwait(false);
            if (TryBuildPlatformsFromSnapshot(LxJson.ToClr(sourcesJson), info))
            {
                DiagLog.Log("LxInit", $"[{info.Name}] fallback probe 1/3 via lx.sources: {info.Platforms.Count} platforms");
                return;
            }

            // 2) SERVER_SCRIPT_CONFIG（LX 独家音源：有该配置视为支持 5 大平台）
            var cfgJson = await runtime.EvaluateStringAsync(
                "JSON.stringify(typeof globalThis.SERVER_SCRIPT_CONFIG !== 'undefined' ? globalThis.SERVER_SCRIPT_CONFIG : null)").ConfigureAwait(false);
            if (LxJson.ToClr(cfgJson) is IDictionary<string, object?> cfgDict && cfgDict.Count > 0)
            {
                AddDefaultFivePlatforms(info);
                DiagLog.Log("LxInit", $"[{info.Name}] fallback probe 2/3 via SERVER_SCRIPT_CONFIG: default 5 platforms");
                return;
            }

            // 3) lx.source 老式元数据
            var srcJson = await runtime.EvaluateStringAsync(
                "JSON.stringify(globalThis.lx && globalThis.lx.source ? globalThis.lx.source : null)").ConfigureAwait(false);
            if (LxJson.ToClr(srcJson) is IDictionary<string, object?> src)
            {
                var hasMeta = false;
                if (src.TryGetValue("name", out var nm) && !string.IsNullOrWhiteSpace(Convert.ToString(nm)))
                { info.Name = Convert.ToString(nm)!; hasMeta = true; }
                if (src.TryGetValue("author", out var au)) info.Author = Convert.ToString(au) ?? "";
                if (src.TryGetValue("version", out var vs)) info.Version = Convert.ToString(vs) ?? "";
                if (src.TryGetValue("description", out var de)) info.Description = Convert.ToString(de) ?? "";
                if (src.TryGetValue("sources", out var snap) && TryBuildPlatformsFromSnapshot(snap, info))
                {
                    DiagLog.Log("LxInit", $"[{info.Name}] fallback probe 3/3 via lx.source.sources: {info.Platforms.Count} platforms");
                    return;
                }
                if (hasMeta)
                {
                    AddDefaultFivePlatforms(info);
                    DiagLog.Log("LxInit", $"[{info.Name}] fallback probe 3/3 via lx.source meta: default 5 platforms");
                    return;
                }
            }

            DiagLog.Log("LxInit", $"[{info.Name}] fallback probes all failed");
        }

        private static bool TryBuildPlatformsFromSnapshot(object? snapshot, MusicSourceInfo info)
        {
            if (snapshot is not IDictionary<string, object?> dict || dict.Count == 0) return false;
            var platforms = new List<MusicSourcePlatform>();
            foreach (var kv in dict)
            {
                if (kv.Value is not IDictionary<string, object?> pd) continue;
                var platform = new MusicSourcePlatform { SourceKey = kv.Key };
                if (pd.TryGetValue("name", out var nm)) platform.DisplayName = Convert.ToString(nm) ?? "";
                if (pd.TryGetValue("type", out var tp)) platform.Type = Convert.ToString(tp) ?? "music";
                platform.Actions = LxProtocol.FilterActions(kv.Key, ReadObjStrList(pd, "actions"));
                platform.Qualities = LxProtocol.FilterQualitys(kv.Key, ReadObjStrList(pd, "qualitys"));
                platforms.Add(platform);
            }
            if (platforms.Count == 0) return false;
            info.Platforms.Clear();
            info.Platforms.AddRange(platforms);
            return true;
        }

        private static IEnumerable<string> ReadObjStrList(IDictionary<string, object?> dict, string key)
        {
            var r = new List<string>();
            if (!dict.TryGetValue(key, out var v) || v == null) return r;
            if (v is IEnumerable<object> en)
            {
                foreach (var item in en)
                {
                    var s = Convert.ToString(item);
                    if (!string.IsNullOrWhiteSpace(s)) r.Add(s!);
                }
            }
            else if (v is IDictionary<string, object?> d2)
            {
                foreach (var kv in d2)
                    if (kv.Value is bool b && b) r.Add(kv.Key);
                    else if (kv.Value is string s && !string.IsNullOrWhiteSpace(s) && s != "false") r.Add(kv.Key);
                    else if (kv.Value != null) r.Add(kv.Key);
            }
            return r;
        }

        /// <summary>默认 5 平台兜底</summary>
        private static void AddDefaultFivePlatforms(MusicSourceInfo info)
        {
            var defaults = new[]
            {
                new { Key = "wy", Name = "网易云音乐" },
                new { Key = "tx", Name = "QQ音乐" },
                new { Key = "kw", Name = "酷我音乐" },
                new { Key = "kg", Name = "酷狗音乐" },
                new { Key = "mg", Name = "咪咕音乐" },
            };
            foreach (var d in defaults)
            {
                if (info.Platforms.Any(p => p.SourceKey == d.Key)) continue;
                info.Platforms.Add(new MusicSourcePlatform
                {
                    SourceKey = d.Key,
                    DisplayName = d.Name,
                    Actions = new List<string> { "musicUrl", "lyric", "pic" },
                    Qualities = new List<string>(LxProtocol.SupportQualitys[d.Key])
                });
            }
        }

        // ----------------- 搜索 -----------------

        public async Task<List<OnlineMusicItem>> SearchAsync(string sourceId, string sourceKey, string keyword, int page = 1, int limit = 50, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(sourceKey) || string.IsNullOrWhiteSpace(keyword))
                return new List<OnlineMusicItem>();
            if (!_runtimes.TryGetValue(sourceId, out var runtime) || !_sources.TryGetValue(sourceId, out var info))
                return new List<OnlineMusicItem>();

            // 延迟加载重试
            if (!info.IsLoaded && info.DelayedLoad)
            {
                if (info.Platforms.Count == 0)
                    await TryReadFallbackSourceInfo(runtime, info).ConfigureAwait(false);
                if (info.Platforms.Count > 0)
                {
                    info.IsLoaded = true;
                    info.DelayedLoad = false;
                    info.LoadError = "";
                    SourcesChanged?.Invoke();
                }
            }

            var ctx = new SearchContext
            {
                Runtime = runtime,
                Source = info,
                SourceKey = sourceKey,
                Keyword = keyword,
                Page = page,
                Limit = limit
            };

            List<OnlineMusicItem> resultList = new();
            foreach (var provider in _searchProviders)
            {
                try
                {
                    var r = await provider.SearchAsync(ctx, ct).ConfigureAwait(false);
                    if (r != null && r.Count > 0) { resultList = r; break; }
                }
                catch (Exception ex) { Debug.WriteLine($"[LxSearch] provider {provider.GetType().Name} failed: {ex.Message}"); }
            }

            // 统一补齐 musicInfo 标准字段（hash/songmid/albumId 等），否则 musicUrl 解析失败
            LxMusicInfoAdapter.Apply(resultList);
            return resultList;
        }

        public async Task<List<OnlineMusicItem>> SearchAllAsync(string keyword, int page = 1, int limit = 20)
        {
            var result = new List<OnlineMusicItem>();
            foreach (var srcId in _sources.Keys.ToList())
            {
                if (!_sources.TryGetValue(srcId, out var src) || !src.IsLoaded) continue;
                foreach (var plat in src.Platforms)
                {
                    try
                    {
                        var list = await SearchAsync(srcId, plat.SourceKey, keyword, page, limit).ConfigureAwait(false);
                        result.AddRange(list);
                    }
                    catch { /* skip */ }
                }
            }
            return result;
        }

        // ----------------- 播放链解析：musicUrl 优先，pic/lyric 异步补全 -----------------

        /// <summary>
        /// 获取音乐直链：musicUrl 调用必须先于 lyric/pic（脚本内部缓存依赖）。
        /// 1. 音质降档重试；2. headers 透传；3. pic/lyric 异步补全不阻塞播放。
        /// </summary>
        public async Task<(string url, Dictionary<string, string>? headers, string? lyric, string? cover)> GetMusicUrlAsync(
            string sourceId, string sourceKey, object? musicInfo, string quality, CancellationToken ct = default)
        {
            // 音源被重新导入后 Id 会变化，持久化的在线曲目仍指向旧 Id：这里映射到当前可用音源
            string lookupId = ResolveSourceId(sourceId, sourceKey);
            if (!_sources.TryGetValue(lookupId, out var srcInfo))
                return ("", null, null, null);

            var platform = srcInfo.Platforms.FirstOrDefault(p => p.SourceKey == sourceKey);
            // 缓存键沿用调用方 Id（曲目自身的 Id），保证失效清理能命中同一项
            string urlCacheKey = BuildUrlCacheKey(sourceId, sourceKey, musicInfo, quality);

            // 已解析地址缓存命中：直接秒出地址（跳过脚本解析与运行时重建），元数据照常后台补全
            if (TryGetCachedUrl(urlCacheKey, out var cached))
            {
                DiagLog.Log("UrlCache", $"hit: {sourceKey} -> direct play (no script resolve)");
                if (_runtimes.TryGetValue(lookupId, out var cachedRuntime))
                    StartMetadataCompletion(sourceId, sourceKey, musicInfo, cachedRuntime, platform, quality);
                return (cached!.Url, cached.Headers, null, null);
            }

            // 假音频负缓存：本平台上次解析已被实锤为"提示音"，跳过本平台解析，
            // 返回空让上层走跨平台换源（避免再次拿到同一段提示音并缓存）
            if (_fakeAudioKeys.ContainsKey(urlCacheKey))
            {
                DiagLog.Log("UrlCache", $"fake-audio marked: {sourceKey} -> skip same-platform resolve");
                return ("", null, null, null);
            }

            string? usedUrl = null;
            string usedQuality = quality;
            Dictionary<string, string>? scriptHeaders = null;
            string? inlineLyric = null, inlineCover = null;
            LxScriptRuntime? runtime = null;

            // 最多两次脚本尝试：每次解析前重建运行时（星海类脚本的授权 token 只在加载时生成且短时有效），
            // 第二次尝试前等待 1s，用于规避后端 503 限流。
            for (int attempt = 0; attempt < 2 && usedUrl == null; attempt++)
            {
                if (attempt > 0) await Task.Delay(1000).ConfigureAwait(false);

                runtime = await RebuildRuntimeAsync(lookupId, srcInfo, force: attempt > 0).ConfigureAwait(false);
                if (runtime == null) break;

                platform = srcInfo.Platforms.FirstOrDefault(p => p.SourceKey == sourceKey) ?? platform;
                var qualityCandidates = BuildQualityCandidates(quality, platform);
                usedQuality = qualityCandidates[0];

                foreach (var q in qualityCandidates)
                {
                    var infoJson = LxJson.FromClr(new Dictionary<string, object?>
                    {
                        ["musicInfo"] = musicInfo ?? new Dictionary<string, object>(),
                        ["type"] = q
                    });
                    var sw = Stopwatch.StartNew();
                    var r = await runtime.EmitRequestAsync(sourceKey, LxProtocol.ActionMusicUrl, infoJson, LxProtocol.RequestTimeout, ct).ConfigureAwait(false);
                    sw.Stop();
                    var u = ExtractMusicUrl(r);
                    DiagLog.Log("LxRequest", $"action=musicUrl, source={sourceKey}, quality={q}, attempt={attempt + 1}, elapsed={sw.ElapsedMilliseconds}ms, url={(u == null ? "null" : "ok")}");
                    if (u != null)
                    {
                        usedUrl = u;
                        usedQuality = q;
                        scriptHeaders = ExtractHeaders(r);
                        (inlineLyric, inlineCover) = ExtractInlineLyricCover(r);
                        break;
                    }
                }
            }

            // 扩展模块提供的直链兜底（用户未安装带 musicUrl 动作的扩展时为空）
            if (usedUrl == null)
            {
                var sdkUrl = await LxExtensionManager.Instance.GetPlaybackUrlAsync(sourceKey, musicInfo as IDictionary<string, object>, quality, CancellationToken.None).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(sdkUrl))
                {
                    usedUrl = sdkUrl;
                    usedQuality = quality;
                    scriptHeaders = null;
                    DiagLog.Log("LxRequest", $"action=musicUrl, source={sourceKey}, platform SDK fallback ok");
                }
            }

            if (runtime == null && _runtimes.TryGetValue(lookupId, out var rt))
                runtime = rt;

            // pic/lyric 独立后台任务异步补全（各 8 秒超时），完成后发事件刷新 UI
            if (runtime != null)
                StartMetadataCompletion(sourceId, sourceKey, musicInfo, runtime, platform, usedQuality);

            if (usedUrl == null)
            {
                DiagLog.Log("LxRequest", $"action=musicUrl, source={sourceKey}, all fallbacks failed -> extension direct");
                var (directUrl, directLyric, directCover) = await LxExtensionManager.Instance.GetDirectMusicUrlAsync(
                    sourceKey, musicInfo as IDictionary<string, object>, quality, CancellationToken.None).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(directUrl))
                    CacheResolvedUrl(urlCacheKey, directUrl, null);
                return (directUrl, null, inlineLyric ?? directLyric, inlineCover ?? directCover);
            }

            CacheResolvedUrl(urlCacheKey, usedUrl, scriptHeaders);
            return (usedUrl, scriptHeaders, inlineLyric, inlineCover);
        }

        /// <summary>
        /// 播放解析（含跨平台自动换源）：当前平台无有效直链时，依次在其他平台按"歌名+歌手"搜索匹配同一首歌，
        /// 找到可用直链即返回，并通过 <paramref name="onHint"/> 输出"尝试切换其他来源"提示。
        /// </summary>
        public async Task<(string url, Dictionary<string, string>? headers, string? lyric, string? cover, string? switchedKey)> ResolveWithSwitchAsync(
            string sourceId, string sourceKey, string title, string artist, int durationSeconds,
            object? musicInfo, string quality, Action<string>? onHint, CancellationToken ct = default)
        {
            var (url, headers, lyric, cover) = await GetMusicUrlAsync(sourceId, sourceKey, musicInfo, quality, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(url))
                return (url, headers, lyric, cover, null);

            // 同上：旧 Id 映射到当前可用音源，否则换源分支会被直接跳过
            string lookupId = ResolveSourceId(sourceId, sourceKey);
            if (!_sources.TryGetValue(lookupId, out var src) || src.Platforms.Count <= 1 || string.IsNullOrWhiteSpace(title))
                return ("", null, lyric, cover, null);

            // 重建一次运行时刷新 token，供所有候选平台共用（避免每个平台各重建一次）
            var runtime = await RebuildRuntimeAsync(lookupId, src, force: false).ConfigureAwait(false);
            string cacheKey = BuildUrlCacheKey(sourceId, sourceKey, musicInfo, quality);
            var keyword = string.IsNullOrWhiteSpace(artist) ? title : $"{title} {artist}";

            foreach (var p in src.Platforms.Where(p => p.SourceKey != sourceKey))
            {
                if (ct.IsCancellationRequested) break;
                onHint?.Invoke("尝试切换其他来源");
                List<OnlineMusicItem> items;
                try { items = await SearchAsync(lookupId, p.SourceKey, keyword, 1, 20, ct).ConfigureAwait(false); }
                catch { continue; }
                var match = items.FirstOrDefault(i => IsSameSong(i, title, artist, durationSeconds));
                if (match == null) continue;

                var (altUrl, altHeaders) = await ResolveOnPlatformAsync(runtime, p.SourceKey, match.RawMusicInfo, quality, p, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(altUrl)) continue;

                // 歌词/封面由新平台提供，保证与音频一致
                string? altLyric = null, altCover = match.PicUrl;
                try
                {
                    var (l, c) = await LxExtensionManager.Instance.GetMetadataAsync(p.SourceKey, match.RawMusicInfo as IDictionary<string, object>, ct).ConfigureAwait(false);
                    altLyric = l;
                    if (!string.IsNullOrWhiteSpace(c)) altCover = c;
                }
                catch { /* 元数据失败不影响播放 */ }

                CacheResolvedUrl(cacheKey, altUrl, altHeaders);
                DiagLog.Log("Resolver", $"switched {sourceKey} -> {p.SourceKey}: {match.Title} - {match.Artist}, url_len={altUrl.Length}");
                return (altUrl, altHeaders, altLyric ?? lyric, altCover ?? cover, p.SourceKey);
            }

            return ("", null, lyric, cover, null);
        }

        /// <summary>在指定平台解析单个候选歌曲的直链：脚本（最多 2 个音质）→ 平台 SDK。</summary>
        private async Task<(string url, Dictionary<string, string>? headers)> ResolveOnPlatformAsync(
            LxScriptRuntime? runtime, string sourceKey, object? musicInfo, string quality, MusicSourcePlatform? platform, CancellationToken ct = default)
        {
            if (runtime != null)
            {
                var qualityCandidates = BuildQualityCandidates(quality, platform);
                foreach (var q in qualityCandidates.Take(2))
                {
                    if (ct.IsCancellationRequested) return ("", null);
                    var infoJson = LxJson.FromClr(new Dictionary<string, object?>
                    {
                        ["musicInfo"] = musicInfo ?? new Dictionary<string, object>(),
                        ["type"] = q
                    });
                    var r = await runtime.EmitRequestAsync(sourceKey, LxProtocol.ActionMusicUrl, infoJson, LxProtocol.RequestTimeout, ct).ConfigureAwait(false);
                    var u = ExtractMusicUrl(r);
                    if (u != null) return (u, ExtractHeaders(r));
                }
            }
            var sdkUrl = await LxExtensionManager.Instance.GetPlaybackUrlAsync(sourceKey, musicInfo as IDictionary<string, object>, quality, ct).ConfigureAwait(false);
            return (sdkUrl ?? "", null);
        }

        /// <summary>判断搜索结果是否为同一首歌：歌名包含关系 + 歌手任一项匹配 + 时长近似。</summary>
        private static bool IsSameSong(OnlineMusicItem c, string title, string artist, int durationSeconds)
        {
            static string Norm(string? s)
            {
                if (string.IsNullOrEmpty(s)) return "";
                var sb = new System.Text.StringBuilder();
                foreach (var ch in s)
                    if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
                return sb.ToString();
            }

            var nt = Norm(title);
            var ct = Norm(c.Title);
            if (nt.Length == 0 || ct.Length == 0) return false;
            if (!ct.Contains(nt) && !nt.Contains(ct)) return false;

            var na = Norm(artist);
            if (na.Length > 0)
            {
                var ca = Norm(c.Artist);
                bool artistOk = ca.Contains(na) || na.Contains(ca);
                if (!artistOk)
                {
                    // 多歌手：任一项命中即可
                    foreach (var a in artist.Split(new[] { '/', '、', ',', '&', ';', '；', '，' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var n = Norm(a);
                        if (n.Length > 0 && ca.Contains(n)) { artistOk = true; break; }
                    }
                }
                if (!artistOk) return false;
            }

            if (durationSeconds > 0 && c.DurationSeconds > 0 && Math.Abs(c.DurationSeconds - durationSeconds) > 10)
                return false;
            return true;
        }

        /// <summary>
        /// 音源重新导入后 Id 会变化（Id 是导入时生成的随机 Guid），而持久化的在线曲目仍带着旧 Id。
        /// 旧 Id 不存在时按「平台归属」映射到当前已加载的音源，避免整批旧曲目无法解析。
        /// </summary>
        private string ResolveSourceId(string sourceId, string sourceKey)
        {
            if (!string.IsNullOrEmpty(sourceId) && _sources.ContainsKey(sourceId)) return sourceId;

            var candidates = _sources.Values
                .Where(s => s.Enabled && s.Platforms.Any(p => p.SourceKey == sourceKey))
                .OrderByDescending(s => s.IsLoaded)
                .ToList();
            var pick = candidates.FirstOrDefault();
            // 平台也不匹配时退到任意启用音源
            pick ??= _sources.Values.FirstOrDefault(s => s.Enabled);
            if (pick == null) return sourceId;

            DiagLog.Log("Resolver", $"stale sourceId '{sourceId}' -> '{pick.Id}' ({pick.Name}) for platform {sourceKey}");
            return pick.Id;
        }

        /// <summary>
        /// 取得音源运行时：健康实例直接复用（不再每首歌重新执行脚本、重新等 inited）；
        /// 只有缓存未命中后的重试、或运行时已超时/故障时才真正重建。
        /// 同一音源并发播放时串行化；重建失败则回退到旧运行时。
        /// </summary>
        private async Task<LxScriptRuntime?> RebuildRuntimeAsync(string sourceId, MusicSourceInfo info, bool force)
        {
            if (!force && _runtimes.TryGetValue(sourceId, out var reusable) && !reusable.IsFaulted)
                return reusable;

            var code = info.SourceCode;
            if (string.IsNullOrWhiteSpace(code))
                return _runtimes.TryGetValue(sourceId, out var existing) && !existing.IsFaulted ? existing : null;

            var gate = _rebuildLocks.GetOrAdd(sourceId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // 等锁期间别的调用可能已经建好健康运行时，直接复用，避免重复执行脚本。
                if (!force && _runtimes.TryGetValue(sourceId, out var ready) && !ready.IsFaulted)
                    return ready;

                LxScriptRuntime? old = _runtimes.TryGetValue(sourceId, out var prior) ? prior : null;
                var sw = Stopwatch.StartNew();
                try
                {
                    await LoadSourceCode(info, code).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    DiagLog.Log("LxInit", $"[{info.Name}] rebuild failed: {ex.Message}");
                    if (old != null) _runtimes[sourceId] = old;
                    else _runtimes.Remove(sourceId);
                    return old;
                }

                if (_runtimes.TryGetValue(sourceId, out var fresh) && fresh != old)
                {
                    if (old != null) { try { old.Dispose(); } catch { } }
                    DiagLog.Log("LxInit", $"[{info.Name}] runtime rebuilt in {sw.ElapsedMilliseconds}ms (token refreshed)");
                    return fresh;
                }
                return old;
            }
            finally { gate.Release(); }
        }

        /// <summary>pic/lyric 后台补全：脚本动作优先，公共 API 补缺，最后发 MetadataCompleted</summary>
        private void StartMetadataCompletion(string sourceId, string sourceKey, object? musicInfo,
            LxScriptRuntime runtime, MusicSourcePlatform? platform, string usedQuality)
        {
            _ = Task.Run(async () =>
            {
                string? lyric = null, cover = null;

                if (platform?.Actions.Contains(LxProtocol.ActionPic, StringComparer.OrdinalIgnoreCase) == true)
                {
                    try
                    {
                        var infoJson = LxJson.FromClr(new Dictionary<string, object?>
                        {
                            ["musicInfo"] = musicInfo ?? new Dictionary<string, object>(),
                            ["type"] = string.IsNullOrWhiteSpace(usedQuality) ? "128k" : usedQuality
                        });
                        var r = await runtime.EmitRequestAsync(sourceKey, LxProtocol.ActionPic, infoJson, LxProtocol.MetadataTimeout).ConfigureAwait(false);
                        cover = LxProtocol.ValidateUrl(ExtractString(r, "url", "pic", "picture", "coverUrl", "picUrl"));
                        DiagLog.Log("LxRequest", $"action=pic, source={sourceKey}, {(cover == null ? "null" : "ok")}");
                    }
                    catch (Exception ex) { DiagLog.Log("LxRequest", $"action=pic, source={sourceKey}, error: {ex.Message}"); }
                }

                if (platform?.Actions.Contains(LxProtocol.ActionLyric, StringComparer.OrdinalIgnoreCase) == true)
                {
                    try
                    {
                        var infoJson = LxJson.FromClr(new Dictionary<string, object?>
                        {
                            ["musicInfo"] = musicInfo ?? new Dictionary<string, object>()
                        });
                        var r = await runtime.EmitRequestAsync(sourceKey, LxProtocol.ActionLyric, infoJson, LxProtocol.MetadataTimeout).ConfigureAwait(false);
                        lyric = ExtractLyric(r);
                        DiagLog.Log("LxRequest", $"action=lyric, source={sourceKey}, len={lyric?.Length ?? 0}");
                    }
                    catch (Exception ex) { DiagLog.Log("LxRequest", $"action=lyric, source={sourceKey}, error: {ex.Message}"); }
                }

                if (string.IsNullOrWhiteSpace(lyric) || string.IsNullOrWhiteSpace(cover))
                {
                    try
                    {
                        var (pubLyric, pubCover) = await LxExtensionManager.Instance.GetMetadataAsync(sourceKey, musicInfo as IDictionary<string, object>, CancellationToken.None).ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(lyric)) lyric = pubLyric;
                        if (string.IsNullOrWhiteSpace(cover)) cover = pubCover;
                    }
                    catch { /* ignore */ }
                }

                if (!string.IsNullOrWhiteSpace(lyric) || !string.IsNullOrWhiteSpace(cover))
                {
                    try { MetadataCompleted?.Invoke(sourceId, sourceKey, musicInfo, lyric, cover); }
                    catch (Exception ex) { Debug.WriteLine($"[LxUrl] MetadataCompleted handler error: {ex.Message}"); }
                }
            });
        }

        /// <summary>兼容外部调用：通过 sourceId + musicId 取 URL（构造最小 musicInfo）</summary>
        public async Task<(string url, Dictionary<string, string>? headers)> GetMusicUrlAsync(string sourceId, string musicId, string quality = "standard")
        {
            var (url, headers, _, _) = await GetMusicUrlAsync(sourceId, "wy",
                new Dictionary<string, object> { ["id"] = musicId }, quality).ConfigureAwait(false);
            return (url, headers);
        }

        public async Task<string> GetLyricAsync(string sourceId, string sourceKey, object? musicInfo)
        {
            string? lyric = null;
            if (_runtimes.TryGetValue(sourceId, out var runtime))
            {
                var infoJson = LxJson.FromClr(new Dictionary<string, object?>
                {
                    ["musicInfo"] = musicInfo ?? new Dictionary<string, object>()
                });
                var r = await runtime.EmitRequestAsync(sourceKey, LxProtocol.ActionLyric, infoJson, LxProtocol.RequestTimeout).ConfigureAwait(false);
                lyric = ExtractLyric(r);
            }

            if (string.IsNullOrWhiteSpace(lyric))
            {
                try
                {
                    var (pubLyric, _) = await LxExtensionManager.Instance.GetMetadataAsync(sourceKey, musicInfo as IDictionary<string, object>, CancellationToken.None).ConfigureAwait(false);
                    lyric = pubLyric;
                }
                catch { /* ignore */ }
            }
            return lyric ?? "";
        }

        public async Task<string> GetPictureAsync(string sourceId, string sourceKey, object? musicInfo)
        {
            string? cover = null;
            if (_runtimes.TryGetValue(sourceId, out var runtime))
            {
                var infoJson = LxJson.FromClr(new Dictionary<string, object?>
                {
                    ["musicInfo"] = musicInfo ?? new Dictionary<string, object>()
                });
                var r = await runtime.EmitRequestAsync(sourceKey, LxProtocol.ActionPic, infoJson, LxProtocol.RequestTimeout).ConfigureAwait(false);
                cover = LxProtocol.ValidateUrl(ExtractString(r, "url", "pic", "picture", "cover", "coverUrl", "picUrl"));
            }

            if (string.IsNullOrWhiteSpace(cover))
            {
                try
                {
                    var (_, pubCover) = await LxExtensionManager.Instance.GetMetadataAsync(sourceKey, musicInfo as IDictionary<string, object>, CancellationToken.None).ConfigureAwait(false);
                    cover = pubCover;
                }
                catch { /* ignore */ }
            }
            return cover ?? "";
        }

        // ----------------- 音质降档与响应提取 -----------------

        private static List<string> BuildQualityCandidates(string? quality, MusicSourcePlatform? platform)
        {
            var q = (quality ?? "").Trim();
            if (string.IsNullOrWhiteSpace(q)) q = "128k";
            var chain = new List<string>();
            void Add(string x)
            {
                if (!string.IsNullOrWhiteSpace(x) && !chain.Contains(x, StringComparer.OrdinalIgnoreCase)) chain.Add(x);
            }
            Add(q);
            var cur = q.ToLowerInvariant();
            while (true)
            {
                var down = DowngradeQuality(cur);
                if (down == null) break;
                Add(down);
                cur = down;
            }
            if (platform != null && platform.Qualities.Count > 0)
            {
                // 对齐 LX 的回退策略：请求音质 → 逐级降级 → 其余声明音质兜底（全量遍历）
                var supported = chain.Where(c => platform.Qualities.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
                var extras = platform.Qualities.Where(pq => !chain.Contains(pq, StringComparer.OrdinalIgnoreCase)).ToList();
                var unsupported = chain.Where(c => !platform.Qualities.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
                if (supported.Count > 0) return supported.Concat(extras).Concat(unsupported).ToList();
                return extras.Concat(chain).ToList();
            }
            return chain;
        }

        private static string? DowngradeQuality(string q) => q switch
        {
            "standard" or "128k" => null,
            "192k" or "320k" => "128k",
            "flac" or "lossless" => "320k",
            "hires" or "flac24bit" or "atmos" or "atmos_plus" or "master" or "jymaster" or "sky" or "jyeffect" or "dongjing" or "smart" => "flac",
            _ => null
        };

        /// <summary>提取并校验音乐 URL（官方校验 + 社区脚本常见的 {url}/{data.url}/{body.url} 宽容形态）</summary>
        private static string? ExtractMusicUrl(object? result)
        {
            if (result is string s) return LxProtocol.ValidateUrl(s);
            if (result is IDictionary<string, object> obj)
            {
                var url = ReadStr(obj, "url", "musicUrl", "uri");
                if (string.IsNullOrWhiteSpace(url) && obj.TryGetValue("data", out var dv) && dv is IDictionary<string, object> d)
                    url = ReadStr(d, "url", "musicUrl", "uri");
                if (string.IsNullOrWhiteSpace(url) && obj.TryGetValue("body", out var bv) && bv is IDictionary<string, object> b)
                    url = ReadStr(b, "url", "musicUrl", "uri");
                return LxProtocol.ValidateUrl(url);
            }
            return null;
        }

        private static Dictionary<string, string>? ExtractHeaders(object? result)
        {
            if (result is IDictionary<string, object> obj && obj.TryGetValue("headers", out var hv) && hv is IDictionary<string, object> hd)
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in hd)
                    if (kv.Value != null && !string.IsNullOrWhiteSpace(Convert.ToString(kv.Value)))
                        headers[kv.Key] = Convert.ToString(kv.Value)!;
                return headers.Count == 0 ? null : headers;
            }
            return null;
        }

        private static (string? lyric, string? cover) ExtractInlineLyricCover(object? result)
        {
            if (result is IDictionary<string, object> obj)
            {
                var lyric = ReadStr(obj, "lyric", "lrc", "lyricContent", "lyrics");
                var cover = ReadStr(obj, "cover", "pic", "picture", "coverUrl", "picUrl");
                return (lyric, cover);
            }
            return (null, null);
        }

        /// <summary>提取歌词（官方 lyric 响应为 {lyric, tlyric?, rlyric?, lxlyric?}；宽容接受纯字符串/URL 包装）</summary>
        private static string? ExtractLyric(object? result)
        {
            if (result is string s)
                return string.IsNullOrWhiteSpace(s) || s.Length > LxProtocol.MaxLyricLength ? null : s;
            if (result is IDictionary<string, object> obj)
            {
                // 词级增强歌词（lxlyric）优先：含逐字时间，普通 lyric 只有行级时间。
                // 仅当确认能解析出词段时才采用，避免个别源的不标准 XML 导致歌词丢失。
                if (TryWordSynced(obj, out var synced)) return synced;
                var l = ReadStr(obj, "lyric", "lrc", "content", "text");
                if (!string.IsNullOrWhiteSpace(l)) return l;
                if (obj.TryGetValue("data", out var d) && d is IDictionary<string, object> dd)
                {
                    if (TryWordSynced(dd, out var synced2)) return synced2;
                    return ReadStr(dd, "lyric", "lrc", "content", "url");
                }
            }
            return null;
        }

        /// <summary>读取并验证词级歌词字段（lxlyric 等）：只有确实解析出逐字词段才返回。</summary>
        private static bool TryWordSynced(IDictionary<string, object> obj, out string? value)
        {
            value = null;
            var raw = ReadStr(obj, "lxlyric", "enhancedLyric", "wordLyric");
            if (string.IsNullOrWhiteSpace(raw)) return false;
            try
            {
                var lines = LrcParser.Parse(raw);
                if (lines.Count == 0 || !lines.Any(l => l.HasSegments)) return false;
                value = raw;
                return true;
            }
            catch { return false; }
        }

        private static string? ExtractString(object? result, params string[] keys)
        {
            if (result == null) return null;
            if (result is string s) return string.IsNullOrWhiteSpace(s) ? null : s;
            if (result is IDictionary<string, object> obj) return ReadStr(obj, keys);
            return null;
        }

        private static string? ReadStr(IDictionary<string, object> obj, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (!obj.TryGetValue(k, out var v) || v == null) continue;
                try
                {
                    var s = Convert.ToString(v);
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
                catch { /* skip */ }
            }
            return null;
        }
    }

    /// <summary>把 JsonElement 松散地反序列化成 Dictionary/object（持久化 RawMusicInfo 用）</summary>
    public sealed class FlexibleObjectJsonConverter : System.Text.Json.Serialization.JsonConverter<object>
    {
        public override object? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.Null: return null;
                case JsonTokenType.True: return true;
                case JsonTokenType.False: return false;
                case JsonTokenType.Number:
                    if (reader.TryGetInt64(out var l)) return l;
                    if (reader.TryGetInt32(out var i)) return i;
                    return reader.GetDouble();
                case JsonTokenType.String:
                    return reader.GetString();
                case JsonTokenType.StartArray:
                    {
                        var list = new List<object?>();
                        while (reader.Read())
                        {
                            if (reader.TokenType == JsonTokenType.EndArray) break;
                            list.Add(Read(ref reader, typeof(object), options));
                        }
                        return list.ToArray();
                    }
                case JsonTokenType.StartObject:
                    {
                        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                        while (reader.Read())
                        {
                            if (reader.TokenType == JsonTokenType.EndObject) break;
                            if (reader.TokenType != JsonTokenType.PropertyName) continue;
                            var key = reader.GetString() ?? "";
                            reader.Read();
                            dict[key] = Read(ref reader, typeof(object), options);
                        }
                        return dict;
                    }
            }
            return null;
        }

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            JsonSerializer.Serialize(writer, value, value?.GetType() ?? typeof(object), options);
        }
    }
}
