using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MusicPlayer.Services
{
    /// <summary>解析后的单行歌词（供合并用）。</summary>
    public sealed class RawLyricLine
    {
        public TimeSpan Time { get; init; }
        public string Text { get; set; } = "";
    }

    /// <summary>
    /// 模块 I：歌词格式兼容。
    /// - 源可能直接返回 LRC 字符串（不是 URL）
    /// - 源可能返回 { lyric, tlyric, rlyric, lxlyric } 对象（JSON）
    /// - 源可能返回 { lyric: '`http://...`' } 这种 URL 包装
    /// - 时间格式兼容 [mm:ss.xx] / [mm:ss.xxx] / [mm:ss]（解析交给 LrcParser）
    /// - 翻译歌词按时间戳合并到主歌词
    /// - 解析失败返回空歌词对象，不抛异常
    /// </summary>
    internal static class LyricUtils
    {
        /// <summary>去掉反引号包装：`http://...` → http://...</summary>
        public static string UnwrapBackticks(string s)
        {
            var t = (s ?? "").Trim();
            if (t.StartsWith("`") && t.EndsWith("`") && t.Length >= 2)
                t = t.Substring(1, t.Length - 2).Trim();
            return t;
        }

        /// <summary>是否是 http/https URL（含被反引号包装的）</summary>
        public static bool IsUrl(string? s)
        {
            var t = UnwrapBackticks(s ?? "");
            return t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 尝试把原始歌词解析为 { 主歌词, 翻译歌词 }：
        /// JSON 对象形态返回 true；纯 LRC 字符串主歌词=原文、翻译为空。
        /// 解析失败返回 (raw, null, false)，由调用方按普通文本处理，绝不抛异常。
        /// </summary>
        public static bool TryParseLyricObject(string raw, out string? mainLyric, out string? translationLyric)
        {
            mainLyric = null;
            translationLyric = null;
            try
            {
                var t = (raw ?? "").Trim();
                if (!t.StartsWith("{")) return false;
                using var doc = JsonDocument.Parse(t);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;

                mainLyric = GetStringMember(root, "lyric", "lrc", "content", "text");
                translationLyric = GetStringMember(root, "tlyric", "translation", "transLyric");
                return mainLyric != null;
            }
            catch
            {
                mainLyric = null;
                translationLyric = null;
                return false;
            }
        }

        private static string? GetStringMember(JsonElement obj, params string[] names)
        {
            foreach (var n in names)
            {
                if (!obj.TryGetProperty(n, out var el)) continue;
                if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) return UnwrapBackticks(s!);
                }
            }
            return null;
        }

        /// <summary>按时间戳把翻译歌词合并到主歌词（同毫秒匹配，追加 " / 翻译"；无匹配的翻译独立成行）。</summary>
        public static string MergeTranslation(string mainLrc, string translationLrc)
        {
            if (string.IsNullOrWhiteSpace(mainLrc)) return mainLrc ?? "";
            if (string.IsNullOrWhiteSpace(translationLrc)) return mainLrc;

            var main = ParseLrcLines(mainLrc);
            var trans = ParseLrcLines(translationLrc);
            if (main.Count == 0 || trans.Count == 0) return mainLrc;

            var transMap = new Dictionary<long, string>();
            foreach (var t in trans)
            {
                var key = t.Time.Ticks;
                if (!transMap.ContainsKey(key)) transMap[key] = t.Text;
            }

            var matchedTrans = new HashSet<long>();
            foreach (var line in main)
            {
                if (string.IsNullOrWhiteSpace(line.Text)) continue;
                if (transMap.TryGetValue(line.Time.Ticks, out var tt) && !string.IsNullOrWhiteSpace(tt))
                {
                    if (!line.Text.Contains(tt, StringComparison.Ordinal))
                        line.Text = line.Text + " / " + tt;
                    matchedTrans.Add(line.Time.Ticks);
                }
            }

            // 主歌词没有对应时间戳的翻译行，独立保留
            var extra = trans.Where(t => !matchedTrans.Contains(t.Time.Ticks) && !string.IsNullOrWhiteSpace(t.Text))
                             .Select(t => FormatLrcLine(t.Time, t.Text));

            var sb = new System.Text.StringBuilder();
            foreach (var line in main)
                sb.AppendLine(FormatLrcLine(line.Time, line.Text));
            foreach (var line in extra)
                sb.AppendLine(line);
            return sb.ToString();
        }

        /// <summary>解析 LRC 文本为行列表（兼容 [mm:ss]、[mm:ss.xx]、[mm:ss.xxx]，一行可带多个时间标签）。</summary>
        public static List<RawLyricLine> ParseLrcLines(string lrc)
        {
            var result = new List<RawLyricLine>();
            if (string.IsNullOrWhiteSpace(lrc)) return result;
            try
            {
                // ^\[(\d{1,2}):(\d{1,2})(?:[.:](\d{1,3}))?\] 支持三种时间格式与一行多标签
                var rx = new System.Text.RegularExpressions.Regex(
                    @"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]",
                    System.Text.RegularExpressions.RegexOptions.Compiled);
                foreach (var raw in lrc.Split('\n'))
                {
                    var line = raw.TrimEnd('\r');
                    var matches = rx.Matches(line);
                    if (matches.Count == 0) continue;
                    var text = rx.Replace(line, "").Trim();
                    foreach (System.Text.RegularExpressions.Match m in matches)
                    {
                        int min = int.Parse(m.Groups[1].Value);
                        int sec = int.Parse(m.Groups[2].Value);
                        int frac = 0;
                        if (m.Groups[3].Success)
                        {
                            var fs = m.Groups[3].Value;
                            // 2 位 = 厘秒，3 位 = 毫秒
                            frac = int.Parse(fs) * (fs.Length == 2 ? 10 : (fs.Length == 1 ? 100 : 1));
                        }
                        result.Add(new RawLyricLine
                        {
                            Time = TimeSpan.FromMinutes(min) + TimeSpan.FromSeconds(sec) + TimeSpan.FromMilliseconds(frac),
                            Text = text
                        });
                    }
                }
                result.Sort((a, b) => a.Time.CompareTo(b.Time));
            }
            catch { /* 解析失败返回已解析部分 */ }
            return result;
        }

        private static string FormatLrcLine(TimeSpan t, string text)
            => $"[{t.Minutes:D2}:{t.Seconds:D2}.{t.Milliseconds / 10:D2}]{text}";
    }
}
