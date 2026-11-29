using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MusicPlayer.Models;

namespace MusicPlayer.Services
{
    /// <summary>
    /// Apple Music 风格 TTML 歌词解析：把 &lt;tt&gt; 文档直接映射为内部的
    /// <see cref="LyricLine"/> / <see cref="LyricWordSegment"/>，不经过中间 LRC 文本。
    ///
    /// 支持的结构：
    /// - &lt;p begin end&gt; → 一行歌词；&lt;span begin end&gt; → 逐字词段（精确句末）
    /// - 时间表达式：hh:mm:ss.mmm / hh:mm:ss:ff（帧，读 ttp:frameRate）、mm:ss.mmm、
    ///   ss.mmm、120ms / 1.2s / 500f / 10t（偏移时间）
    /// - 译文：ttm:role="translation" 的 &lt;p&gt; / &lt;span&gt;，或 xml:lang 与文档主语言不同的段落；
    ///   按开始时间对齐到原文，写入 LyricLine.Translation（渲染为副行）
    /// - 对唱：ttm:agent 记录到 LyricLine.Agent（当前不参与渲染，供后续分左右/分色使用）
    ///
    /// 返回 null 表示"不是 TTML"，调用方继续走原有 LRC 解析。
    /// </summary>
    public static class TtmlParser
    {
        private static readonly Regex OffsetTime =
            new Regex(@"^(?<v>[0-9]+(?:\.[0-9]+)?)(?<u>ms|s|m|h|f|t)$",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static IReadOnlyList<LyricLine>? TryParse(string content)
        {
            if (string.IsNullOrWhiteSpace(content)) return null;

            // 只处理根元素为 <tt> 的 XML；.lrcx / 词级 XML 的根是 <lyric> / <lrc>。
            var head = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            if (!head.StartsWith("<", StringComparison.Ordinal)) return null;

            XDocument doc;
            // 保留文本节点：TTML 的词间空格写在 span 之间的文本节点里，
            // 默认解析会把纯空白文本节点丢掉，导致英文单词粘成一片。
            try { doc = XDocument.Parse(content, LoadOptions.PreserveWhitespace); }
            catch { return null; }

            var root = doc.Root;
            if (root == null || !IsTag(root, "tt")) return null;

            double frameRate = ReadFrameRate(root);
            double tickRate = ReadDoubleAttr(root, "tickRate") ?? frameRate;

            var paragraphs = root.Descendants().Where(e => IsTag(e, "p")).ToList();
            if (paragraphs.Count == 0) return null;

            // 主语言只用于区分"不同语言的译文段落"。原文段落通常占多数，
            // 取段落语言的众数比直接信任 <tt xml:lang> 更稳（有些文件把根语言标成译文语言）。
            string? rootLang = PrimaryLanguage(paragraphs, LangOf(root));
            var agentTypes = ReadAgentTypes(root);
            var iTunesTranslations = ReadITunesTranslations(root);

            var originals = new List<ParsedLine>();
            var translations = new List<ParsedLine>();

            foreach (var p in paragraphs)
            {
                var line = BuildParagraph(p, frameRate, tickRate, rootLang, agentTypes, out bool isTranslation);
                if (line == null) continue;
                if (isTranslation) translations.Add(line);
                else originals.Add(line);
            }

            if (originals.Count == 0) return null;

            // 独立译文段落按开始时间对齐到原文；同一行内的译文 span 已在 BuildParagraph 中处理。
            if (translations.Count > 0)
            {
                foreach (var o in originals)
                {
                    if (o.Translation != null) continue;
                    var match = BestTranslation(o, translations);
                    if (match != null) o.Translation = match.Text;
                }
            }

            // Apple Music 常把译文放在 <iTunesMetadata><translations> 里，
            // 通过 <text for="L1"> 按 itunes:key 对齐；这类译文不在行内 span 中。
            if (iTunesTranslations.Count > 0)
            {
                foreach (var o in originals)
                {
                    if (o.Translation == null && !string.IsNullOrEmpty(o.Key) &&
                        iTunesTranslations.TryGetValue(o.Key, out var text))
                        o.Translation = text;
                }
            }

            originals.Sort((a, b) => a.Time.CompareTo(b.Time));

            var result = new List<LyricLine>(originals.Count);
            foreach (var o in originals)
            {
                if (string.IsNullOrWhiteSpace(o.Text)) continue;
                result.Add(new LyricLine(o.Time, o.Text, o.Segments, o.Translation, o.Agent,
                    o.Background, o.BackgroundTranslation, o.AgentType));
            }
            return result.Count > 0 ? result : null;
        }

        // ------------------------- 段落 / 词段 -------------------------

        private sealed class ParsedLine
        {
            public TimeSpan Time;
            public string Text = "";
            public List<LyricWordSegment>? Segments;
            /// <summary>和声（x-bg）词段：独立时间轴，渲染为同一行内的副行。</summary>
            public List<LyricWordSegment>? Background;
            public string? Translation;
            public string? BackgroundTranslation;
            public string? Agent;
            public string? AgentType;
            public string? Key;

            public double Begin => Time.TotalSeconds;
            public double End
            {
                get
                {
                    double end = Segments != null && Segments.Count > 0
                        ? Segments[Segments.Count - 1].End
                        : Begin;
                    if (Background != null && Background.Count > 0)
                        end = Math.Max(end, Background[Background.Count - 1].End);
                    return end;
                }
            }
        }

        private static ParsedLine? BuildParagraph(XElement p, double frameRate, double tickRate,
            string? rootLang, IReadOnlyDictionary<string, string> agentTypes, out bool isTranslation)
        {
            isTranslation = IsTranslationNode(p, rootLang);

            double? pBegin = ParseTime(Attr(p, "begin"), frameRate, tickRate);
            double? pEnd = ParseTime(Attr(p, "end"), frameRate, tickRate);
            double? pDur = ParseTime(Attr(p, "dur"), frameRate, tickRate);
            if (pEnd == null && pBegin != null && pDur != null) pEnd = pBegin + pDur;

            var spans = TimedLeafSpans(p);

            // 段落内没有带时间的 span：整段作为普通整行歌词。
            if (spans.Count == 0)
            {
                double? onlyBegin = pBegin;
                if (!onlyBegin.HasValue) return null;
                var text = p.Value.Trim();
                if (text.Length == 0) return null;
                return new ParsedLine { Time = TimeSpan.FromSeconds(onlyBegin.Value), Text = text };
            }

            double lineStart = pBegin ?? ParseTime(Attr(spans[0], "begin"), frameRate, tickRate) ?? 0;
            double lineEnd = pEnd ?? lineStart;

            var words = new List<LyricWordSegment>(spans.Count);
            var bgWords = new List<LyricWordSegment>(4);
            // AMLL/Apple 的译文 span 常常不带 begin/end（如 ttm:role="x-translation"），
            // 不在 TimedLeafSpans 里，需要单独收集整段译文文本。主唱与和声译文分轨收集。
            string? translation = CollectTranslationText(p, rootLang, backgroundOnly: false);
            string? bgTranslation = CollectTranslationText(p, rootLang, backgroundOnly: true);

            for (int i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                // 和声（x-bg）词单独成表：Apple/AMLL 会把和声嵌套在主唱段落内部，
                // 且其时间与主唱词交错。若混在一张表里，词表时间不再单调，
                // 逐字擦除按时间二分出的窗口会漏掉和声词，表现为"整段和声突然跳亮"。
                bool isBg = IsBackgroundNode(span, p);
                var target = isBg ? bgWords : words;
                double? startAttr = ParseTime(Attr(span, "begin"), frameRate, tickRate);
                double? endAttr = ParseTime(Attr(span, "end"), frameRate, tickRate);
                double? durAttr = ParseTime(Attr(span, "dur"), frameRate, tickRate);

                // 个别条目会把占位时间写成 00:00.000（如万象霜天里的“星”字），
                // 在非零起点段落中这是无效值，按“缺省时间”处理，由前后词推断，
                // 否则该字会在整首歌一开始就被点亮。
                bool zeroPlaceholder = lineStart > 0.05;
                if (zeroPlaceholder && startAttr.HasValue && startAttr.Value <= 0.001) startAttr = null;
                if (zeroPlaceholder && endAttr.HasValue && endAttr.Value <= 0.001) endAttr = null;

                double s = startAttr ?? (target.Count > 0 ? target[target.Count - 1].End : lineStart);
                double e;
                if (endAttr.HasValue) e = endAttr.Value;
                else if (durAttr.HasValue) e = s + durAttr.Value;
                else e = i + 1 < spans.Count
                    ? (NextSpanStart(spans, i, frameRate, tickRate, zeroPlaceholder) ?? s + 0.2)
                    : Math.Max(lineEnd, s + 0.2);

                var text = LyricSpanText(span, rootLang);
                if (text.Length == 0) continue;

                // 行内译文 span：不进入逐字时间轴（译文已由 CollectTranslationText 统一收集）。
                if (IsTranslationNode(span, rootLang)) continue;

                if (e <= s) e = s + 0.2;

                // TTML 按音节/词切分且空格写在 span 之间的文本节点里（如 "ne"+"ver" = never），
                // 因此关闭自动补空格，只在原文确实有空白时保留一个空格。
                var segmentText = text;
                if (!EndsWithWhitespace(segmentText) && HasTrailingWhitespace(span))
                    segmentText += " ";
                target.Add(new LyricWordSegment(s, e, segmentText, autoSpace: false, isBackground: isBg));
            }

            // 整段都是和声（没有主唱词）时，把它当作主唱内容显示，避免整行消失。
            if (words.Count == 0 && bgWords.Count > 0)
            {
                words = bgWords;
                bgWords = new List<LyricWordSegment>(0);
                if (string.IsNullOrWhiteSpace(translation) && !string.IsNullOrWhiteSpace(bgTranslation))
                    translation = bgTranslation;
                bgTranslation = null;
            }

            // 和声歌词常用括号表示伴唱；渲染时去掉最外层一对括号。
            if (bgWords.Count > 0) StripBackgroundParentheses(bgWords);

            if (words.Count == 0)
            {
                // 独立译文段落（整段都是 translation span）：保留为译文条目，供原文对齐。
                if (!isTranslation) return null;
                var transText = string.Concat(spans.Select(sp => sp.Value)).Trim();
                if (transText.Length == 0) return null;
                return new ParsedLine
                {
                    Time = TimeSpan.FromSeconds(lineStart),
                    Text = transText
                };
            }

            var plain = string.Concat(words.Select(w => w.DisplayText));
            if (plain.Trim().Length == 0) return null;

            return new ParsedLine
            {
                Time = TimeSpan.FromSeconds(lineStart),
                Text = plain,
                Segments = words,
                Background = bgWords.Count > 0 ? bgWords : null,
                Translation = translation,
                BackgroundTranslation = bgTranslation,
                Agent = AgentOf(p),
                AgentType = AgentTypeOf(p, agentTypes),
                Key = KeyOf(p)
            };
        }

        /// <summary>该 span 属于和声（背景人声）轨道：自身或到段落之间的祖先带
        /// ttm:role="x-bg" / "bg"。</summary>
        private static bool IsBackgroundNode(XElement e, XElement paragraph)
        {
            for (var cur = e; cur != null; cur = cur.Parent)
            {
                var role = cur.Attributes()
                    .FirstOrDefault(a => a.Name.LocalName == "role")?.Value;
                if (role != null && role.IndexOf("bg", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
                if (ReferenceEquals(cur, paragraph)) break;
            }
            return false;
        }

        /// <summary>收集段落里的译文文本：整段译文直接取段落文本；行内译文 span 取其文本
        /// （这类 span 往往没有 begin/end，不在逐字时间轴中）。主唱与和声译文分开收集。</summary>
        private static string? CollectTranslationText(XElement p, string? rootLang, bool backgroundOnly)
        {
            if (IsTranslationNode(p, rootLang))
                return backgroundOnly ? null : p.Value.Trim();

            var parts = p.Descendants()
                .Where(e => IsTag(e, "span") && IsTranslationNode(e, rootLang))
                .Where(e => !e.Descendants().Any(d => IsTag(d, "span") && IsTranslationNode(d, rootLang)))
                .Where(e => IsBackgroundNode(e, p) == backgroundOnly)
                .Select(e => e.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToList();

            return parts.Count == 0 ? null : string.Concat(parts).Trim();
        }

        private static string LyricSpanText(XElement span, string? rootLang)
        {
            var sb = new StringBuilder();
            foreach (var node in span.DescendantNodes())
            {
                if (node is not XText text) continue;
                // 和声/主唱 span 内可能嵌套 <span ttm:role="x-translation">，
                // 这属于译文，不能混进歌词原文，否则会得到 "(Huh...)喔..."。
                if (text.Ancestors().Any(a => IsTranslationNode(a, rootLang))) continue;
                sb.Append(text.Value);
            }
            return sb.ToString();
        }

        private static bool EndsWithWhitespace(string s) =>
            s.Length > 0 && char.IsWhiteSpace(s[s.Length - 1]);

        /// <summary>该 span 在 XML 中后面紧跟的文本节点是否以空白开头（用于保留词间空格）。</summary>
        private static bool HasTrailingWhitespace(XElement e)
        {
            var next = e.NodesAfterSelf().FirstOrDefault();
            return next is XText t && t.Value.Length > 0 && char.IsWhiteSpace(t.Value[0]);
        }

        /// <summary>段落内最内层的带时间 span（跳过包裹其他计时 span 的容器 span）。</summary>
        private static List<XElement> TimedLeafSpans(XElement p) =>
            p.Descendants()
             .Where(e => IsTag(e, "span") && HasAttr(e, "begin"))
             .Where(e => !e.Descendants().Any(d => IsTag(d, "span") && HasAttr(d, "begin")))
             .ToList();

        /// <summary>向后找下一个有效词段的开始时间，用于推断缺省/占位词段的结束时间。</summary>
        private static double? NextSpanStart(List<XElement> spans, int index,
            double frameRate, double tickRate, bool skipZero)
        {
            for (int j = index + 1; j < spans.Count; j++)
            {
                double? t = ParseTime(Attr(spans[j], "begin"), frameRate, tickRate);
                if (t.HasValue && (!skipZero || t.Value > 0.001)) return t;
            }
            return null;
        }

        /// <summary>译文段落与原文按开始时间对齐：先找 0.25s 内的最近开始时间，
        /// 再退化为找时间区间重叠最多的一段。</summary>
        private static ParsedLine? BestTranslation(ParsedLine origin, List<ParsedLine> translations)
        {
            ParsedLine? nearest = null;
            double bestDelta = 0.25;
            foreach (var t in translations)
            {
                double delta = Math.Abs(t.Begin - origin.Begin);
                if (delta <= bestDelta)
                {
                    bestDelta = delta;
                    nearest = t;
                }
            }
            if (nearest != null) return nearest;

            // 时间区间重叠兜底（个别文件译文段落 begin 与原文略有偏移）。
            double bestOverlap = 0;
            ParsedLine? overlap = null;
            foreach (var t in translations)
            {
                double lo = Math.Max(origin.Begin, t.Begin);
                double hi = Math.Min(origin.End, t.End);
                if (hi <= lo) continue;
                if (hi - lo > bestOverlap)
                {
                    bestOverlap = hi - lo;
                    overlap = t;
                }
            }
            return overlap;
        }

        private static string? AgentOf(XElement e)
        {
            var a = e.Attributes().FirstOrDefault(x => x.Name.LocalName == "agent");
            return string.IsNullOrWhiteSpace(a?.Value) ? null : a.Value.Trim();
        }

        private static Dictionary<string, string> ReadAgentTypes(XElement root)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var agent in root.Descendants().Where(e => IsTag(e, "agent")))
            {
                var id = Attr(agent, "id")?.Trim();
                var type = Attr(agent, "type")?.Trim();
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(type))
                    result[id] = type;
            }
            return result;
        }

        private static string? AgentTypeOf(XElement p, IReadOnlyDictionary<string, string> agentTypes)
        {
            var id = AgentOf(p);
            return id != null && agentTypes.TryGetValue(id, out var type) ? type : null;
        }

        private static string? KeyOf(XElement p)
        {
            var a = p.Attributes().FirstOrDefault(x => x.Name.LocalName == "key");
            return string.IsNullOrWhiteSpace(a?.Value) ? null : a.Value.Trim();
        }

        /// <summary>读取 Apple Music 的 iTunesMetadata/translations：&lt;text for="L1"&gt;译文&lt;/text&gt;。
        /// 优先中文（zh-Hans / zh-Hant / zh），否则取第一组译文。</summary>
        private static Dictionary<string, string> ReadITunesTranslations(XElement root)
        {
            var groups = root.Descendants().Where(e => IsTag(e, "translation")).ToList();
            if (groups.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);

            var chosen = groups.FirstOrDefault(e => IsChineseLang(LangOf(e))) ?? groups[0];
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var text in chosen.Descendants().Where(e => IsTag(e, "text")))
            {
                var key = Attr(text, "for")?.Trim();
                var value = text.Value.Trim();
                if (!string.IsNullOrEmpty(key) && value.Length > 0)
                    result[key] = value;
            }
            return result;
        }

