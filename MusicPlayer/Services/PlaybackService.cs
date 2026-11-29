using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;
using MusicPlayer.Models;

namespace MusicPlayer.Services
{
    /// <summary>
    /// Owns the <see cref="MediaPlayer"/> and the System Media Transport Controls (SMTC).
    ///
    /// The key behaviour: SMTC's media display has no dedicated lyrics field, so on every
    /// lyric change we write the current lyric line into <c>MusicProperties.Artist</c> and
    /// call <c>DisplayUpdater.Update()</c>. Windows then surfaces that text as the "artist"
    /// in the volume OSD, the media flyout, and the lock screen.
    ///
    /// When a track has no .lrc, the real artist tag is used instead (graceful fallback).
    /// </summary>
    public sealed class PlaybackService : IDisposable
    {
        // MediaPlayer / SMTC 按需创建（见 EnsurePlayer）：构造时就建会把媒体基金会栈整体拉起来，
        // 而"打开软件但还没播放"是最常见的状态，那部分原生内存纯属白占。
        // 所有使用点都走 _player? / EnsurePlayer()，未创建时读位置返回 0、写状态为 no-op。
        private MediaPlayer? _player;
        private SystemMediaTransportControls? _smtc;
        private readonly DispatcherTimer _positionTimer;
        private double _volume = 1.0;

        private MediaSource? _currentSource;
        private Track? _currentTrack;
        private int _currentLyricIndex = -1;
        private int _currentSmtcLyricIndex = -1;   // SMTC line, driven by the delayed position
        private string? _lastArtistText;
        private string? _currentTitle;
        private string? _currentAlbum;
        private RandomAccessStreamReference? _currentThumbRef;
        private bool _displayTypeInitialized;
        private int _displayRefreshTick;

        // Repeat / shuffle state.
        private RepeatMode _repeat = RepeatMode.None;
        private bool _shuffle;
        private readonly List<int> _shuffleOrder = new();
        private int _shufflePos = -1;

        // Manual lyric timing offset (clamped to ±5s).
        private TimeSpan _lyricDelay = TimeSpan.Zero;

        // 是否把歌词写入 SMTC 的 artist 字段（系统媒体控件显示歌词）。
        private bool _smtcLyricsEnabled = true;

        public List<Track> Queue { get; } = new();
        public int CurrentIndex { get; private set; } = -1;
        public Track? CurrentTrack => _currentTrack;
        public bool IsPlaying { get; private set; }

        /// <summary>Real-time playback position (reads the underlying MediaPlayer each
        /// call). Used by the per-frame lyrics loop so scrolling stays smooth between
        /// the 200ms position-timer ticks.</summary>
        public TimeSpan Position => _player?.Position ?? TimeSpan.Zero;

        /// <summary>Repeat mode: None, All (loop queue), or One (loop current track).</summary>
        public RepeatMode Repeat
        {
            get => _repeat;
            set { _repeat = value; PlaybackModeChanged?.Invoke(); }
        }

        /// <summary>When true, tracks are played in a shuffled order.</summary>
        public bool IsShuffle
        {
            get => _shuffle;
            set
            {
                if (_shuffle == value) return;
                _shuffle = value;
                if (value) BuildShuffleOrder();
                PlaybackModeChanged?.Invoke();
            }
        }

        /// <summary>Manual lyric timing offset, clamped to ±5s. Positive values delay
        /// lyrics (show later), negative values advance them (show earlier). Changing
        /// this re-evaluates the current line immediately.</summary>
        public TimeSpan LyricDelay
        {
            get => _lyricDelay;
            set
            {
                var clamped = TimeSpan.FromTicks(
                    Math.Clamp(value.Ticks, -TimeSpan.FromSeconds(5).Ticks, TimeSpan.FromSeconds(5).Ticks));
                if (_lyricDelay == clamped) return;
                _lyricDelay = clamped;
                if (_currentTrack != null)
                    EvaluateLyrics(Position);
            }
        }

        /// <summary>
        /// 是否把当前歌词行写入 SMTC 的 artist 字段（即"系统媒体控件显示歌词"）。
        /// 关闭后 SMTC 只显示真实艺术家。切换时立即刷新，无需等到下一行歌词。
        /// </summary>
        public bool SmtcLyricsEnabled
        {
            get => _smtcLyricsEnabled;
            set
            {
                if (_smtcLyricsEnabled == value) return;
                _smtcLyricsEnabled = value;
                if (_currentTrack == null) return;
                _currentSmtcLyricIndex = -1;
                if (value)
                    EvaluateLyrics(Position);                     // 重新按当前进度取歌词行
                else
                    ApplyDisplay(_currentTrack.Artist ?? string.Empty);  // 立刻落回真实艺术家
            }
        }

        public double Volume
        {
            get => _player?.Volume ?? _volume;
            set
            {
                _volume = Math.Clamp(value, 0, 1);
                if (_player != null) _player.Volume = _volume;
            }
        }

        /// <summary>
        /// 用于将 OnlineMusic 类型的 Track 解析为真实 URL 的回调。
        /// 播放器在遇到 OnlineMusic 类型曲目时，会在打开前调用这个回调：
        /// 返回值：(resolvedUrl, requestHeadersOrNull)
        /// </summary>
        public Func<Track, Task<(string url, Dictionary<string, string>? headers)>>? OnlineUrlResolver { get; set; }

        /// <summary>
        /// 清除某曲目缓存的播放 URL（可选）。持久化缓存策略下，签名链接可能过期：
        /// 播放服务在解析失败或媒体打开失败时调用它，然后自动重解析并重放一次。
        /// </summary>
        public Action<Track>? InvalidateOnlineUrl { get; set; }

        /// <summary>网络曲目播放到"假音频"（平台提示音：实际时长与元数据严重不符）时回调，
        /// 宿主把该曲目当前平台的解析标记为假并清缓存，随后重试会自动换源。</summary>
        public Action<Track>? OnlineFakeAudioReporter { get; set; }

        /// <summary>当前曲目接近播完时预解析下一首网络曲目的播放链（结果写入解析缓存）。</summary>
        public Func<Track, Task>? OnlineUrlPreResolver { get; set; }

        /// <summary>已对哪首曲目做过失效重试（每首只自动重试一次，防止死循环）。</summary>
        private Track? _onlineRetryTrack;

        /// <summary>本次播放周期内已做过预解析的下一首（避免 50ms tick 反复触发）。</summary>
        private Track? _preresolvedFor;

        /// <summary>
        /// 播放世代：每次 PlayTrackAsync 自增。被新播放取代的旧世代续体不得再改动
        /// _currentTrack / _currentSource，也不得再抛 TrackChanged，
        /// 否则会出现"播放服务的当前曲目"与"UI 的当前曲目"不一致（旧歌歌词覆盖新歌）。
        /// </summary>
        private int _playEpoch;

