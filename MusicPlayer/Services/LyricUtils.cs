using System;
using System.Collections.Generic;
using System.Text.Json;
using MusicPlayer.Models;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 模块 I：歌词格式兼容。
    /// - 源可能直接返回 LRC 字符串（不是 URL）
    /// - 源可能返回 { lyric, tlyric, rlyric, lxlyric } 对象（JSON）
    /// - 源可能返回 { lyric: '`http://...`' } 这种 URL 包装
    /// - 时间格式统一交给 <see cref="LrcParser"/> 解析（[mm:ss.xx] / [mm:ss.xxx] / [mm:ss] / [mm:ss,xxx]）
    /// - 翻译歌词按时间戳合并到主歌词行（写入 LyricLine.Translation，不再拼接文本再解析）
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

        /// <summary>
        /// 把翻译轨按时间戳并入主歌词行：时间戳相同的主行写入 <see cref="LyricLine.Translation"/>，
        /// 由渲染层显示为副行；主轨没有对应时间戳的翻译行作为独立普通行保留。
        /// 两轨都由 <see cref="LrcParser.Parse"/> 解析，时间格式/换行/offset 与本地歌词完全一致。
        /// </summary>
        public static IReadOnlyList<LyricLine> MergeTranslationLines(string mainLrc, string? translationLrc)
        {
            var main = LrcParser.Parse(mainLrc);
            if (main.Count == 0) return main;
            if (string.IsNullOrWhiteSpace(translationLrc)) return main;

            var trans = LrcParser.Parse(translationLrc);
            if (trans.Count == 0) return main;

            var transMap = new Dictionary<long, string>();
            foreach (var t in trans)
            {
                if (string.IsNullOrWhiteSpace(t.Text)) continue;
                transMap.TryAdd(t.Time.Ticks, t.Text);
            }

            var result = new List<LyricLine>(main.Count + 4);
            var matched = new HashSet<long>();
            foreach (var line in main)
            {
                if (transMap.TryGetValue(line.Time.Ticks, out var text) &&
                    !line.HasTranslation &&
                    !line.Text.Contains(text, StringComparison.Ordinal))
                {
                    result.Add(line.WithTranslation(text));
                    matched.Add(line.Time.Ticks);
                    continue;
                }
                result.Add(line);
                if (transMap.ContainsKey(line.Time.Ticks)) matched.Add(line.Time.Ticks);
            }

            // 主轨没有对应时间戳的翻译行：独立成行，避免整句丢失。
            foreach (var t in trans)
            {
                if (matched.Contains(t.Time.Ticks)) continue;
                if (string.IsNullOrWhiteSpace(t.Text)) continue;
                result.Add(new LyricLine(t.Time, t.Text));
            }

            result.Sort((a, b) => a.Time.CompareTo(b.Time));
            return result;
        }
    }
}
