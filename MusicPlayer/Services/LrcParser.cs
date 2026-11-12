using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MusicPlayer.Models;

namespace MusicPlayer.Services
{
    /// <summary>
    /// Parses LRC lyric files into timed <see cref="LyricLine"/> collections.
    /// Handles: multiple timestamps per line, [mm:ss.xx] / [.xxx] / [,xxx] fractions,
    /// ID tags ([ti:],[ar:],[al:],[by:],[offset:]) and [offset:] time adjustment.
    ///
    /// 词级（逐字）扩展：
    /// - TTML：根元素为 &lt;tt&gt; 的文档交给 <see cref="TtmlParser"/>（词段、句末、译文、角色）
    /// - 词级 XML：&lt;lyric type="word"&gt;&lt;line start end&gt;&lt;w start end&gt;… 与 LX lxlyric 的
    ///   &lt;lrc&gt;&lt;body&gt;&lt;p t d&gt;&lt;t s d&gt;…（时间单位自动识别毫秒/秒）
    /// - 行内增强标签：[00:10.00]&lt;00:00.50&gt;春&lt;00:00.40&gt;天…
    /// 解析出的词段写入 LyricLine.Segments；无词级数据的行 Segments 为 null，渲染退化为整行高亮。
    /// </summary>
    public static class LrcParser
    {
        // Matches [mm:ss.xx] / [mm:ss.xxx] / [mm:ss] / [mm:ss,xxx]
        private static readonly Regex TimeTag =
            new Regex(@"\[(\d{1,3}):(\d{1,2})(?:[.:,](\d{1,3}))?\]", RegexOptions.Compiled);

        // A bare ID tag line, e.g.  [ti:Song]  /  [offset:+500]
        private static readonly Regex IdTag =
            new Regex(@"^\[(?<id>[a-zA-Z]+):\s*(?<val>.*)\]\s*$", RegexOptions.Compiled);

        // 行内增强标签：<00:00.50> / <mm:ss.xx>
        private static readonly Regex InlineTimeTag =
            new Regex(@"<(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?>", RegexOptions.Compiled);