        /// <summary>
        /// true = 正在切换曲目（旧源已拆、新源尚未打开）。此窗口内的 MediaFailed
        /// 是拆掉旧源引起的，并非缓存直链失效，必须忽略，否则会误清缓存并重播上一首。
        /// </summary>
        private volatile bool _switchingSource;

        /// <summary>当前源是否至少打开成功过一次；用于区分"播放中途失败"与"切换拆源"。</summary>
        private volatile bool _mediaEverOpened;

        /// <summary>网络曲目看门狗时长：Play() 后超过该时间仍未打开即判定直链失效并自愈。</summary>
        private const int OnlineOpenWatchdogMs = 4000;

        /// <summary>
        /// 用于在播放前从远程 URL 加载封面图（可选）。
        /// 输入：图片 URL；输出：BitmapImage 字节数组（或 null）。
        /// </summary>
        public Func<string, Task<byte[]?>>? RemoteCoverLoader { get; set; }

        /// <summary>UI 层提供的 DPI 缩放（PixelsPerDip），用于全屏封面高清解码宽度计算；
        /// 未设置或读取失败时按 1.0 处理。</summary>
        public Func<double>? DpiScaleProvider { get; set; }

        /// <summary>UI 层提供的全屏封面"最大可能逻辑像素宽"（按窗口最大化时的布局公式推算），
        /// 用于高清解码宽度计算；未设置时回退 400。</summary>
        public Func<double>? MaxCoverWidthProvider { get; set; }

        // Events for the UI layer.
        // TrackChanged: (track, 小图 320px, 大图按全屏封面最大可能尺寸×DPI×1.5 解码，仅供全屏封面)；大图可能为 null。
        public event Action<Track?, BitmapImage?, BitmapImage?>? TrackChanged;
        public event Action<bool>? IsPlayingChanged;
        public event Action<TimeSpan, TimeSpan>? PositionChanged;   // position, duration
        public event Action<int, string>? LyricChanged;              // index (-1 = none), text
        public event Action<string> ErrorOccurred;
        public event Action? PlaybackModeChanged;                    // repeat/shuffle toggled
        public event Action? QueueChanged;                           // 播放队列内容变化（SetQueue/插播）
        // 曲目成功开始（封面已就绪且世代有效）后广播一次，供播放通知等功能使用。
        public event Action<Track, BitmapImage?>? TrackStarted;

        /// <summary>插播后尚未开始播放的曲目（按下标顺序排队，同一曲目可重复插播）。
        /// 用于判断"切到其他列表时是否还需提示覆盖播放列表"：全部播完即不再提示。</summary>
        private readonly List<Track> _pendingInserts = new();

        /// <summary>是否仍有未开始播放的插播曲目。</summary>
        public bool HasPendingInserts => _pendingInserts.Count > 0;

        public PlaybackService()
        {
            // 注意：这里**不**创建 MediaPlayer。真正需要时由 EnsurePlayer() 懒创建：
            // 首次播放、或用户在未播放时调整音量/歌词偏移。SMTC 依附于 MediaPlayer，
            // 因此也一起延后——未播放前系统媒体浮出控件本来也没有内容可显示。
            // 33ms（约 30Hz）：歌词行切换（含逐字歌词的短行）仍能被及时捕获，
            // 同时把 UI 线程唤醒次数从 50 次/秒降到 30 次/秒；每次 tick 仅两次二分查找，
            // 位置文本的格式化已按秒去重。
            _positionTimer = new DispatcherTimer(DispatcherPriority.DataBind)
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _positionTimer.Tick += OnPositionTick;
        }

        /// <summary>
        /// 懒创建播放器与系统媒体控件。重复调用安全；返回的实例在本次会话内一直复用。
        /// 测得首播时媒体管线会一次性涨 100MB+，把它推迟到"真的要出声"的那一刻。
        /// </summary>
        private MediaPlayer EnsurePlayer()
        {
            if (_player != null) return _player;

            var player = new MediaPlayer();
            _player = player;

            var smtc = player.SystemMediaTransportControls;
            _smtc = smtc;
            smtc.IsEnabled = true;
            smtc.IsPlayEnabled = true;
            smtc.IsPauseEnabled = true;
            smtc.IsNextEnabled = true;
            smtc.IsPreviousEnabled = true;
            smtc.ButtonPressed += OnSmtcButtonPressed;

            player.MediaOpened += OnMediaOpened;
            player.MediaEnded += OnMediaEnded;
            player.MediaFailed += OnMediaFailed;
            player.Volume = _volume;      // 未播放期间用户调过的音量在这里补上

            // 延后创建后 SMTC 是全新的：之前记下的显示状态全部作废，等下一次 ApplyDisplay 重建。
            _displayTypeInitialized = false;
            _lastArtistText = null;
            return player;
        }

        public void SetQueue(IEnumerable<Track> tracks, int startIndex = 0)
        {
            Queue.Clear();
            Queue.AddRange(tracks);
            CurrentIndex = Queue.Count == 0 ? -1 : Math.Clamp(startIndex, 0, Queue.Count - 1);
            _shuffleOrder.Clear();
            _shufflePos = -1;

            // If the current playback track no longer exists in the new queue, clear
            // _currentTrack so that next/previous fall back to walking the queue from
            // CurrentIndex instead of being stuck on a stale (and invisible) track.
            // We intentionally do NOT stop/start media here; that's the caller's job.
            if (_currentTrack != null)
            {
                int idxInQueue = Queue.IndexOf(_currentTrack);
                if (idxInQueue < 0)
                {
                    // The previously playing song is no longer in the queue.
                    // Null out so we don't keep a stale reference, and keep
                    // CurrentIndex clamped (which now points to the queue fallback).
                    _currentTrack = null;
                }
                else
                {
                    // Re-sync CurrentIndex to the actual track position in case the
                    // queue was reordered (e.g. after adding folders). Prevents
                    // next/previous from jumping off the wrong row.
                    CurrentIndex = idxInQueue;
                }
            }

            // 新队列取代旧队列：插播待播记录随之失效
            _pendingInserts.Clear();
            UpdateSmtcSkipFlags();
            QueueChanged?.Invoke();
        }