        private static bool IsChineseLang(string? lang) =>
            !string.IsNullOrEmpty(lang) &&
            (lang.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
             lang.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(lang, "zh", StringComparison.OrdinalIgnoreCase) ||
             lang.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase) ||
             lang.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase));

        /// <summary>去掉和声歌词最外层一对括号（支持全角括号），不改变词段时间。</summary>
        private static void StripBackgroundParentheses(List<LyricWordSegment> segs)
        {
            int first = -1, last = -1;
            for (int i = 0; i < segs.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(segs[i].Text)) continue;
                if (first < 0) first = i;
                last = i;
            }
            if (first < 0) return;

            var a = segs[first];
            var b = segs[last];
            string at = a.Text.TrimStart();
            string bt = b.Text.TrimEnd();
            if (!IsOpenParen(at[0]) || !IsCloseParen(bt[^1])) return;

            if (first == last)
            {
                string text = a.Text;
                int open = text.IndexOfAny(new[] { '(', '（' });
                int close = text.LastIndexOfAny(new[] { ')', '）' });
                if (open >= 0 && close > open)
                    text = text.Remove(close, 1).Remove(open, 1);
                segs[first] = new LyricWordSegment(a.Start, a.End, text, false, true);
                return;
            }

            segs[first] = new LyricWordSegment(a.Start, a.End, RemoveFirstParen(a.Text), false, true);
            segs[last] = new LyricWordSegment(b.Start, b.End, RemoveLastParen(b.Text), false, true);
        }

        private static bool IsOpenParen(char c) => c == '(' || c == '（';
        private static bool IsCloseParen(char c) => c == ')' || c == '）';

        private static string RemoveFirstParen(string text)
        {
            int i = text.IndexOfAny(new[] { '(', '（' });
            return i >= 0 ? text.Remove(i, 1) : text;
        }

        private static string RemoveLastParen(string text)
        {
            int i = text.LastIndexOfAny(new[] { ')', '）' });
            return i >= 0 ? text.Remove(i, 1) : text;
        }

        /// <summary>节点自身或祖先带 ttm:role="translation"，或 xml:lang 与文档主语言不同。</summary>
        private static bool IsTranslationNode(XElement e, string? rootLang)
        {
            for (var cur = e; cur != null; cur = cur.Parent)
            {
                var role = cur.Attributes()
                    .FirstOrDefault(a => a.Name.LocalName == "role")?.Value;
                if (role != null && role.IndexOf("translation", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            if (!string.IsNullOrEmpty(rootLang))
            {
                var lang = EffectiveLang(e);
                if (lang != null && !string.Equals(lang, rootLang, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // ------------------------- 时间表达式 -------------------------

        /// <summary>解析 TTML 时间表达式，返回秒。支持时钟时间与偏移时间。</summary>
        private static double? ParseTime(string? raw, double frameRate, double tickRate)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim();

            var om = OffsetTime.Match(s);
            if (om.Success)
            {
                double v = double.Parse(om.Groups["v"].Value, CultureInfo.InvariantCulture);
                switch (om.Groups["u"].Value.ToLowerInvariant())
                {
                    case "h": return v * 3600.0;
                    case "m": return v * 60.0;
                    case "s": return v;
                    case "ms": return v / 1000.0;
                    case "f": return v / SafeRate(frameRate);
                    case "t": return v / SafeRate(tickRate);
                }
            }

            var parts = s.Split(':');
            if (parts.Length >= 3)
            {
                double hours = Num(parts[0]);
                double minutes = Num(parts[1]);
                double seconds;
                double frames = 0;
                if (parts.Length >= 4)
                {
                    seconds = Num(parts[2]);
                    frames = Num(parts[3]);
                }
                else
                {
                    seconds = Num(parts[2]);
                }
                return hours * 3600.0 + minutes * 60.0 + seconds + frames / SafeRate(frameRate);
            }
            if (parts.Length == 2)
                return Num(parts[0]) * 60.0 + Num(parts[1]);

            // 没有单位的裸数字按秒处理（少数生成器会省略单位）。
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var bare)
                ? bare : null;
        }

        private static double Num(string s) =>
            double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

        private static double SafeRate(double rate) => rate > 0.01 ? rate : 30.0;

        private static double ReadFrameRate(XElement root)
        {
            double rate = ReadDoubleAttr(root, "frameRate") ?? 30.0;

            // ttp:frameRateMultiplier="1000 1001"：有效帧率 = frameRate * num / den。
            var mul = root.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == "frameRateMultiplier")?.Value;
            if (!string.IsNullOrWhiteSpace(mul))
            {
                var pieces = mul.Trim().Split(' ', '\t');
                if (pieces.Length == 2
                    && double.TryParse(pieces[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
                    && double.TryParse(pieces[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den)
                    && den > 0)
                {
                    rate *= num / den;
                }
            }
            return SafeRate(rate);
        }

        private static double? ReadDoubleAttr(XElement e, string name)
        {
            var a = e.Attributes().FirstOrDefault(x => x.Name.LocalName == name);
            if (a == null) return null;
            return double.TryParse(a.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                ? v : null;
        }

        // ------------------------- XML 辅助 -------------------------

        private static bool IsTag(XElement e, string name)
            => string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

        private static bool HasAttr(XElement e, string name)
            => e.Attributes().Any(a => a.Name.LocalName == name);

        private static string? Attr(XElement e, string name)
        {
            var a = e.Attributes().FirstOrDefault(x => x.Name.LocalName == name);
            return a?.Value;
        }

        private static string? LangOf(XElement e)
        {
            var a = e.Attributes().FirstOrDefault(x => x.Name.LocalName == "lang");
            return string.IsNullOrWhiteSpace(a?.Value) ? null : a.Value.Trim();
        }

        /// <summary>沿祖先链取生效的 xml:lang（语言常写在包裹译文段的 &lt;div&gt; 上）。</summary>
        private static string? EffectiveLang(XElement e)
        {
            for (var cur = e; cur != null; cur = cur.Parent)
            {
                var l = LangOf(cur);
                if (l != null) return l;
            }
            return null;
        }

        /// <summary>段落语言的众数作为文档主语言；没有任何段落标注语言时退回根元素的 xml:lang。
        /// 不直接信任根语言：部分文件把 &lt;tt xml:lang&gt; 标成译文语言。</summary>
        private static string? PrimaryLanguage(List<XElement> paragraphs, string? rootLang)
        {
            var langs = paragraphs.Select(EffectiveLang)
                .Where(l => !string.IsNullOrEmpty(l))
                .ToList();
            if (langs.Count == 0) return rootLang;
            return langs.GroupBy(l => l!, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .First()
                .Key;
        }
    }
}
