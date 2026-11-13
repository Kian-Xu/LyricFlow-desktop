using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using MusicPlayer.Models;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;

namespace MusicPlayer.Controls
{
    /// <summary>
    /// 自绘歌词视图：把整个歌词渲染层移出 WPF 视觉树，用单个 SkiaSharp 画布一次性绘制，
    /// 取代原先"每行一个 ListBoxItem + 逐字 TextBlock + BlurEffect + CacheMode"的结构，
    /// 消除逐帧布局、逐字渐变画刷与离屏位图合成造成的掉帧。
    ///
    /// 布局只在尺寸/字号/数据变化时重算并缓存；逐帧循环只推进状态（播放行、滚动弹簧、
    /// 间奏位移、强调/增幅），并把结果直接画到画布。逐字擦除与微升完全由播放时间无状态
    /// 推导，seek/滚轮浏览后无需重建任何视觉对象。
    /// </summary>
    public class SkiaLyricsView : System.Windows.Controls.Grid
    {
        // ===================== 常量（与原 WPF 实现逐项一致） =====================
        private const double Tau = 0.167;               // 滚动/位移的指数阻尼时间常数
        private const double CenterRatio = 0.5;         // 居中行锚定在视口 50% 高度
        private const double OpacityStep = 0.28;        // 每远 1 行透明度递减
        private const double MinOpacity = 0.12;         // 透明度下限
        private const double BlurStep = 2.8;            // 每远 1 行模糊半径递增
        private const double MaxBlurRadius = 13;        // 模糊半径上限
        private const int ActiveRange = 8;              // 逐帧样式窗口（±8 行）
        private const int WordRange = 4;                // 逐字动画窗口（±4 行）
        private const double WordLiftPixels = 3;        // 词级微升高度（向上）
        private const double WordLiftRamp = 1.0;        // 微升推进时长
        private const double InterludeHoldSeconds = 1.0;
        private const double InterludeMoveSeconds = 0.35;
        private const double InterludeSettleSeconds = 0.45;
        private const double InterludeRollLead = 0.35;  // 位置接管提前量
        private const double InterludeGrace = 2.0;      // End 后的位移回正宽限
        private const double DotPeriod = 2.8;
        private const double DotFadeIn = 0.5;
        private const double DotFadeOut = 0.35;
        private const double DotDiameter = 9;
        private const double DotSlot = 21;              // 6+9+6，圆点中心间距
        private const double ContentPadX = 8;           // ContentPresenter 水平内边距
        private const double TranslationTopMargin = 2;
        private const double HarmonyTopMargin = 1;
        private const double DuetScale = 0.82;
        private const double HarmonyScale = 0.62;
        private const double TranslationScale = 0.40;
        private const double LineSpacingRatio = 1.20;   // 句距 = 主行高 * 1.20（原 1.36，收紧约 12%）
        private const double MaxWholeLineHeightRatio = 6; // 整行最多 6 行高后省略
        private const double WheelScrollPixels = 72;     // 滚轮每格浏览的像素
        private const double BrowseResumeSeconds = 3.0;  // 停止操作后恢复自动跟随的等待时间

        // ===================== 宿主回调 =====================
        /// <summary>当前播放位置（秒，原始播放位置，不含歌词延迟，与原渲染循环一致）。</summary>
        public Func<double>? PositionSeconds { get; set; }
        /// <summary>是否正在播放。</summary>
        public Func<bool>? IsPlaying { get; set; }
        /// <summary>跳转到指定秒（点击歌词行）。</summary>
        public Action<double>? SeekToSeconds { get; set; }

        // ===================== 数据 =====================
        private LyricLine[] _lines = Array.Empty<LyricLine>();
        private LyricInterlude[] _interludes = Array.Empty<LyricInterlude>();
        private double[] _lineStarts = Array.Empty<double>();
        private double[] _lineEnds = Array.Empty<double>();
        private bool _hasDuetLines;

        // ===================== 外观 =====================
        private SKColor _accent = new SKColor(0x63, 0x66, 0xF1);
        private SKColor _inactive = new SKColor(0x6B, 0x72, 0x80);
        private SKColor _translation = new SKColor(0x6B, 0x72, 0x80);
        private double _fontSize = 27;
        private int _weightIndex = 1; // 0=Regular 1=Bold 2=Heavy
        private bool _fullscreen;

        private static SKTypeface? _tfRegular, _tfBold, _tfHeavy;
        // 主字体（内嵌 AlibabaPuHuiTi）缺字时的系统 fallback 缓存：按码点缓存，
        // 日文长音符"ー"、特殊符号等外语字形用系统字体补齐，避免渲染成方框（tofu）。
        private static readonly Dictionary<int, SKTypeface?> _fallbackTypefaces = new();

        // ===================== 布局缓存 =====================
        private sealed class WordBox
        {
            public int SegIndex;
            public string Text = "";
            public float X, Y;      // 相对行内容区原点（已含行对齐）
            public float Width;
        }

        private sealed class LineLayout
        {
            public bool IsWordLine;
            public float MainFontSize;
            public float MainLineHeight;
            public SKFont? MainFont, HarmonyFont, TransFont;
            public List<WordBox> Words = new();
            public float MainHeight;
            // 和声副行（词级：BackgroundSegments 独立时间轴，逐字擦除）
            public bool HasHarmony;
            public float HarmonyFontSize, HarmonyLineHeight, HarmonyTop, HarmonyHeight;
            public List<WordBox> HarmonyWords = new();
            // 译文副行
            public bool HasTranslation;
            public float TransFontSize, TransLineHeight, TransTop, TransHeight;
            public List<string> TransLines = new();
            // 整行（无词级）
            public List<string> WholeLines = new();
            public float ContentHeight;   // 不含句距
            public float BlockHeight;     // 含句距（= 原容器 ActualHeight）
        }

        private LineLayout[] _layouts = Array.Empty<LineLayout>();
        private double[] _lineTops = Array.Empty<double>();
        private double[] _lineCenters = Array.Empty<double>();
        private double _totalHeight;
        private double _layoutWidth = -1, _layoutFontSize = -1;
        private int _layoutWeight = -1;
        private bool _layoutFullscreen;
        private bool _layoutDirty = true;

        // ===================== 动画状态 =====================
        private readonly SKElement _skia;
        private bool _loopSubscribed;
        private TimeSpan _lastFrameTs = TimeSpan.Zero;
        private TimeSpan _lastPaintTs = TimeSpan.Zero;
        private const double MinPaintIntervalSeconds = 1.0 / 60.0;
        private bool _hasWordLyrics;
        private bool _hasInterludes;
        private double _curSeconds;
        private bool _playing;

        // 播放行（小数视图位置）与锚定
        private double _playLine = -1;
        private int _anchorIdx = -1, _nextIdx = -1;
        private int _startIdx = -1;      // 上一次"最新开始行"
        private int _anchorMemory = -1;  // 居中行（跨帧保持）

        // 滚动
        private double _scrollOffset, _scrollTarget;
        private bool _snapPending = true;
        private bool _browsing;       // 滚轮浏览中：暂停自动跟随
        private double _browseIdle;   // 最近一次滚轮操作后的静止时长
        private bool _hovering;       // 鼠标悬停歌词区域：临时清除全部模糊

        // 间奏
        private double _interludeLift = double.NaN;
        private double _liftValue;
        private int _liftLastIdx = -1;
        private double _liftRatio;

        // 行级平滑状态
        private double[] _emphasis = Array.Empty<double>();
        private double[] _singBoost = Array.Empty<double>();
        private double[] _opacity = Array.Empty<double>();
        private double[] _radius = Array.Empty<double>();
        private bool[] _singing = Array.Empty<bool>();
        private bool[] _active = Array.Empty<bool>();
        // 模糊档位稳定性：档位变化期间走实时路径，连续稳定若干帧后才写位图缓存
        private int[] _sigmaQ = Array.Empty<int>();
        private byte[] _sigmaStable = Array.Empty<byte>();

        // 重绘判定
        private double _prevScroll = double.NaN, _prevLift = double.NaN;
        private double _prevCur = double.NaN;
        private bool _forceRedraw = true;

        // ===================== 字体缓存（显式 SKFont） =====================
        private readonly Dictionary<(SKTypeface tf, float size), SKFont> _fonts = new();

        private SKFont GetFont(SKTypeface tf, float size)
        {
            var key = (tf, size);
            if (!_fonts.TryGetValue(key, out var f))
            {
                // Subpixel 默认 false：字形的水平落点会被四舍五入到整像素，
                // 逐字布局累计的小数宽度（右对齐的译文/对唱行、擦除渐变边缘）会出现整像素跳变。
                // 注意：Subpixel 只作用于水平字形定位；垂直基线仍会被 Skia 取整。
                // 需要垂直亚像素的歌词文本改走 SKPath（见下方文本路径缓存），
                // 这里保留 Subpixel=true 给路径不可用时的 DrawText 回退。
                f = new SKFont(tf, size) { Edging = SKFontEdging.Antialias, Subpixel = true };
                _fonts[key] = f;
            }
            return f;
        }