        /// <summary>
        /// 插播：把曲目插入到当前播放曲目的下一首位置（而非追加到队尾）。
        /// 若无正在播放的曲目，则追加到队列末尾。混洗开启时同步更新混洗顺序，
        /// 保证插入曲目仍位于当前曲目的下一首。
        /// </summary>
        public void InsertNext(Track track)
        {
            if (track == null) return;

            if (_currentTrack == null || CurrentIndex < 0)
            {
                Queue.Add(track);
                _pendingInserts.Add(track);
                UpdateSmtcSkipFlags();
                QueueChanged?.Invoke();
                return;
            }

            int at = CurrentIndex + 1;
            Queue.Insert(at, track);
            _pendingInserts.Add(track);

            if (_shuffle)
            {
                // 队列下标 at 及其后的元素整体后移 1
                for (int i = 0; i < _shuffleOrder.Count; i++)
                    if (_shuffleOrder[i] >= at) _shuffleOrder[i]++;
                // 把新下标插到当前曲目的混洗位置之后，作为下一首
                int insertPos = _shufflePos >= 0 ? _shufflePos + 1 : _shuffleOrder.Count;
                _shuffleOrder.Insert(insertPos, at);
            }

            QueueChanged?.Invoke();
        }

        public Task PlayAtAsync(int index)
        {
            if (index < 0 || index >= Queue.Count) return Task.CompletedTask;
            CurrentIndex = index;
            if (_shuffle)
            {
                EnsureShuffleOrder();
                _shufflePos = _shuffleOrder.IndexOf(index);
            }
            return PlayTrackAsync(Queue[index]);
        }

        /// <summary>
        /// 只解析网络曲目的播放直链，不切换播放源、不改动任何播放状态。
        /// 供宿主在"把搜索结果加入在线歌曲列表"之前做前置检查：返回 false 表示音源没能给出可用直链
        /// （无版权、音源异常，或跨平台换源也失败）。解析成功后直链已写入音源服务的缓存，
        /// 随后 PlayTrackAsync 会直接命中缓存，不会重复联网解析。
        /// </summary>
        public async Task<bool> TryResolveOnlineUrlAsync(Track track)
        {
            if (track == null || track.SourceKind != TrackSourceKind.OnlineMusic) return false;
            var resolver = OnlineUrlResolver;
            if (resolver == null) return false;
            try
            {
                var (url, _) = await resolver(track).ConfigureAwait(true);
                return !string.IsNullOrWhiteSpace(url);
            }
            catch (Exception ex)
            {
                DiagLog.Log("Play", "pre-resolve failed: " + ex.Message);
                return false;
            }
        }

        public async Task PlayTrackAsync(Track track)
        {
            if (track == null) return;

            // 新世代：使此前仍在进行中的播放续体全部失效；并进入"切歌中"窗口，
            // 期间拆旧源引发的 MediaFailed 一律忽略（否则会误判直链失效并重播上一首）。
            int epoch = ++_playEpoch;
            _switchingSource = true;
            _mediaEverOpened = false;

            // 换了别的曲目：解除上一首的"已重试"锁定，使其日后再次失效时仍能自愈。
            if (!ReferenceEquals(_onlineRetryTrack, track)) _onlineRetryTrack = null;

            _positionTimer.Stop();
            _currentTrack = track;

            // 该曲目已开始播放：从插播待播记录中移除。
            // 所有插播曲目都开始播放后，HasPendingInserts 变为 false，
            // 此时切到其他列表不再提示覆盖播放列表。
            int pendingAt = _pendingInserts.FindIndex(t => ReferenceEquals(t, track));
            if (pendingAt >= 0) _pendingInserts.RemoveAt(pendingAt);

            _currentLyricIndex = -1;
            _currentSmtcLyricIndex = -1;
            _lastArtistText = null;
            _displayRefreshTick = 0;
            _preresolvedFor = null;

            _currentTitle = track.Title;
            _currentAlbum = track.Album;
            _displayTypeInitialized = false;

            var oldSource = _currentSource;
            _currentSource = null;
            // 先断开播放器对旧源的引用，再释放旧源：否则 MediaPlayer 在赋值新源之前
            // 一直持有一个已 Dispose 的 MediaSource，MF 拓扑会多留一份原生缓冲
            // （实测连切歌曲后私有内存回落变慢）。此刻 _switchingSource 为 true，
            // 由此产生的 MediaFailed 会被忽略，不会误判成直链失效。
            if (_player != null)
            {
                try { _player.Source = null; } catch { /* 断开失败不影响后续换源 */ }
            }
            oldSource?.Dispose();

            // ---- 根据 Track.SourceKind 解析 MediaSource ----
            string? resolvedUrl = null;
            Dictionary<string, string>? resolvedHeaders = null;

            try
            {
                switch (track.SourceKind)
                {
                    case TrackSourceKind.LocalFile:
                        {
                            var file = track.File;
                            _currentSource = file != null
                                ? MediaSource.CreateFromStorageFile(file)
                                : MediaSource.CreateFromUri(new Uri(new Uri("file:///"), track.Path.Replace('\\', '/')));
                            break;
                        }
                    case TrackSourceKind.ResolvedStream:
                        {
                            resolvedUrl = track.ResolvedUrl;
                            resolvedHeaders = track.RequestHeaders;
                            if (string.IsNullOrWhiteSpace(resolvedUrl))
                                throw new InvalidOperationException("网络流缺少播放 URL");
                            // 模块 G2：脚本返回的 headers（Referer/UA/Cookie）透传到播放器 HTTP 层；
                            // 失败或无 headers 时回落 CreateFromUri
                            var withHeaders = await HttpMediaSourceFactory.TryCreateAsync(resolvedUrl, resolvedHeaders).ConfigureAwait(true);
                            _currentSource = withHeaders ?? MediaSource.CreateFromUri(new Uri(resolvedUrl));
                            break;
                        }
                    case TrackSourceKind.OnlineMusic:
                        {
                            if (OnlineUrlResolver == null)
                                throw new InvalidOperationException("尚未配置网络音乐 URL 解析器（OnlineUrlResolver）");
                            try
                            {
                                var (u, h) = await OnlineUrlResolver(track).ConfigureAwait(true);
                                resolvedUrl = u;
                                resolvedHeaders = h;
                                if (string.IsNullOrWhiteSpace(resolvedUrl))
                                    throw new InvalidOperationException("音源未能返回有效的播放链接");
                                // 模块 G2：headers 透传（与 ResolvedStream 相同策略）
                                var withHeaders = await HttpMediaSourceFactory.TryCreateAsync(resolvedUrl, resolvedHeaders).ConfigureAwait(true);
                                _currentSource = withHeaders ?? MediaSource.CreateFromUri(new Uri(resolvedUrl));
                            }
                            catch (Exception) when (InvalidateOnlineUrl != null && !ReferenceEquals(_onlineRetryTrack, track))
                            {
                                // 首次失败：大概率是缓存的签名 URL 已失效 → 清缓存重新解析再试一次
                                _onlineRetryTrack = track;
                                InvalidateOnlineUrl(track);
                                DiagLog.Log("Play", "resolve failed -> invalidate cached url & retry once");
                                var (u2, h2) = await OnlineUrlResolver(track).ConfigureAwait(true);
                                resolvedUrl = u2;
                                resolvedHeaders = h2;
                                if (string.IsNullOrWhiteSpace(resolvedUrl))
                                    throw new InvalidOperationException("音源未能返回有效的播放链接");
                                var withHeaders2 = await HttpMediaSourceFactory.TryCreateAsync(resolvedUrl, resolvedHeaders).ConfigureAwait(true);
                                _currentSource = withHeaders2 ?? MediaSource.CreateFromUri(new Uri(resolvedUrl));
                            }
                            break;
                        }
                }
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke("无法打开媒体：" + ex.Message);
                IsPlaying = false;
                IsPlayingChanged?.Invoke(false);
                return;
            }

            // 已被更新的播放取代：丢弃本次解析出来的源，不再改动任何播放状态。
            // （解析网络直链是异步的，期间用户可能已经点了别的歌。）
            if (epoch != _playEpoch)
            {
                try { _currentSource?.Dispose(); } catch { /* ignore */ }
                _currentSource = null;
                return;
            }

            // ---- 加载封面图 ----
            ApplyDisplay(track.Artist);
            // 到这里才真正需要播放器：懒创建并把之前记下的音量补上
            EnsurePlayer().Source = _currentSource;
            // 换源会把 SMTC 的上/下一首标志重置为 false，必须在此之后重新声明，
            // 否则任务栏/系统媒体浮出控件里的切歌按钮会被禁用
            UpdateSmtcSkipFlags();

            var cover = await LoadCoverAsync(track).ConfigureAwait(true);
            (BitmapImage? art, RandomAccessStreamReference? smtc) thumb = (cover.thumb, cover.smtc);
            BitmapImage? artLarge = cover.large; // 全屏封面专用高清图（DPI 自适应解码，仅占当前曲一份）
            byte[]? diagBytes = cover.bytes;     // 诊断用：封面原始字节
            string diagSource = cover.source;    // 诊断用：封面来源路径

            // ---- 封面链路诊断（第 1 步）：源字节长度/源图尺寸/解码后大图尺寸，写 %TEMP%\cover_diag.log ----
            try
            {
                string srcSize = diagBytes != null ? GetSourcePixelSize(diagBytes) : "(无字节，WinRT 缩略图路径)";
                string line = $"[CoverDiag] {DateTime.Now:HH:mm:ss} \"{track.Title}\" src={diagSource} " +
                    $"bytes={(diagBytes?.Length.ToString() ?? "-")} srcPx={srcSize} " +
                    $"small={PxOf(thumb.art)} large={PxOf(artLarge)} largeTarget={(diagBytes != null ? LargeDecodeWidth(diagBytes) : LargeDecodeWidth(null))}";
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cover_diag.log"), line + Environment.NewLine);
            }
            catch { /* 诊断失败不影响播放 */ }

            // 封面加载含 await，期间可能又切了歌：再次校验世代，防止旧播放覆盖新状态。
            if (epoch != _playEpoch) return;

            // 曲目确已开始（封面已就绪且世代仍有效）：广播一次，附带可用的最佳封面。
            TrackStarted?.Invoke(track, artLarge ?? thumb.art);

            _currentThumbRef = thumb.smtc;
            ApplyDisplay(track.Artist);

            EnsurePlayer().Play();
            IsPlaying = true;
            if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Playing;
            _positionTimer.Start();

            EvaluateLyrics(TimeSpan.Zero);
            TrackChanged?.Invoke(track, thumb.art, artLarge);
            IsPlayingChanged?.Invoke(true);

            // 切歌窗口结束：此后若仍有 MediaFailed，则是当前曲目自身的问题（可真失效重试）。
            // 留 1.2s 宽限，避免刚拆掉的旧源延迟上报的失败被当成新源失败。
            _ = EndSwitchWindowAsync(epoch);

            // 网络曲目：装看门狗。缓存直链失效时 MediaFailed 可能落在切歌窗口内被忽略，
            // 这里保证"迟迟打不开"也一定能被发现并自愈（清缓存重解析重放）。
            if (track.SourceKind == TrackSourceKind.OnlineMusic)
                ArmOnlineOpenWatchdog(epoch, track);
        }