        public static IReadOnlyList<LyricLine> Parse(string content)
        {
            if (string.IsNullOrWhiteSpace(content)) return Array.Empty<LyricLine>();

            // TTML（Apple Music 风格）：根元素为 <tt> 时由专用解析器直接产出内部模型，
            // 不经过增强 LRC 文本。不是 TTML 时返回 null，继续走原有分支。
            var ttmlLines = TtmlParser.TryParse(content);
            if (ttmlLines != null && ttmlLines.Count > 0) return ttmlLines;

            // 先尝试词级 XML（.lrcx / lxlyric）。识别失败或没有词级行时回退到普通 LRC 解析，
            // 保证异常格式不会导致歌词整体丢失。
            var wordLines = TryParseWordXml(content);
            if (wordLines != null && wordLines.Count > 0) return wordLines;

            var result = new List<LyricLine>();

            int offsetMs = 0;

            foreach (var rawLine in content.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;

                // Bare ID tag line (no lyric timestamps on it)
                var idMatch = IdTag.Match(line);
                if (idMatch.Success && !TimeTag.IsMatch(line))
                {
                    if (idMatch.Groups["id"].Value.Equals("offset", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(idMatch.Groups["val"].Value.Trim(), out var ms))
                    {
                        offsetMs = ms;
                    }
                    continue;
                }

                var matches = TimeTag.Matches(line);
                if (matches.Count == 0) continue;

                // Lyric text is everything after the final timestamp on the line.
                var last = matches[matches.Count - 1];
                string text = line.Substring(last.Index + last.Length).Trim();

                // 丢弃只有时间戳、没有文本的空行：在线歌词常带这类占位行，
                // 它们会占据无内容的歌词站点，导致滚动节奏突变。
                if (text.Length == 0) continue;

                foreach (Match m in matches)
                {
                    var ts = ParseTimestamp(m);
                    if (!ts.HasValue) continue;

                    // Convention: offset is added to every timestamp (positive => later).
                    var adjusted = ts.Value + TimeSpan.FromMilliseconds(offsetMs);
                    if (adjusted < TimeSpan.Zero) adjusted = TimeSpan.Zero;

                    // 行内增强标签：词级时间相对该行起始时间。
                    var segs = ParseInlineWords(text, adjusted.TotalSeconds);
                    if (segs != null)
                    {
                        var plain = InlineTimeTag.Replace(text, "").Trim();
                        result.Add(new LyricLine(adjusted, plain, segs));
                    }
                    else
                    {
                        result.Add(new LyricLine(adjusted, text));
                    }
                }
            }

            // 稳定排序：保留同一时间戳各行的文件原始顺序（如"原文在前、译文在后"）。
            var sorted = result.OrderBy(l => l.Time).ToList();

            // 合并时间戳完全相同的行（双语歌词的原文与译文常共用同一时间戳）。
            // - 两行都无词级数据：合并成 "\n" 双行显示（原有行为）；
            // - 仅一行有词级数据：把另一行作为译文副行挂到逐字行上，保留逐字时间轴。
            var merged = new List<LyricLine>(sorted.Count);
            foreach (var line in sorted)
            {
                if (merged.Count > 0 && merged[merged.Count - 1].Time == line.Time)
                {
                    var prev = merged[merged.Count - 1];
                    if (prev.HasSegments && !line.HasSegments)
                    {
                        // 同一时间戳下的普通行作为译文；若已有译文则追加成多行（#7 允许副行多行）。
                        var translation = prev.HasTranslation
                            ? prev.Translation + "\n" + line.Text
                            : line.Text;
                        merged[merged.Count - 1] = prev.WithTranslation(translation);
                        continue;
                    }
                    if (!prev.HasSegments && line.HasSegments)
                    {
                        merged[merged.Count - 1] = line.WithTranslation(prev.Text);
                        continue;
                    }
                    if (!prev.HasSegments && !line.HasSegments)
                    {
                        string text = prev.Text.Length == 0 ? line.Text
                            : (line.Text.Length == 0 ? prev.Text : prev.Text + "\n" + line.Text);
                        merged[merged.Count - 1] = new LyricLine(prev.Time, text);
                        continue;
                    }
                }
                merged.Add(line);
            }
            return merged;
        }

        // ------------------------- 词级 XML -------------------------

        /// <summary>
        /// 解析词级 XML 歌词。返回 null 表示"不是可解析的词级 XML"（调用方回退普通 LRC）。
        /// 支持两种主流结构：
        /// 1) &lt;lyric type="word"&gt;&lt;line start end&gt;&lt;w start end&gt;text&lt;/w&gt; &lt;-- 绝对时间
        /// 2) &lt;lrc&gt;&lt;body&gt;&lt;p t d&gt;&lt;t s d&gt;text&lt;/t&gt; &lt;-- s/d 为相对该行的偏移
        /// </summary>
        private static IReadOnlyList<LyricLine>? TryParseWordXml(string content)
        {
            if (!content.TrimStart().StartsWith("<", StringComparison.Ordinal)) return null;

            XDocument doc;
            try { doc = XDocument.Parse(content); }
            catch { return null; }

            var root = doc.Root;
            if (root == null) return null;

            var lineNodes = root.Descendants()
                .Where(e => IsTag(e, "line") || IsTag(e, "p"))
                .ToList();
            if (lineNodes.Count == 0) return null;

            bool useSeconds = DetectSecondsUnit(root, lineNodes);
            double unit = Scale(useSeconds);

            // 文档级时间偏移（<meta><offset>0</offset>），单位毫秒，与普通 LRC 的 offset 一致
            double offsetSec = 0;
            var offsetNode = root.Descendants().FirstOrDefault(e => IsTag(e, "offset"));
            if (offsetNode != null && int.TryParse(offsetNode.Value.Trim(), out var offsetMs))
                offsetSec = offsetMs / 1000.0;

            var lines = new List<LyricLine>(lineNodes.Count);
            foreach (var node in lineNodes)
            {
                double? startAttr = Attr(node, "start") ?? Attr(node, "t");
                if (!startAttr.HasValue) continue;
                double start = startAttr.Value * unit + offsetSec;

                double? endAttr = Attr(node, "end");
                double durAttr = Attr(node, "d") ?? 0;
                double lineEnd = endAttr.HasValue
                    ? endAttr.Value * unit + offsetSec
                    : start + durAttr * unit;
                if (lineEnd <= start) lineEnd = start + 1.0;

                var wordNodes = node.Elements()
                    .Where(e => IsTag(e, "w") || IsTag(e, "t"))
                    .ToList();

                if (wordNodes.Count == 0)
                {
                    // 无词级子节点：整行文本，作为普通（无逐字）行
                    var txt = node.Value.Trim();
                    if (txt.Length == 0) continue;
                    lines.Add(new LyricLine(TimeSpan.FromSeconds(start), txt));
                    continue;
                }

                var segs = new List<LyricWordSegment>(wordNodes.Count);
                for (int i = 0; i < wordNodes.Count; i++)
                {
                    var wn = wordNodes[i];
                    var wordText = wn.Value;
                    if (wordText.Length == 0) continue;

                    // <t s d> 的 s 是相对行起始的偏移；<w start end> 是绝对时间
                    bool relative = Attr(wn, "s").HasValue;
                    double wStartRaw = Attr(wn, "start") ?? Attr(wn, "s") ?? 0;
                    double ws = relative
                        ? start + wStartRaw * unit
                        : wStartRaw * unit + offsetSec;

                    double? wEndAttr = Attr(wn, "end");
                    double wDur = Attr(wn, "d") ?? 0;
                    double we;
                    if (wEndAttr.HasValue)
                        we = wEndAttr.Value * unit + offsetSec;
                    else if (wDur > 0)
                        we = ws + wDur * unit;
                    else if (i + 1 < wordNodes.Count)
                        we = NextWordStart(wordNodes[i + 1], start, offsetSec, useSeconds);
                    else
                        we = lineEnd;

                    if (we <= ws) we = ws + 0.2;
                    segs.Add(new LyricWordSegment(ws, we, wordText));
                }

                if (segs.Count == 0)
                {
                    var txt = node.Value.Trim();
                    if (txt.Length == 0) continue;
                    lines.Add(new LyricLine(TimeSpan.FromSeconds(start), txt));
                    continue;
                }

                // 整行文本由词段拼接（用 DisplayText 保留英文词间空格）
                var plainText = string.Concat(segs.Select(s => s.DisplayText));
                lines.Add(new LyricLine(TimeSpan.FromSeconds(start), plainText, segs));
            }

            lines.Sort((a, b) => a.Time.CompareTo(b.Time));
            return lines;
        }

        private static double NextWordStart(XElement wn, double lineStart, double offsetSec, bool useSeconds)
        {
            double? s = Attr(wn, "start") ?? Attr(wn, "s");
            if (!s.HasValue) return lineStart + 0.3;
            return Attr(wn, "s").HasValue
                ? lineStart + s.Value * Scale(useSeconds)
                : s.Value * Scale(useSeconds) + offsetSec;
        }

        /// <summary>时间单位判定：f="0" 强制秒；时间值普遍很大（≥600）视为毫秒；带小数的短值视为秒。</summary>
        private static bool DetectSecondsUnit(XElement root, List<XElement> lineNodes)
        {
            if ((root.Attribute("f")?.Value ?? "") == "0" ||
                root.Descendants().Any(e => (e.Attribute("f")?.Value ?? "") == "0"))
                return true;

            double max = 0;
            bool hasFraction = false;

            void Scan(XElement e, params string[] names)
            {
                foreach (var n in names)
                {
                    var v = Attr(e, n);
                    if (!v.HasValue) continue;
                    if (v.Value > max) max = v.Value;
                    if (Math.Abs(v.Value - Math.Floor(v.Value)) > 0.0001) hasFraction = true;
                }
            }

            foreach (var e in lineNodes)
            {
                Scan(e, "start", "end", "t", "d");
                foreach (var w in e.Elements()) Scan(w, "start", "end", "s", "d");
            }

            if (max >= 600) return false;  // 毫秒
            return hasFraction;            // 短值且带小数 → 秒
        }

        private static double Scale(bool useSeconds) => useSeconds ? 1.0 : 0.001;

        private static bool IsTag(XElement e, string name)
            => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

        private static double? Attr(XElement e, string name)
        {
            var a = e.Attribute(name);
            if (a == null) return null;
            return double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                ? v : null;
        }

        // ------------------------- 行内增强标签 -------------------------

        /// <summary>
        /// 解析行内增强标签：[00:10.00]&lt;00:00.50&gt;春&lt;00:00.40&gt;天…
        /// 标签内时间有两种常见写法，按首个标签判定：
        /// - 相对：&lt;00:00.50&gt; 表示相对本行起点（标签值小于行首时间）
        /// - 绝对：&lt;00:10.50&gt; 表示全曲绝对时间（标签值 ≥ 行首时间）
        /// 标签前的文本作为首段。无标签时返回 null。
        /// </summary>
        private static IReadOnlyList<LyricWordSegment>? ParseInlineWords(string text, double lineStartSec)
        {
            var ms = InlineTimeTag.Matches(text);
            if (ms.Count == 0) return null;

            // 绝对时间标签通常 ≥ 行首时间；相对标签则远小于行首时间。
            bool absolute = InlineOffsetSeconds(ms[0]) >= lineStartSec + 1.0;

            var segs = new List<LyricWordSegment>(ms.Count + 1);
            double prevEnd = lineStartSec;

            var pre = text.Substring(0, ms[0].Index).Trim();
            if (pre.Length > 0)
            {
                var preEnd = lineStartSec + EstimateDuration(pre);
                segs.Add(new LyricWordSegment(lineStartSec, preEnd, pre));
                prevEnd = preEnd;
            }

            for (int i = 0; i < ms.Count; i++)
            {
                var m = ms[i];
                int cStart = m.Index + m.Length;
                int cEnd = i + 1 < ms.Count ? ms[i + 1].Index : text.Length;
                var wt = text.Substring(cStart, cEnd - cStart);
                if (wt.Length == 0) continue;

                double s = absolute ? InlineOffsetSeconds(m) : lineStartSec + InlineOffsetSeconds(m);
                double e = i + 1 < ms.Count
                    ? (absolute ? InlineOffsetSeconds(ms[i + 1]) : lineStartSec + InlineOffsetSeconds(ms[i + 1]))
                    : s + EstimateDuration(wt);
                if (e <= s) e = s + 0.2;

                // 个别工具把标签写成相对上一个字的偏移，可能出现时间倒退；
                // 这里做单调修正，避免擦除进度回跳（画面闪烁）。
                if (s < prevEnd)
                {
                    double d = Math.Max(e - s, 0.15);
                    s = prevEnd;
                    e = s + d;
                }
                prevEnd = e;
                segs.Add(new LyricWordSegment(s, e, wt));
            }

            return segs.Count > 0 ? segs : null;
        }

        private static double InlineOffsetSeconds(Match m)
        {
            int min = int.Parse(m.Groups[1].Value);
            int sec = int.Parse(m.Groups[2].Value);
            double frac = 0;
            if (m.Groups[3].Success && m.Groups[3].Value.Length > 0)
            {
                var f = m.Groups[3].Value;
                double v = double.Parse(f, CultureInfo.InvariantCulture);
                frac = f.Length switch
                {
                    1 => v / 10.0,
                    2 => v / 100.0,
                    _ => v / 1000.0
                };
            }
            return min * 60 + sec + frac;
        }

        /// <summary>无时间信息时按字数估算时长（约每字 0.25 秒，最短 0.2 秒）。</summary>
        private static double EstimateDuration(string s) => Math.Max(0.2, s.Trim().Length * 0.25);

        // ------------------------- 普通 LRC -------------------------

        private static TimeSpan? ParseTimestamp(Match m)
        {
            if (!int.TryParse(m.Groups[1].Value, out var min)) return null;
            if (!int.TryParse(m.Groups[2].Value, out var sec)) return null;

            int ms = 0;
            var fracGroup = m.Groups[3];
            if (fracGroup.Success && fracGroup.Value.Length > 0)
            {
                var frac = fracGroup.Value;
                // 1 digit => tenths, 2 => hundredths, 3+ => milliseconds (truncate to 3)
                if (frac.Length == 1) ms = int.Parse(frac) * 100;
                else if (frac.Length == 2) ms = int.Parse(frac) * 10;
                else ms = int.Parse(frac.Length > 3 ? frac.Substring(0, 3) : frac);
            }

            return TimeSpan.FromMinutes(min) + TimeSpan.FromSeconds(sec) + TimeSpan.FromMilliseconds(ms);
        }

        /// <summary>
        /// 读取并解析本地 LRC/TTML 文件（UTF-8 优先，失败回退系统编码）。
        /// 本地歌词解析缓存：按"路径 + 修改时间"复用已解析结果，
        /// 避免每次播放同一首歌都重新解析 TTML / LRCX。上限 32 首，简易 LRU。
        /// </summary>
        private static readonly Dictionary<string, (long Ticks, IReadOnlyList<LyricLine> Lines)> FileCache =
            new(StringComparer.OrdinalIgnoreCase);
        private const int FileCacheLimit = 32;

        public static IReadOnlyList<LyricLine> ParseFile(string path)
        {
            if (!File.Exists(path)) return Array.Empty<LyricLine>();
            long ticks;
            try { ticks = File.GetLastWriteTimeUtc(path).Ticks; }
            catch { ticks = 0; }

            lock (FileCache)
            {
                if (FileCache.TryGetValue(path, out var hit) && hit.Ticks == ticks)
                {
                    FileCache.Remove(path);          // 重新插入，维持最近使用顺序
                    FileCache[path] = hit;
                    return hit.Lines;
                }
                FileCache.Remove(path);
            }

            string content;
            try { content = File.ReadAllText(path, Encoding.UTF8); }
            catch
            {
                try { content = File.ReadAllText(path, Encoding.Default); }
                catch { return Array.Empty<LyricLine>(); }
            }
            var parsed = Parse(content);

            lock (FileCache)
            {
                if (FileCache.Count >= FileCacheLimit)
                {
                    var oldest = FileCache.Keys.FirstOrDefault();
                    if (oldest != null) FileCache.Remove(oldest);
                }
                FileCache[path] = (ticks, parsed);
            }
            return parsed;
        }
    }
}
