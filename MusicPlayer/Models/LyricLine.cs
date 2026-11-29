using System;
using System.Collections.Generic;

namespace MusicPlayer.Models
{
    /// <summary>
    /// 逐字歌词中的单个词/字：精确起止时间（秒，相对歌曲起始）。
    /// 仅当歌词来自词级格式（TTML / .lrcx / lxlyric / 行内增强标签）时才存在。
    /// </summary>
    public sealed class LyricWordSegment
    {
        public double Start { get; }
        public double End { get; }
        public string Text { get; }

        private readonly bool _autoSpace;

        /// <summary>是否为和声（背景人声）词段。和声词不占用主唱时间轴：
        /// 渲染层把它排在同一条歌词行内的独立副行上，按自己的时间逐字擦除。</summary>
        public bool IsBackground { get; }

        public LyricWordSegment(double start, double end, string text)
            : this(start, end, text, true)
        {
        }

        /// <param name="autoSpace">true（默认）：英文/数字结尾的词自动补尾随空格，兼容按"词"分段的格式；
        /// false：完全按原始文本渲染，适用于 TTML 这类按音节分段、空格已存在于原文的格式。</param>
        public LyricWordSegment(double start, double end, string text, bool autoSpace)
            : this(start, end, text, autoSpace, false)
        {
        }

        public LyricWordSegment(double start, double end, string text, bool autoSpace, bool isBackground)
        {
            Start = start;
            End = end;
            Text = text;
            _autoSpace = autoSpace;
            IsBackground = isBackground;
        }

        /// <summary>
        /// 渲染用文本：默认情况下英文/数字结尾的词补一个尾随空格（中文逐字分词本身不含空格），
        /// 保证 WrapPanel 排布时英文单词之间不会粘连。autoSpace=false 时直接使用原文。
        /// </summary>
        public string DisplayText => _autoSpace && NeedsSpace ? Text + " " : Text;

        private bool NeedsSpace
        {
            get
            {
                if (Text.Length == 0) return false;
                char c = Text[Text.Length - 1];
                if (c == ' ') return false;
                return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')
                    || ",.;:!?)]".IndexOf(c) >= 0;
            }
        }

        public override string ToString() => $"[{Start:F2}-{End:F2}]{Text}";
    }

    /// <summary>
    /// A single line of timed lyrics (LRC).
    /// </summary>
    public sealed class LyricLine
    {
        public TimeSpan Time { get; }
        public string Text { get; }

        /// <summary>逐字词段。null / 空表示该行没有词级时间数据，渲染层退化为整行高亮。
        /// 只含主唱词；和声词在 <see cref="BackgroundSegments"/>。</summary>
        public IReadOnlyList<LyricWordSegment>? Segments { get; }

        /// <summary>和声（背景人声）词段。渲染为同一行下方的次级副行，
        /// 拥有独立的时间轴与逐字擦除，不参与主唱词的顺序更新。</summary>
        public IReadOnlyList<LyricWordSegment>? BackgroundSegments { get; }

        public bool HasSegments => Segments != null && Segments.Count > 0;

        public bool HasBackgroundSegments => BackgroundSegments != null && BackgroundSegments.Count > 0;

        /// <summary>译文（TTML 等格式中的翻译轨）。null / 空表示没有译文；
        /// 渲染层在原文下方显示一行较小的次级文字，不影响逐字擦除。</summary>
        public string? Translation { get; }

        /// <summary>和声（背景人声）译文。与主唱译文分开保存，渲染时另起一行。</summary>
        public string? BackgroundTranslation { get; }

        public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);

        public bool HasBackgroundTranslation => !string.IsNullOrWhiteSpace(BackgroundTranslation);

        /// <summary>对唱角色（TTML ttm:agent 的 id）。用于判定对唱行（见 IsDuetSecondary），
        /// 预留给后续"按角色分左右/分色"的对唱样式。</summary>
        public string? Agent { get; }

        /// <summary>TTML ttm:agent 的 type（person / other / group），决定对唱行的初始侧。</summary>
        public string? AgentType { get; }

        /// <summary>
        /// 显示层标记：该行是与上一行不同角色、且时间重叠的对唱行。
        /// 仅用于缩小字号，不改变行的独立性（滚动、抢唱、间奏仍按普通行处理）。
        /// </summary>
        public bool IsDuetSecondary { get; set; }

        /// <summary>
        /// 该句唱完的时刻（仅逐字行可精确得知：取最后一个词的结束时间）。
        /// 整行歌词没有句末时间时返回 null，由渲染层以下一句开始时间近似。
        /// 用于"抢唱"判断：相邻行时间重叠时，一句唱完但下一句仍在唱的时刻。
        /// </summary>
        public TimeSpan? EndTime
        {
            get
            {
                var segs = Segments;
                if (segs == null || segs.Count == 0) return null;
                double end = segs[segs.Count - 1].End;
                // 和声常拖在主唱尾音之后，句末时刻取两者较晚的一个。
                var bg = BackgroundSegments;
                if (bg != null && bg.Count > 0) end = Math.Max(end, bg[bg.Count - 1].End);
                double start = Time.TotalSeconds;
                if (!(end > start)) end = start + 0.05;
                return TimeSpan.FromSeconds(end);
            }
        }

        public LyricLine(TimeSpan time, string text)
        {
            Time = time;
            Text = text;
        }

        public LyricLine(TimeSpan time, string text, IReadOnlyList<LyricWordSegment>? segments,
            string? translation, string? agent = null, IReadOnlyList<LyricWordSegment>? backgroundSegments = null,
            string? backgroundTranslation = null, string? agentType = null)
            : this(time, text)
        {
            Segments = segments;
            BackgroundSegments = backgroundSegments;
            Translation = string.IsNullOrWhiteSpace(translation) ? null : translation;
            BackgroundTranslation = string.IsNullOrWhiteSpace(backgroundTranslation) ? null : backgroundTranslation;
            Agent = agent;
            AgentType = string.IsNullOrWhiteSpace(agentType) ? null : agentType.Trim();
        }

        public LyricLine(TimeSpan time, string text, IReadOnlyList<LyricWordSegment> segments)
            : this(time, text, segments, null)
        {
        }

        /// <summary>复制本行并替换译文；用于把同时间戳的普通译文行并入逐字行。</summary>
        public LyricLine WithTranslation(string? translation) =>
            new(Time, Text, Segments, translation, Agent, BackgroundSegments, BackgroundTranslation, AgentType)
            { IsDuetSecondary = IsDuetSecondary };

        public override string ToString() => $"[{Time:mm\\:ss\\.ff}] {Text}";
    }

    /// <summary>
    /// 一段长间奏等待区间：[<see cref="Start"/>, <see cref="End"/>] 内，前一句（<see cref="LineIndex"/>）
    /// 已唱完并上移离开焦点，后一句保持原位不动，两句之间显示三个依次呼吸的圆点。
    /// 仅用于显示层（CurrentLyrics），不参与 Track.Lyrics 的播放/媒体信息计算。
    /// </summary>
    public sealed class LyricInterlude
    {
        /// <summary>间奏前那一句在 CurrentLyrics 中的索引（该行此时已经唱完）。</summary>
        public int LineIndex { get; }

        /// <summary>间奏开始（前一句唱完）时刻，秒。</summary>
        public double Start { get; }

        /// <summary>间奏结束（后一句开始）时刻，秒。</summary>
        public double End { get; }

        public LyricInterlude(int lineIndex, TimeSpan start, TimeSpan end)
        {
            LineIndex = lineIndex;
            Start = start.TotalSeconds;
            End = end.TotalSeconds;
        }
    }
}