        /// <summary>延迟关闭"切歌中"标记；若期间又切了歌（世代已变）则直接返回。</summary>
        private async Task EndSwitchWindowAsync(int epoch)
        {
            try { await Task.Delay(1200).ConfigureAwait(true); } catch { /* ignore */ }
            if (epoch == _playEpoch) _switchingSource = false;
        }

        /// <summary>
        /// 会话恢复：把曲目设为"当前曲目"并广播封面/元数据，但不加载媒体源、不发声。
        /// 用户按下播放键时由 <see cref="Play"/> 懒加载并开播。
        /// </summary>
        public async Task RestoreCurrentAsync(Track track)
        {
            if (track == null) return;

            int epoch = ++_playEpoch;
            _switchingSource = false;
            _mediaEverOpened = false;
            _positionTimer.Stop();

            _currentTrack = track;
            _currentTitle = track.Title;
            _currentAlbum = track.Album;
            _currentLyricIndex = -1;
            _currentSmtcLyricIndex = -1;
            _lastArtistText = null;
            _displayRefreshTick = 0;
            _displayTypeInitialized = false;
            IsPlaying = false;

            var cover = await LoadCoverAsync(track).ConfigureAwait(true);
            BitmapImage? art = cover.thumb;
            BitmapImage? artLarge = cover.large;

            // 封面缺失时回退到曲目已加载的封面（启动恢复的网络歌曲来自 covers/ 磁盘缓存）
            art ??= track.ThumbnailLarge ?? track.Thumbnail;
            artLarge ??= art;

            if (epoch != _playEpoch) return;

            _currentThumbRef = cover.smtc;

            ApplyDisplay(track.Artist);
            if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
            EvaluateLyrics(TimeSpan.Zero);
            TrackChanged?.Invoke(track, art, artLarge);
            IsPlayingChanged?.Invoke(false);
        }

        public void Play()
        {
            if (_currentTrack == null) return;
            // 会话恢复后媒体源尚未加载（_currentSource 为空）：首次播放时懒加载再开播
            if (_currentSource == null)
            {
                _ = PlayTrackAsync(_currentTrack);
                return;
            }
            _player?.Play();
            IsPlaying = true;
            if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Playing;
            _positionTimer.Start();
            IsPlayingChanged?.Invoke(true);
        }

