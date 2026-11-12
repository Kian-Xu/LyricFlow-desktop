using System;
using System.Collections.Generic;
using System.Linq;

namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// LX Music 自定义源协议常量与规则（对齐 lx-music-desktop/src/main/modules/userApi/renderer/preload.js）。
    /// 本层只含协议规则，不含任何具体音源的业务逻辑（域名、搜索实现等）。
    /// </summary>
    internal static class LxProtocol
    {
        // ---- 事件名（官方仅这 3 个） ----
        public const string EventRequest = "request";
        public const string EventInited = "inited";
        public const string EventUpdateAlert = "updateAlert";

        // ---- 动作名 ----
        public const string ActionMusicUrl = "musicUrl";
        public const string ActionLyric = "lyric";
        public const string ActionPic = "pic";
        /// <summary>搜索动作：LX 官方协议未定义脚本侧搜索（官方由内置 musicSdk 搜索），
        /// 此为社区脚本扩展动作，脚本声明了才走脚本搜索。</summary>
        public const string ActionSearch = "search";

        // ---- 宿主标识 ----
        public const string Version = "2.0.0";
        public const string Env = "desktop";

        // ---- 平台（官方 allSources） ----
        public static readonly string[] AllSources = { "kw", "kg", "tx", "wy", "mg", "local" };

        /// <summary>官方 supportQualitys 白名单</summary>
        public static readonly IReadOnlyDictionary<string, string[]> SupportQualitys =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["kw"] = new[] { "128k", "320k", "flac", "flac24bit" },
                ["kg"] = new[] { "128k", "320k", "flac", "flac24bit" },
                ["tx"] = new[] { "128k", "320k", "flac", "flac24bit" },
                ["wy"] = new[] { "128k", "320k", "flac", "flac24bit" },
                ["mg"] = new[] { "128k", "320k", "flac", "flac24bit" },
                ["local"] = Array.Empty<string>(),
            };

        /// <summary>官方 supportActions 白名单：在线平台仅 musicUrl，local 平台 musicUrl/lyric/pic</summary>
        public static readonly IReadOnlyDictionary<string, string[]> SupportActions =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["kw"] = new[] { ActionMusicUrl },
                ["kg"] = new[] { ActionMusicUrl },
                ["tx"] = new[] { ActionMusicUrl },
                ["wy"] = new[] { ActionMusicUrl },
                ["mg"] = new[] { ActionMusicUrl },
                ["local"] = new[] { ActionMusicUrl, ActionLyric, ActionPic },
            };

        /// <summary>
        /// 官方偏离说明：本播放器没有内置 musicSdk，歌词/封面只能来自脚本或公共 API。
        /// 因此在官方白名单基础上，额外放行在线平台声明的 lyric/pic 动作（社区脚本常声明）。
        /// </summary>
        private static readonly string[] ToleratedExtraActions = { ActionLyric, ActionPic };

        /// <summary>按官方规则过滤脚本声明的动作（交集；另放行 lyric/pic 扩展，见上）。search 为扩展动作也放行。</summary>
        public static List<string> FilterActions(string source, IEnumerable<string> declared)
        {
            var whitelist = SupportActions.TryGetValue(source, out var a) ? a : Array.Empty<string>();
            var result = new List<string>();
            foreach (var d in declared)
            {
                if (string.IsNullOrWhiteSpace(d) || result.Contains(d, StringComparer.OrdinalIgnoreCase)) continue;
                if (whitelist.Contains(d, StringComparer.OrdinalIgnoreCase) ||
                    ToleratedExtraActions.Contains(d, StringComparer.OrdinalIgnoreCase) ||
                    d.Equals(ActionSearch, StringComparison.OrdinalIgnoreCase))
                    result.Add(d);
            }
            return result;
        }

        /// <summary>
        /// 音质过滤：官方取声明 ∩ 白名单；但社区脚本常声明 hires/master 等扩展音质，
        /// 过度过滤会导致脚本按自身逻辑可播的音质被裁掉，故此处保留脚本声明全集
        /// （官方白名单仍用于校验与排序参考）。
        /// </summary>
        public static List<string> FilterQualitys(string source, IEnumerable<string> declared)
        {
            var result = new List<string>();
            foreach (var d in declared)
                if (!string.IsNullOrWhiteSpace(d) && !result.Contains(d, StringComparer.OrdinalIgnoreCase))
                    result.Add(d);
            return result;
        }

        // ---- 响应校验（对齐 preload.js handleRequest 的校验规则） ----

        /// <summary>musicUrl/pic 响应：必须是 ≤2048 且 ^https?: 的字符串。合法返回之，否则 null。</summary>
        public static string? ValidateUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (url.Length > 2048) return null;
            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? url : null;
        }

        public const int MaxLyricLength = 51200;
        public const int MaxSubLyricLength = 5120;
        public const int MaxLxLyricLength = 8192;

        /// <summary>inited 等待：无请求 15s；脚本发过 lx.request（联网初始化）则延长到 30s</summary>
        public static readonly TimeSpan InitedWaitNormal = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan InitedWaitExtended = TimeSpan.FromSeconds(30);

        /// <summary>宿主 → 脚本 request 动作的超时（官方主进程 20s）</summary>
        public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

        /// <summary>脚本 search 动作超时：正常脚本搜索 1 次 HTTP 即回（<5s），
        /// 与播放解耦调短，让后端/公开 API 兜底更早接管（播放 musicUrl 仍用 RequestTimeout）。</summary>
        public static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(12);

        /// <summary>pic/lyric 异步补全的超时（不阻塞播放主流程，可短一些）</summary>
        public static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(8);
    }
}
