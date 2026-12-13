using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using MusicPlayer.Models;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;
using Windows.Data.Text;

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
        private const double WordLiftPixels = 3;        // 普通词微升高度
        private const double WordLiftRamp = 1.0;        // 普通词微升推进时长
        private const float EmphasisPadPixels = 6f;     // 强调词的缩放/上浮/辉光额外留白
        // ===== AMLL 风格强调辉光（颜色改为歌曲强调色） =====
        private const double EmphasisMinSeconds = 1.3;  // 中日文多字词时长阈值
        private const double EmphasisCjkSingleMinSeconds = 1.3; // 中日文单字时长阈值
        private const double EmphasisEnglishMinSeconds = 1.3; // 英文单词时长阈值
        private const int EmphasisEnglishMinChars = 2;  // 英文 trim 后字符数下限
        private const int EmphasisEnglishMaxChars = 9;  // 英文 trim 后字符数上限（beautiful 等 9 字母词可触发）
        private const int EmphasisCjkMaxChars = 4;      // 中日文多字词上限：只接受 2~4 字
        private const float EmphasisStaggerDivisor = 2.5f; // 逐字符 delay = du / 2.5 / N * i
        private const float EmphasisFloatEm = 0.05f;   // 每个字符的上浮基准（背景行翻倍）
        private const float EmphasisFloatFactor = 1.4f; // 上浮动画时长 = 1.4 * du
        private const float EmphasisScaleFactor = 0.10f; // 强调缩放：1 + transX * 0.10 * amount
        private const float EmphasisOffsetXFactor = 0.03f;
        private const float EmphasisOffsetYFactor = 0.025f;
        private const float EmphasisMaxAmount = 1.2f;
        private const float EmphasisMaxBlur = 0.8f;
        private const float EmphasisMinAmount = 0.40f; // 1s 左右也保留明显的强调幅度
        private const float EmphasisMinBlur = 0.60f;   // 1s 左右也保留可见的强调色辉光
        private const float EmphasisMaxShadowEm = 0.3f; // text-shadow blur 上限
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
        private const double WheelTau = 0.10;            // 滚轮浏览的阻尼时间常数，越小越跟手
        private const double HoverTau = 0.18;            // 悬停变清晰/离开恢复的阻尼时间常数
        private const double BrowseResumeSeconds = 3.0;  // 停止操作后恢复自动跟随的等待时间

        // ---- 逐行错峰滚动（Apple Music 风格） ----
        // 每一行不直接使用全局滚动偏移，而是读取该偏移在 (现在 - 行延迟) 时刻的值：
        // 上方的行先动、下方的行依次跟上。滚动本身仍由 _scrollOffset 的原有阻尼逻辑推进，
        // 这里只做时间平移，不改变滚动速度曲线。
        private const double StaggerStepSeconds = 0.05;  // 相邻两行的启动间隔
        private const double StaggerMaxDelaySeconds = 0.30; // 单行最大延迟
        private const double StaggerSettlePixels = 0.5;  // 判定"已静止"的像素阈值
        private const int StaggerHistoryCapacity = 192;  // 滚动位置历史（约 1 秒）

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
        // 桌面歌词模式：只绘制当前行 + 译文，固定居中、无滚动/模糊/交互。
        private bool _desktopMode;
        // 桌面歌词当前显示的行：句间空隙保持上一行，避免时间抖动时闪回第一行。
        private int _desktopLineIndex = -1;
        private long _deskBackSinceMs;
        // 主界面/标题栏当前的歌词行（由桌面窗口按 CurrentLyricIndex 同步）。
        // 它比桌面视图自己的时间更权威，能避免本地时间抖动时闪回旧行。
        private int _desktopLineOverride = -1;

        /// <summary>设置桌面歌词应显示的行（-1 表示交回视图按时间自行选择）。</summary>
        public void SetDesktopLineOverride(int index)
        {
            if (_desktopLineOverride == index) return;
            _desktopLineOverride = index;
            _forceRedraw = true;
        }

        private static SKTypeface? _tfRegular, _tfBold, _tfHeavy;
        // 主字体（内嵌 AlibabaPuHuiTi）缺字时的系统 fallback 缓存：按码点缓存，
        // 日文长音符"ー"、特殊符号等外语字形用系统字体补齐，避免渲染成方框（tofu）。
        private static readonly Dictionary<int, SKTypeface?> _fallbackTypefaces = new();

        // ===================== 布局缓存 =====================
        private sealed class GlyphBox
        {
            public string Text = "";
            public float X, Width;  // 相对词原点
            public SKPath[] Paths = Array.Empty<SKPath>();
            public bool PathFailed;
        }

        private sealed class WordBox
        {
            public int SegIndex;
            public string Text = "";
            public float X, Y;      // 相对行内容区原点（已含行对齐）
            public float Width;
            public bool IsEmphasis; // 强调词：逐字符辉光/缩放/上浮
            public bool IsLastWord; // 行内最后一个非空白词，AMLL 会额外加强
            public float EmpAmount, EmpBlur, EmpDuration, EmpAnchorCount;
            public int EmpCharOffset;       // 单词被拆成多个 segment 时，在整词中的字符偏移
            public float EmpStart;          // 整词起点（而不是当前 segment 起点）
            public float EmpVisualEnd;      // 整词强调动画结束时刻
            public SKPath[] Paths = Array.Empty<SKPath>();
            public bool PathFailed;
            public readonly List<GlyphBox> Glyphs = new();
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
        private static readonly WordsSegmenter? CjkWordSegmenter = CreateCjkWordSegmenter();
        private readonly SKElement _skia;
        private bool _loopSubscribed;
        private TimeSpan _lastFrameTs = TimeSpan.Zero;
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
        private double _browseTarget;   // 滚轮浏览的目标位置（_scrollOffset 平滑追随它）
        private bool _snapPending = true;
        private bool _browsing;       // 滚轮浏览中：暂停自动跟随
        private double _browseIdle;   // 最近一次滚轮操作后的静止时长
        private bool _hovering;       // 鼠标悬停歌词区域：临时清除全部模糊
        private double _hoverAmount;  // 0=正常，1=完全悬停；用于透明度/模糊平滑过渡

        // 逐行错峰滚动：每行读取"延迟后"的全局滚动偏移，形成由上到下的依次上拉。
        private readonly double[] _scrollHistTime = new double[StaggerHistoryCapacity];
        private readonly double[] _scrollHistOffset = new double[StaggerHistoryCapacity];
        private int _scrollHistStart;
        private int _scrollHistCount;
        private double _frameClock;               // 单调递增的动画时钟（秒）
        private double[] _lineScroll = Array.Empty<double>(); // 每行实际使用的滚动偏移
        private double[] _lineDelay = Array.Empty<double>();  // 每行启动延迟（秒）
        private bool _staggerMoving;              // 本帧是否有行仍在错峰追赶（驱动重绘）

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
        private double _prevPlayLine = double.NaN;
        private bool _prevPlaying;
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
        // 现在静态行（无逐字高亮/逐字符微升进行中）按"行+布局代次+配色代次+内容指纹+量化sigma"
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
        // 预算实测：一首歌滚动一遍最多缓存 64 张行位图（约 10MB），但可视区只有 ±8 行，
        // 64 张几乎全是"往回滚"才可能用到的。24 张（约 4MB）足够覆盖前后各一首的浏览，
        // 缓存 96MB 的旧上限在长会话里会直接抬高进程峰值。
        private const int MaxLineImages = 24;
        private const long MaxLineImageBytes = 32L * 1024 * 1024;
        private const byte SigmaStableFrames = 6; // 模糊档位稳定约 100ms 后才写缓存
        // 实时模糊画笔/滤镜按量化档位复用，避免过渡期每帧每行新建
        private readonly Dictionary<int, SKPaint> _liveBlurPaints = new();
        private readonly Dictionary<int, SKImageFilter> _liveBlurFilters = new();
        private readonly Dictionary<int, SKImageFilter> _glowImageFilters = new();

        private sealed class GlowGlyphEntry
        {
            public SKImage Image = null!;
            public SKRect Dest;
            public long LastUse;
        }

        // 强调辉光的模糊结果按字形缓存；每帧只做图像缩放/alpha 合成，不再重复 SaveLayer+模糊。
        private readonly Dictionary<(SKFont Font, string Text, int SigmaQ, uint Color), GlowGlyphEntry> _glowGlyphs = new();
        private const int MaxGlowGlyphEntries = 192;
        private readonly SKPaint _glowGlyphPaint = new() { IsAntialias = true };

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
        // 实测连切 29 首后路径缓存涨到 1338 条且只增不减（只在 Unloaded 清空），
        // 每条 SKPath 都占用原生内存。512 条足以覆盖跨歌曲复用的常见词。
        private const int MaxTextPathEntries = 512;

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

        /// <summary>按量化 sigma 复用强调色阴影层的模糊 ImageFilter。</summary>
        private SKImageFilter GetGlowImageFilter(float sigma)
        {
            int q = Math.Max(1, (int)Math.Round(sigma * 4)); // 0.25px 档
            if (_glowImageFilters.TryGetValue(q, out var cached)) return cached;

            if (_glowImageFilters.Count >= 8)
            {
                int oldest = -1;
                foreach (int k in _glowImageFilters.Keys) { oldest = k; break; }
                if (oldest >= 0)
                {
                    _glowImageFilters.Remove(oldest, out var old);
                    old?.Dispose();
                }
            }

            var filter = SKImageFilter.CreateBlur(q / 4f, q / 4f);
            _glowImageFilters[q] = filter;
            return filter;
        }

        private void ClearGlowImageFilters()
        {
            foreach (var f in _glowImageFilters.Values) f.Dispose();
            _glowImageFilters.Clear();
        }

        private static uint ColorKey(SKColor c) =>
            ((uint)c.Alpha << 24) | ((uint)c.Red << 16) | ((uint)c.Green << 8) | c.Blue;

        private GlowGlyphEntry? GetGlowGlyph(SKFont font, GlyphBox g, float sigma)
        {
            if (g.PathFailed || g.Paths.Length == 0) return null;

            int sigmaQ = Math.Max(1, (int)Math.Round(sigma * 4));
            var key = (font, g.Text, sigmaQ, ColorKey(_accent));
            if (_glowGlyphs.TryGetValue(key, out var hit))
            {
                hit.LastUse = _frameCounter;
                return hit;
            }

            SKRect bounds = SKRect.Empty;
            bool has = false;
            foreach (var p in g.Paths)
            {
                var b = p.Bounds;
                if (b.Width <= 0.01f && b.Height <= 0.01f) continue;
                bounds = has ? SKRect.Union(bounds, b) : b;
                has = true;
            }
            if (!has) return null;

            float pad = sigma * 3f + 2f;
            var dest = new SKRect(bounds.Left - pad, bounds.Top - pad,
                bounds.Right + pad, bounds.Bottom + pad);
            int w = Math.Max(1, (int)Math.Ceiling(dest.Width));
            int h = Math.Max(1, (int)Math.Ceiling(dest.Height));
            if (w > 2048 || h > 2048) return null;

            using var surface = SKSurface.Create(new SKImageInfo(w, h,
                SKColorType.Rgba8888, SKAlphaType.Premul));
            if (surface == null) return null;

            var c = surface.Canvas;
            c.Clear(SKColors.Transparent);
            c.Translate(-dest.Left, -dest.Top);
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = _accent,
                ImageFilter = GetGlowImageFilter(sigma),
            };
            foreach (var p in g.Paths) c.DrawPath(p, paint);

            var image = surface.Snapshot();
            if (image == null) return null;

            if (_glowGlyphs.Count >= MaxGlowGlyphEntries)
            {
                (SKFont Font, string Text, int SigmaQ, uint Color) oldestKey = default;
                long oldestUse = long.MaxValue;
                bool found = false;
                foreach (var kv in _glowGlyphs)
                {
                    if (!found || kv.Value.LastUse < oldestUse)
                    {
                        oldestKey = kv.Key;
                        oldestUse = kv.Value.LastUse;
                        found = true;
                    }
                }
                if (found)
                {
                    var old = _glowGlyphs[oldestKey];
                    old.Image.Dispose();
                    _glowGlyphs.Remove(oldestKey);
                }
            }

            var entry = new GlowGlyphEntry { Image = image, Dest = dest, LastUse = _frameCounter };
            _glowGlyphs[key] = entry;
            return entry;
        }

        private void DrawGlowGlyph(SKCanvas canvas, SKFont font, GlyphBox g, EmphasisMotion m,
            float sigma, float strength, byte alpha, float maxGlow)
        {
            int a = (int)(alpha * maxGlow * strength);
            if (a <= 0) return;

            var entry = GetGlowGlyph(font, g, sigma);
            if (entry == null) return;

            _glowGlyphPaint.Shader = null;
            _glowGlyphPaint.MaskFilter = null;
            _glowGlyphPaint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp(a, 0, 255));

            canvas.Save();
            ApplyEmphasisMotion(canvas, g, m, font.Size);
            canvas.DrawImage(entry.Image, entry.Dest, _blitSampling, _glowGlyphPaint);
            canvas.Restore();
        }

        private void ClearGlowGlyphCache()
        {
            foreach (var e in _glowGlyphs.Values) e.Image.Dispose();
            _glowGlyphs.Clear();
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
            MouseEnter += (_, _) => { if (_desktopMode) return; _hovering = true; _forceRedraw = true; };
            MouseLeave += (_, _) => { if (_desktopMode) return; _hovering = false; _forceRedraw = true; };
            Unloaded += (_, _) =>
            {
                DisposeLayoutPaths(_layouts);
                _layouts = Array.Empty<LineLayout>();
                _layoutDirty = true;
                ClearTextPathCache();
                ClearGlowImageFilters();
                ClearGlowGlyphCache();
            };
        }

        // ===================== 对外 API =====================
        /// <summary>诊断用：当前缓存规模（行位图张数/字节、辉光字形数、文本路径数）。UI 线程读取。</summary>
        internal (int Lines, long Bytes, int Glow, int Paths) CacheStats =>
            (_lineImages.Count, _lineImageBytes, _glowGlyphs.Count, _textPaths.Count);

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

        /// <summary>按当前字体缓存测量一段文本宽度（供桌面歌词窗口做单行字号自适应）。</summary>
        public double MeasureTextWidth(string text, double fontSize, int weightIndex)
        {
            if (string.IsNullOrEmpty(text) || fontSize <= 0) return 0;
            var tf = GetMainTypeface(weightIndex);
            var font = GetFont(tf, (float)fontSize);
            return MeasureTextWithFallback(font, text);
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

        /// <summary>桌面歌词单行模式：只画当前行+译文，固定居中，取消滚动/模糊/悬停/点击交互。</summary>
        public void SetDesktopMode(bool on)
        {
            if (_desktopMode == on) return;
            _desktopMode = on;
            _hovering = false;
            _hoverAmount = 0;
            _forceRedraw = true;
        }

        public bool DesktopMode => _desktopMode;

        /// <summary>把窗口拖到当前行需要显示的文案（主行 + 译文），供窗口做字号自适应。</summary>
        public bool TryGetDesktopLineText(out string mainText, out string? translation)
        {
            mainText = "";
            translation = null;
            int idx = FindDesktopLineIndex();
            if (idx < 0 || idx >= _lines.Length) return false;
            var line = _lines[idx];
            mainText = line.Text ?? "";
            translation = !string.IsNullOrWhiteSpace(line.Translation)
                ? line.Translation
                : line.BackgroundTranslation;
            return mainText.Length > 0 || !string.IsNullOrWhiteSpace(translation);
        }

        /// <summary>当前应显示在桌面歌词上的行：优先正在唱的主行（抢唱/重叠取较晚开始），
        /// 句间空隙保持上一行；只有连续多帧确认时间回退（真实 seek）才切回更早的行，
        /// 避免播放位置抖动时闪回开头。</summary>
        private int FindDesktopLineIndex()
        {
            int n = _lines.Length;
            if (n == 0) return -1;

            // 0) 主界面当前行（标题栏歌词）优先：桌面视图与主界面严格同步，
            //    不再受桌面视图自身时间抖动影响而闪回更早的行。
            if (_desktopLineOverride >= 0 && _desktopLineOverride < n)
            {
                _desktopLineIndex = _desktopLineOverride;
                _deskBackSinceMs = 0;
                return _desktopLineOverride;
            }

            // 1) 正在唱的行优先。
            int singing = -1;
            for (int i = 0; i < n; i++)
            {
                if (!_singing[i]) continue;
                if (singing < 0) { singing = i; continue; }
                bool duet = _lines[i].IsDuetSecondary;
                bool curDuet = _lines[singing].IsDuetSecondary;
                if (!duet && curDuet) singing = i;
                else if (duet == curDuet && _lineStarts[i] > _lineStarts[singing]) singing = i;
            }
            if (singing >= 0)
            {
                _desktopLineIndex = singing;
                _deskBackSinceMs = 0;
                return singing;
            }

            // 2) 没有行在唱：按时间找"最后已开始"的行。
            int candidate = -1;
            for (int i = n - 1; i >= 0; i--)
                if (_lineStarts[i] <= _curSeconds + 0.0001 && !_lines[i].IsDuetSecondary) { candidate = i; break; }
            if (candidate < 0)
                for (int i = n - 1; i >= 0; i--)
                    if (_lineStarts[i] <= _curSeconds + 0.0001) { candidate = i; break; }
            if (candidate < 0) candidate = 0;

            if (_desktopLineIndex < 0 || _desktopLineIndex >= n)
            {
                _desktopLineIndex = candidate;
                _deskBackSinceMs = 0;
                return candidate;
            }

            // 3) 句间空隙：保持上一行；疑似回退（时间抖动/seek）需持续 200ms 才确认，
            //    避免播放位置短暂抖动时闪回很靠前的歌词。
            if (candidate < _desktopLineIndex)
            {
                long now = Environment.TickCount64;
                if (_deskBackSinceMs == 0) _deskBackSinceMs = now;
                else if (now - _deskBackSinceMs >= 200)
                {
                    _desktopLineIndex = candidate;
                    _deskBackSinceMs = 0;
                }
                return _desktopLineIndex;
            }

            _deskBackSinceMs = 0;
            if (candidate > _desktopLineIndex) _desktopLineIndex = candidate; // 快进/新行
            return _desktopLineIndex;
        }

        private void DrawDesktop(SKCanvas canvas, float viewW, float viewH)
        {
            int idx = FindDesktopLineIndex();
            if (idx < 0 || idx >= _layouts.Length) return;
            var layout = _layouts[idx];
            if (layout == null) return;
            float top = Math.Max(0, (viewH - layout.ContentHeight) / 2f);
            DrawLine(canvas, idx, layout, top, 255, viewW, true);
        }

        public void ResetScroll()
        {
            _startIdx = -1;
            _anchorMemory = -1;
            _scrollOffset = 0; _scrollTarget = 0;
            _browseTarget = 0;
            _snapPending = true;
            _interludeLift = double.NaN;
            _liftValue = 0; _liftLastIdx = -1; _liftRatio = 0;
            _hoverAmount = 0;
            _lastFrameTs = TimeSpan.Zero;
            _prevScroll = double.NaN; _prevLift = double.NaN; _prevCur = double.NaN;
            // 逐行错峰状态一并复位：下一次布局后所有行从同一个位置重新开始。
            ResetScrollHistory();
            _lineScroll = Array.Empty<double>();
            _lineDelay = Array.Empty<double>();
            _staggerMoving = false;
            // 桌面歌词行缓存复位：换歌词/换曲后重新按时间定位。
            _desktopLineIndex = -1;
            _deskBackSinceMs = 0;
            _desktopLineOverride = -1;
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
                else
                {
                    // 滚轮事件只改目标位置，实际偏移用阻尼追随，避免每格 72px 的硬跳。
                    double k = 1 - Math.Exp(-dt / WheelTau);
                    _scrollOffset += (_browseTarget - _scrollOffset) * k;
                    if (Math.Abs(_browseTarget - _scrollOffset) < 0.05)
                        _scrollOffset = _browseTarget;
                }
            }

            // ---- 吸附（数据/尺寸变化后的首帧） ----
            bool snapped = false;
            if (_snapPending)
            {
                _scrollOffset = _scrollTarget;
                _snapPending = false;
                snapped = true;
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
                    // 滚轮浏览/seek 导致偏移偏离锚定时收紧位移，避免内容被推出视口。
                    // 注意位移只能 <=0（向上）；间奏结束后滚动目标继续下移时，
                    // 这里的追赶量会变正，若不夹到 0 会把间奏前的行往下推，造成与下一行重叠。
                    double catchUpLift = -aC - rowGap + _scrollOffset + viewH * CenterRatio;
                    _liftValue = Math.Min(0, Math.Max(_liftValue, catchUpLift));
                    _liftLastIdx = li;
                    _liftRatio = Math.Min(1, Math.Abs(_liftValue) / rowGap);
                }
            }
            else
            {
                _interludeLift = double.NaN;
            }

            // ---- 逐行错峰滚动 ----
            // 滚轮浏览、seek 吸附、间奏位移期间保持整块移动（与 AMLL 的 disableStagger 一致），
            // 只有正常播放时的换行滚动才启用阶梯延迟。
            bool staggerDisabled = _browsing || snapped || (interlude != null && liftValid);
            UpdateStaggerScroll(dt, staggerDisabled);

            // ---- 行级样式（透明度/模糊/强调/增幅） ----
            bool stylesMoving = UpdateLineStates(stylePlayLine, _anchorIdx, cur, dt, interlude);

            // ---- 重绘判定 ----
            // 播放位置跳变（暂停中 seek）同样需要重绘：擦除/微升由时间推导。
            // 不再因为"有词级歌词"就每帧重绘：只有邻近行确实有词在变化时才重绘。
            bool interludeAnimating = _playing && _hasInterludes && interlude != null;
            double prevCur = _prevCur;
            bool liveWords = HasLiveWordAnimation(prevCur, cur);
            bool playLineChanged = double.IsNaN(_prevPlayLine) ||
                                   Math.Abs(_playLine - _prevPlayLine) > 0.0005;
            bool playingChanged = _playing != _prevPlaying;
            double timeDelta = Math.Abs(cur - prevCur);
            // 正常播放的时间推进不算跳变；只有暂停时 seek 或明显时间跳跃才强制重绘。
            bool timeJump = (!_playing && timeDelta > 0.0005) || timeDelta > 0.12;
            bool moved = _forceRedraw
                || liveWords
                || playLineChanged
                || playingChanged
                || timeJump
                || interludeAnimating
                || double.IsNaN(_prevScroll)
                || Math.Abs(_scrollOffset - _prevScroll) > 0.01
                || _staggerMoving
                || Math.Abs(_liftValue - _prevLift) > 0.01
                || stylesMoving;
            _prevCur = cur;
            _prevPlayLine = _playLine;
            _prevPlaying = _playing;

            // 不额外限制帧率：交给 WPF 的 CompositionTarget 按显示器/合成节奏驱动。
            // moved 仍然保证暂停、滚动稳定、无词级动画时不产生无意义重绘。
            if (moved)
            {
                _prevScroll = _scrollOffset;
                _prevLift = _liftValue;
                _forceRedraw = false;
                _skia.InvalidateVisual();
            }
        }

        /// <summary>
        /// 逐行错峰滚动：静止时按当前可见顺序刷新每行的启动延迟；滚动过程中，
        /// 每行读取"全局滚动偏移在 (现在 − 该行延迟) 时刻"的历史值。
        /// 因此每行都严格沿原滚动曲线运动，只是启动先后不同——<see cref="_scrollOffset"/>
        /// 的目标、阻尼时间常数、间奏/滚轮逻辑全部不变。
        /// </summary>
        private void UpdateStaggerScroll(double dt, bool disabled)
        {
            _frameClock += dt;

            int n = _layouts.Length;
            if (_lineScroll.Length != n || _lineDelay.Length != n)
            {
                _lineScroll = new double[n];
                _lineDelay = new double[n];
                for (int i = 0; i < n; i++) _lineScroll[i] = _scrollOffset;
                ResetScrollHistory();
            }

            if (disabled)
            {
                // 整块移动（滚轮浏览 / seek / 间奏）：所有行对齐同一偏移，
                // 历史只保留当前值，退出后从当前位置重新开始错峰，避免回跳。
                ResetScrollHistory();
                PushScrollHistory(_frameClock, _scrollOffset);
                _staggerMoving = false;
                for (int i = 0; i < n; i++)
                {
                    if (Math.Abs(_lineScroll[i] - _scrollOffset) > 0.01) _staggerMoving = true;
                    _lineScroll[i] = _scrollOffset;
                }
                return;
            }

            PushScrollHistory(_frameClock, _scrollOffset);

            // 静止判定：主偏移已到目标，且所有行都已完成各自的延迟追随。
            // 只在静止时刷新延迟，滚动途中保持延迟不变，避免延迟变化造成行位置跳变。
            bool settled = Math.Abs(_scrollOffset - _scrollTarget) < StaggerSettlePixels;
            if (settled)
            {
                for (int i = 0; i < n; i++)
                {
                    if (Math.Abs(_lineScroll[i] - _scrollOffset) > StaggerSettlePixels)
                    {
                        settled = false;
                        break;
                    }
                }
            }

            if (settled)
            {
                int first = FindFirstVisibleLine();
                for (int i = 0; i < n; i++)
                {
                    _lineDelay[i] = i < first
                        ? 0
                        : Math.Min(StaggerMaxDelaySeconds, (i - first) * StaggerStepSeconds);
                    _lineScroll[i] = _scrollOffset;
                }
                _staggerMoving = false;
                return;
            }

            _staggerMoving = false;
            for (int i = 0; i < n; i++)
            {
                double target = ScrollHistoryAt(_frameClock - _lineDelay[i]);
                if (Math.Abs(target - _lineScroll[i]) > 0.01) _staggerMoving = true;
                _lineScroll[i] = target;
            }
        }

        /// <summary>当前主偏移下第一条可见行（顶部仍有一部分在视口内）。</summary>
        private int FindFirstVisibleLine()
        {
            for (int i = 0; i < _lineTops.Length; i++)
            {
                if (_lineTops[i] - _scrollOffset + _layouts[i].BlockHeight >= -1) return i;
            }
            return Math.Max(0, _lineTops.Length - 1);
        }

        private void ResetScrollHistory()
        {
            _scrollHistStart = 0;
            _scrollHistCount = 0;
        }

        private void PushScrollHistory(double time, double offset)
        {
            if (_scrollHistCount == StaggerHistoryCapacity)
            {
                _scrollHistTime[_scrollHistStart] = time;
                _scrollHistOffset[_scrollHistStart] = offset;
                _scrollHistStart = (_scrollHistStart + 1) % StaggerHistoryCapacity;
            }
            else
            {
                int idx = (_scrollHistStart + _scrollHistCount) % StaggerHistoryCapacity;
                _scrollHistTime[idx] = time;
                _scrollHistOffset[idx] = offset;
                _scrollHistCount++;
            }

            // 只保留最大延迟 + 余量所需的历史。
            while (_scrollHistCount > 2 &&
                   _scrollHistTime[_scrollHistStart] < time - (StaggerMaxDelaySeconds + 0.2))
            {
                _scrollHistStart = (_scrollHistStart + 1) % StaggerHistoryCapacity;
                _scrollHistCount--;
            }
        }

        /// <summary>取历史中指定时刻的滚动偏移（线性插值）。</summary>
        private double ScrollHistoryAt(double time)
        {
            if (_scrollHistCount == 0) return _scrollOffset;
            int first = _scrollHistStart;
            int last = (_scrollHistStart + _scrollHistCount - 1) % StaggerHistoryCapacity;
            if (time <= _scrollHistTime[first]) return _scrollHistOffset[first];
            if (time >= _scrollHistTime[last]) return _scrollHistOffset[last];

            for (int k = 0; k < _scrollHistCount - 1; k++)
            {
                int a = (_scrollHistStart + k) % StaggerHistoryCapacity;
                int b = (a + 1) % StaggerHistoryCapacity;
                if (time <= _scrollHistTime[b])
                {
                    double span = _scrollHistTime[b] - _scrollHistTime[a];
                    double f = span > 1e-6 ? (time - _scrollHistTime[a]) / span : 1.0;
                    return _scrollHistOffset[a] + (_scrollHistOffset[b] - _scrollHistOffset[a]) * f;
                }
            }
            return _scrollHistOffset[last];
        }

        /// <summary>邻近行是否有词正在擦除/微升/强调，或刚刚进入开始时刻。
        /// WPF 的 Rendering 仍按显示器节奏回调，但内容不变时不再触发整屏重绘。</summary>
        private bool HasLiveWordAnimation(double prev, double cur)
        {
            if (!_hasWordLyrics || _layouts.Length == 0) return false;
            if (double.IsNaN(prev) || double.IsNaN(cur)) return true;

            int center = (int)Math.Floor(_playLine);
            int lo = Math.Max(0, center - WordRange - 2);
            int hi = Math.Min(_layouts.Length - 1, center + WordRange + 2);
            for (int i = lo; i <= hi; i++)
            {
                var layout = _layouts[i];
                if (layout == null) continue;
                bool wordWindow = _singing[i] || Math.Abs(i - _playLine) <= WordRange;
                if (!wordWindow) continue;
                var line = _lines[i];
                if (layout.IsWordLine && line.Segments is { Count: > 0 })
                {
                    if (HasLiveWords(line.Segments, layout.Words, prev, cur)) return true;
                }
                if (layout.HasHarmony && line.BackgroundSegments is { Count: > 0 })
                {
                    if (HasLiveWords(line.BackgroundSegments, layout.HarmonyWords, prev, cur)) return true;
                }
            }
            return false;
        }

        private static bool HasLiveWords(IReadOnlyList<LyricWordSegment> segs,
            List<WordBox> boxes, double prev, double cur)
        {
            foreach (var wb in boxes)
            {
                var seg = segs[wb.SegIndex];
                // 跳过的帧里刚好跨过词起点，也必须重绘一次。
                if (seg.Start > prev && seg.Start <= cur) return true;
                if (cur < seg.Start) continue;
                if (cur < seg.End) return true; // 正在擦除
                if (wb.IsEmphasis)
                {
                    if (cur < wb.EmpVisualEnd) return true; // 辉光/缩放/上浮尾段
                }
                else if (cur < seg.Start + WordLiftRamp)
                {
                    return true; // 普通词微升仍在进行
                }
            }
            return false;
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

            double hoverTarget = _hovering ? 1.0 : 0.0;
            if (Math.Abs(hoverTarget - _hoverAmount) < 0.001)
                _hoverAmount = hoverTarget;
            else
            {
                _hoverAmount += (hoverTarget - _hoverAmount) * (1 - Math.Exp(-dt / HoverTau));
                moving = true;
            }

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
                // 鼠标悬停时平滑变清晰/不透明，离开时平滑恢复，而不是瞬间跳变。
                if (_hoverAmount > 0.001)
                {
                    opacity += (1 - opacity) * _hoverAmount;
                    radius *= 1 - _hoverAmount;
                }
                if (radius > 0.05 && _hoverAmount < 0.999)
                    radius = Math.Round(radius * 2) * 0.5;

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
            DisposeLayoutPaths(_layouts);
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

                // 译文副行：主唱译文在前，和声译文另起一行
                if (line.HasTranslation || line.HasBackgroundTranslation)
                {
                    layout.HasTranslation = true;
                    layout.TransFontSize = (float)transSize;
                    layout.TransLineHeight = (float)transLineH;
                    layout.TransTop = cursor + (float)TranslationTopMargin;
                    layout.TransFont = GetFont(regTf, layout.TransFontSize);
                    var transLines = new List<string>();
                    if (line.HasTranslation)
                        transLines.AddRange(WrapText(layout.TransFont, line.Translation!,
                            avail, float.PositiveInfinity, layout.TransLineHeight));
                    if (line.HasBackgroundTranslation)
                        transLines.AddRange(WrapText(layout.TransFont, line.BackgroundTranslation!,
                            avail, float.PositiveInfinity, layout.TransLineHeight));
                    layout.TransLines = transLines;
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

            // 先按“不可断开的词”聚合 segment，再按词簇换行。
            // TTML 常把一个英文单词拆成多个音节 span（un / chan / ging），
            // 直接按 span 换行会把单词劈到两行。
            var clusters = new List<List<int>>();
            for (int i = 0; i < segs.Count; i++)
            {
                if (clusters.Count == 0 || CanBreakBetween(segs[i - 1].DisplayText, segs[i].DisplayText))
                    clusters.Add(new List<int> { i });
                else
                    clusters[^1].Add(i);
            }

            foreach (var cluster in clusters)
            {
                float clusterW = 0;
                foreach (var idx in cluster) clusterW += widths[idx];

                if (row.Count > 0 && rowW + clusterW > avail)
                {
                    rows.Add(row);
                    row = new List<int>();
                    rowW = 0;
                }
                foreach (var idx in cluster)
                {
                    row.Add(idx);
                }
                rowW += clusterW;
            }
            if (row.Count > 0) rows.Add(row);

            int lastWordIdx = -1;
            for (int i = 0; i < segs.Count; i++)
                if (!string.IsNullOrWhiteSpace(segs[i].DisplayText)) lastWordIdx = i;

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
                    var wb = new WordBox
                    {
                        SegIndex = idx,
                        Text = segs[idx].DisplayText,
                        X = x,
                        Y = yy,
                        Width = widths[idx],
                    };
                    // 按完整文本建字盒，再只去掉首尾空白：保留词尾空格宽度，避免强调词被拉长后吃掉词间距。
                    BuildGlyphBoxes(font, wb.Text, wb.Width, wb.Glyphs);
                    TrimGlyphBoxWhitespace(wb.Glyphs);
                    boxes.Add(wb);
                    x += widths[idx];
                }
            }

            AssignEmphasisGroups(boxes, segs, lastWordIdx);
            BindWordPaths(font, boxes);
        }

        /// <summary>两个相邻 TTML 音节段之间是否允许换行。英文/数字/撇号/连字符
        /// 属于同一个词，不能在中间断开；空格或 CJK 边界才允许换行。</summary>
        private static bool CanBreakBetween(string prev, string next)
        {
            if (string.IsNullOrEmpty(prev) || string.IsNullOrEmpty(next)) return true;
            char a = prev[^1];
            char b = next[0];
            if (char.IsWhiteSpace(a) || char.IsWhiteSpace(b)) return true;
            if (IsCjk(a) || IsCjk(b)) return true;
            return !(IsWordChar(a) && IsWordChar(b));
        }

        private static bool IsWordChar(char c) =>
            char.IsLetterOrDigit(c) || c == '\'' || c == '’' || c == '-';

        private static bool IsCjk(char c) =>
            (c >= '\u3040' && c <= '\u30FF') ||   // 日文假名
            (c >= '\u3400' && c <= '\u4DBF') ||   // 扩展 A
            (c >= '\u4E00' && c <= '\u9FFF') ||   // 基本汉字
            (c >= '\uF900' && c <= '\uFAFF') ||   // 兼容汉字
            (c >= '\uAC00' && c <= '\uD7AF');     // 韩文

        /// <summary>把每个词的路径直接绑定到布局对象，绘制热路径不再查字符串字典。</summary>
        private void BindWordPaths(SKFont font, List<WordBox> boxes)
        {
            foreach (var wb in boxes)
            {
                if (wb.IsEmphasis)
                {
                    foreach (var g in wb.Glyphs)
                    {
                        if (TryGetTextPaths(font, g.Text, out var src))
                            g.Paths = ClonePaths(src);
                        else
                        {
                            g.Paths = Array.Empty<SKPath>();
                            g.PathFailed = true;
                        }
                    }
                }
                else
                {
                    if (TryGetTextPaths(font, wb.Text, out var src))
                        wb.Paths = ClonePaths(src);
                    else
                    {
                        wb.Paths = Array.Empty<SKPath>();
                        wb.PathFailed = true;
                    }
                }
            }
        }

        private static SKPath[] ClonePaths(SKPath[] source)
        {
            var copy = new SKPath[source.Length];
            for (int i = 0; i < source.Length; i++) copy[i] = new SKPath(source[i]);
            return copy;
        }

        private static void DisposeLayoutPaths(LineLayout[] layouts)
        {
            foreach (var layout in layouts)
            {
                if (layout == null) continue;
                DisposeWordPaths(layout.Words);
                DisposeWordPaths(layout.HarmonyWords);
            }
        }

        private static void DisposeWordPaths(List<WordBox> boxes)
        {
            foreach (var wb in boxes)
            {
                foreach (var p in wb.Paths) p.Dispose();
                wb.Paths = Array.Empty<SKPath>();
                foreach (var g in wb.Glyphs)
                {
                    foreach (var p in g.Paths) p.Dispose();
                    g.Paths = Array.Empty<SKPath>();
                }
            }
        }

        /// <summary>去掉字盒列表首尾的纯空白 glyph；中间空格保留。</summary>
        private static void TrimGlyphBoxWhitespace(List<GlyphBox> glyphs)
        {
            int start = 0, end = glyphs.Count;
            while (start < end && string.IsNullOrWhiteSpace(glyphs[start].Text)) start++;
            while (end > start && string.IsNullOrWhiteSpace(glyphs[end - 1].Text)) end--;
            if (start == 0 && end == glyphs.Count) return;
            glyphs.RemoveRange(end, glyphs.Count - end);
            if (start > 0) glyphs.RemoveRange(0, start);
        }

        /// <summary>把词拆成 grapheme（英文逐字母、中文逐字、emoji 不拆散），
        /// 并按词宽等比归一，保证逐字符绘制后仍与整词测量宽度对齐。</summary>
        private void BuildGlyphBoxes(SKFont font, string text, float width, List<GlyphBox> glyphs)
        {
            glyphs.Clear();
            if (string.IsNullOrEmpty(text) || width <= 0.01f) return;

            var parts = new List<(string Text, float Width)>(text.Length);
            float sum = 0;
            var e = StringInfo.GetTextElementEnumerator(text);
            while (e.MoveNext())
            {
                string s = e.GetTextElement();
                float w = MeasureTextWithFallback(font, s);
                parts.Add((s, w));
                sum += w;
            }
            if (parts.Count == 0) return;

            float scale = sum > 0.001f ? width / sum : 1f;
            float x = 0;
            foreach (var (t, w) in parts)
            {
                float cw = w * scale;
                glyphs.Add(new GlyphBox { Text = t, X = x, Width = cw });
                x += cw;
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

            if (_desktopMode)
            {
                DrawDesktop(canvas, viewW, viewH);
                return;
            }

            for (int i = 0; i < n; i++)
            {
                var layout = _layouts[i];
                // 每行使用自己的错峰滚动偏移：上方行先动、下方行依次跟上。
                double lineScroll = _lineScroll.Length == _layouts.Length ? _lineScroll[i] : _scrollOffset;
                double top = _lineTops[i] - lineScroll;
                if (i <= _liftLastIdx) top += _liftValue;

                // 强调词的辉光/缩放/上浮会超出文字包围盒；有强调动画时给图层/剔除边界留空间。
                float glowPad = HasActiveEmphasis(i, layout)
                    ? layout.MainFontSize * 0.55f
                    : 0f;
                if (top + layout.BlockHeight < -60 - glowPad || top > viewH + 60 + glowPad) continue;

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
                            bx0 - padL - glowPad,
                            (float)top - padL - glowPad - EmphasisPadPixels,
                            bx1 + padL + glowPad,
                            (float)top + layout.ContentHeight + padL + glowPad);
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

        /// <summary>判定行内容本帧是否仍在变化（逐字高亮/逐字符微升进行中）。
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
                    bool emphasis = wb.IsEmphasis;
                    bool liftDone;
                    if (emphasis)
                    {
                        double visualEnd = EmphasisVisualEnd(seg, wb);
                        liftDone = _curSeconds >= visualEnd;
                        if (_curSeconds >= seg.Start && _curSeconds < visualEnd)
                            dynamic = true; // 逐字符辉光/缩放/上浮期间必须实时绘制
                    }
                    else
                    {
                        liftDone = _curSeconds >= seg.Start + WordLiftRamp;
                    }
                    if (p >= 1 && liftDone) state = 2;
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
                        bool emphasis = wb.IsEmphasis;
                        bool liftDone;
                        if (emphasis)
                        {
                            double visualEnd = EmphasisVisualEnd(seg, wb);
                            liftDone = _curSeconds >= visualEnd;
                            if (_curSeconds >= seg.Start && _curSeconds < visualEnd)
                                dynamic = true;
                        }
                        else
                        {
                            liftDone = _curSeconds >= seg.Start + WordLiftRamp;
                        }
                        if (p >= 1 && liftDone) state = 2;
                        else { state = 1; dynamic = true; }
                    }
                    h = unchecked((h ^ (state * 397 + wb.SegIndex + 100000)) * 16777619);
                }
            }
            fingerprint = h;
            return dynamic;        }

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
            float padTop = padL + EmphasisPadPixels;            // 强调词缩放/上浮会顶出内容顶边
            float logW = bx1 - bx0 + padL * 2;
            float logH = layout.ContentHeight + padL + padTop;
            int wPx = Math.Max(1, (int)Math.Ceiling(logW * scale));
            int hPx = Math.Max(1, (int)Math.Ceiling(logH * scale));

            var bmp = new SKBitmap(wPx, hPx);
            using (var c = new SKCanvas(bmp))
            {
                c.Scale(scale, scale);
                c.Translate(padL - bx0, padTop);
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
                Top = -padTop,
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
            ClearGlowGlyphCache();
        }

        private void DrawLine(SKCanvas canvas, int i, LineLayout layout,
            float top, byte alpha, float viewW, bool forceActive = false)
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
                bool wordWindow = forceActive || _singing[i] || Math.Abs(i - _playLine) <= WordRange;
                bool complete = _curSeconds > _lineEnds[i] + 0.05;
                foreach (var wb in layout.Words)
                {
                    var seg = segs[wb.SegIndex];
                    float baseline = top + wb.Y + topPad - fm.Ascent;
                    double progress = 0;
                    float wordLift = 0;
                    if (wordWindow)
                    {
                        progress = complete ? 1 : WordProgress(seg, _curSeconds);
                        // 桌面歌词不播放词级微升动画。
                        if (!_desktopMode && _curSeconds >= seg.Start)
                            wordLift = (float)(WordLiftPixels * Smootherstep(Math.Clamp((_curSeconds - seg.Start) / WordLiftRamp, 0, 1)));
                    }
                    DrawWord(canvas, font, wb, seg, padX + wb.X, baseline, alpha,
                        progress, wordLift, wordWindow, false);
                }
            }
            else
            {
                var font = layout.MainFont!;
                var fm = font.Metrics;
                float textH = -fm.Ascent + fm.Descent;
                float topPad = (layout.MainLineHeight - textH) / 2f;
                paint.Shader = null;
                paint.Color = WithAlpha(forceActive || _active[i] ? _accent : _inactive, alpha);

                for (int r = 0; r < layout.WholeLines.Count; r++)
                {
                    string txt = layout.WholeLines[r];
                    float baseline = top + r * layout.MainLineHeight + topPad - fm.Ascent;
                    float w = MeasureTextWithFallback(font, txt);
                    float x = padX + AlignX(w, avail, line.IsDuetSecondary);
                    DrawTextPath(canvas, font, txt, x, baseline, paint);
                }
            }

            // 和声副行：词级——BackgroundSegments 独立时间轴逐字擦除 + 微升，对齐随主行。
            // 桌面歌词也显示伴唱（不再跳过）。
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
                    float wordLift = 0;
                    if (hWordWindow)
                    {
                        progress = WordProgress(seg, _curSeconds);
                        if (!_desktopMode && _curSeconds >= seg.Start)
                            wordLift = (float)(WordLiftPixels * Smootherstep(Math.Clamp((_curSeconds - seg.Start) / WordLiftRamp, 0, 1)));
                    }
                    DrawWord(canvas, font, wb, seg, padX + wb.X, baseline, hAlpha,
                        progress, wordLift, hWordWindow, true);
                }
            }

            // 译文副行（对齐随主行：普通模式居中 / 全屏左对齐）
            if (layout.HasTranslation)
            {
                var font = layout.TransFont!;
                var fm = font.Metrics;
                float textH = -fm.Ascent + fm.Descent;
                float topPad = (layout.TransLineHeight - textH) / 2f;
                // 译文固定使用 100% 强调色，不做高亮过渡。
                paint.Shader = null;
                paint.Color = WithAlpha(_accent, alpha);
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

        private static bool IsCjkOrKana(int cp)
        {
            return (cp >= 0x3040 && cp <= 0x30FF) ||  // 平假名/片假名（含长音符 ー）
                   (cp >= 0x3400 && cp <= 0x4DBF) ||  // CJK 扩展 A
                   (cp >= 0x4E00 && cp <= 0x9FFF) ||  // CJK 基本区
                   (cp >= 0xF900 && cp <= 0xFAFF) ||  // 兼容区
                   (cp >= 0x20000 && cp <= 0x2FA1F);  // 扩展 B-F
        }

        private static bool IsCjkWord(string text)
        {
            bool any = false;
            for (int i = 0; i < text.Length;)
            {
                char c = text[i];
                int cp, len;
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    cp = char.ConvertToUtf32(c, text[i + 1]);
                    len = 2;
                }
                else
                {
                    cp = c;
                    len = 1;
                }
                bool isWhitespace = cp <= 0xFFFF && char.IsWhiteSpace((char)cp);
                if (isWhitespace)
                {
                    i += len;
                    continue;
                }
                bool isPunctuation = cp <= 0xFFFF && char.IsPunctuation((char)cp);
                if (!IsCjkOrKana(cp) && !isPunctuation) return false;
                if (IsCjkOrKana(cp)) any = true;
                i += len;
            }
            return any;
        }

        private static bool ContainsCjkOrKana(string text)
        {
            for (int i = 0; i < text.Length;)
            {
                char c = text[i];
                int cp, len;
                if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    cp = char.ConvertToUtf32(c, text[i + 1]);
                    len = 2;
                }
                else
                {
                    cp = c;
                    len = 1;
                }
                if (IsCjkOrKana(cp)) return true;
                i += len;
            }
            return false;
        }

        /// <summary>强调判定：中日文单字 ≥1.3s；中日文多字词 2~4 字且 ≥1.3s；英文 ≥1.3s 且 2~9 字符。</summary>
        private static bool IsEmphasisText(string text, double start, double end, int glyphCount)
        {
            double duration = end - start;
            text = text.Trim();
            if (string.IsNullOrEmpty(text)) return false;
            if (IsCjkWord(text))
            {
                if (glyphCount <= 1) return duration >= EmphasisCjkSingleMinSeconds;
                return glyphCount <= EmphasisCjkMaxChars && duration >= EmphasisMinSeconds;
            }
            return duration >= EmphasisEnglishMinSeconds &&
                   text.Length >= EmphasisEnglishMinChars &&
                   text.Length <= EmphasisEnglishMaxChars;
        }

        private static WordsSegmenter? CreateCjkWordSegmenter()
        {
            try { return new WordsSegmenter("zh-Hans"); }
            catch { return null; }
        }

        /// <summary>对一行歌词做中日文分词，记录每个词结束处的字符偏移。
        /// 返回 null 时退化为逐 segment 判断。</summary>
        private static HashSet<int>? BuildCjkWordBoundaries(string text)
        {
            if (CjkWordSegmenter == null || string.IsNullOrEmpty(text)) return null;
            try
            {
                var ends = new HashSet<int>();
                foreach (var word in CjkWordSegmenter.GetTokens(text))
                {
                    var s = word.SourceTextSegment;
                    ends.Add((int)(s.StartPosition + s.Length));
                }
                return ends;
            }
            catch { return null; }
        }

        private static bool IsWordBoundary(IReadOnlyList<LyricWordSegment> segs, int a, int b,
            HashSet<int>? cjkWordEnds, int boundaryOffset)
        {
            string sa = segs[a].DisplayText;
            string sb = segs[b].DisplayText;
            if (string.IsNullOrWhiteSpace(sa) || string.IsNullOrWhiteSpace(sb)) return true;
            // 空格可能在 CJK 段的尾部/下一个段的头部（TTML 把词间空白挂在 span 上），
            // 必须在 CJK 分支之前判断；否则 segmented word 边界会盖掉空格边界。
            if (char.IsWhiteSpace(sa[^1]) || char.IsWhiteSpace(sb[0])) return true;

            bool ca = ContainsCjkOrKana(sa);
            bool cb = ContainsCjkOrKana(sb);
            if (ca || cb)
            {
                if (ca != cb) return true; // CJK 与英文/数字/标点之间不合并
                // 均为 CJK：按系统分词边界决定，保证"今宵""上选"这类多字词能合并。
                if (cjkWordEnds != null) return cjkWordEnds.Contains(boundaryOffset);
                return true; // 没有分词器时保持旧的逐字行为
            }

            return char.IsWhiteSpace(sa[^1]) || char.IsWhiteSpace(sb[0]);
        }

        /// <summary>TTML 会把英文词拆成多个 span，也会把中文逐字拆开；按行分词后把同一词的相邻段合并。
        /// 合并只影响强调参数/动画，不改变每段的擦除时间。</summary>
        private static void AssignEmphasisGroups(List<WordBox> boxes,
            IReadOnlyList<LyricWordSegment> segs, int lastWordIdx)
        {
            int i = 0;
            while (i < boxes.Count)
            {
                int rowEnd = i + 1;
                while (rowEnd < boxes.Count &&
                       Math.Abs(boxes[rowEnd].Y - boxes[i].Y) < 0.01f)
                    rowEnd++;

                var rowText = new StringBuilder();
                var rowEnds = new int[rowEnd - i];
                bool rowHasCjk = false;
                for (int k = i; k < rowEnd; k++)
                {
                    rowText.Append(boxes[k].Text);
                    rowEnds[k - i] = rowText.Length;
                    if (!rowHasCjk && ContainsCjkOrKana(boxes[k].Text)) rowHasCjk = true;
                }
                HashSet<int>? cjkWordEnds = rowHasCjk
                    ? BuildCjkWordBoundaries(rowText.ToString())
                    : null;

                int g = i;
                while (g < rowEnd)
                {
                    int j = g + 1;
                    while (j < rowEnd &&
                           !IsWordBoundary(segs, boxes[j - 1].SegIndex, boxes[j].SegIndex,
                               cjkWordEnds, rowEnds[j - 1 - i]))
                        j++;

                    var group = new List<WordBox>(j - g);
                    for (int k = g; k < j; k++) group.Add(boxes[k]);

                    double start = double.MaxValue;
                    double end = double.MinValue;
                    bool isLast = false;
                    int anchor = 0;
                    var text = new StringBuilder();
                    foreach (var wb in group)
                    {
                        var seg = segs[wb.SegIndex];
                        start = Math.Min(start, seg.Start);
                        end = Math.Max(end, seg.End);
                        if (wb.SegIndex == lastWordIdx) isLast = true;
                        anchor += wb.Glyphs.Count;
                        text.Append(wb.Text);
                    }

                    string merged = text.ToString().Trim();
                    if (anchor > 0 && IsEmphasisText(merged, start, end, anchor))
                        ApplyEmphasisGroup(group, start, end, isLast, anchor);
                    else
                        foreach (var wb in group) wb.IsEmphasis = false;

                    g = j;
                }

                i = rowEnd;
            }
        }

        private static void ApplyEmphasisGroup(List<WordBox> group,
            double start, double end, bool isLast, int anchor)
        {
            float du = (float)Math.Max(1.0, end - start);

            float amount = du / 2f;
            amount = amount > 1f ? MathF.Sqrt(amount) : amount * amount * amount;
            amount *= 0.6f;

            float blur = du / 3f;
            blur = blur > 1f ? MathF.Sqrt(blur) : blur * blur * blur;
            blur *= 0.5f;

            if (isLast)
            {
                amount *= 1.6f;
                blur *= 1.5f;
                du *= 1.2f;
            }

            float lastDelay = du / EmphasisStaggerDivisor / Math.Max(1, anchor) * (anchor - 1);
            float visualEnd = (float)Math.Max(end, start + lastDelay + du * EmphasisFloatFactor);

            float empAmount = Math.Min(EmphasisMaxAmount, Math.Max(EmphasisMinAmount, amount));
            float empBlur = Math.Min(EmphasisMaxBlur, Math.Max(EmphasisMinBlur, blur));

            int offset = 0;
            foreach (var wb in group)
            {
                wb.IsEmphasis = true;
                wb.IsLastWord = isLast;
                wb.EmpAmount = empAmount;
                wb.EmpBlur = empBlur;
                wb.EmpDuration = du;
                wb.EmpAnchorCount = Math.Max(1, anchor);
                wb.EmpStart = (float)start;
                wb.EmpCharOffset = offset;
                wb.EmpVisualEnd = visualEnd;
                offset += wb.Glyphs.Count;
            }
        }

        // AMLL 使用 32 帧关键帧；这里缓存一条 0→1→0 的强调曲线供逐字符采样。
        private static readonly float[] EmpEaseTable = BuildEmpEaseTable();

        private static float[] BuildEmpEaseTable()
        {
            var table = new float[33];
            for (int i = 0; i <= 32; i++) table[i] = EmpEasingRaw(i / 32f);
            return table;
        }

        private static float EmpEasingRaw(float x)
        {
            x = Math.Clamp(x, 0f, 1f);
            if (x <= 0f || x >= 1f) return 0f;
            return x < 0.5f
                ? BezierY(x * 2f, 0.2f, 0.4f, 0.58f, 1f)
                : 1f - BezierY((x - 0.5f) * 2f, 0.3f, 0f, 0.58f, 1f);
        }

        private static float SampleEmpEasing(float x)
        {
            x = Math.Clamp(x, 0f, 1f);
            float f = x * 32f;
            int i = (int)f;
            if (i >= 32) return EmpEaseTable[32];
            return EmpEaseTable[i] + (EmpEaseTable[i + 1] - EmpEaseTable[i]) * (f - i);
        }

        private static float BezierY(float x, float x1, float y1, float x2, float y2)
        {
            if (x <= 0f) return 0f;
            if (x >= 1f) return 1f;

            float t = x;
            for (int i = 0; i < 10; i++)
            {
                float xt = BezierAxis(t, x1, x2);
                float dx = BezierAxisDerivative(t, x1, x2);
                if (MathF.Abs(dx) < 1e-4f) break;
                float delta = (xt - x) / dx;
                t = Math.Clamp(t - delta, 0f, 1f);
                if (MathF.Abs(delta) < 1e-5f) break;
            }
            return BezierAxis(t, y1, y2);
        }

        private static float BezierAxis(float t, float p1, float p2)
        {
            float u = 1f - t;
            return 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t;
        }

        private static float BezierAxisDerivative(float t, float p1, float p2)
        {
            float u = 1f - t;
            return 3f * u * u * p1 + 6f * u * t * (p2 - p1) + 3f * t * t * (1f - p2);
        }

        private struct EmphasisMotion
        {
            public float Scale;
            public float OffsetX;
            public float OffsetY;
            public float FloatY;
            public float Glow;
        }

        /// <summary>单字符的强调状态：缩放、推挤、上浮和阴影透明度，全部按字符 delay 错峰。</summary>
        private static EmphasisMotion GetEmphasisMotion(WordBox wb, int charIndex,
            double tSinceWord, bool isBg, float fontSize)
        {
            float du = wb.EmpDuration;
            int n = Math.Max(1, (int)wb.EmpAnchorCount);
            int globalIndex = wb.EmpCharOffset + charIndex;
            float delay = du / EmphasisStaggerDivisor / n * globalIndex;

            float local = du > 0.001f ? (float)((tSinceWord - delay) / du) : 1f;
            float trans = local <= 0f || local >= 1f ? 0f : SampleEmpEasing(local);

            // AMLL 的逐字符 delay 会造成后段字符发光偏晚；这里叠加一条整词包络，
            // 保证整个词同时有可见辉光，同时保留逐字符脉冲和自然的尾部余辉。
            float wordLocal = du > 0.001f ? (float)(tSinceWord / du) : 1f;
            float wordTrans = wordLocal <= 0f || wordLocal >= 1f ? 0f : SampleEmpEasing(wordLocal);

            float glow = Math.Max(trans, wordTrans) * wb.EmpBlur;

            float scale = 1f + trans * EmphasisScaleFactor * wb.EmpAmount;
            float offsetX = -trans * EmphasisOffsetXFactor * wb.EmpAmount * (n / 2f - globalIndex) * fontSize;
            float offsetY = -trans * EmphasisOffsetYFactor * wb.EmpAmount * fontSize;

            float floatDuration = du * EmphasisFloatFactor;
            float ff = floatDuration > 0.001f
                ? Math.Clamp((float)((tSinceWord - delay) / floatDuration), 0f, 1f)
                : 1f;
            float up = EmphasisFloatEm * (isBg ? 2f : 1f);
            float floatY = (MathF.Sin(ff * MathF.PI) * up + ff * up) * fontSize;

            return new EmphasisMotion
            {
                Scale = scale,
                OffsetX = offsetX,
                OffsetY = offsetY,
                FloatY = floatY,
                Glow = glow,
            };
        }

        /// <summary>强调动画何时真正结束：组参数中已按整词最后一个字符算好。</summary>
        private static double EmphasisVisualEnd(LyricWordSegment seg, WordBox wb)
        {
            if (!wb.IsEmphasis) return seg.End;
            return wb.EmpVisualEnd;
        }

        /// <summary>当前行/和声是否有强调动画仍在进行（辉光或上浮）。</summary>
        private bool HasActiveEmphasis(int i, LineLayout layout)
        {
            if (!_singing[i] && Math.Abs(i - _playLine) > WordRange) return false;
            var segs = _lines[i].Segments;
            if (segs != null && layout.IsWordLine)
            {
                foreach (var wb in layout.Words)
                {
                    if (!wb.IsEmphasis) continue;
                    if (_curSeconds >= wb.EmpStart && _curSeconds < wb.EmpVisualEnd) return true;
                }
            }
            var bgSegs = _lines[i].BackgroundSegments;
            if (bgSegs != null && layout.HasHarmony)
            {
                foreach (var wb in layout.HarmonyWords)
                {
                    if (!wb.IsEmphasis) continue;
                    if (_curSeconds >= wb.EmpStart && _curSeconds < wb.EmpVisualEnd) return true;
                }
            }
            return false;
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

        /// <summary>与普通词完全相同的四段软边擦除渐变；xOffset 用于逐字符路径。</summary>
        private static SKShader? CreateWipeTextGradient(float width, float xOffset, double progress,
            SKColor accent, SKColor inactive)
        {
            if (width <= 0.01f || progress <= 0 || progress >= 1) return null;

            float fade = Math.Clamp(width * 0.28f, 4f, 14f);
            fade = Math.Min(fade, width / 2f);
            float wipe = width * (float)progress;
            fade = Math.Min(fade, 2f * wipe);
            fade = Math.Min(fade, 2f * (width - wipe));
            float onEnd = Math.Max(0f, wipe - fade / 2f);
            float offStart = Math.Min(width, wipe + fade / 2f);

            float p1 = onEnd / width;
            float p2 = offStart / width;

            return SKShader.CreateLinearGradient(
                new SKPoint(-xOffset, 0), new SKPoint(width - xOffset, 0),
                new[] { accent, accent, inactive, inactive },
                new[] { 0f, p1, p2, 1f },
                SKShaderTileMode.Clamp);
        }

        private void DrawWordPaths(SKCanvas canvas, SKFont font, WordBox wb, SKPaint paint)
        {
            if (wb.PathFailed)
            {
                DrawTextWithFallback(canvas, font, wb.Text, 0, 0, paint);
                return;
            }
            foreach (var p in wb.Paths) canvas.DrawPath(p, paint);
        }

        private void DrawGlyphPaths(SKCanvas canvas, SKFont font, GlyphBox g, SKPaint paint)
        {
            if (g.PathFailed)
            {
                DrawTextWithFallback(canvas, font, g.Text, 0, 0, paint);
                return;
            }
            foreach (var p in g.Paths) canvas.DrawPath(p, paint);
        }

        /// <summary>普通词：原有整词软边擦除 + 词级微升。</summary>
        private void DrawNormalWord(SKCanvas canvas, SKFont font, WordBox wb, float x, float baseline,
            byte alpha, double progress, float wordLift)
        {
            var paint = _textPaint;
            var accent = WithAlpha(_accent, alpha);
            var inactive = WithAlpha(_inactive, alpha);

            canvas.Save();
            canvas.Translate(x, baseline - wordLift);

            paint.MaskFilter = null;
            if (progress <= 0)
            {
                paint.Shader = null;
                paint.Color = inactive;
                DrawWordPaths(canvas, font, wb, paint);
            }
            else if (progress >= 1)
            {
                paint.Shader = null;
                paint.Color = accent;
                DrawWordPaths(canvas, font, wb, paint);
            }
            else
            {
                using var shader = CreateWipeTextGradient(wb.Width, 0, progress, accent, inactive);
                if (shader != null)
                {
                    paint.Color = SKColors.White;
                    paint.Shader = shader;
                    DrawWordPaths(canvas, font, wb, paint);
                    paint.Shader = null;
                }
                else
                {
                    paint.Shader = null;
                    paint.Color = accent;
                    DrawWordPaths(canvas, font, wb, paint);
                }
            }

            paint.MaskFilter = null;
            paint.Shader = null;
            canvas.Restore();
        }

        /// <summary>把 AMLL 的 scale/translate 强调变换作用到单字符路径上。</summary>
        private static void ApplyEmphasisMotion(SKCanvas canvas, GlyphBox g, EmphasisMotion m, float fontSize)
        {
            canvas.Translate(g.X + m.OffsetX, m.OffsetY - m.FloatY);
            float cx = g.Width * 0.5f;
            float cy = -fontSize * 0.35f;
            canvas.Translate(cx, cy);
            canvas.Scale(m.Scale, m.Scale);
            canvas.Translate(-cx, -cy);
        }

        /// <summary>强调词：普通词擦除 + AMLL 的逐字符强调色 text-shadow 脉冲/缩放/上浮。</summary>
        private void DrawEmphasisWord(SKCanvas canvas, SKFont font, WordBox wb, LyricWordSegment seg,
            float x, float baseline, byte alpha, double progress, bool isBg)
        {
            var paint = _textPaint;
            var accent = WithAlpha(_accent, alpha);
            var inactive = WithAlpha(_inactive, alpha);
            double tSinceWord = _curSeconds - wb.EmpStart;

            var motions = new EmphasisMotion[wb.Glyphs.Count];
            for (int i = 0; i < wb.Glyphs.Count; i++)
                motions[i] = GetEmphasisMotion(wb, i, tSinceWord, isBg, font.Size);

            canvas.Save();
            canvas.Translate(x, baseline);

            // 强调色阴影使用预模糊的字形图像；每帧只做图像缩放/alpha 合成。
            float maxCharGlow = 0f;
            foreach (var m in motions) maxCharGlow = Math.Max(maxCharGlow, m.Glow);
            if (maxCharGlow > 0.001f)
            {
                float wideSigma = Math.Min(EmphasisMaxShadowEm, wb.EmpBlur * 0.45f) * font.Size * 0.5f;
                float tightSigma = Math.Min(0.12f, wb.EmpBlur * 0.18f) * font.Size * 0.5f;
                for (int i = 0; i < wb.Glyphs.Count; i++)
                {
                    DrawGlowGlyph(canvas, font, wb.Glyphs[i], motions[i], wideSigma, 0.85f, alpha, maxCharGlow);
                    DrawGlowGlyph(canvas, font, wb.Glyphs[i], motions[i], tightSigma, 1.0f, alpha, maxCharGlow);
                }
            }

            // 清晰文字仍使用普通词同一套软边擦除；强调只叠加字符变换和阴影。
            for (int i = 0; i < wb.Glyphs.Count; i++)
            {
                var g = wb.Glyphs[i];
                canvas.Save();
                ApplyEmphasisMotion(canvas, g, motions[i], font.Size);

                paint.MaskFilter = null;
                if (progress <= 0)
                {
                    paint.Shader = null;
                    paint.Color = inactive;
                    DrawGlyphPaths(canvas, font, g, paint);
                }
                else if (progress >= 1)
                {
                    paint.Shader = null;
                    paint.Color = accent;
                    DrawGlyphPaths(canvas, font, g, paint);
                }
                else
                {
                    using var shader = CreateWipeTextGradient(wb.Width, g.X, progress, accent, inactive);
                    if (shader != null)
                    {
                        paint.Shader = shader;
                        paint.Color = SKColors.White;
                    }
                    else
                    {
                        paint.Shader = null;
                        paint.Color = accent;
                    }
                    DrawGlyphPaths(canvas, font, g, paint);
                    paint.Shader = null;
                }

                canvas.Restore();
            }

            paint.MaskFilter = null;
            paint.Shader = null;
            canvas.Restore();
        }

        private void DrawWord(SKCanvas canvas, SKFont font, WordBox wb, LyricWordSegment seg,
            float x, float baseline, byte alpha, double progress, float wordLift, bool wordWindow, bool isBg)
        {
            if (wb.Glyphs.Count == 0) return;
            if (wordWindow && wb.IsEmphasis)
                DrawEmphasisWord(canvas, font, wb, seg, x, baseline, alpha, progress, isBg);
            else
                DrawNormalWord(canvas, font, wb, x, baseline, alpha, progress, wordLift);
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
            if (_desktopMode) return;
            if (_lines.Length == 0) return;
            if (!_browsing)
            {
                _browsing = true;
                _browseTarget = _scrollOffset;
            }
            _browseIdle = 0;
            _snapPending = false;
            // 滚轮向上（Delta>0）→ 查看更早的内容（内容下移）。
            // 只推进浏览目标，OnFrame 再用阻尼平滑追随，连续滚轮会累积目标而不是硬跳。
            _browseTarget -= e.Delta / 120.0 * WheelScrollPixels;
            _prevScroll = double.NaN; // 立即重绘
            e.Handled = true;
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_desktopMode) return;
            if (_lines.Length == 0) return;
            double viewY = e.GetPosition(this).Y;
            int idx = HitTestLine(viewY);
            if (idx >= 0)
            {
                _browsing = false; // 点击跳转后立即恢复自动跟随
                SeekToSeconds?.Invoke(_lineStarts[idx]);
            }
            e.Handled = true;
        }

        /// <summary>按每行实际绘制位置命中（错峰滚动期间各行偏移不同）。</summary>
        private int HitTestLine(double viewY)
        {
            for (int i = 0; i < _layouts.Length; i++)
            {
                double lineScroll = _lineScroll.Length == _layouts.Length ? _lineScroll[i] : _scrollOffset;
                double top = _lineTops[i] - lineScroll;
                if (viewY >= top && viewY < top + _layouts[i].BlockHeight)
                    return i;
            }
            return -1;
        }
    }
}
