using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MusicPlayer.Models;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 当前播放内容的一份不可变快照。UI 线程写入，本地 HTTP 线程读取，
    /// 通过整体替换引用保证读到的字段始终属于同一时刻。
    /// </summary>
    public sealed record NowPlayingSnapshot(
        int TrackId,
        string Title,
        string Artist,
        string Album,
        TimeSpan Duration,
        TimeSpan Position,
        bool IsPlaying,
        int LyricIndex,
        string CurrentLyric,
        IReadOnlyList<LyricLine> Lyrics,
        byte[]? Cover,
        string CoverType = "image/jpeg")
    {
        public static readonly NowPlayingSnapshot Empty = new(
            0, "", "", "", TimeSpan.Zero, TimeSpan.Zero, false, -1, "",
            Array.Empty<LyricLine>(), null);
    }

    /// <summary>
    /// 播放信息的线程安全容器：主程序在 UI 线程更新，端口服务在后台线程读取。
    /// </summary>
    public sealed class NowPlayingShareState
    {
        private readonly object _gate = new();
        private NowPlayingSnapshot _current = NowPlayingSnapshot.Empty;
        private int _trackSeq;

        public NowPlayingSnapshot Current
        {
            get { lock (_gate) return _current; }
        }

        /// <summary>切歌：曲目 ID 自增，供客户端判断是否需要重新拉取歌词。</summary>
        public void SetTrack(Track? track)
        {
            lock (_gate)
            {
                int id = ++_trackSeq;
                if (track == null)
                {
                    _current = new NowPlayingSnapshot(id, "", "", "", TimeSpan.Zero, TimeSpan.Zero,
                        _current.IsPlaying, -1, "", Array.Empty<LyricLine>(), null);
                    return;
                }

                _current = new NowPlayingSnapshot(id,
                    track.Title ?? "", track.Artist ?? "", track.Album ?? "",
                    track.Duration, TimeSpan.Zero, _current.IsPlaying,
                    -1, "", track.Lyrics, null);
            }
        }

        /// <summary>歌词集合被解析/替换（含 AMLL 覆盖）后同步。</summary>
        public void SetLyrics(IReadOnlyList<LyricLine>? lyrics)
        {
            lock (_gate)
            {
                var value = lyrics ?? Array.Empty<LyricLine>();
                if (ReferenceEquals(_current.Lyrics, value)) return;
                _current = _current with { Lyrics = value };
            }
        }

        /// <summary>当前歌词行。索引为 -1（前奏/无歌词）时不输出艺术家，避免客户端误当歌词。</summary>
        public void SetLyric(int index, string? text)
        {
            lock (_gate)
            {
                _current = _current with
                {
                    LyricIndex = index,
                    CurrentLyric = index >= 0 ? (text ?? "") : ""
                };
            }
        }

        public void SetPlaying(bool playing)
        {
            lock (_gate)
            {
                if (_current.IsPlaying == playing) return;
                _current = _current with { IsPlaying = playing };
            }
        }

        public void SetPosition(TimeSpan position, TimeSpan duration)
        {
            lock (_gate)
            {
                _current = _current with
                {
                    Position = position < TimeSpan.Zero ? TimeSpan.Zero : position,
                    Duration = duration > TimeSpan.Zero ? duration : _current.Duration
                };
            }
        }

        /// <summary>封面回填；曲目已切换时丢弃旧结果。
        /// coverType 为图片实际格式（image/jpeg、image/png、image/webp），
        /// 原图字节会原样输出，不再统一转成 JPEG。</summary>
        public void SetCoverForTrack(int trackId, byte[]? cover, string coverType = "image/jpeg")
        {
            lock (_gate)
            {
                if (_current.TrackId != trackId) return;
                _current = _current with
                {
                    Cover = cover,
                    CoverType = string.IsNullOrWhiteSpace(coverType) ? "image/jpeg" : coverType
                };
            }
        }
    }

    /// <summary>
    /// 本地歌曲信息端口服务（只监听 127.0.0.1 / ::1，不对外网开放）。
    ///
    /// 端点：
    ///   GET /api/now        当前歌曲状态 JSON（含当前歌词行与进度）
    ///   GET /api/lyrics     当前歌曲完整歌词 JSON（含逐字时间与译文）
    ///   GET /api/now.txt    当前歌曲状态纯文本
    ///   GET /lyric.txt      当前歌词行纯文本
    ///   GET /lyrics.txt     完整歌词纯文本（LRC 形式）
    ///   GET /cover          当前封面原图（本地音频的内嵌封面 / 在线歌曲的音源原图，
    ///                       格式为 JPEG / PNG / WebP，Content-Type 随实际格式）
    ///
    /// 服务只输出歌曲数据，不提供任何网页；接收端使用项目根目录的 nowplaying.html。
    /// 所有响应带 CORS 头，便于壁纸引擎等 Web 客户端跨源读取。
    /// 使用 TcpListener 自实现极简 HTTP/1.1，避免 HttpListener 的 http.sys
    /// 在受限环境或未预留 URL ACL 时出现“句柄无效 / 拒绝访问”。
    /// </summary>
    public sealed class NowPlayingServer : IDisposable
    {
        public const int DefaultPort = 51888;

        private readonly NowPlayingShareState _state;
        private readonly List<TcpListener> _listeners = new();
        private CancellationTokenSource? _cts;

        // 每次启动程序生成唯一前缀，避免浏览器把上一个会话的同号封面（/cover?v=1）
        // 按 immutable 缓存复用，导致刚打开软件时显示成别的歌曲封面。
        private readonly string _coverVersion = Guid.NewGuid().ToString("N")[..8];

        private readonly object _lyricsCacheGate = new();
        private string? _lyricsJsonCache;
        private int _lyricsCacheTrackId = -1;
        private IReadOnlyList<LyricLine>? _lyricsCacheSource;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public NowPlayingServer(NowPlayingShareState state)
        {
            _state = state;
        }

        public bool IsRunning => _listeners.Count > 0;

        public int Port { get; private set; } = DefaultPort;

        public string Url => $"http://127.0.0.1:{Port}/";

        /// <summary>启动监听；端口被占用等问题会抛出异常，由调用方展示给用户。</summary>
        public void Start(int port)
        {
            if (IsRunning) return;

            var listeners = new List<TcpListener>();

            var v4 = new TcpListener(IPAddress.Loopback, port);
            v4.Start(); // 端口占用等错误直接抛给调用方
            listeners.Add(v4);

            try
            {
                // 让 localhost 解析到 IPv6 的客户端也能连接
                var v6 = new TcpListener(IPAddress.IPv6Loopback, port);
                v6.Server.DualMode = false;
                v6.Start();
                listeners.Add(v6);
            }
            catch { /* 系统禁用 IPv6 时忽略 */ }

            _listeners.AddRange(listeners);
            Port = port;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            foreach (var listener in listeners)
                _ = Task.Run(() => AcceptLoopAsync(listener, token));

            DiagLog.Log("Share", $"now playing server listening on {Url}");
        }

        public void Stop()
        {
            var listeners = _listeners.ToArray();
            _listeners.Clear();
            var cts = _cts;
            _cts = null;

            try { cts?.Cancel(); } catch { /* ignore */ }
            foreach (var listener in listeners)
            {
                try { listener.Stop(); } catch { /* ignore */ }
            }
            try { cts?.Dispose(); } catch { /* ignore */ }
        }

        private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                Socket socket;
                try
                {
                    socket = await listener.AcceptSocketAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { break; }
                catch (InvalidOperationException) { break; }

                _ = Task.Run(() => HandleSocketAsync(socket, token));
            }
        }

        private async Task HandleSocketAsync(Socket socket, CancellationToken serverToken)
        {
            using (socket)
            {
                try
                {
                    socket.NoDelay = true;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(8));
                    using var stream = new NetworkStream(socket, ownsSocket: false);

                    var request = await ReadRequestAsync(stream, timeout.Token).ConfigureAwait(false);
                    if (request == null) return;

                    var line = request.Value;
                    var response = BuildResponse(line.Method, line.Target);
                    await WriteResponseAsync(stream, response,
                        string.Equals(line.Method, "HEAD", StringComparison.Ordinal), timeout.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) { /* 客户端超时/服务停止 */ }
                catch (IOException) { /* 客户端提前断开 */ }
                catch (SocketException) { /* 客户端提前断开 */ }
                catch (Exception ex)
                {
                    DiagLog.Log("Share", "connection failed: " + ex.Message);
                }
            }
        }

        private readonly record struct RequestLine(string Method, string Target);

        private static async Task<RequestLine?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
        {
            var buffer = new byte[8192];
            int total = 0;
            bool headerComplete = false;

            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token)
                    .ConfigureAwait(false);
                if (read <= 0) return null;
                total += read;

                for (int i = 0; i + 3 < total; i++)
                {
                    if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n'
                        && buffer[i + 2] == (byte)'\r' && buffer[i + 3] == (byte)'\n')
                    {
                        headerComplete = true;
                        break;
                    }
                }
                if (headerComplete) break;
            }

            int lineEnd = -1;
            for (int i = 0; i + 1 < total; i++)
            {
                if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n')
                {
                    lineEnd = i;
                    break;
                }
            }
            if (lineEnd <= 0) return null;

            var firstLine = Encoding.ASCII.GetString(buffer, 0, lineEnd);
            var parts = firstLine.Split(' ');
            if (parts.Length < 2) return null;

            return new RequestLine(parts[0].ToUpperInvariant(), parts[1]);
        }

        private sealed record HttpResponse(
            int Status,
            string Reason,
            string ContentType,
            byte[] Body,
            bool Immutable = false);

        private HttpResponse BuildResponse(string method, string target)
        {
            if (string.Equals(method, "OPTIONS", StringComparison.Ordinal))
                return new HttpResponse(204, "No Content", "text/plain; charset=utf-8", Array.Empty<byte>());

            if (!string.Equals(method, "GET", StringComparison.Ordinal)
                && !string.Equals(method, "HEAD", StringComparison.Ordinal))
                return TextResponse(405, "Method Not Allowed", "method not allowed");

            string path = target;
            if (Uri.TryCreate(target, UriKind.Absolute, out var absolute)
                && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
                path = absolute.AbsolutePath;
            int queryIndex = path.IndexOf('?');
            if (queryIndex >= 0) path = path.Substring(0, queryIndex);
            path = path.ToLowerInvariant();

            var snapshot = _state.Current;
            switch (path)
            {
                case "/api/now":
                    return JsonResponse(JsonSerializer.Serialize(BuildNowPayload(snapshot), JsonOptions));

                case "/api/lyrics":
                    return JsonResponse(GetLyricsJson(snapshot));

                case "/api/now.txt":
                case "/now.txt":
                    return TextResponse(BuildNowText(snapshot));

                case "/lyric.txt":
                    return TextResponse(snapshot.CurrentLyric + Environment.NewLine);

                case "/lyrics.txt":
                    return TextResponse(BuildLyricsText(snapshot));

                case "/cover":
                case "/cover.jpg":
                    if (snapshot.Cover is not { Length: > 0 } cover)
                        return TextResponse(404, "Not Found", "no cover");
                    return new HttpResponse(200, "OK", snapshot.CoverType, cover, Immutable: true);

                default:
                    return JsonResponse("{\"error\":\"not found\"}", 404, "Not Found");
            }
        }

        private object BuildNowPayload(NowPlayingSnapshot s)
        {
            double duration = s.Duration.TotalSeconds;
            double position = s.Position.TotalSeconds;
            return new
            {
                app = "LyricFlow",
                // 本次运行实例的唯一标识：曲目序号每次启动都从 1 开始，
                // 客户端需用它区分“重启后的同一序号”与“真正的同一首歌”。
                session = _coverVersion,
                trackId = s.TrackId,
                title = s.Title,
                artist = s.Artist,
                album = s.Album,
                lyric = s.CurrentLyric,
                lyricIndex = s.LyricIndex,
                lyricsCount = s.Lyrics.Count,
                position = Math.Round(position, 3),
                duration = Math.Round(duration, 3),
                progress = duration > 0 ? Math.Round(Math.Clamp(position / duration, 0, 1), 4) : 0,
                isPlaying = s.IsPlaying,
                hasLyrics = s.Lyrics.Count > 0,
                coverUrl = s.Cover is { Length: > 0 }
                    ? $"http://127.0.0.1:{Port}/cover?v={_coverVersion}-{s.TrackId}"
                    : null,
                serverTime = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
            };
        }

        private string GetLyricsJson(NowPlayingSnapshot s)
        {
            lock (_lyricsCacheGate)
            {
                if (_lyricsJsonCache != null
                    && _lyricsCacheTrackId == s.TrackId
                    && ReferenceEquals(_lyricsCacheSource, s.Lyrics))
                    return _lyricsJsonCache;

                var payload = new
                {
                    app = "LyricFlow",
                    session = _coverVersion,
                    trackId = s.TrackId,
                    title = s.Title,
                    artist = s.Artist,
                    album = s.Album,
                    lines = s.Lyrics.Select(line => new
                    {
                        time = Math.Round(line.Time.TotalSeconds, 3),
                        end = line.EndTime.HasValue
                            ? Math.Round(line.EndTime.Value.TotalSeconds, 3)
                            : (double?)null,
                        text = line.Text,
                        translation = line.Translation,
                        duet = line.IsDuetSecondary,
                        words = line.Segments?.Select(SegmentPayload).ToArray(),
                        background = line.BackgroundSegments?.Select(SegmentPayload).ToArray(),
                        // 和声/背景人声的译文：壁纸页的副行在显示和声词时一并显示它
                        backgroundTranslation = line.BackgroundTranslation,
                    }).ToArray(),
                };

                _lyricsJsonCache = JsonSerializer.Serialize(payload, JsonOptions);
                _lyricsCacheTrackId = s.TrackId;
                _lyricsCacheSource = s.Lyrics;
                return _lyricsJsonCache;
            }
        }

        private static object SegmentPayload(LyricWordSegment word) => new
        {
            start = Math.Round(word.Start, 3),
            end = Math.Round(word.End, 3),
            text = word.DisplayText,
        };

        private static string BuildNowText(NowPlayingSnapshot s)
        {
            var sb = new StringBuilder();
            sb.Append("Title: ").AppendLine(s.Title);
            sb.Append("Artist: ").AppendLine(s.Artist);
            sb.Append("Album: ").AppendLine(s.Album);
            sb.Append("Lyric: ").AppendLine(s.CurrentLyric);
            sb.Append("Position: ").AppendLine(s.Position.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture));
            sb.Append("Duration: ").AppendLine(s.Duration.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture));
            sb.Append("Playing: ").AppendLine(s.IsPlaying ? "true" : "false");
            return sb.ToString();
        }

        private static string BuildLyricsText(NowPlayingSnapshot s)
        {
            var sb = new StringBuilder();
            foreach (var line in s.Lyrics)
            {
                sb.Append('[')
                  .Append(line.Time.ToString(@"mm\:ss\.ff", CultureInfo.InvariantCulture))
                  .Append("] ")
                  .AppendLine(line.Text);
                if (line.HasTranslation)
                    sb.Append("        ").AppendLine(line.Translation);
            }
            return sb.ToString();
        }

        private static HttpResponse JsonResponse(string json, int status = 200, string reason = "OK") =>
            new(status, reason, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json));

        private static HttpResponse TextResponse(string text) =>
            TextResponse(200, "OK", text);

        private static HttpResponse TextResponse(int status, string reason, string text) =>
            new(status, reason, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(text));

        private static async Task WriteResponseAsync(
            NetworkStream stream, HttpResponse response, bool headOnly, CancellationToken token)
        {
            var headers = new StringBuilder(360);
            headers.Append("HTTP/1.1 ").Append(response.Status).Append(' ').Append(response.Reason).Append("\r\n");
            headers.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
            headers.Append("Content-Length: ").Append(response.Body.Length).Append("\r\n");
            headers.Append("Connection: close\r\n");
            headers.Append("Access-Control-Allow-Origin: *\r\n");
            headers.Append("Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
            headers.Append("Access-Control-Allow-Headers: *\r\n");
            headers.Append("Access-Control-Allow-Private-Network: true\r\n");
            headers.Append("Access-Control-Max-Age: 86400\r\n");
            headers.Append("X-Content-Type-Options: nosniff\r\n");
            headers.Append(response.Immutable
                ? "Cache-Control: public, max-age=31536000, immutable\r\n"
                : "Cache-Control: no-store\r\n");
            headers.Append("\r\n");

            var headerBytes = Encoding.ASCII.GetBytes(headers.ToString());
            await stream.WriteAsync(headerBytes, token).ConfigureAwait(false);
            if (!headOnly && response.Body.Length > 0)
                await stream.WriteAsync(response.Body, token).ConfigureAwait(false);
            await stream.FlushAsync(token).ConfigureAwait(false);
        }

        public void Dispose() => Stop();
    }
}