        // ===================== 静态行位图缓存 =====================
        // 非活跃行原先每帧 SaveLayer(整幅画布) + 高斯模糊（软件渲染下极贵）。
        // 现在静态行（无逐字擦除/微升进行中）按"行+布局代次+配色代次+内容指纹+量化sigma"
        // 栅格化一次（含模糊），之后每帧仅按浮点坐标 blit（线性采样 → 亚像素平滑滚动），
        // 行透明度在 blit 时经画笔 alpha 施加。栅格化复用 DrawLine，因此文本同样走
        // SKPath，实时绘制与缓存内容使用同一套亚像素字形轮廓。
        private sealed class LineImageEntry
        {
            public SKImage Image = null!;
            public float Left, Top, Width, Height; // 逻辑像素，相对行原点（含模糊扩散留白）
            public long Bytes;                     // 位图字节数，用于总内存预算
            public long LastUse;
        }

        private readonly Dictionary<long, LineImageEntry> _lineImages = new();
        private long _lineImageBytes;
        private readonly SKPaint _textPaint = new() { IsAntialias = true };
        // 行位图缓存用小数目标矩形 blit，必须开启 IsAntialias（否则 Skia 会按整像素
        // 落点采样，缓存行仍只能整像素滚动；实测 IsAntialias=false 时 0.125/0.25px
        // 相位输出完全相同，true 时才有亚像素灰度变化）。
        private readonly SKPaint _blitPaint = new() { IsAntialias = true };
        private readonly SKPaint _dotPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
        private readonly SKSamplingOptions _blitSampling = new(SKFilterMode.Linear, SKMipmapMode.None);
        private int _layoutGen, _colorGen;
        private float _renderScale = -1;
        private long _frameCounter;
        private const int MaxLineImages = 64;
        private const long MaxLineImageBytes = 96L * 1024 * 1024;
        private const byte SigmaStableFrames = 6; // 模糊档位稳定约 100ms 后才写缓存
        // 实时模糊画笔/滤镜按量化档位复用，避免过渡期每帧每行新建
        private readonly Dictionary<int, SKPaint> _liveBlurPaints = new();
        private readonly Dictionary<int, SKImageFilter> _liveBlurFilters = new();

        // ===================== 文本矢量路径缓存（垂直亚像素） =====================
        // DrawText 的字形缓存只支持水平亚像素定位，基线 Y 会被取整到设备像素，
        // 因此滚动、间奏整行位移、逐词微升直接 DrawText 时只能整像素跳变。
        // 把需要浮点定位的文本转成 SKPath 再 DrawPath：路径光栅化在设备空间按
        // 亚像素计算覆盖率，垂直方向也能连续移动；路径同时可用作行位图缓存的
        // 栅格化源，保证实时绘制与缓存内容一致。
        private sealed class TextPathEntry
        {
            public SKPath[] Paths = Array.Empty<SKPath>();
            public bool Failed;   // 路径不可用（如彩色 emoji），回退 DrawText
            public long LastUse;  // 以 _frameCounter 记 LRU
        }

        private readonly Dictionary<(SKFont Font, string Text), TextPathEntry> _textPaths = new();
        private const int MaxTextPathEntries = 2048;

        /// <summary>取一段文本的路径（词/行局部坐标，基线 y=0）。返回 false 时调用方回退 DrawText。</summary>
        private bool TryGetTextPaths(SKFont font, string text, out SKPath[] paths)
        {
            paths = Array.Empty<SKPath>();
            if (string.IsNullOrEmpty(text)) return false;

            var key = (font, text);
            if (_textPaths.TryGetValue(key, out var hit))
            {
                hit.LastUse = _frameCounter;
                paths = hit.Paths;
                return !hit.Failed;
            }

            var entry = BuildTextPathEntry(font, text);
            entry.LastUse = _frameCounter;
            if (_textPaths.Count >= MaxTextPathEntries) EvictTextPaths(Math.Max(1, MaxTextPathEntries / 64));
            _textPaths[key] = entry;
            paths = entry.Paths;
            return !entry.Failed;
        }

        private TextPathEntry BuildTextPathEntry(SKFont font, string text)
        {
            var entry = new TextPathEntry();
            var built = new List<SKPath>();
            try
            {
                // 复用现有缺字拆分：主字体覆盖的字整段建路径，缺字码点用系统 fallback 字体。
                var runs = BuildFallbackRuns(font, text);
                if (runs.Count == 0)
                {
                    entry.Failed = true;
                    return entry;
                }

                foreach (var r in runs)
                {
                    var p = r.Font.GetTextPath(r.Text, new SKPoint(r.X, 0));
                    if (p == null)
                    {
                        entry.Failed = true;
                        break;
                    }
                    // 位图字形（彩色 emoji）会得到空路径。空白 run 允许为空；
                    // 只要有一个可见 run 没有轮廓，就整词回退 DrawText，避免吞字。
                    if (p.PointCount == 0 && HasNonWhitespace(r.Text))
                    {
                        p.Dispose();
                        entry.Failed = true;
                        break;
                    }
                    built.Add(p);
                }
            }
            catch
            {
                entry.Failed = true;
            }

            if (entry.Failed)
            {
                foreach (var p in built) p.Dispose();
                return entry;
            }

            entry.Paths = built.ToArray();
            return entry;
        }

        private static bool HasNonWhitespace(string text)
        {
            foreach (char c in text) if (!char.IsWhiteSpace(c)) return true;
            return false;
        }

        /// <summary>按 LRU 淘汰路径并释放 native 资源。</summary>
        private void EvictTextPaths(int count)
        {
            for (int k = 0; k < count && _textPaths.Count > 0; k++)
            {
                (SKFont Font, string Text) oldestKey = default;
                long oldestUse = long.MaxValue;
                bool found = false;
                foreach (var kv in _textPaths)
                {
                    if (!found || kv.Value.LastUse < oldestUse)
                    {
                        oldestKey = kv.Key;
                        oldestUse = kv.Value.LastUse;
                        found = true;
                    }
                }
                if (!found) break;
                var entry = _textPaths[oldestKey];
                foreach (var p in entry.Paths) p.Dispose();
                _textPaths.Remove(oldestKey);
            }
        }

        private void ClearTextPathCache()
        {
            foreach (var entry in _textPaths.Values)
                foreach (var p in entry.Paths) p.Dispose();
            _textPaths.Clear();
        }

        // ===================== 构造 =====================
        public SkiaLyricsView()
        {
            Cursor = Cursors.Hand;
            _skia = new SKElement { Focusable = false };
            _skia.PaintSurface += OnPaintSurface;
            Children.Add(_skia);

            SizeChanged += (_, _) =>
            {
                _layoutDirty = true;
                if (!_browsing) _snapPending = true;
                _forceRedraw = true;
            };
            IsVisibleChanged += (_, e) =>
            {
                if ((bool)e.NewValue) StartLoop();
                else StopLoop();
            };

            PreviewMouseLeftButtonUp += OnMouseUp;
            PreviewMouseWheel += OnMouseWheel;
            MouseEnter += (_, _) => { _hovering = true; _forceRedraw = true; };
            MouseLeave += (_, _) => { _hovering = false; _forceRedraw = true; };
            Unloaded += (_, _) => ClearTextPathCache();
        }

        // ===================== 对外 API =====================
        public void SetLyrics(IReadOnlyList<LyricLine>? lines, IReadOnlyList<LyricInterlude>? interludes)
        {
            _lines = lines == null ? Array.Empty<LyricLine>() : new List<LyricLine>(lines).ToArray();
            _interludes = interludes == null ? Array.Empty<LyricInterlude>() : new List<LyricInterlude>(interludes).ToArray();
            _hasDuetLines = false;
            _hasWordLyrics = false;
            foreach (var l in _lines)
            {
                if (l.IsDuetSecondary) _hasDuetLines = true;
                if (l.Segments is { Count: > 0 } || l.BackgroundSegments is { Count: > 0 })
                    _hasWordLyrics = true;
            }
            _hasInterludes = _interludes.Length > 0;
            _lastPaintTs = TimeSpan.Zero;

            RebuildTiming();
            _layoutDirty = true;
            ResetScroll();
            StartLoop();
        }

        public void SetColors(System.Windows.Media.Color accent, System.Windows.Media.Color inactive, System.Windows.Media.Color translation)
        {
            _accent = ToSk(accent);
            _inactive = ToSk(inactive);
            _translation = ToSk(translation);
            _colorGen++;
            ClearImageCache(); // 颜色已烘焙进缓存位图
            _forceRedraw = true;
        }

        public void SetFont(double fontSize, int weightIndex)
        {
            if (Math.Abs(_fontSize - fontSize) > 0.01 || _weightIndex != weightIndex)
            {
                _fontSize = fontSize;
                _weightIndex = weightIndex;
                _layoutDirty = true;
                if (!_browsing) _snapPending = true;
                _forceRedraw = true;
            }
        }