        public void Pause()
        {
            _player?.Pause();
            IsPlaying = false;
            if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Paused;
            _positionTimer.Stop();
            IsPlayingChanged?.Invoke(false);
        }

        public void TogglePlayPause()
        {
            if (IsPlaying) Pause(); else Play();
        }

        public void Next()
        {
            if (Queue.Count == 0) return;

            // Nothing is playing yet (e.g. the current track was removed or nothing
            // has been loaded). Start at CurrentIndex if it's valid, otherwise the
            // first track, instead of skipping one.
            if (_currentTrack == null)
            {
                int start = CurrentIndex >= 0 ? CurrentIndex : 0;
                if (start >= Queue.Count) start = 0;
                _ = SafePlayAt(start);
                return;
            }

            int next = GetNextIndex();
            if (next < 0)
            {
                // Reached the end of the queue with no repeat: stop playback.
                IsPlaying = false;
                if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
                _positionTimer.Stop();
                IsPlayingChanged?.Invoke(false);
                return;
            }
            _ = SafePlayAt(next);
        }

        /// <summary>无副作用地预览下一首的队列下标（不推进随机游标；供预解析使用，
        /// 算错也只是多解析一首，无害）。</summary>
        private int PeekNextIndex()
        {
            if (Queue.Count == 0 || _currentTrack == null) return -1;
            if (_shuffle)
            {
                EnsureShuffleOrder();
                int pos = _shufflePos + 1;
                if (pos >= _shuffleOrder.Count)
                {
                    if (_repeat != RepeatMode.All) return -1;
                    return _shuffleOrder[0];
                }
                return _shuffleOrder[pos];
            }
            int i = CurrentIndex < 0 ? 0 : CurrentIndex + 1;
            if (i >= Queue.Count) return _repeat == RepeatMode.All ? 0 : -1;
            return i;
        }

        /// <summary>接近曲终时预解析下一首网络曲目的播放链：结果进解析缓存，切歌时 UrlCache 命中秒开。
        /// 只对时长 > 60s 的曲目启用，距结尾 30s 内触发一次。</summary>
        private void MaybePreresolveNext(TimeSpan pos)
        {
            if (OnlineUrlPreResolver == null || _currentTrack == null) return;
            if (_currentTrack.SourceKind != TrackSourceKind.OnlineMusic) return;
            var dur = GetDuration();
            if (dur < TimeSpan.FromSeconds(60)) return;
            if (dur - pos > TimeSpan.FromSeconds(30)) return;
            int next = PeekNextIndex();
            if (next < 0) return;
            var nt = Queue[next];
            if (nt.SourceKind != TrackSourceKind.OnlineMusic) return;
            if (ReferenceEquals(_preresolvedFor, nt)) return;
            _preresolvedFor = nt;
            _ = Task.Run(async () =>
            {
                try { await OnlineUrlPreResolver(nt).ConfigureAwait(false); }
                catch { /* 预解析失败不影响当前播放，切歌时会正常解析 */ }
            });
        }

        public void Previous()
        {
            if (Queue.Count == 0) return;

            // Nothing playing yet — behave symmetrically with Next(): start at the
            // current valid fallback index instead of advancing off a null track.
            if (_currentTrack == null)
            {
                int start = CurrentIndex >= 0 ? CurrentIndex : Queue.Count - 1;
                if (start >= Queue.Count) start = Queue.Count - 1;
                _ = SafePlayAt(start);
                return;
            }

            int prev = GetPreviousIndex();
            if (prev < 0) return;
            _ = SafePlayAt(prev);
        }

        /// <summary>Fire-and-forget wrapper around PlayAtAsync that forwards any
        /// unobserved exception to the ErrorOccurred channel instead of silently
        /// dropping it on the floor (which would look like "button had no effect").</summary>
        private async Task SafePlayAt(int index)
        {
            try { await PlayAtAsync(index).ConfigureAwait(true); }
            catch (Exception ex) { ErrorOccurred?.Invoke("切歌失败：" + ex.Message); }
        }

        // ---- Repeat / shuffle helpers ----

        /// <summary>Computes the next queue index honouring shuffle & repeat, advancing the
        /// shuffle pointer as a side effect. Returns -1 when the queue is exhausted and
        /// no repeat applies (caller should stop playback).</summary>
        private int GetNextIndex()
        {
            if (Queue.Count == 0) return -1;
            if (_shuffle)
            {
                EnsureShuffleOrder();
                int pos = _shufflePos + 1;
                if (pos >= _shuffleOrder.Count)
                {
                    if (_repeat == RepeatMode.All)
                    {
                        BuildShuffleOrder(); // fresh permutation for the next round
                        pos = 0;
                    }
                    else return -1;
                }
                _shufflePos = pos;
                return _shuffleOrder[pos];
            }
            int i = CurrentIndex < 0 ? 0 : CurrentIndex + 1;
            if (i >= Queue.Count)
                return _repeat == RepeatMode.All ? 0 : -1;
            return i;
        }

        private int GetPreviousIndex()
        {
            if (Queue.Count == 0) return -1;
            if (_shuffle)
            {
                EnsureShuffleOrder();
                int pos = _shufflePos <= 0
                    ? (_repeat == RepeatMode.All ? _shuffleOrder.Count - 1 : 0)
                    : _shufflePos - 1;
                _shufflePos = pos;
                return _shuffleOrder[pos];
            }
            if (CurrentIndex <= 0)
                return _repeat == RepeatMode.All ? Queue.Count - 1 : 0;
            return CurrentIndex - 1;
        }

        /// <summary>Builds a fresh Fisher-Yates permutation of all queue indices.</summary>
        private void BuildShuffleOrder()
        {
            _shuffleOrder.Clear();
            for (int i = 0; i < Queue.Count; i++) _shuffleOrder.Add(i);
            var rng = new Random();
            for (int i = _shuffleOrder.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (_shuffleOrder[i], _shuffleOrder[j]) = (_shuffleOrder[j], _shuffleOrder[i]);
            }
            if (CurrentIndex >= 0)
                _shufflePos = _shuffleOrder.IndexOf(CurrentIndex);
            else
                _shufflePos = -1;
        }

        /// <summary>Ensures a shuffle order exists for the current queue and is positioned
        /// at the playing track.</summary>
        private void EnsureShuffleOrder()
        {
            if (_shuffleOrder.Count != Queue.Count)
                BuildShuffleOrder();
        }

