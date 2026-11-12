using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Services.Lx
{
    /// <summary>lx.request 的请求参数（对齐官方 options：method/timeout/headers/body/form/formData）</summary>
    internal sealed class LxHttpRequestOptions
    {
        public string Method { get; set; } = "GET";
        /// <summary>官方：timeout ≤ 60000ms，默认 60000</summary>
        public int TimeoutMs { get; set; } = 60000;
        public Dictionary<string, string>? Headers { get; set; }
        public string? Body { get; set; }
        public string? Form { get; set; }      // application/x-www-form-urlencoded
        public string? FormData { get; set; }  // multipart/form-data（"name=value" 行集合，简化）
        /// <summary>脚本未显式带 Cookie 时附加的默认 Cookie（音源头部声明的账号信息）</summary>
        public string? DefaultCookie { get; set; }
    }

    /// <summary>lx.request 的响应（对齐官方 response 对象：statusCode/statusMessage/headers/bytes/raw/body）</summary>
    internal sealed class LxHttpResponse
    {
        public int StatusCode;
        public string StatusMessage = "";
        public Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Raw = Array.Empty<byte>();
        public string? Error; // 非空表示请求失败
    }

    /// <summary>
    /// lx.request 的底层异步 HTTP 执行器。绝不阻塞调用线程；
    /// 由 LxScriptRuntime 在后台线程发起，完成后投递回引擎线程执行 JS 回调。
    /// </summary>
    internal sealed class LxHttpExecutor
    {
        private static readonly HttpClient Shared = new(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });

        /// <summary>响应体上限 10MB</summary>
        private const int MaxBodyBytes = 10 * 1024 * 1024;

        public static async Task<LxHttpResponse> SendAsync(string url, LxHttpRequestOptions opt, CancellationToken ct)
        {
            var result = new LxHttpResponse();
            try
            {
                int timeoutMs = opt.TimeoutMs;
                if (timeoutMs <= 0 || timeoutMs > 60000) timeoutMs = 60000; // 官方 clamp 到 60s
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);

                using var msg = new HttpRequestMessage(new HttpMethod(opt.Method.ToUpperInvariant()), url);

                if (opt.Headers != null)
                {
                    foreach (var kv in opt.Headers)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                        // Content-Type 属于内容头，放到内容设置阶段处理
                        if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                        msg.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }

                if ((opt.Headers == null || !opt.Headers.ContainsKey("Cookie")) && !string.IsNullOrWhiteSpace(opt.DefaultCookie))
                    msg.Headers.TryAddWithoutValidation("Cookie", opt.DefaultCookie);

                var method = msg.Method.Method;
                if (method is "POST" or "PUT" or "PATCH" or "DELETE")
                {
                    string? contentType = null;
                    opt.Headers?.TryGetValue("Content-Type", out contentType);
                    if (opt.Form != null)
                    {
                        msg.Content = new StringContent(opt.Form, Encoding.UTF8, "application/x-www-form-urlencoded");
                    }
                    else if (opt.FormData != null)
                    {
                        var mp = new MultipartFormDataContent();
                        foreach (var line in opt.FormData.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        {
                            int eq = line.IndexOf('=');
                            if (eq <= 0) continue;
                            mp.Add(new StringContent(line[(eq + 1)..]), line[..eq]);
                        }
                        msg.Content = mp;
                    }
                    else if (opt.Body != null)
                    {
                        var sc = new StringContent(opt.Body, Encoding.UTF8);
                        if (!string.IsNullOrWhiteSpace(contentType))
                        {
                            try { sc.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType); } catch { /* ignore */ }
                        }
                        msg.Content = sc;
                    }
                }

                using var resp = await Shared.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                result.StatusCode = (int)resp.StatusCode;
                result.StatusMessage = resp.ReasonPhrase ?? "";

                foreach (var h in resp.Headers) result.Headers[h.Key] = string.Join(", ", h.Value);
                foreach (var h in resp.Content.Headers) result.Headers[h.Key] = string.Join(", ", h.Value);

                await using var stream = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                using var ms = new System.IO.MemoryStream();
                var buf = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(buf, timeoutCts.Token).ConfigureAwait(false)) > 0)
                {
                    ms.Write(buf, 0, read);
                    if (ms.Length > MaxBodyBytes) break; // 截断保护
                }
                result.Raw = ms.ToArray();
                return result;
            }
            catch (Exception ex)
            {
                result.Error = ex is OperationCanceledException && !ct.IsCancellationRequested
                    ? "Request timeout"
                    : ex.Message;
                return result;
            }
        }
    }
}