        public void SetFullscreen(bool fullscreen)
        {
            if (_fullscreen != fullscreen)
            {
                _fullscreen = fullscreen;
                _layoutDirty = true;
                _forceRedraw = true;
            }
        }

        public void ResetScroll()
        {
            _startIdx = -1;
            _anchorMemory = -1;
            _scrollOffset = 0; _scrollTarget = 0;
            _snapPending = true;
            _interludeLift = double.NaN;
            _liftValue = 0; _liftLastIdx = -1; _liftRatio = 0;
            _lastFrameTs = TimeSpan.Zero;
            _prevScroll = double.NaN; _prevLift = double.NaN; _prevCur = double.NaN;
            _forceRedraw = true;
        }

        /// <summary>外部状态变化（播放/暂停/seek/换色）时唤醒重绘。</summary>
        public void InvalidateLyrics() => _forceRedraw = true;

        // ===================== 时间缓存 =====================
        private void RebuildTiming()
        {
            int n = _lines.Length;
            _lineStarts = new double[n];
            _lineEnds = new double[n];
            for (int i = 0; i < n; i++)
            {
                _lineStarts[i] = _lines[i].Time.TotalSeconds;
                var end = _lines[i].EndTime;
                if (end.HasValue) _lineEnds[i] = end.Value.TotalSeconds;
                else if (i + 1 < n) _lineEnds[i] = _lineStarts[i + 1];
                else _lineEnds[i] = double.MaxValue;
            }
            _emphasis = new double[n];
            _singBoost = new double[n];
            _opacity = new double[n];
            _radius = new double[n];
            _singing = new bool[n];
            _active = new bool[n];
            _sigmaQ = new int[n];
            _sigmaStable = new byte[n];
        }

        // ===================== 字体 =====================
        private static SKTypeface GetMainTypeface(int weight)
        {
            switch (weight)
            {
                case 0: return _tfRegular ??= LoadTypeface("AlibabaPuHuiTi-Regular.ttf");
                case 2: return _tfHeavy ??= LoadTypeface("AlibabaPuHuiTi-Heavy.ttf");
                default: return _tfBold ??= LoadTypeface("AlibabaPuHuiTi-Bold.ttf");
            }
        }

        private static SKTypeface LoadTypeface(string fileName)
        {
            try
            {
                var uri = new Uri("pack://application:,,,/Assets/Fonts/" + fileName);
                var info = Application.GetResourceStream(uri);
                if (info != null)
                {
                    using var s = info.Stream;
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    var tf = SKTypeface.FromData(SKData.CreateCopy(ms.ToArray()));
                    if (tf != null) return tf;
                }
            }
            catch { /* 落到系统字体 */ }
            return SKTypeface.FromFamilyName("Microsoft YaHei");
        }

        private static SKTypeface? GetFallbackTypeface(int codepoint)
        {
            if (_fallbackTypefaces.TryGetValue(codepoint, out var tf)) return tf;
            tf = SKFontManager.Default.MatchCharacter(codepoint);
            _fallbackTypefaces[codepoint] = tf;
            return tf;
        }

        private static SKColor ToSk(System.Windows.Media.Color c) => new SKColor(c.R, c.G, c.B, c.A);

        // ===================== 逐帧循环 =====================
        private void StartLoop()
        {
            if (_loopSubscribed) return;
            _loopSubscribed = true;
            _lastFrameTs = TimeSpan.Zero;
            _lastPaintTs = TimeSpan.Zero;
            System.Windows.Media.CompositionTarget.Rendering += OnFrame;
        }

        private void StopLoop()
        {
            if (!_loopSubscribed) return;
            _loopSubscribed = false;
            System.Windows.Media.CompositionTarget.Rendering -= OnFrame;
        }