        /// <summary>
        /// 播放列表弹窗的展示顺序（返回队列下标）：当前播放曲目恒为第一首，
        /// 其后按实际播放顺序展开。随机播放开启时用混洗顺序，关闭时用队列原顺序。
        /// 每轮的首尾衔接保留完整的一轮排列，不会漏歌。
        /// </summary>
        public IReadOnlyList<int> GetDisplayOrder()
        {
            int n = Queue.Count;
            if (n == 0) return Array.Empty<int>();

            // 优先按曲目对象定位（队列可能被重排过），再退回索引。
            int cur = _currentTrack != null ? Queue.IndexOf(_currentTrack) : CurrentIndex;
            if (cur < 0 || cur >= n) cur = CurrentIndex >= 0 && CurrentIndex < n ? CurrentIndex : 0;

            var order = new List<int>(n);
            if (_shuffle)
            {
                EnsureShuffleOrder();
                // 从当前曲目在混洗序列中的位置向后展开，已播部分补到末尾
                int start = _shuffleOrder.IndexOf(cur);
                if (start < 0) start = 0;
                for (int i = 0; i < n; i++) order.Add(_shuffleOrder[(start + i) % n]);
            }
            else
            {
                for (int i = 0; i < n; i++) order.Add((cur + i) % n);
            }
            return order;
        }

        public void Seek(TimeSpan position)
        {
            if (_currentTrack == null) return;
            if (_player != null) _player.Position = position;
            EvaluateLyrics(position);
            PositionChanged?.Invoke(position, GetDuration());
        }

        // ---- SMTC display ----

        /// <summary>
        /// 声明 SMTC 是否支持上/下一首。任务栏与系统媒体浮出控件（Win11 快速设置里的媒体卡片）
        /// 的切歌按钮是否可用，由这两个标志决定；Windows 会在每次更换播放源或刷新显示时
        /// 把它们重置为 false，只在构造函数里声明一次会被清掉，因此需要反复声明。
        /// </summary>
        private void UpdateSmtcSkipFlags()
        {
            if (_smtc == null) return;   // 播放器尚未创建：创建时会重新声明
            bool canSkip = Queue.Count > 1;
            _smtc.IsNextEnabled = canSkip;
            _smtc.IsPreviousEnabled = canSkip;
        }

        /// <summary>
        /// Re-pushes the FULL SMTC display (title, album, artist, thumbnail) and calls Update().
        /// Re-applying every field on each lyric change stops the system media controls from
        /// intermittently dropping the title or cover art between updates.
        /// </summary>
        private void ApplyDisplay(string artistText)
        {
            // 未创建播放器时也要记住最近一次文案，等播放器创建后由第一次 ApplyDisplay 补推。
            _lastArtistText = artistText;
            if (_smtc == null) return;
            try
            {
                if (!_displayTypeInitialized)
                {
                    _smtc.DisplayUpdater.Type = MediaPlaybackType.Music;
                    _displayTypeInitialized = true;
                }
                // 上/下一首按钮可用性；每次刷新 SMTC 显示时一并重新声明（详见 UpdateSmtcSkipFlags）
                UpdateSmtcSkipFlags();

                var music = _smtc.DisplayUpdater.MusicProperties;
                music.Title = _currentTitle ?? string.Empty;
                music.AlbumTitle = _currentAlbum ?? string.Empty;
                music.Artist = artistText ?? string.Empty;
                if (_currentThumbRef != null)
                    _smtc.DisplayUpdater.Thumbnail = _currentThumbRef;
                _smtc.DisplayUpdater.Update();
            }
            catch { /* non-fatal */ }
        }

        /// <summary>Updates the SMTC "artist" field (carrying the current lyric) via a full re-apply.</summary>
        private void UpdateSmtcArtist(string text)
        {
            if (string.Equals(_lastArtistText, text, StringComparison.Ordinal)) return;
            ApplyDisplay(text);
        }

        // ---- Lyric sync ----

        private void OnPositionTick(object? sender, EventArgs e)
        {
            if (_currentTrack == null || _player == null) return;
            var pos = _player.Position;
            PositionChanged?.Invoke(pos, GetDuration());
            EvaluateLyrics(pos);
            MaybePreresolveNext(pos);

            // Safety net: some Windows builds intermittently wipe the SMTC display
            // mid-playback. Re-assert the full display every few seconds so the
            // title/cover self-heal instead of staying missing until the next lyric
            // change (which may be a while during instrumentals or lyric-less tracks).
            if (++_displayRefreshTick >= 60) // ~3s at 50ms ticks
            {
                _displayRefreshTick = 0;
                ApplyDisplay(_lastArtistText ?? _currentTrack.Artist ?? string.Empty);
            }
        }

        private void EvaluateLyrics(TimeSpan position)
        {
            if (_currentTrack == null) return;

            // The in-app lyric highlight follows the raw playback position, so the
            // manual delay only affects what the system media controls show — not
            // the app's own lyrics panel.
            int idxUi = FindLyricIndex(_currentTrack.Lyrics, position);
            if (idxUi != _currentLyricIndex)
            {
                _currentLyricIndex = idxUi;
                string uiText = idxUi >= 0
                    ? _currentTrack.Lyrics[idxUi].Text
                    : (_currentTrack.Artist ?? string.Empty); // before first line, or no lyrics
                LyricChanged?.Invoke(idxUi, uiText);
            }

            // SMTC lyrics apply the user's manual offset: positive = show later,
            // negative = show earlier. Tracked independently from the UI line.
            // 关闭"SMTC 显示歌词"时恒为 -1，artist 字段落回真实艺术家。
            var effective = position - _lyricDelay;
            int idxSmtc = _smtcLyricsEnabled ? FindLyricIndex(_currentTrack.Lyrics, effective) : -1;
            if (idxSmtc != _currentSmtcLyricIndex)
            {
                _currentSmtcLyricIndex = idxSmtc;
                string smtcText = idxSmtc >= 0
                    ? _currentTrack.Lyrics[idxSmtc].Text
                    : (_currentTrack.Artist ?? string.Empty);
                UpdateSmtcArtist(smtcText);   // <-- the SMTC lyric-as-artist trick
            }
        }

