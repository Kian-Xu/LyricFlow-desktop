using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// metadata 扩展的 JS 运行时：复用音源脚本沙箱（lx.request / 定时器 / 编码工具），
    /// 脚本注册 lx.on('request') 后按 action 分发；宿主不内置任何平台接口。
    ///   入参 { sourceKey, musicInfo }
    ///   metadata 返回 { lyric, cover }
    ///   musicUrl 返回 { url, headers } 或 URL 字符串
    /// </summary>
    internal sealed class ExtensionMetadataProvider : IDisposable
    {
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(12);

        private readonly LxScriptRuntime _runtime = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly string _entryPath;
        private readonly string _name;
        private bool _loaded;

        public ExtensionMetadataProvider(string entryPath, string name)
        {
            _entryPath = entryPath;
            _name = name;
        }

        private async Task EnsureLoadedAsync()
        {
            if (_loaded) return;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_loaded) return;
                var code = await File.ReadAllTextAsync(_entryPath).ConfigureAwait(false);
                var infoJson = LxJson.FromClr(new Dictionary<string, object?>
                {
                    ["name"] = _name,
                    ["type"] = "metadata"
                });
                await _runtime.ExecuteScriptAsync(code, infoJson).ConfigureAwait(false);
                if (!await _runtime.HasRequestHandlerAsync().ConfigureAwait(false))
                    DiagLog.Log("Extensions", $"metadata 扩展未注册 lx.on('request')：{_entryPath}");
                _loaded = true;
            }
            catch (Exception ex)
            {
                DiagLog.Log("Extensions", $"metadata 扩展加载失败 {_entryPath}: {ex.Message}");
                _loaded = true; // 失败也不再重试，避免每次播放都重复报错
            }
            finally { _gate.Release(); }
        }

        public async Task<(string? lyric, string? cover)> GetMetadataAsync(
            string sourceKey, IDictionary<string, object> musicInfo, CancellationToken ct)
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
            var payload = LxJson.FromClr(new Dictionary<string, object?>
            {
                ["sourceKey"] = sourceKey,
                ["musicInfo"] = musicInfo
            });
            var r = await _runtime.EmitRequestAsync("extension", "metadata", payload, CallTimeout).ConfigureAwait(false);
            if (r is string s) return (string.IsNullOrWhiteSpace(s) ? null : s, null);
            if (r is IDictionary<string, object?> d)
                return (Str(d, "lyric", "lrc"), Str(d, "cover", "pic", "picture", "coverUrl", "picUrl"));
            return (null, null);
        }

        public async Task<object?> GetSearchAsync(
            string sourceKey, string keyword, int page, int limit, CancellationToken ct)
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
            var payload = LxJson.FromClr(new Dictionary<string, object?>
            {
                ["sourceKey"] = sourceKey,
                ["keyword"] = keyword,
                ["page"] = page,
                ["limit"] = limit
            });
            return await _runtime.EmitRequestAsync("extension", "search", payload, CallTimeout).ConfigureAwait(false);
        }

        public async Task<(string? url, Dictionary<string, string>? headers)> GetMusicUrlAsync(
            string sourceKey, IDictionary<string, object> musicInfo, string quality, CancellationToken ct)
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
            var payload = LxJson.FromClr(new Dictionary<string, object?>
            {
                ["sourceKey"] = sourceKey,
                ["musicInfo"] = musicInfo,
                ["quality"] = quality
            });
            var r = await _runtime.EmitRequestAsync("extension", "musicUrl", payload, CallTimeout).ConfigureAwait(false);
            if (r is string s) return (LxProtocol.ValidateUrl(s), null);
            if (r is IDictionary<string, object?> d)
            {
                var url = LxProtocol.ValidateUrl(Str(d, "url", "musicUrl"));
                return (url, Headers(d));
            }
            return (null, null);
        }

        private static Dictionary<string, string>? Headers(IDictionary<string, object?> d)
        {
            if (!d.TryGetValue("headers", out var h) || h is not IDictionary<string, object?> hd) return null;
            var r = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in hd)
            {
                var v = Convert.ToString(kv.Value);
                if (!string.IsNullOrWhiteSpace(v)) r[kv.Key] = v!;
            }
            return r.Count > 0 ? r : null;
        }

        private static string? Str(IDictionary<string, object?> d, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (!d.TryGetValue(k, out var v) || v == null) continue;
                var s = Convert.ToString(v)?.Trim();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
            return null;
        }

        public void Dispose()
        {
            try { _runtime.Dispose(); } catch { /* ignore */ }
        }
    }
}