        private void OnFrame(object? sender, EventArgs e)
        {
            if (!IsVisible || _lines.Length == 0) return;
            // 最小化时 WPF 仍可能派发 Rendering；不在后台空转全量绘制。
            if (Window.GetWindow(this) is { WindowState: WindowState.Minimized }) return;

            var ts = TimeSpan.FromSeconds(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
            double rawDt = _lastFrameTs == TimeSpan.Zero ? 1.0 / 60 : (ts - _lastFrameTs).TotalSeconds;
            _lastFrameTs = ts;
            if (rawDt <= 0 || rawDt > 0.5) rawDt = 1.0 / 60;
            double dt = rawDt;

            double cur = PositionSeconds?.Invoke() ?? 0;
            _playing = IsPlaying?.Invoke() ?? false;
            _curSeconds = cur;

            EnsureLayout();
            if (_layouts.Length == 0) return;

            double viewH = ActualHeight;
            if (viewH <= 0) return;

            // ---- 播放行（小数视图位置） ----
            _playLine = ComputePlayLine(cur, out _anchorIdx, out _nextIdx);
            double scrollCenter = CenterAt(_playLine, _anchorIdx, _nextIdx);
            double stylePlayLine = _playLine;

            // ---- 间奏：位置接管 + 整行位移 ----
            var interlude = FindActiveInterlude(cur);
            bool live = interlude != null && cur <= interlude.End;
            bool liftValid = interlude != null
                && interlude.LineIndex >= 0
                && interlude.LineIndex + 1 < _layouts.Length;

            if (live && liftValid)
            {
                int li = interlude!.LineIndex;
                double aC = _lineCenters[li], bC = _lineCenters[li + 1];
                double rowGap = bC - aC;
                if (rowGap > 0.5)
                {
                    double rollStart = interlude.End - InterludeRollLead;
                    if (cur < rollStart)
                    {
                        scrollCenter = aC;
                        stylePlayLine = li;
                    }
                    else
                    {
                        double p = Smoothstep(Math.Clamp((cur - rollStart) / InterludeRollLead, 0, 1));
                        scrollCenter = aC + (bC - aC) * p;
                        stylePlayLine = li + p;
                    }
                }
            }

            _scrollTarget = scrollCenter - viewH * CenterRatio;

            // ---- 滚轮浏览：停止操作 3 秒后恢复自动跟随 ----
            if (_browsing)
            {
                _browseIdle += dt;
                if (_browseIdle >= BrowseResumeSeconds)
                {
                    _browsing = false;
                    _prevScroll = double.NaN;
                }
            }

            // ---- 吸附（数据/尺寸变化后的首帧） ----
            if (_snapPending)
            {
                _scrollOffset = _scrollTarget;
                _snapPending = false;
            }
            else if (!_browsing)
            {
                double k = 1 - Math.Exp(-dt / Tau);
                _scrollOffset += (_scrollTarget - _scrollOffset) * k;
                if (!_playing && Math.Abs(_scrollTarget - _scrollOffset) < 0.1)
                    _scrollOffset = _scrollTarget;
            }

            // ---- 间奏位移（上移一整行 + 宽限回正） ----
            _liftLastIdx = -1;
            _liftValue = 0;
            _liftRatio = 0;
            if (interlude != null && liftValid)
            {
                int li = interlude.LineIndex;
                double aC = _lineCenters[li], bC = _lineCenters[li + 1];
                double rowGap = bC - aC;
                if (rowGap > 0.5)
                {
                    if (live)
                    {
                        GetInterludeTiming(interlude, out double hold, out double move);
                        double ramp = Smoothstep(Math.Clamp((cur - interlude.Start - hold) / move, 0, 1));
                        double targetLift = -rowGap * ramp;
                        if (double.IsNaN(_interludeLift) || _browsing) _interludeLift = targetLift;
                        else
                        {
                            _interludeLift += (targetLift - _interludeLift) * (1 - Math.Exp(-dt / Tau));
                            if (!_playing && Math.Abs(targetLift - _interludeLift) < 0.1)
                                _interludeLift = targetLift;
                        }
                        _liftValue = Math.Clamp(_interludeLift, -rowGap, 0);
                    }
                    else
                    {
                        _interludeLift = double.NaN;
                        // 宽限期：随全局偏移追赶，位移线性回正
                        _liftValue = Math.Clamp(-aC - rowGap + _scrollOffset + viewH * CenterRatio, -rowGap, 0);
                    }
                    // 滚轮浏览/seek 导致偏移偏离锚定时收紧位移，避免内容被推出视口
                    _liftValue = Math.Max(_liftValue, -aC - rowGap + _scrollOffset + viewH * CenterRatio);
                    _liftLastIdx = li;
                    _liftRatio = Math.Min(1, Math.Abs(_liftValue) / rowGap);
                }
            }
            else
            {
                _interludeLift = double.NaN;
            }

            // ---- 行级样式（透明度/模糊/强调/增幅） ----
            bool stylesMoving = UpdateLineStates(stylePlayLine, _anchorIdx, cur, dt, interlude);

            // ---- 重绘判定 ----
            // 播放位置跳变（暂停中 seek）同样需要重绘：擦除/微升由时间推导。
            // 没有词级数据时不再因为 _playing 强制每帧重绘：滚动/换行由偏移差触发，
            // 大幅减少普通 LRC 在播放期间的无效全量绘制。
            bool interludeAnimating = _playing && _hasInterludes && interlude != null;
            bool moved = _forceRedraw
                || (_playing && _hasWordLyrics)
                || interludeAnimating
                || double.IsNaN(_prevScroll)
                || Math.Abs(cur - _prevCur) > 0.0005
                || Math.Abs(_scrollOffset - _prevScroll) > 0.01
                || Math.Abs(_liftValue - _prevLift) > 0.01
                || stylesMoving;
            _prevCur = cur;

            // 高刷屏上 CompositionTarget 可能高于 60Hz；限制到 60fps，避免
            // 对整幅 SKElement 做无意义的软件光栅化。强制重绘（换歌/换色等）不受限。
            bool paintDue = _forceRedraw
                || _lastPaintTs == TimeSpan.Zero
                || (ts - _lastPaintTs).TotalSeconds >= MinPaintIntervalSeconds;
            if (moved && paintDue)
            {
                _prevScroll = _scrollOffset;
                _prevLift = _liftValue;
                _forceRedraw = false;
                _lastPaintTs = ts;
                _skia.InvalidateVisual();
            }
        }

        // ===================== 播放行计算（抢唱/LEAD 过渡） =====================
        private double ComputePlayLine(double t, out int anchorIdx, out int nextIdx)
        {
            int n = _lines.Length;
            int started = FindStarted(t);
            if (started < 0) started = 0;

            if (started != _startIdx)
            {
                _startIdx = started;
                _anchorMemory = FirstUnfinished(t, started);
            }
            if (_anchorMemory < 0) _anchorMemory = Math.Min(started, n - 1);
            else if (_anchorMemory >= n) _anchorMemory = n - 1;
            anchorIdx = _anchorMemory;

            nextIdx = anchorIdx;
            double nextT = 0;
            for (int j = started + 1; j < n && j <= started + 5; j++)
            {
                double sj = _lineStarts[j];
                int pred = Math.Max(anchorIdx, FirstUnfinished(sj, j));
                if (pred != anchorIdx) { nextIdx = pred; nextT = sj; break; }
            }

            double q = 0;
            if (nextIdx != anchorIdx)
            {
                double anchorT = _lineStarts[anchorIdx];
                double lead = Math.Min(0.35, Math.Max(0.05, (nextT - anchorT) * 0.5));
                double toNext = nextT - t;
                if (toNext <= lead) q = Math.Clamp((lead - toNext) / lead, 0, 1);
            }
            double eased = q * q * (3 - 2 * q);
            return anchorIdx + (nextIdx - anchorIdx) * eased;
        }

        private int FindStarted(double t)
        {
            int lo = 0, hi = _lines.Length - 1, result = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (_lineStarts[mid] <= t) { result = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return result;
        }

        private int FirstUnfinished(double t, int lastStarted)
        {
            int max = Math.Min(lastStarted, _lines.Length - 1);
            for (int i = 0; i <= max; i++)
                if (_lineEnds[i] > t) return i;
            return Math.Max(0, max);
        }

        private double CenterAt(double viewIndex, int idx, int nextIdx)
        {
            if (_lineCenters.Length == 0) return 0;
            if (nextIdx <= idx) return _lineCenters[idx];
            double frac = (viewIndex - idx) / (nextIdx - idx);
            return _lineCenters[idx] + (_lineCenters[nextIdx] - _lineCenters[idx]) * frac;
        }

        // ===================== 间奏时序 =====================
        private LyricInterlude? FindActiveInterlude(double t)
        {
            LyricInterlude? found = null;
            for (int i = 0; i < _interludes.Length; i++)
            {
                if (t < _interludes[i].Start) break;
                found = _interludes[i];
            }
            return found != null && t <= found.End + InterludeGrace ? found : null;
        }

        private static void GetInterludeTiming(LyricInterlude interlude, out double hold, out double move)
        {
            double duration = interlude.End - interlude.Start;
            hold = Math.Min(InterludeHoldSeconds, Math.Max(0, duration * 0.35));
            move = Math.Min(InterludeMoveSeconds, Math.Max(0.15, duration - hold - 0.3));
        }

        // ===================== 行级样式 =====================
        private bool UpdateLineStates(double playLine, int anchorIdx, double cur, double dt, LyricInterlude? interlude)
        {
            int n = _lines.Length;
            bool moving = false;

            for (int i = 0; i < n; i++)
            {
                double lineStart = _lineStarts[i];
                double lineEnd = _lineEnds[i];
                if (interlude != null && i == interlude.LineIndex)
                    lineEnd = Math.Min(lineEnd, interlude.Start + Math.Min(InterludeHoldSeconds, Math.Max(0, (interlude.End - interlude.Start) * 0.35)));

                bool singing = cur >= lineStart && cur < lineEnd;
                _singing[i] = singing;

                double dist = i - playLine;
                if (i <= _liftLastIdx) dist -= _liftRatio;
                double abs = Math.Abs(dist);

                // 对唱强调：正在唱且不是居中行时提亮
                double targetEmph = 0;
                if (_hasDuetLines)
                {
                    targetEmph = singing && i != anchorIdx ? 1 : 0;
                    if (abs > ActiveRange) targetEmph = 0;
                }
                double emph = _emphasis[i];
                if (Math.Abs(targetEmph - emph) < 0.005) emph = targetEmph;
                else { emph += (targetEmph - emph) * (1 - Math.Exp(-dt / 0.16)); moving = true; }
                _emphasis[i] = emph;

                double opacity = 1 - abs * OpacityStep;
                if (opacity < MinOpacity) opacity = MinOpacity;
                double radius = abs * BlurStep;
                if (radius > MaxBlurRadius) radius = MaxBlurRadius;

                if (emph > 0.001)
                {
                    opacity += (1 - opacity) * emph;
                    radius *= 1 - emph;
                }

                // 正在唱的行：提亮去模糊；离开后指数衰减
                double boost = _singBoost[i];
                if (singing)
                {
                    double nb = boost + (1 - boost) * (1 - Math.Exp(-dt / 0.18));
                    if (Math.Abs(1 - nb) < 0.001) nb = 1;
                    if (Math.Abs(nb - boost) > 0.001) moving = true;
                    boost = nb;
                }
                else if (boost > 0.001)
                {
                    // 平滑衰减，不因行已滚远（abs>1.5）就瞬间清零：
                    // 否则 radius/opacity 会跳变，唱完那一下"突变为模糊/变淡"。
                    boost = boost * Math.Exp(-dt / 0.18);
                    moving = true;
                }
                _singBoost[i] = boost;
                if (boost > 0.001)
                {
                    opacity += (1 - opacity) * boost;
                    radius *= 1 - boost;
                }

                if (radius > 0.05) radius = Math.Round(radius * 2) * 0.5;
                // 鼠标悬停在歌词上时清除全部模糊，离开后按原规则恢复
                if (_hovering) radius = 0;

                if (Math.Abs(_opacity[i] - opacity) > 0.002 || Math.Abs(_radius[i] - radius) > 0.01)
                    moving = true;
                _opacity[i] = opacity;
                _radius[i] = radius;

                // sigma = radius / 2；与缓存键一致按 0.25 档量化。档位连续稳定后才允许进缓存。
                int sigmaQ = (int)Math.Round(radius * 2);
                if (sigmaQ == _sigmaQ[i])
                {
                    if (_sigmaStable[i] < SigmaStableFrames) _sigmaStable[i]++;
                }
                else
                {
                    _sigmaQ[i] = sigmaQ;
                    _sigmaStable[i] = 0;
                }
                _active[i] = abs < 0.5 || emph > 0.6;
            }
            return moving;
        }

        // ===================== 布局 =====================
        private void EnsureLayout()
        {
            double w = ActualWidth;
            if (w <= 1) return;
            if (!_layoutDirty
                && Math.Abs(_layoutWidth - w) < 0.5
                && Math.Abs(_layoutFontSize - _fontSize) < 0.01
                && _layoutWeight == _weightIndex
                && _layoutFullscreen == _fullscreen
                && _layouts.Length == _lines.Length)
                return;
            BuildLayout(w);
        }

        private void BuildLayout(double width)
        {
            int n = _lines.Length;
            _layouts = new LineLayout[n];
            _lineTops = new double[n];
            _lineCenters = new double[n];

            var mainTf = GetMainTypeface(_weightIndex);
            var regTf = _tfRegular ??= LoadTypeface("AlibabaPuHuiTi-Regular.ttf");

            double mainSize = _fontSize;
            double mainLineH = mainSize * 1.2;
            double duetSize = Math.Round(mainSize * DuetScale);
            double duetLineH = duetSize * 1.2;
            double harmonySize = Math.Max(9, Math.Round(mainSize * HarmonyScale));
            double harmonyLineH = harmonySize * 1.2;
            double transSize = Math.Max(9, Math.Round(mainSize * TranslationScale));
            double transLineH = transSize * 1.35;
            double maxWholeH = mainLineH * MaxWholeLineHeightRatio;

            float avail = (float)(width - ContentPadX * 2);
            if (avail < 10) avail = 10;

            double y = 0;
            for (int i = 0; i < n; i++)
            {
                var line = _lines[i];
                bool duet = line.IsDuetSecondary;
                float fsize = (float)(duet ? duetSize : mainSize);
                float lineH = (float)(duet ? duetLineH : mainLineH);

                var layout = new LineLayout
                {
                    MainFontSize = fsize,
                    MainLineHeight = lineH,
                    IsWordLine = line.HasSegments,
                    MainFont = GetFont(mainTf, fsize),
                };

                if (line.HasSegments)
                {
                    LayoutWords(line.Segments!, layout.MainFont, avail, lineH, 0, layout.Words, duet);
                    int rows = 0;
                    foreach (var w in layout.Words) rows = Math.Max(rows, (int)Math.Round(w.Y / lineH) + 1);
                    layout.MainHeight = Math.Max(1, rows) * lineH;
                }
                else
                {
                    layout.WholeLines = WrapText(layout.MainFont, line.Text, avail, (float)maxWholeH, lineH);
                    layout.MainHeight = Math.Max(1, layout.WholeLines.Count) * lineH;
                }

                float cursor = layout.MainHeight;

                // 和声副行：词级渲染——用 BackgroundSegments 自己的文本与时间轴逐字擦除，
                // 对齐随主行（普通模式居中 / 全屏左对齐）
                if (line.HasBackgroundSegments)
                {
                    layout.HasHarmony = true;
                    layout.HarmonyFontSize = (float)harmonySize;
                    layout.HarmonyLineHeight = (float)harmonyLineH;
                    layout.HarmonyTop = cursor + (float)HarmonyTopMargin;
                    layout.HarmonyFont = GetFont(mainTf, layout.HarmonyFontSize);
                    LayoutWords(line.BackgroundSegments!, layout.HarmonyFont, avail, layout.HarmonyLineHeight, layout.HarmonyTop, layout.HarmonyWords, duet);
                    int hrows = 0;
                    foreach (var w in layout.HarmonyWords) hrows = Math.Max(hrows, (int)Math.Round((w.Y - layout.HarmonyTop) / layout.HarmonyLineHeight) + 1);
                    layout.HarmonyHeight = Math.Max(1, hrows) * layout.HarmonyLineHeight;
                    cursor = layout.HarmonyTop + layout.HarmonyHeight;
                }

                // 译文副行
                if (line.HasTranslation)
                {
                    layout.HasTranslation = true;
                    layout.TransFontSize = (float)transSize;
                    layout.TransLineHeight = (float)transLineH;
                    layout.TransTop = cursor + (float)TranslationTopMargin;
                    layout.TransFont = GetFont(regTf, layout.TransFontSize);
                    // 用正无穷表示“不限制行数”。此前误传 float.MaxValue（有限值），
                    // WrapText 里 (int)(maxHeight / lineH) 溢出成负数，maxRows 被兜成 1，
                    // 导致长译文只显示一行并截断省略，无法换行。
                    layout.TransLines = WrapText(layout.TransFont, line.Translation!, avail, float.PositiveInfinity, layout.TransLineHeight);
                    layout.TransHeight = Math.Max(1, layout.TransLines.Count) * layout.TransLineHeight;
                    cursor = layout.TransTop + layout.TransHeight;
                }

                layout.ContentHeight = cursor;
                layout.BlockHeight = cursor + (float)(mainLineH * LineSpacingRatio);

                _layouts[i] = layout;
                _lineTops[i] = y;
                _lineCenters[i] = y + layout.BlockHeight / 2.0;
                y += layout.BlockHeight;
            }

            _totalHeight = y;
            _layoutWidth = width;
            _layoutFontSize = _fontSize;
            _layoutWeight = _weightIndex;
            _layoutFullscreen = _fullscreen;
            _layoutDirty = false;
            _layoutGen++;
            ClearImageCache(); // 布局变化后旧缓存的几何全部失效
        }

        private void LayoutWords(IReadOnlyList<LyricWordSegment> segs, SKFont font,
            float avail, float lineH, float topOffset, List<WordBox> boxes, bool duet)
        {
            boxes.Clear();
            if (segs.Count == 0) return;

            float[] widths = new float[segs.Count];
            for (int i = 0; i < segs.Count; i++)
                widths[i] = MeasureTextWithFallback(font, segs[i].DisplayText);

            var rows = new List<List<int>>();
            var row = new List<int>();
            float rowW = 0;
            for (int i = 0; i < segs.Count; i++)
            {
                if (row.Count > 0 && rowW + widths[i] > avail)
                {
                    rows.Add(row);
                    row = new List<int>();
                    rowW = 0;
                }
                row.Add(i);
                rowW += widths[i];
            }
            if (row.Count > 0) rows.Add(row);

            for (int r = 0; r < rows.Count; r++)
            {
                var rr = rows[r];
                float total = 0;
                foreach (var idx in rr) total += widths[idx];
                // 对齐：普通模式居中；全屏主唱左对齐、对唱右对齐（与 AlignX 一致）。
                // TTML 行几乎都带逐字词段，必须在这里判断对唱，否则全屏下对唱行会误排到左边。
                float x = !_fullscreen ? (avail - total) / 2f : duet ? avail - total : 0;
                float yy = topOffset + r * lineH;
                foreach (var idx in rr)
                {
                    boxes.Add(new WordBox
                    {
                        SegIndex = idx,
                        Text = segs[idx].DisplayText,
                        X = x,
                        Y = yy,
                        Width = widths[idx],
                    });
                    x += widths[idx];
                }
            }
        }

        private List<string> WrapText(SKFont font, string text, float maxWidth, float maxHeight, float lineH)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text) || maxWidth <= 0) return result;
            int maxRows = double.IsInfinity(maxHeight) || double.IsNaN(maxHeight)
                ? int.MaxValue
                : Math.Max(1, (int)(maxHeight / lineH));