        private static int FindLyricIndex(IReadOnlyList<LyricLine> lyrics, TimeSpan position)
        {
            if (lyrics == null || lyrics.Count == 0) return -1;
            int lo = 0, hi = lyrics.Count - 1, result = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (lyrics[mid].Time <= position) { result = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return result;
        }

        private TimeSpan GetDuration()
        {
            if (_currentTrack != null && _currentTrack.Duration > TimeSpan.Zero)
                return _currentTrack.Duration;
            var player = _player;
            if (player == null) return TimeSpan.Zero;   // 还没播过：不为了读时长去创建播放器
            try
            {
                var nat = player.NaturalDuration;
                return nat > TimeSpan.Zero ? nat : TimeSpan.Zero;
            }
            catch { return TimeSpan.Zero; }
        }

        // ---- MediaPlayer events ----

        private void OnMediaOpened(MediaPlayer sender, object args)
        {
            // 媒体已成功打开：切歌窗口结束，此后失败才可能是当前源的真实问题。
            _mediaEverOpened = true;

            // 假音频（平台"请到手机端播放"提示音）检测：实际时长远短于元数据宣称时长。
            // 提示音实测约 11s（181KB 固定 MP3）；命中后标记本平台解析为假并换源重播一次。
            if (_currentTrack != null && _currentTrack.SourceKind == TrackSourceKind.OnlineMusic)
            {
                var expected = _currentTrack.Duration;
                var actual = sender.NaturalDuration;
                if (expected > TimeSpan.FromSeconds(60) && actual > TimeSpan.Zero && actual < TimeSpan.FromSeconds(25))
                {
                    DiagLog.Log("Play", $"fake audio detected: \"{_currentTrack.Title}\" actual={actual.TotalSeconds:0.#}s expected={expected.TotalSeconds:0.#}s");
                    OnlineFakeAudioReporter?.Invoke(_currentTrack);
                    RetryOnlineTrackOnce(_currentTrack, "fake audio (prompt voice)");
                    return;
                }
            }

            _switchingSource = false;

            // Duration may only be known once the file is opened.
            if (_currentTrack != null && _currentTrack.Duration <= TimeSpan.Zero)
                PositionChanged?.Invoke(Position, GetDuration());

            // Some Windows versions reset the SMTC display when a new item opens;
            // re-assert it so the title/cover don't vanish at the start of playback.
            var artist = _lastArtistText ?? _currentTrack?.Artist ?? string.Empty;
            Application.Current?.Dispatcher.BeginInvoke(new Action(() => ApplyDisplay(artist)));
        }

        private void OnMediaEnded(MediaPlayer sender, object args) =>
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                // Repeat-One replays the current track instead of advancing.
                if (_repeat == RepeatMode.One && CurrentIndex >= 0)
                    _ = SafePlayAt(CurrentIndex);
                else
                    Next();
            }));

        private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            // 切歌过程中拆掉旧源也会触发 MediaFailed（实测切歌后约 200ms 上报）。
            // 这类失败是拆源的副作用，不能据此清缓存或重播，否则会把用户刚点的歌顶掉。
            // 注意：缓存直链失效的失败也可能落在这个窗口内，所以这里不能完全依赖 MediaFailed，
            // 真正的兜底是 ArmOnlineOpenWatchdog（开机后长时间打不开就重解析）。
            if (_switchingSource)
            {
                DiagLog.Log("Play", $"media failed during switch window (ignored): {args.ErrorMessage}");
                return;
            }

            if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
            IsPlaying = false;
            _positionTimer.Stop();
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                IsPlayingChanged?.Invoke(false)));

            // 仅当本次源确实成功打开过（中途失败），才判定为该曲直链失效并自愈；
            // 未打开过的情况交给看门狗处理，避免与切歌拆源混淆。
            if (_mediaEverOpened)
                RetryOnlineTrackOnce(_currentTrack, "media failed mid-play");
        }

        /// <summary>
        /// 网络曲目"打开看门狗"：Play() 之后若超过 <see cref="OnlineOpenWatchdogMs"/> 仍未
        /// MediaOpened，说明缓存的签名直链已失效（歌单里的老歌放置数天后极常见），
        /// 此时清掉该曲缓存、重新走音源解析并重放"同一首"。每首只自动重试一次。
        /// </summary>
        private void ArmOnlineOpenWatchdog(int epoch, Track track)
        {
            if (InvalidateOnlineUrl == null) return;
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(OnlineOpenWatchdogMs).ConfigureAwait(false); } catch { return; }
                if (epoch != _playEpoch || _mediaEverOpened) return;
                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (epoch != _playEpoch || _mediaEverOpened) return;
                    if (!ReferenceEquals(_currentTrack, track)) return;
                    RetryOnlineTrackOnce(track, $"never opened within {OnlineOpenWatchdogMs}ms");
                }));
            });
        }

        /// <summary>失效自愈：清缓存 → 重解析 → 重放同一首（每首仅一次，避免死循环）。</summary>
        private void RetryOnlineTrackOnce(Track? track, string reason)
        {
            if (track == null || track.SourceKind != TrackSourceKind.OnlineMusic) return;
            if (InvalidateOnlineUrl == null || ReferenceEquals(_onlineRetryTrack, track)) return;
            if (!ReferenceEquals(track, _currentTrack)) return;

            _onlineRetryTrack = track;
            InvalidateOnlineUrl(track);
            DiagLog.Log("Play", $"retry online track \"{track.Title}\" ({reason})");
            int epoch = _playEpoch;
            Application.Current?.Dispatcher.BeginInvoke(new Action(async () =>
            {
                // 重试前确认没有更新的播放开始，避免把用户刚点的歌顶掉。
                if (epoch != _playEpoch) return;
                await PlayTrackAsync(track);
            }));
        }

        private void OnSmtcButtonPressed(SystemMediaTransportControls sender,
            SystemMediaTransportControlsButtonPressedEventArgs args)
        {
            Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
            {
                switch (args.Button)
                {
                    case SystemMediaTransportControlsButton.Play: Play(); break;
                    case SystemMediaTransportControlsButton.Pause: Pause(); break;
                    case SystemMediaTransportControlsButton.Next: Next(); break;
                    case SystemMediaTransportControlsButton.Previous: Previous(); break;
                }
            }));
        }

        // ---- Thumbnail helpers ----

        /// <summary>按路径重建 StorageFile（播放封面兜底）。</summary>
        private static async Task<StorageFile?> GetStorageFileFromPathAsync(string path)
        {
            try { return await StorageFile.GetFileFromPathAsync(path); }
            catch { return null; }
        }

        /// <summary>
        /// 统一的封面加载链：网络远程图 → 本地内嵌封面 → Shell 缩略图。
        /// 两条播放路径（实际播放 / 会话恢复）共用；位图解码放到后台线程，
        /// 避免在 UI 线程做大图解码造成切歌时的可感知卡顿。
        /// </summary>
        private async Task<(BitmapImage? thumb, BitmapImage? large,
            RandomAccessStreamReference? smtc, byte[]? bytes, string source)>
            LoadCoverAsync(Track track)
        {
            BitmapImage? thumb = null;
            BitmapImage? large = null;
            RandomAccessStreamReference? smtc = null;
            byte[]? bytes = null;
            string source = "none";
            try
            {
                if (track.SourceKind != TrackSourceKind.LocalFile)
                {
                    if (!string.IsNullOrWhiteSpace(track.OnlinePicUrl) && RemoteCoverLoader != null)
                        bytes = await RemoteCoverLoader(track.OnlinePicUrl!).ConfigureAwait(true);
                    source = "remote";
                    if (bytes != null)
                    {
                        var data = bytes;
                        var decoded = await Task.Run(() => (
                            thumb: BytesToBitmap(data),
                            large: BytesToBitmap(data, LargeDecodeWidth(data)))).ConfigureAwait(true);
                        thumb = decoded.thumb;
                        large = decoded.large;
                        smtc = await BytesToStreamRefAsync(data).ConfigureAwait(true);
                    }
                    // PicUrl 缺失或下载失败：回退到曲目已加载的封面
                    // （启动恢复的网络歌曲封面来自 covers/ 磁盘缓存，挂在 Thumbnail 上）
                    if (thumb == null)
                    {
                        var existing = track.ThumbnailLarge ?? track.Thumbnail;
                        if (existing != null)
                        {
                            thumb = existing;
                            large = existing;
                            source = "track-thumbnail";
                        }
                    }
                }
                else
                {
                    // 优先纯托管提取内嵌封面（避免 Shell 缩略图管线的内存/速度开销）
                    bytes = await Task.Run(() => EmbeddedArtReader.TryReadArt(track.Path)).ConfigureAwait(true);
                    if (bytes != null)
                    {
                        var data = bytes;
                        var decoded = await Task.Run(() => (
                            thumb: BytesToBitmap(data, 320),
                            large: BytesToBitmap(data, LargeDecodeWidth(data)))).ConfigureAwait(true);
                        thumb = decoded.thumb;
                        large = decoded.large;
                        smtc = await BytesToStreamRefAsync(data).ConfigureAwait(true);
                        source = "embedded";
                    }
                    else
                    {
                        // 回退：缓存命中的本地曲目没有预创建 StorageFile，按路径重建并回填
                        var file = track.File ?? await GetStorageFileFromPathAsync(track.Path).ConfigureAwait(true);
                        if (file != null && track.File == null) track.File = file;
                        var t = await LoadThumbnailAsync(file, LargeDecodeWidth(null)).ConfigureAwait(true);
                        thumb = t.art;
                        large = t.artLarge;
                        smtc = t.smtc;
                        source = "winrt-fallback";
                    }
                }
            }
            catch { /* 封面加载失败不阻断播放/恢复 */ }
            return (thumb, large, smtc, bytes, source);
        }

        private static async Task<(BitmapImage? art, BitmapImage? artLarge, RandomAccessStreamReference? smtc)>
            LoadThumbnailAsync(StorageFile? file, int largeWidth)
        {
            if (file == null) return (null, null, null);
            byte[]? bytes = null;
            try
            {
                // 请求尺寸按大图目标走（Shell 返回不超过原图的缩略图），同一份字节解大/小两张
                var thumb = await file.GetThumbnailAsync(ThumbnailMode.MusicView,
                    (uint)Math.Max(largeWidth, 300), ThumbnailOptions.UseCurrentScale);
                if (thumb != null)
                {
                    using (thumb)
                    using (var reader = new DataReader(thumb))
                    {
                        await reader.LoadAsync((uint)thumb.Size);
                        bytes = new byte[(int)thumb.Size];
                        reader.ReadBytes(bytes);
                    }
                }
            }
            catch { /* no art available */ }

            return (BytesToBitmap(bytes), BytesToBitmap(bytes, largeWidth),
                await BytesToStreamRefAsync(bytes));
        }

        private static BitmapImage? BytesToBitmap(byte[]? bytes, int decodeWidth = 320)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                // 封顶解码尺寸：封面原图常达 500~1500px，界面最大显示 144px
                // （DecodePixelWidth 即解码后位图的物理像素宽，等价 WinUI 的 DecodePixelType.Physical）
                bmp.DecodePixelWidth = decodeWidth;
                using (var ms = new MemoryStream(bytes))
                {
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                }
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        /// <summary>全屏封面大图的解码宽度：按最大可能封面逻辑像素 × DPI × 1.15 倍超采样，
        /// 并封顶到源图原始像素宽（bytes 为 null 的 WinRT 回退分支跳过源宽读取）。
        /// 原系数 1.5 会让 1920×1080@125% 解码到 1008px（4.1MB/张），而封面显示尺寸
        /// 只有约 538 逻辑像素；1.15 仍保留超采样，但每张省下约 40% 的原生位图内存。</summary>
        private int LargeDecodeWidth(byte[]? bytes)
        {
            double dpi = 1;
            try { dpi = DpiScaleProvider?.Invoke() ?? 1; } catch { }
            if (dpi <= 0) dpi = 1;
            double maxCover = 400;
            try { double v = MaxCoverWidthProvider?.Invoke() ?? 0; if (v > 0) maxCover = v; } catch { }
            int target = Math.Max(320, (int)Math.Ceiling(maxCover * dpi * 1.15));
            int srcW = bytes != null ? GetSourcePixelWidth(bytes) : 0;
            if (srcW > 0) target = Math.Min(target, srcW);
            return target;
        }

        /// <summary>只读图片元数据（DelayCreation 不解码像素），取源图原始像素宽；失败返回 0。</summary>
        private static int GetSourcePixelWidth(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                var frame = BitmapFrame.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                return frame.PixelWidth;
            }
            catch { return 0; }
        }

        /// <summary>诊断用：源图 "宽x高"（只读元数据，不解码像素）。</summary>
        private static string GetSourcePixelSize(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                var frame = BitmapFrame.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                return $"{frame.PixelWidth}x{frame.PixelHeight}";
            }
            catch { return "unreadable"; }
        }

        /// <summary>诊断用：位图解码后 "宽x高"。</summary>
        private static string PxOf(BitmapImage? bmp)
            => bmp == null ? "null" : $"{bmp.PixelWidth}x{bmp.PixelHeight}";

        private static async Task<RandomAccessStreamReference?> BytesToStreamRefAsync(byte[]? bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream))
                {
                    writer.WriteBytes(bytes);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }
                stream.Seek(0);
                return RandomAccessStreamReference.CreateFromStream(stream);
            }
            catch { return null; }
        }

        public void Dispose()
        {
            _positionTimer.Stop();
            // 播放器可能是懒创建过的，也可能从未创建：两条路径都要能安全退出
            if (_smtc != null) _smtc.ButtonPressed -= OnSmtcButtonPressed;
            if (_player != null)
            {
                _player.MediaOpened -= OnMediaOpened;
                _player.MediaEnded -= OnMediaEnded;
                _player.MediaFailed -= OnMediaFailed;
            }
            try { if (_smtc != null) _smtc.PlaybackStatus = MediaPlaybackStatus.Closed; } catch { }
            if (_player != null) _player.Source = null;
            _currentSource?.Dispose();
            _player?.Dispose();
        }
    }
}
