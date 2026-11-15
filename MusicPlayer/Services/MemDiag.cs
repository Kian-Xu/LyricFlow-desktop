using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows.Media.Imaging;
using MusicPlayer.Models;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 内存归因诊断（默认开启；环境变量 <c>LYRICFLOW_MEMDIAG=0</c> 可关闭）。
    ///
    /// 每次切歌在 diag.log 里追加**一行**，同时给出：
    ///   · 进程级：工作集 / 私有字节 / 峰值（原生 + 托管的总和，即任务管理器里看到的数）
    ///   · 托管堆：已用、已提交、碎片、累计分配、三代 GC 次数
    ///   · 封面：曲库里仍被 Track 引用住的位图（按引用去重）的张数与估算字节，
    ///           大图按 ≥512px 单独统计 —— 用来验证"每首常驻一张 1024px 封面"
    ///   · 歌词：Skia 行位图缓存 / 文本路径 / 辉光字形，以及歌词 LRU 与 AMLL 记录规模
    ///
    /// 相邻两行的差值 = "切这一首歌"的真实增量，可直接归因到上面某一项：
    ///   ≈4MB/首 → 大封面常驻；≈2MB/首 → 大图解码 + SMTC 流；&lt;0.5MB/首 → 正常缓存/GC。
    /// </summary>
    internal static class MemDiag
    {
        private const double Mb = 1024.0 * 1024.0;

        /// <summary>ViewModel 侧缓存规模（由 MainViewModel 注入，UI 线程读取）。</summary>
        internal readonly record struct VmStats(
            int LyricLru, int AmllOrig, int AmllTried, int AmllApplied,
            int ArtWidth, int ArtHeight, int ArtLargeWidth, int ArtLargeHeight);

        /// <summary>Skia 歌词缓存规模（由 MainWindow 注入）。</summary>
        internal readonly record struct SkiaStats(
            int LineImages, long LineImageBytes, int GlowGlyphs, int TextPaths);

        internal static Func<VmStats>? VmStatsProvider;
        internal static Func<SkiaStats>? SkiaStatsProvider;

        private static readonly bool Enabled = ReadEnabled();

        private static bool ReadEnabled()
        {
            var v = Environment.GetEnvironmentVariable("LYRICFLOW_MEMDIAG")?.Trim();
            if (string.IsNullOrEmpty(v)) return true;
            return !(v == "0"
                     || v.Equals("off", StringComparison.OrdinalIgnoreCase)
                     || v.Equals("false", StringComparison.OrdinalIgnoreCase));
        }

        private static int _seq;
        private static bool _hasPrev;
        private static double _prevWsMb, _prevPrivMb, _prevManagedMb;
        private static bool _errorLogged;

        /// <summary>切歌后调用一次：记录当前内存水位与各项缓存规模（曲线上的一个采样点）。</summary>
        internal static void TrackSwitch(Track? track, IReadOnlyList<Track>? library)
        {
            if (!Enabled) return;
            try
            {
                string prefix = $"#{++_seq} t=\"{Escape(track?.Title)}\" " +
                                $"kind={track?.SourceKind.ToString() ?? "-"} " +
                                $"lyricLines={track?.Lyrics.Count ?? 0}";
                DiagLog.Log("Mem", BuildLine(prefix, library));
            }
            catch (Exception ex) { LogOnce(ex); }
        }

        /// <summary>打一个不关联曲目的采样点（启动完成 / 退出前 / 定时采样）。</summary>
        internal static void Mark(string tag, IReadOnlyList<Track>? library = null)
        {
            if (!Enabled) return;
            try { DiagLog.Log("Mem", BuildLine($"{tag} #{++_seq}", library)); }
            catch (Exception ex) { LogOnce(ex); }
        }

        private static System.Windows.Threading.DispatcherTimer? _tickTimer;
        private static double _lastTickWs = -1;

        /// <summary>
        /// 低频采样（默认 10 秒）：滚动曲库、进出全屏这类"不切歌"的操作没有 TrackSwitch 采样点，
        /// 以前完全看不见。这里按工作集变化 ≥2MB 才记一行，空闲时不刷屏。
        /// 定时行不更新"上次基准"，所以切歌行的 (+x.x) 仍严格是"这一首"的增量。
        /// </summary>
        internal static void StartPeriodicSampling(Func<IReadOnlyList<Track>?> tracks, double seconds = 10)
        {
            if (!Enabled || _tickTimer != null) return;
            var app = System.Windows.Application.Current;
            if (app == null) return;

            _tickTimer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(seconds)
            };
            _tickTimer.Tick += (_, _) =>
            {
                try
                {
                    using var proc = Process.GetCurrentProcess();
                    double ws = proc.WorkingSet64 / Mb;
                    if (_lastTickWs >= 0 && Math.Abs(ws - _lastTickWs) < 2.0) return;
                    _lastTickWs = ws;
                    IReadOnlyList<Track>? lib = null;
                    try { lib = tracks(); } catch { }
                    DiagLog.Log("Mem", BuildLine($"tick #{++_seq}", lib, updateBaseline: false));
                }
                catch (Exception ex) { LogOnce(ex); }
            };
            _tickTimer.Start();
        }

        /// <summary>采集失败时只报一次，避免每首歌刷屏；也避免"没有日志"与"关掉了诊断"混淆。</summary>
        private static void LogOnce(Exception ex)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            try { DiagLog.Log("Mem", "snapshot failed: " + ex.GetType().Name + ": " + ex.Message); }
            catch { /* 诊断自身失败就彻底放弃 */ }
        }

        private static string BuildLine(string prefix, IReadOnlyList<Track>? library, bool updateBaseline = true)
        {
            using var proc = Process.GetCurrentProcess();
            proc.Refresh();

            double ws = proc.WorkingSet64 / Mb;
            double priv = proc.PrivateMemorySize64 / Mb;
            double peak = proc.PeakWorkingSet64 / Mb;
            double managed = GC.GetTotalMemory(false) / Mb;

            GCMemoryInfo gcInfo;
            try { gcInfo = GC.GetGCMemoryInfo(); }
            catch { gcInfo = default; }
            double commit = gcInfo.TotalCommittedBytes / Mb;
            double frag = gcInfo.FragmentedBytes / Mb;
            double alloc = GC.GetTotalAllocatedBytes(false) / Mb;

            var sb = new StringBuilder(512);
            sb.Append(prefix)
              .Append(" | WS ").Append(F1(ws)).Append(updateBaseline ? Delta(ws, _prevWsMb) : "")
              .Append(" | Priv ").Append(F1(priv)).Append(updateBaseline ? Delta(priv, _prevPrivMb) : "")
              .Append(" | Peak ").Append(F1(peak))
              .Append(" | Managed ").Append(F1(managed)).Append(updateBaseline ? Delta(managed, _prevManagedMb) : "")
              .Append(" | Commit ").Append(F1(commit))
              .Append(" frag ").Append(F1(frag))
              .Append(" | alloc ").Append(F1(alloc))
              .Append(" | GC ")
              .Append(GC.CollectionCount(0)).Append('/')
              .Append(GC.CollectionCount(1)).Append('/')
              .Append(GC.CollectionCount(2));

            if (updateBaseline)
            {
                _prevWsMb = ws;
                _prevPrivMb = priv;
                _prevManagedMb = managed;
                _hasPrev = true;
            }

            VmStats? vm = null;
            try { if (VmStatsProvider != null) vm = VmStatsProvider(); } catch { /* ignore */ }

            if (vm is { } v)
            {
                sb.Append(" | art ").Append(v.ArtWidth).Append('x').Append(v.ArtHeight)
                  .Append(" large ").Append(v.ArtLargeWidth).Append('x').Append(v.ArtLargeHeight);
            }

            if (library is { Count: > 0 })
            {
                var c = CountLibraryCovers(library);
                sb.Append(" | covers tracks=").Append(library.Count)
                  .Append(" refs=").Append(c.Refs)
                  .Append(" large=").Append(c.LargeCount).Append('=').Append(F1(c.LargeBytes / Mb))
                  .Append(" small=").Append(c.SmallCount).Append('=').Append(F1(c.SmallBytes / Mb))
                  .Append(" loads=").Append(MediaLibraryService.TrackedCoverLoads)
                  .Append(" thumb=").Append(ThumbCache.Hits).Append('/').Append(ThumbCache.Misses);
            }

            SkiaStats? skia = null;
            try { if (SkiaStatsProvider != null) skia = SkiaStatsProvider(); } catch { /* ignore */ }
            if (skia is { } s)
            {
                sb.Append(" | skia lines=").Append(s.LineImages).Append('=').Append(F1(s.LineImageBytes / Mb))
                  .Append(" glow=").Append(s.GlowGlyphs)
                  .Append(" paths=").Append(s.TextPaths);
            }

            if (vm is { } v2)
            {
                sb.Append(" | lyric lru=").Append(v2.LyricLru)
                  .Append(" amll=").Append(v2.AmllOrig)
                  .Append(" tried=").Append(v2.AmllTried)
                  .Append(" applied=").Append(v2.AmllApplied);
            }

            return sb.ToString();
        }

        /// <summary>统计曲库里仍被 Track 引用住的封面位图：按引用去重（同专辑共享同一张），
        /// 大图（≥512px）与列表小图分开计字节。这是"每首常驻一张大图"的直接证据。</summary>
        private static (int Refs, int LargeCount, long LargeBytes, int SmallCount, long SmallBytes)
            CountLibraryCovers(IReadOnlyList<Track> library)
        {
            var seen = new HashSet<BitmapSource>(ReferenceEqualityComparer.Instance);
            int refs = 0, largeCount = 0, smallCount = 0;
            long largeBytes = 0, smallBytes = 0;

            foreach (var t in library)
            {
                Count(t.Thumbnail);
                Count(t.ThumbnailLarge);
            }
            return (refs, largeCount, largeBytes, smallCount, smallBytes);

            void Count(BitmapSource? bmp)
            {
                if (bmp == null) return;
                refs++;
                if (!seen.Add(bmp)) return;              // 共享位图只算一次
                long bytes = (long)bmp.PixelWidth * bmp.PixelHeight * 4;
                if (bmp.PixelWidth >= 512) { largeCount++; largeBytes += bytes; }
                else { smallCount++; smallBytes += bytes; }
            }
        }

        private static string F1(double v) => v.ToString("0.0", CultureInfo.InvariantCulture) + "MB";

        private static string Delta(double now, double prev) =>
            !_hasPrev ? "" : " (" + (now - prev).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + ")";

        private static string Escape(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "-";
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                if (c == '"' || c == '\r' || c == '\n') sb.Append('\'');
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }
}