            int start = 0;
            while (start < text.Length && result.Count < maxRows)
            {
                int remaining = text.Length - start;
                int lo = 1, hi = remaining, best = 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (MeasureTextWithFallback(font, text.Substring(start, mid)) <= maxWidth) { best = mid; lo = mid + 1; }
                    else hi = mid - 1;
                }
                bool isLast = result.Count == maxRows - 1;
                if (isLast && start + best < text.Length)
                {
                    const string ell = "…";
                    float ellW = MeasureTextWithFallback(font, ell);
                    int fit = best;
                    while (fit > 1 && MeasureTextWithFallback(font, text.Substring(start, fit)) + ellW > maxWidth) fit--;
                    result.Add(text.Substring(start, fit) + ell);
                    break;
                }
                // 非末行：优先在空格处断行，避免把单词劈成两半；单词本身超宽时才字符级断行。
                int lineLen = best;
                if (start + best < text.Length)
                {
                    int space = text.LastIndexOf(' ', start + best - 1, best);
                    if (space >= start) lineLen = space - start; // 断在空格前，空格丢弃
                }
                if (lineLen < 1) lineLen = 1; // 单词超宽：兜底至少取 1 字符，避免死循环
                result.Add(text.Substring(start, lineLen));
                start += lineLen;
                while (start < text.Length && text[start] == ' ') start++; // 跳过断行后的空格
            }
            return result;
        }

        // ===================== 绘制 =====================
        private void OnPaintSurface(object? sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            if (_lines.Length == 0 || _layouts.Length == 0 || _snapPending) return;

            double aw = ActualWidth, ah = ActualHeight;
            if (aw <= 0 || ah <= 0) return;

            float scale = e.Info.Width > 0 ? e.Info.Width / (float)aw : 1f;
            if (_renderScale > 0 && Math.Abs(scale - _renderScale) > 0.001f)
                ClearImageCache(); // DPI/缩放变化：缓存位图的设备分辨率不再匹配
            _renderScale = scale;
            canvas.Scale(scale, scale);
            DrawAll(canvas, (float)aw, (float)ah);
        }

        private void DrawAll(SKCanvas canvas, float viewW, float viewH)
        {
            int n = _lines.Length;
            _frameCounter++;

            for (int i = 0; i < n; i++)
            {
                var layout = _layouts[i];
                double top = _lineTops[i] - _scrollOffset;
                if (i <= _liftLastIdx) top += _liftValue;

                if (top + layout.BlockHeight < -60 || top > viewH + 60) continue;

                double opacity = _opacity[i];
                if (opacity <= 0.004) continue;
                byte alpha = (byte)Math.Clamp((int)(opacity * 255), 0, 255);
                float sigma = (float)(_radius[i] / 2.0); // WPF BlurEffect Radius → Skia sigma

                // 静态行走位图缓存：每帧仅亚像素 blit，避免整幅 SaveLayer 模糊；
                // 动态行（逐字擦除/微升进行中）实时绘制。
                // 模糊档位刚变化（LEAD 过渡/seek）时同样走实时路径，档位稳定约 100ms 后再写缓存，
                // 避免过渡期每行按档位反复栅格化并触发 LRU 淘汰。
                if (_sigmaStable[i] >= SigmaStableFrames && !ClassifyLine(i, layout, out int fingerprint))
                {
                    var entry = GetLineImage(i, layout, sigma, fingerprint, viewW);
                    if (entry != null)
                    {
                        _blitPaint.Color = new SKColor(255, 255, 255, alpha);
                        float dx = entry.Left;
                        float dy = (float)top + entry.Top;
                        canvas.DrawImage(entry.Image,
                            new SKRect(dx, dy, dx + entry.Width, dy + entry.Height),
                            _blitSampling, _blitPaint);
                        continue;
                    }
                }

                if (sigma > 0.25f)
                {
                    var layerPaint = GetLiveBlurPaint(sigma);
                    // 图层限定在行内容包围盒（外扩 3σ，与位图缓存留白一致）+ 词级微升高度，
                    // 避免每帧为整幅视口分配软件图层；图层外无任何绘制内容，像素结果不变。
                    if (TryGetLineBounds(i, layout, viewW, out float bx0, out float bx1))
                    {
                        float padL = sigma * 3f + 1f;
                        var bounds = new SKRect(
                            bx0 - padL,
                            (float)top - padL - (float)WordLiftPixels,
                            bx1 + padL,
                            (float)top + layout.ContentHeight + padL);
                        canvas.SaveLayer(bounds, layerPaint);
                    }
                    else
                    {
                        canvas.SaveLayer(layerPaint);
                    }
                    DrawLine(canvas, i, layout, (float)top, alpha, viewW);
                    canvas.Restore();
                }
                else
                {
                    DrawLine(canvas, i, layout, (float)top, alpha, viewW);
                }
            }

            DrawInterludeDots(canvas, viewW);
        }

        /// <summary>判定行内容本帧是否仍在变化（逐字擦除/微升进行中）。
        /// 返回 false 表示可进位图缓存，fingerprint 为内容指纹（与绘制状态一一对应）。</summary>
        private bool ClassifyLine(int i, LineLayout layout, out int fingerprint)
        {
            fingerprint = 0;
            if (!layout.IsWordLine)
            {
                fingerprint = _active[i] ? 3 : 1;
                return false;
            }
            bool wordWindow = _singing[i] || Math.Abs(i - _playLine) <= WordRange;
            if (!wordWindow)
            {
                fingerprint = 1; // 与实时绘制一致：窗口外全部按未唱处理
                return false;
            }
            bool complete = _curSeconds > _lineEnds[i] + 0.05;
            var segs = _lines[i].Segments!;
            int h = unchecked((int)2166136261);
            bool dynamic = false;
            foreach (var wb in layout.Words)
            {
                var seg = segs[wb.SegIndex];
                int state;
                if (_curSeconds < seg.Start) state = 0;
                else
                {
                    double p = complete ? 1 : WordProgress(seg, _curSeconds);
                    bool liftDone = _curSeconds >= seg.Start + WordLiftRamp;
                    if (p >= 1 && liftDone) state = 2; // 已唱完且微升到位 → 静态
                    else { state = 1; dynamic = true; }
                }
                h = unchecked((h ^ (state * 397 + wb.SegIndex)) * 16777619);
            }
            if (layout.HasHarmony)
            {
                var bgSegs = _lines[i].BackgroundSegments!;
                foreach (var wb in layout.HarmonyWords)
                {
                    var seg = bgSegs[wb.SegIndex];
                    int state;
                    if (_curSeconds < seg.Start) state = 0;
                    else
                    {
                        double p = WordProgress(seg, _curSeconds);
                        bool liftDone = _curSeconds >= seg.Start + WordLiftRamp;
                        if (p >= 1 && liftDone) state = 2;
                        else { state = 1; dynamic = true; }
                    }
                    h = unchecked((h ^ (state * 397 + wb.SegIndex + 100000)) * 16777619);
                }
            }
            fingerprint = h;
            return dynamic;
        }

        private static long MakeImageKey(int a, int b, int c, int d, int e)
        {
            long h = 1469598103934665603L;
            h = (h ^ a) * 1099511628211L;
            h = (h ^ b) * 1099511628211L;
            h = (h ^ c) * 1099511628211L;
            h = (h ^ d) * 1099511628211L;
            h = (h ^ e) * 1099511628211L;
            return h;
        }

        private LineImageEntry? GetLineImage(int i, LineLayout layout, float sigma, int fingerprint, float viewW)
        {
            float scale = _renderScale;
            if (scale <= 0) return null;
            int sigmaQ = (int)Math.Round(sigma * 4); // 半径已量化到 0.5 → sigma 0.25 档
            long key = MakeImageKey(i, _layoutGen, _colorGen, fingerprint, sigmaQ);
            if (_lineImages.TryGetValue(key, out var hit))
            {
                hit.LastUse = _frameCounter;
                return hit;
            }

            var entry = RenderLineImage(i, layout, sigma, viewW, scale);
            if (entry == null) return null;
            entry.LastUse = _frameCounter;

            // 同时限制张数和总字节数：4K/高 DPI 下单张行图可能达到数 MB，
            // 只按张数淘汰会让缓存膨胀到数百 MB。
            while (_lineImages.Count > 0 &&
                   (_lineImages.Count >= MaxLineImages || _lineImageBytes + entry.Bytes > MaxLineImageBytes))
                EvictLineImages(1);

            if (entry.Bytes <= MaxLineImageBytes)
            {
                _lineImages[key] = entry;
                _lineImageBytes += entry.Bytes;
            }
            return entry;
        }

        /// <summary>把静态行栅格化为位图（设备分辨率与实时绘制一致，模糊烘焙其中）。
        /// 渲染参数与 DrawLine 实时路径逐项一致，避免可见的栅格化差异。</summary>
        private LineImageEntry? RenderLineImage(int i, LineLayout layout, float sigma, float viewW, float scale)
        {
            // 行内容包围盒（逻辑像素，画布 X 坐标）
            if (!TryGetLineBounds(i, layout, viewW, out float bx0, out float bx1)) return null;

            float padL = sigma > 0.03f ? sigma * 3f + 1f : 2f; // 模糊扩散约 3σ；无模糊时留 2px 防字形边缘裁切
            float logW = bx1 - bx0 + padL * 2;
            float logH = layout.ContentHeight + padL * 2;
            int wPx = Math.Max(1, (int)Math.Ceiling(logW * scale));
            int hPx = Math.Max(1, (int)Math.Ceiling(logH * scale));

            var bmp = new SKBitmap(wPx, hPx);
            using (var c = new SKCanvas(bmp))
            {
                c.Scale(scale, scale);
                c.Translate(padL - bx0, padL);
                DrawLine(c, i, layout, 0, 255, viewW);
            }

            SKBitmap final = bmp;
            if (sigma > 0.03f)
            {
                // 两段式：先栅格化整行内容，再对并集做模糊——与原 SaveLayer+filter 语义一致
                final = new SKBitmap(wPx, hPx);
                using var src = SKImage.FromBitmap(bmp);
                using var c2 = new SKCanvas(final);
                using var fp = new SKPaint();
                using var filter = SKImageFilter.CreateBlur(sigma, sigma);
                fp.ImageFilter = filter;
                c2.Scale(scale, scale);
                c2.DrawImage(src, new SKRect(0, 0, wPx / scale, hPx / scale), _blitSampling, fp);
                bmp.Dispose();
            }

            var img = SKImage.FromBitmap(final);
            final.Dispose();

            return new LineImageEntry
            {
                Image = img,
                Left = bx0 - padL,
                Top = -padL,
                Width = wPx / scale,
                Height = hPx / scale,
                Bytes = (long)wPx * hPx * 4,
            };
        }

        /// <summary>行内容包围盒（画布逻辑 X 坐标，Y 为行顶 0 到 ContentHeight）。</summary>
        private bool TryGetLineBounds(int i, LineLayout layout, float viewW, out float bx0, out float bx1)
        {
            float padX = (float)ContentPadX;
            float avail = viewW - padX * 2;
            bx0 = float.MaxValue;
            bx1 = float.MinValue;

            if (layout.IsWordLine)
            {
                foreach (var wb in layout.Words)
                {
                    float x0 = padX + wb.X, x1 = x0 + wb.Width;
                    if (x0 < bx0) bx0 = x0;
                    if (x1 > bx1) bx1 = x1;
                }
            }
            else
            {
                var font = layout.MainFont!;
                bool duet = _lines[i].IsDuetSecondary;
                for (int r = 0; r < layout.WholeLines.Count; r++)
                {
                    float w = MeasureTextWithFallback(font, layout.WholeLines[r]);
                    float x0 = padX + AlignX(w, avail, duet);
                    if (x0 < bx0) bx0 = x0;
                    if (x0 + w > bx1) bx1 = x0 + w;
                }
            }
            if (layout.HasHarmony)
            {
                foreach (var wb in layout.HarmonyWords)
                {
                    float x0 = padX + wb.X, x1 = x0 + wb.Width;
                    if (x0 < bx0) bx0 = x0;
                    if (x1 > bx1) bx1 = x1;
                }
            }
            if (layout.HasTranslation)
            {
                var font = layout.TransFont!;
                bool duet = _lines[i].IsDuetSecondary;
                foreach (var t in layout.TransLines)
                {
                    float w = MeasureTextWithFallback(font, t);
                    float x0 = padX + AlignX(w, avail, duet);
                    if (x0 < bx0) bx0 = x0;
                    if (x0 + w > bx1) bx1 = x0 + w;
                }
            }
            return bx1 > bx0 && layout.ContentHeight > 0;
        }

        /// <summary>按量化 sigma 复用实时模糊的画笔/滤镜，避免过渡期每帧每行新建。</summary>
        private SKPaint GetLiveBlurPaint(float sigma)
        {
            int q = (int)Math.Round(sigma * 4); // 与位图缓存键的 sigmaQ 一致
            if (_liveBlurPaints.TryGetValue(q, out var cached)) return cached;

            if (_liveBlurPaints.Count >= 8)
            {
                int oldest = -1;
                foreach (int k in _liveBlurPaints.Keys) { oldest = k; break; }
                if (oldest >= 0)
                {
                    _liveBlurPaints.Remove(oldest);
                    if (_liveBlurFilters.Remove(oldest, out var oldFilter)) oldFilter.Dispose();
                }
            }

            var filter = SKImageFilter.CreateBlur(sigma, sigma);
            var paint = new SKPaint { ImageFilter = filter };
            _liveBlurFilters[q] = filter;
            _liveBlurPaints[q] = paint;
            return paint;
        }

        private void EvictLineImages(int count)
        {
            for (int k = 0; k < count && _lineImages.Count > 0; k++)
            {
                long oldestKey = 0; long oldestUse = long.MaxValue; bool found = false;
                foreach (var kv in _lineImages)
                {
                    if (!found || kv.Value.LastUse < oldestUse)
                    {
                        oldestUse = kv.Value.LastUse;
                        oldestKey = kv.Key;
                        found = true;
                    }
                }
                if (!found) break;
                var victim = _lineImages[oldestKey];
                victim.Image.Dispose();
                _lineImageBytes -= victim.Bytes;
                _lineImages.Remove(oldestKey);
            }
            if (_lineImageBytes < 0) _lineImageBytes = 0;
        }

        private void ClearImageCache()
        {
            foreach (var kv in _lineImages) kv.Value.Image.Dispose();
            _lineImages.Clear();
            _lineImageBytes = 0;
        }

        private void DrawLine(SKCanvas canvas, int i, LineLayout layout,
            float top, byte alpha, float viewW)
        {
            var line = _lines[i];
            var paint = _textPaint;
            float padX = (float)ContentPadX;
            float avail = viewW - padX * 2;

            if (layout.IsWordLine)
            {
                var font = layout.MainFont!;
                var fm = font.Metrics;
                float textH = -fm.Ascent + fm.Descent;
                float topPad = (layout.MainLineHeight - textH) / 2f;

                var segs = line.Segments!;
                bool wordWindow = _singing[i] || Math.Abs(i - _playLine) <= WordRange;
                bool complete = _curSeconds > _lineEnds[i] + 0.05;

                foreach (var wb in layout.Words)
                {
                    var seg = segs[wb.SegIndex];
                    float baseline = top + wb.Y + topPad - fm.Ascent;

                    double progress = 0;
                    float lift = 0;
                    if (wordWindow)
                    {
                        progress = complete ? 1 : WordProgress(seg, _curSeconds);
                        if (_curSeconds >= seg.Start)
                            lift = (float)(WordLiftPixels * Smootherstep(Math.Clamp((_curSeconds - seg.Start) / WordLiftRamp, 0, 1)));
                    }

                    DrawWord(canvas, font, wb.Text, padX + wb.X, baseline - lift, wb.Width, progress, alpha);
                }
            }
            else
            {
                var font = layout.MainFont!;
                var fm = font.Metrics;
                float textH = -fm.Ascent + fm.Descent;
                float topPad = (layout.MainLineHeight - textH) / 2f;
                paint.Shader = null;
                paint.Color = WithAlpha(_active[i] ? _accent : _inactive, alpha);

                for (int r = 0; r < layout.WholeLines.Count; r++)
                {
                    string txt = layout.WholeLines[r];
                    float baseline = top + r * layout.MainLineHeight + topPad - fm.Ascent;
                    float w = MeasureTextWithFallback(font, txt);
                    float x = padX + AlignX(w, avail, line.IsDuetSecondary);
                    DrawTextPath(canvas, font, txt, x, baseline, paint);
                }
            }

            // 和声副行：词级——BackgroundSegments 独立时间轴逐字擦除 + 微升，对齐随主行
            if (layout.HasHarmony)
            {
                var font = layout.HarmonyFont!;
                var fm = font.Metrics;
                float textH = -fm.Ascent + fm.Descent;
                float topPad = (layout.HarmonyLineHeight - textH) / 2f;
                // 和声副行的强调色/未唱底色与主唱保持一致（此前 *8/10 让高亮变淡、底色发灰）。
                byte hAlpha = alpha;
                var bgSegs = line.BackgroundSegments!;
                bool hWordWindow = _singing[i] || Math.Abs(i - _playLine) <= WordRange;
                foreach (var wb in layout.HarmonyWords)
                {
                    var seg = bgSegs[wb.SegIndex];
                    float baseline = top + wb.Y + topPad - fm.Ascent;

                    double progress = 0;
                    float lift = 0;
                    if (hWordWindow)
                    {
                        progress = WordProgress(seg, _curSeconds);
                        if (_curSeconds >= seg.Start)
                            lift = (float)(WordLiftPixels * Smootherstep(Math.Clamp((_curSeconds - seg.Start) / WordLiftRamp, 0, 1)));
                    }

                    DrawWord(canvas, font, wb.Text, padX + wb.X, baseline - lift, wb.Width, progress, hAlpha);
                }
            }

            // 译文副行（Regular，对齐随主行：普通模式居中 / 全屏左对齐）
            if (layout.HasTranslation)
            {
                var font = layout.TransFont!;
                var fm = font.Metrics;
                float textH = -fm.Ascent + fm.Descent;
                float topPad = (layout.TransLineHeight - textH) / 2f;
                paint.Shader = null;
                paint.Color = WithAlpha(_translation, alpha);
                for (int r = 0; r < layout.TransLines.Count; r++)
                {
                    string txt = layout.TransLines[r];
                    float baseline = top + layout.TransTop + r * layout.TransLineHeight + topPad - fm.Ascent;
                    float w = MeasureTextWithFallback(font, txt);
                    float x = padX + AlignX(w, avail, line.IsDuetSecondary);
                    DrawTextPath(canvas, font, txt, x, baseline, paint);
                }
            }
        }

        /// <summary>整行文本的水平对齐：普通模式居中；全屏主唱左对齐、对唱右对齐。</summary>
        private float AlignX(float w, float avail, bool duet)
        {
            if (!_fullscreen) return (avail - w) / 2f;
            return duet ? avail - w : 0;
        }

        private static double WordProgress(LyricWordSegment seg, double cur)
        {
            if (cur < seg.Start) return 0;
            double dur = seg.End - seg.Start;
            if (dur <= 0.001) return cur >= seg.End ? 1 : 0;
            if (cur >= seg.End) return 1;
            return Math.Clamp((cur - seg.Start) / dur, 0, 1);
        }

        // ===================== 字体 fallback =====================
        // 内嵌 AlibabaPuHuiTi 缺字（如日文长音符"ー"、特殊符号）时，用系统字体按码点补齐，
        // 避免 DrawText 无 fallback 而渲染成方框。主字体覆盖的字仍整段绘制以保留字距。
        private struct FallbackRun
        {
            public string Text;
            public SKFont Font;
            public float X;
        }

        private List<FallbackRun> BuildFallbackRuns(SKFont font, string text)
        {
            var runs = new List<FallbackRun>();
            if (string.IsNullOrEmpty(text)) return runs;

            float x = 0;
            var primary = new StringBuilder();
            float primaryStartX = 0;

            void FlushPrimary()
            {
                if (primary.Length == 0) return;
                var t = primary.ToString();
                runs.Add(new FallbackRun { Text = t, Font = font, X = primaryStartX });
                x += font.MeasureText(t);
                primary.Clear();
            }

            for (int i = 0; i < text.Length;)
            {
                char c = text[i];
                int cp, len;
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    cp = char.ConvertToUtf32(c, text[i + 1]);
                    len = 2;
                }
                else { cp = c; len = 1; }

                if (font.ContainsGlyph(cp))
                {
                    if (primary.Length == 0) primaryStartX = x;
                    primary.Append(text, i, len);
                }
                else
                {
                    FlushPrimary();
                    var ft = GetFallbackTypeface(cp) ?? font.Typeface;
                    var ff = GetFont(ft, font.Size);
                    var unit = text.Substring(i, len);
                    runs.Add(new FallbackRun { Text = unit, Font = ff, X = x });
                    x += ff.MeasureText(unit);
                }
                i += len;
            }
            FlushPrimary();
            return runs;
        }

        private float MeasureTextWithFallback(SKFont font, string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            if (font.ContainsGlyphs(text)) return font.MeasureText(text);
            float total = 0;
            foreach (var r in BuildFallbackRuns(font, text)) total += r.Font.MeasureText(r.Text);
            return total;
        }

        private void DrawTextWithFallback(SKCanvas canvas, SKFont font, string text, float x, float baseline, SKPaint paint)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (font.ContainsGlyphs(text))
            {
                canvas.DrawText(text, x, baseline, font, paint);
                return;
            }
            foreach (var r in BuildFallbackRuns(font, text))
                canvas.DrawText(r.Text, x + r.X, baseline, r.Font, paint);
        }

        /// <summary>路径文本绘制：在浮点坐标下填充字形轮廓，垂直方向也能亚像素移动。
        /// 路径不可用（彩色 emoji 等）时回退 DrawText。</summary>
        private void DrawTextPath(SKCanvas canvas, SKFont font, string text, float x, float baseline, SKPaint paint)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (!TryGetTextPaths(font, text, out var paths))
            {
                DrawTextWithFallback(canvas, font, text, x, baseline, paint);
                return;
            }

            canvas.Save();
            canvas.Translate(x, baseline);
            foreach (var p in paths) canvas.DrawPath(p, paint);
            canvas.Restore();
        }

        /// <summary>在调用方已 Translate 到词原点的局部坐标下绘制路径；失败则回退字形绘制。</summary>
        private void DrawWordRuns(SKCanvas canvas, SKFont font, string text, SKPaint paint)
        {
            if (!TryGetTextPaths(font, text, out var paths))
            {
                DrawTextWithFallback(canvas, font, text, 0, 0, paint);
                return;
            }
            foreach (var p in paths) canvas.DrawPath(p, paint);
        }

        private void DrawWord(SKCanvas canvas, SKFont font, string text, float x, float baseline,
            float width, double progress, byte alpha)
        {
            if (string.IsNullOrEmpty(text)) return;
            var paint = _textPaint;
            var accent = WithAlpha(_accent, alpha);
            var inactive = WithAlpha(_inactive, alpha);

            // 词内局部坐标：基线 y=0、词首 x=0。整个词在浮点坐标下绘制，
            // 滚动/微升的小数偏移不会被 Skia 的字形缓存取整。
            canvas.Save();
            canvas.Translate(x, baseline);

            if (progress <= 0)
            {
                paint.Shader = null;
                paint.Color = inactive;
                DrawWordRuns(canvas, font, text, paint);
            }
            else if (progress >= 1)
            {
                paint.Shader = null;
                paint.Color = accent;
                DrawWordRuns(canvas, font, text, paint);
            }
            else
            {
                // 软边擦除：四段线性渐变。软边过宽会让短词（单个 CJK 字/假名）在擦除期间
                // 大面积呈现"强调色与未唱灰"的淡色混合，擦除结束瞬间跳回纯强调色，肉眼可见；
                // 收紧软边宽度（上限 14px、占比 0.28），收尾过渡更平滑、跳变更弱。
                float fade = Math.Clamp(width * 0.28f, 4f, 14f);
                fade = Math.Min(fade, width / 2f);
                float wipe = width * (float)progress;
                fade = Math.Min(fade, 2f * wipe);
                fade = Math.Min(fade, 2f * (width - wipe));
                float onEnd = Math.Max(0f, wipe - fade / 2f);
                float offStart = Math.Min(width, wipe + fade / 2f);

                float p1 = width > 0 ? onEnd / width : 0;
                float p2 = width > 0 ? offStart / width : 1;

                // 渐变端点用词内坐标 (0..width)，外层 Translate 负责绝对位置；
                // 视觉结果与原绝对坐标渐变一致。
                using var shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0), new SKPoint(width, 0),
                    new[] { accent, accent, inactive, inactive },
                    new[] { 0f, p1, p2, 1f },
                    SKShaderTileMode.Clamp);
                // _textPaint 是字段级共享画笔，上一处（上一行末尾词、或缓存栅格化）绘制会把
                // paint.Color 留成另一个 alpha 值。SKShader 绘制时画笔颜色仍参与最终合成
                // （shader 颜色 × paint.Color），若残留颜色 alpha < 255，渐变的 accent/inactive
                // 会被二次衰减——整词同时变淡、对每行首词尤其明显（它前面隔着一整行，残留
                // alpha 最低）。这里把画笔颜色复位为满 alpha 白，让 shader 颜色原样通过。
                paint.Color = SKColors.White;
                paint.Shader = shader;
                DrawWordRuns(canvas, font, text, paint);
                paint.Shader = null;
            }

            canvas.Restore();
        }

        private void DrawInterludeDots(SKCanvas canvas, float viewW)
        {
            var interlude = FindActiveInterlude(_curSeconds);
            if (interlude == null) return;
            if (interlude.LineIndex < 0 || interlude.LineIndex + 1 >= _layouts.Length) return;
            if (_curSeconds < interlude.Start || _curSeconds > interlude.End) return;

            GetInterludeTiming(interlude, out double hold, out double move);
            double appearDelay = hold + move + InterludeSettleSeconds;
            double fadeIn = Math.Clamp((_curSeconds - interlude.Start - appearDelay) / DotFadeIn, 0, 1);
            double fadeOut = Math.Clamp((interlude.End - _curSeconds) / DotFadeOut, 0, 1);
            double fade = fadeIn * fadeOut;
            if (fade <= 0.004) return;

            int li = interlude.LineIndex;
            // 圆点应落在"前一句文字底边"与"后一句顶边"的中点，即两句之间句距的视觉中央。
            // 句距 = 主行高 × LineSpacingRatio（BlockHeight = ContentHeight + 句距），
            // 用 BlockHeight 会把圆点顶到后一句顶边（偏下约半句距）；用 ContentHeight 才是正确的中点。
            double aBottom = _lineTops[li] + _layouts[li].ContentHeight - _scrollOffset + (li <= _liftLastIdx ? _liftValue : 0);
            double bTop = _lineTops[li + 1] - _scrollOffset;
            float y = (float)((aBottom + bTop) / 2.0);

            // 横向：普通模式居中；全屏时第一个圆点左缘对齐歌词文字左缘（内容左缘 + 8px）
            float firstCenterX = (float)(_fullscreen
                ? ContentPadX + DotDiameter / 2.0
                : viewW / 2.0 - DotSlot);

            double origin = interlude.Start + appearDelay;
            double phase0 = 2 * Math.PI * (_curSeconds - origin) / DotPeriod;

            for (int k = 0; k < 3; k++)
            {
                double phase = phase0 - k * (2 * Math.PI / 3);
                double pulse = 0.5 + 0.5 * Math.Sin(phase);
                double op = fade * (0.3 + 0.7 * pulse);
                _dotPaint.Color = new SKColor(_accent.Red, _accent.Green, _accent.Blue, (byte)Math.Clamp((int)(op * 255), 0, 255));
                canvas.DrawCircle(firstCenterX + (float)(k * DotSlot), y, (float)(DotDiameter / 2.0), _dotPaint);
            }
        }

        private static SKColor WithAlpha(SKColor c, byte alpha)
        {
            int a = c.Alpha * alpha / 255;
            return new SKColor(c.Red, c.Green, c.Blue, (byte)a);
        }

        private static double Smoothstep(double t)
        {
            t = Math.Clamp(t, 0, 1);
            return t * t * (3 - 2 * t);
        }

        private static double Smootherstep(double t)
        {
            t = Math.Clamp(t, 0, 1);
            return t * t * t * (t * (t * 6 - 15) + 10);
        }

        // ===================== 鼠标交互：滚轮浏览 + 点击跳转 =====================
        private void OnMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_lines.Length == 0) return;
            _browsing = true;
            _browseIdle = 0;
            // 滚轮向上（Delta>0）→ 查看更早的内容（内容下移）
            _scrollOffset -= e.Delta / 120.0 * WheelScrollPixels;
            _prevScroll = double.NaN; // 立即重绘
            e.Handled = true;
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_lines.Length == 0) return;
            double layoutY = e.GetPosition(this).Y + _scrollOffset;
            int idx = HitTestLine(layoutY);
            if (idx >= 0)
            {
                _browsing = false; // 点击跳转后立即恢复自动跟随
                SeekToSeconds?.Invoke(_lineStarts[idx]);
            }
            e.Handled = true;
        }

        private int HitTestLine(double layoutY)
        {
            for (int i = 0; i < _layouts.Length; i++)
            {
                if (layoutY >= _lineTops[i] && layoutY < _lineTops[i] + _layouts[i].BlockHeight)
                    return i;
            }
            return -1;
        }
    }
}
