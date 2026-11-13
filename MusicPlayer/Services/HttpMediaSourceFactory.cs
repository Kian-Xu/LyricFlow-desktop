using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Storage.Streams;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 模块 G2：把音源脚本返回的 HTTP 头（Referer/User-Agent/Cookie 等）透传到播放器 HTTP 层。
    /// WinRT MediaPlayer 的 CreateFromUri 无法带自定义请求头，这里实现一个支持 Range 随机访问的
    /// IRandomAccessStream（内部用 HttpClient + Range 请求 + 256KB 分块缓存），再用 CreateFromStream 包装。
    /// 无 headers 时直接回落 MediaSource.CreateFromUri，行为与原来一致。
    /// </summary>
    internal static class HttpMediaSourceFactory
    {
        public static async Task<MediaSource?> TryCreateAsync(string url, Dictionary<string, string>? headers)
        {
            if (headers == null || headers.Count == 0) return null; // 无 headers 走原生 URI 路径
            try
            {
                var stream = await HttpRandomAccessStream.CreateAsync(url, headers).ConfigureAwait(false);
                return MediaSource.CreateFromStream(stream, stream.ContentType);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LxHttp] TryCreateAsync failed for {url}: {ex.Message}");
                DiagLog.Log("LxHttp", $"headers-transparent playback failed, fallback to plain URI: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>带自定义请求头的 Range 随机访问流（媒体引擎按块读取）。</summary>
    internal sealed class HttpRandomAccessStream : IRandomAccessStreamWithContentType, IDisposable
    {
        private const ulong UnknownSize = ulong.MaxValue;
        private const int ChunkSize = 256 * 1024;
        /// <summary>服务器不支持 Range 时允许一次性缓冲的上限；超过则判定不可播放。</summary>
        private const long MaxBufferedBytes = 64L * 1024 * 1024;

        private static readonly HttpClient Client = new(new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseCookies = false // Cookie 由脚本 headers 显式控制
        })
        {
            Timeout = Timeout.InfiniteTimeSpan // 流式读取不能有整体超时
        };

        private readonly Uri _uri;
        private readonly Dictionary<string, string> _headers;
        private readonly object _streamSync = new();
        private ulong _size = UnknownSize;
        private bool _supportsRange;
        private string _contentType = "audio/mpeg";
        /// <summary>不支持 Range 时整段缓冲一次，后续读取都在此切片，避免反复整文件下载。</summary>
        private byte[]? _fullBuffer;

        private HttpRandomAccessStream(string url, Dictionary<string, string>? headers)
        {
            _uri = new Uri(url);
            _headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (headers != null)
                foreach (var kv in headers)
                    _headers[kv.Key] = kv.Value;
            if (!_headers.ContainsKey("User-Agent"))
                _headers["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) MusicPlayer/1.0";
        }

        public static async Task<HttpRandomAccessStream> CreateAsync(string url, Dictionary<string, string>? headers)
        {
            var s = new HttpRandomAccessStream(url, headers);
            await s.ProbeAsync().ConfigureAwait(false);
            return s;
        }

        /// <summary>用 Range(0,0) 探测：拿到文件总大小与 Range 支持情况</summary>
        private async Task ProbeAsync()
        {
            using var req = BuildRequest();
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            _contentType = ResolveContentType(resp, _uri);
            if (code == 206)
            {
                _supportsRange = true;
                var cr = resp.Content.Headers.ContentRange;
                if (cr?.Length != null) _size = (ulong)cr.Length.Value;
                else if (resp.Content.Headers.ContentLength != null)
                    _size = (ulong)resp.Content.Headers.ContentLength.Value;
            }
            else if (code == 200)
            {
                _supportsRange = false;
                // 服务器忽略 Range：一次性把整个响应体读入内存（有硬上限）。
                // 这样后续任意位置读取都从缓冲切片，不会每前进 256KB 就重新下载整首。
                _fullBuffer = await ReadBoundedAsync(resp, MaxBufferedBytes).ConfigureAwait(false);
                if (_fullBuffer == null)
                    throw new HttpRequestException(
                        $"file exceeds {MaxBufferedBytes} bytes without Range support: {_uri}");
                _size = (ulong)_fullBuffer.Length;
            }
            else
            {
                throw new HttpRequestException($"HTTP {code} while probing {_uri}");
            }
            DiagLog.Log("LxHttp", $"probe {_uri.Host}: range={_supportsRange}, size={(_size == UnknownSize ? "unknown" : _size.ToString())}");
        }

        private static string ResolveContentType(HttpResponseMessage resp, Uri uri)
        {
            var mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) &&
                mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                return mediaType;

            return uri.AbsolutePath.ToLowerInvariant() switch
            {
                var p when p.EndsWith(".flac") => "audio/flac",
                var p when p.EndsWith(".m4a") || p.EndsWith(".mp4") => "audio/mp4",
                var p when p.EndsWith(".aac") => "audio/aac",
                var p when p.EndsWith(".wav") => "audio/wav",
                var p when p.EndsWith(".ogg") || p.EndsWith(".oga") => "audio/ogg",
                _ => "audio/mpeg"
            };
        }

        private HttpRequestMessage BuildRequest()
        {
            var req = new HttpRequestMessage(HttpMethod.Get, _uri);
            foreach (var kv in _headers)
            {
                try { req.Headers.TryAddWithoutValidation(kv.Key, kv.Value); }
                catch { /* 跳过非法头 */ }
            }
            return req;
        }

        // ---------------- IRandomAccessStream ----------------
        public bool CanRead => true;
        public bool CanWrite => false;
        public string ContentType => _contentType;

        public ulong Size { get => _size; set { /* 只读：媒体引擎可能尝试设置，忽略 */ } }
        public ulong Position { get; private set; }

        public void Seek(ulong position)
        {
            Position = position;
            // 顺序读取缓存有自己的位置，Seek 后必须丢弃，否则同一个 IInputStream
            // 上的下一次 ReadAsync 会从旧位置继续。
            ChunkedInputStream? old;
            lock (_streamSync)
            {
                old = _seqReader;
                _seqReader = null;
            }
            try { old?.Dispose(); } catch { /* ignore */ }
        }

        public IInputStream GetInputStreamAt(ulong position) => new ChunkedInputStream(this, position);

        public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException("只读流");

        public IRandomAccessStream CloneStream()
        {
            // 共享只读缓冲/大小信息，但克隆有独立的位置和顺序读取缓存。
            return new HttpRandomAccessStream(this);
        }

        private HttpRandomAccessStream(HttpRandomAccessStream source)
        {
            _uri = source._uri;
            _headers = new Dictionary<string, string>(source._headers, StringComparer.OrdinalIgnoreCase);
            _size = source._size;
            _supportsRange = source._supportsRange;
            _contentType = source._contentType;
            _fullBuffer = source._fullBuffer;
        }

        // CsWinRT 投影中 IRandomAccessStream 继承 IInputStream/IOutputStream，需显式实现
        private ChunkedInputStream? _seqReader;

        public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)
        {
            ChunkedInputStream reader;
            lock (_streamSync)
            {
                _seqReader ??= (ChunkedInputStream)GetInputStreamAt(Position);
                reader = _seqReader;
            }
            return reader.ReadAsync(buffer, count, options);
        }

        public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException("只读流");

        public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException("只读流");

        // ---------------- 内部：分块顺序读 ----------------
        /// <summary>读取响应体，超过上限返回 null（不把超大文件读进内存）。</summary>
        private static async Task<byte[]?> ReadBoundedAsync(HttpResponseMessage resp, long maxBytes)
        {
            var len = resp.Content.Headers.ContentLength;
            if (len.HasValue && len.Value > maxBytes) return null;

            using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            while (true)
            {
                int read = await stream.ReadAsync(buf).ConfigureAwait(false);
                if (read <= 0) break;
                ms.Write(buf, 0, read);
                if (ms.Length > maxBytes) return null;
            }
            return ms.ToArray();
        }

        private async Task<byte[]> FetchRangeAsync(long start, long end, CancellationToken ct)
        {
            // 即使服务器忽略 Range 返回整文件，也只读到本次请求需要的字节数就断开，
            // 单次内存/流量被钳制在 ChunkSize 以内。
            int maxBytes = (int)Math.Min(end - start + 1, ChunkSize);

            using var req = BuildRequest();
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
            using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode} fetching range {start}-{end}");

            // 探测时支持 Range，但个别 CDN 在后续请求返回 200 全量内容；
            // 此时响应体从 0 开始，不能当作 start 位置的数据使用。
            if (start > 0 && resp.StatusCode == HttpStatusCode.OK)
                throw new HttpRequestException($"server ignored Range for {start}-{end}");

            using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            var buffer = new byte[maxBytes];
            int total = 0;
            while (total < maxBytes)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(total, maxBytes - total), ct).ConfigureAwait(false);
                if (read <= 0) break;
                total += read;
            }
            if (total == 0) return Array.Empty<byte>();
            return total == maxBytes ? buffer : buffer[..total];
        }

        public void Dispose()
        {
            ChunkedInputStream? old;
            lock (_streamSync)
            {
                old = _seqReader;
                _seqReader = null;
            }
            try { old?.Dispose(); } catch { /* ignore */ }
            _fullBuffer = null;
        }

        private sealed class ChunkedInputStream : IInputStream
        {
            private readonly HttpRandomAccessStream _owner;
            private ulong _pos;
            private byte[] _cache = Array.Empty<byte>();
            private ulong _cacheStart;
            private readonly SemaphoreSlim _fetchGate = new(1, 1);

            internal ChunkedInputStream(HttpRandomAccessStream owner, ulong start)
            {
                _owner = owner;
                _pos = start;
            }

            public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options)
                => AsyncInfo.Run<IBuffer, uint>(async (ct, progress) =>
                {
                    var data = await ReadCoreAsync(count, ct).ConfigureAwait(false);
                    if (data.Length > 0)
                    {
                        data.AsBuffer().CopyTo(buffer);
                        buffer.Length = (uint)data.Length;
                    }
                    else
                    {
                        buffer.Length = 0;
                    }
                    progress?.Report((uint)data.Length);
                    return buffer;
                });

            private async Task<byte[]> ReadCoreAsync(uint count, CancellationToken ct)
            {
                if (_owner._size != UnknownSize && _pos >= _owner._size) return Array.Empty<byte>();

                // 不支持 Range 的服务器：探测阶段已整段缓冲，这里直接切片（任意 seek 都有效）。
                var full = _owner._fullBuffer;
                if (full != null)
                {
                    int take = (int)Math.Min((long)count, (long)full.Length - (long)_pos);
                    if (take <= 0) return Array.Empty<byte>();
                    var data = new byte[take];
                    Array.Copy(full, (int)_pos, data, 0, take);
                    _pos += (ulong)take;
                    return data;
                }

                await _fetchGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // 缓存未覆盖当前位置 → 拉取新块
                    if (_pos < _cacheStart || _pos >= _cacheStart + (ulong)_cache.Length)
                    {
                        long start = (long)_pos;
                        long end = _owner._size == UnknownSize
                            ? start + ChunkSize - 1
                            : Math.Min(start + ChunkSize - 1, (long)_owner._size - 1);
                        _cache = await _owner.FetchRangeAsync(start, end, ct).ConfigureAwait(false);
                        _cacheStart = (ulong)start;
                        if (_cache.Length == 0) return Array.Empty<byte>();
                    }

                    int available = (int)((ulong)_cache.Length - (_pos - _cacheStart));
                    int take = (int)Math.Min((long)count, available);
                    if (take <= 0) return Array.Empty<byte>();
                    var data = new byte[take];
                    Array.Copy(_cache, (int)(_pos - _cacheStart), data, 0, take);
                    _pos += (ulong)take;
                    return data;
                }
                finally { _fetchGate.Release(); }
            }

            public void Dispose() => _fetchGate.Dispose();
        }
    }
}
