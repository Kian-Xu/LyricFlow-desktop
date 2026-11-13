using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jint;

namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// 单个音源脚本的独立运行时：引擎专属后台线程（actor 模型），
    /// 所有 JS 执行都通过工作队列进入该线程，杜绝 Jint 的线程安全问题。
    /// —— lx.request：CLR 桥接后立即返回，HTTP 在后台线程执行，完成后投递回引擎线程触发 JS 回调（真异步）。
    /// —— request 事件路由：requestKey → TaskCompletionSource，脚本 settle 时完成（官方 20s 超时）。
    /// —— 空闲时泵：RunAvailableContinuations（Promise 微任务）+ __lx_pump（setTimeout 定时器）。
    /// 沙箱：不开放 AllowClr，脚本只能通过显式注入的桥接函数访问宿主。
    /// </summary>
    internal sealed class LxScriptRuntime : IDisposable
    {
        // 有界队列：脚本卡死或请求洪水时宁可快速失败，也不无限堆积内存。
        private const int MaxQueuedWork = 256;
        private readonly BlockingCollection<Action<Engine>> _work = new(MaxQueuedWork);
        private readonly Thread _thread;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<(bool ok, string? json)>> _pending = new();
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _httpInflight = new();
        private readonly SemaphoreSlim _httpGate = new(8, 8);
        private volatile bool _disposed;
        private volatile bool _faulted;
        private int _scriptRequestCount;
        private string _defaultCookie = "";

        /// <summary>脚本 lx.send(eventName, jsonPayload) 消息（在引擎线程触发，订阅方不得触碰引擎）</summary>
        public event Action<string, string>? ScriptMessage;

        /// <summary>脚本通过 lx.request 发起的请求计数（用于动态延长 inited 等待）</summary>
        public int ScriptRequestCount => _scriptRequestCount;

        /// <summary>引擎曾超时/不可用；调用方应丢弃该运行时并重建。</summary>
        public bool IsFaulted => _faulted;

        public LxScriptRuntime()
        {
            _thread = new Thread(ThreadLoop) { IsBackground = true, Name = "lx-script-runtime" };
            _thread.Start();
        }

        public Task Ready => _ready.Task;

        /// <summary>设置默认 Cookie（音源头部声明的账号信息；脚本未显式带 Cookie 时附加）</summary>
        public void SetDefaultCookie(string cookie) => _defaultCookie = cookie ?? "";

        /// <summary>在引擎线程执行脚本代码（脚本加载入口）。scriptInfoJson 先注入为 lx.currentScriptInfo。
        /// rawScript 单独注入，避免把整份脚本源码再 JSON 序列化一遍。</summary>
        public Task ExecuteScriptAsync(string code, string scriptInfoJson, string? rawScript = null)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Post(engine =>
            {
                try
                {
                    engine.SetValue("__lx_script_info_json", scriptInfoJson);
                    if (rawScript != null) engine.SetValue("__lx_raw_script", rawScript);
                    // currentScriptInfo 在 bootstrap 初始化时已固化，这里执行前刷新一次
                    engine.Execute("try { globalThis.lx.currentScriptInfo = JSON.parse(globalThis.__lx_script_info_json || '{}'); " +
                                   "if (globalThis.__lx_raw_script !== undefined) globalThis.lx.currentScriptInfo.rawScript = globalThis.__lx_raw_script; } catch(e) {}");
                    engine.Execute(code);
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    if (ex is TimeoutException) Fault();
                    tcs.TrySetException(ex);
                }
            }))
                tcs.TrySetException(new InvalidOperationException("script runtime queue is full"));
            return tcs.Task;
        }

        /// <summary>在引擎线程求值一个表达式，返回字符串结果（诊断/降级探测用）</summary>
        public Task<string?> EvaluateStringAsync(string expression)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Post(engine =>
            {
                try
                {
                    var v = engine.Evaluate(expression);
                    tcs.TrySetResult(v.IsString() ? v.AsString() : v.ToString());
                }
                catch (Exception ex)
                {
                    if (ex is TimeoutException) Fault();
                    tcs.TrySetResult(null);
                }
            }))
                tcs.TrySetResult(null);
            return tcs.Task;
        }

        /// <summary>
        /// 宿主 → 脚本：派发 request 动作（musicUrl/lyric/pic/search）。
        /// infoJson 为 info 载荷的 JSON 文本；超时、取消或脚本异常返回 null。
        /// 取消采用"丢弃结果"语义（JS 侧继续执行，不阻塞脚本泵）。
        /// </summary>
        public async Task<object?> EmitRequestAsync(string source, string action, string infoJson, TimeSpan timeout, CancellationToken ct = default)
        {
            var key = Guid.NewGuid().ToString("N");
            var tcs = new TaskCompletionSource<(bool ok, string? json)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[key] = tcs;
            if (!Post(engine => engine.Execute(
                $"globalThis.__lx_dispatch_request({Js(key)},{Js(source)},{Js(action)},{Js(infoJson)})")))
            {
                _pending.TryRemove(key, out _);
                DiagLog.Log("LxRt", $"request {action}/{source} rejected: runtime queue full");
                return null;
            }
            try
            {
                var (ok, json) = await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
                if (!ok)
                {
                    DiagLog.Log("LxRt", $"request {action}/{source} rejected: {json}");
                    return null;
                }
                return LxJson.ToClr(json);
            }
            catch (TimeoutException)
            {
                Fault();
                DiagLog.Log("LxRt", $"request {action}/{source} TIMEOUT ({timeout.TotalSeconds}s)");
                return null;
            }
            catch (OperationCanceledException)
            {
                DiagLog.Log("LxRt", $"request {action}/{source} cancelled");
                return null;
            }
            finally { _pending.TryRemove(key, out _); }
        }

        public async Task<bool> HasRequestHandlerAsync(TimeSpan? timeout = null)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Post(engine =>
            {
                try { tcs.TrySetResult(engine.Evaluate("typeof globalThis.__lx_has_request_handler === 'function' ? globalThis.__lx_has_request_handler() : false").AsBoolean()); }
                catch (Exception ex)
                {
                    if (ex is TimeoutException) Fault();
                    tcs.TrySetResult(false);
                }
            })) return false;
            try
            {
                return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch { return false; }
        }

        // ================= 引擎线程 =================

        private void ThreadLoop()
        {
            Engine engine;
            try
            {
                engine = new Engine(cfg => cfg
                    .LimitMemory(64_000_000)
                    .LimitRecursion(1024)
                    // 单次宿主调用（脚本加载 / 事件派发 / 泵）的硬时间上限：
                    // 脚本里的 while(true) 会抛 TimeoutException，而不是永久占住引擎线程。
                    .TimeoutInterval(TimeSpan.FromSeconds(20)));
                RegisterBridges(engine);
                engine.Execute(LxBootstrapJs.Source);
                _ready.TrySetResult();
            }
            catch (Exception ex)
            {
                _faulted = true;
                _ready.TrySetException(ex);
                DiagLog.Log("LxRt", "engine init failed: " + ex);
                return;
            }

            while (!_disposed && !_faulted)
            {
                try
                {
                    if (_work.TryTake(out var item, 25))
                    {
                        try { item(engine); }
                        catch (Exception ex)
                        {
                            if (ex is TimeoutException) Fault();
                            DiagLog.Log("LxRt", "work item error: " + ex.Message);
                        }
                    }
                    // Jint 4.x：ProcessTasks 强制处理微任务/常规任务队列（替代 3.x 的 RunAvailableContinuations）
                    try { engine.Advanced.ProcessTasks(); } catch { /* ignore */ }
                    // 用 Invoke 调已定义的函数，避免每 25ms 重新解析一段脚本源码。
                    try { engine.Invoke("__lx_pump"); } catch { /* ignore */ }
                }
                catch (Exception ex) { DiagLog.Log("LxRt", "loop error: " + ex); }
            }
        }

        /// <summary>标记运行时不可用：取消在途 HTTP，并让引擎线程退出；下次使用时会重建。</summary>
        private void Fault()
        {
            if (_faulted) return;
            _faulted = true;
            foreach (var kv in _pending)
            {
                try { kv.Value.TrySetResult((false, "runtime faulted")); } catch { /* ignore */ }
            }
            foreach (var kv in _httpInflight)
            {
                try { kv.Value.Cancel(); } catch { /* ignore */ }
            }
        }

        /// <summary>投递到引擎线程；队列已满/已释放时返回 false（调用方应快速失败）。</summary>
        private bool Post(Action<Engine> item)
        {
            if (_disposed || _faulted) return false;
            try
            {
                if (item == null) return false;
                if (!_work.TryAdd(item))
                {
                    DiagLog.Log("LxRt", "work queue overflow, dropping item");
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

        // ================= CLR 桥接 =================

        private void RegisterBridges(Engine engine)
        {
            engine.SetValue("__lx_log", new Action<string, string>((level, msg) =>
                DiagLog.Log("LxScript", $"[{level}] {msg}")));

            engine.SetValue("__lx_send", new Action<string, string>((ev, payload) =>
            {
                try { ScriptMessage?.Invoke(ev, payload); } catch { /* ignore */ }
            }));

            engine.SetValue("__lx_settle", new Action<string, bool, string>((key, ok, json) =>
            {
                if (_pending.TryGetValue(key, out var tcs)) tcs.TrySetResult((ok, json));
            }));

            // ---- lx.request 异步 HTTP ----
            engine.SetValue("__lx_http_start", new Action<string, string, string>(HttpStart));
            engine.SetValue("__lx_http_cancel", new Action<string>(id =>
            {
                if (_httpInflight.TryRemove(id, out var cts)) { try { cts.Cancel(); cts.Dispose(); } catch { } }
            }));

            // ---- crypto ----
            engine.SetValue("__lx_md5", new Func<string, string>(LxCryptoProvider.Md5Hex));
            engine.SetValue("__lx_aes", new Func<string, string, string, string, string>(LxCryptoProvider.AesEncryptJson));
            engine.SetValue("__lx_rsa", new Func<string, string, string>(LxCryptoProvider.RsaEncryptJson));
            engine.SetValue("__lx_random", new Func<int, string>(LxCryptoProvider.RandomBytesB64));
            engine.SetValue("__lx_hash_create", new Func<string, string>(LxCryptoProvider.HashCreate));
            engine.SetValue("__lx_hash_update", new Action<string, string>(LxCryptoProvider.HashUpdate));
            engine.SetValue("__lx_hash_digest", new Func<string, string, string>(LxCryptoProvider.HashDigest));

            // ---- zlib ----
            engine.SetValue("__lx_zlib_inflate", new Func<string, string>(LxZlibProvider.Inflate));
            engine.SetValue("__lx_zlib_deflate", new Func<string, string>(LxZlibProvider.Deflate));

            // ---- 编码 / Buffer 桥（纯函数，线程安全） ----
            var latin1 = Encoding.GetEncoding(28591);
            engine.SetValue("__lx_utf8_to_b64", new Func<string, string>(s => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? ""))));
            engine.SetValue("__lx_b64_to_utf8", new Func<string, string>(s => Encoding.UTF8.GetString(Convert.FromBase64String(s ?? ""))));
            engine.SetValue("__lx_b64_to_hex", new Func<string, string>(s => Convert.ToHexString(Convert.FromBase64String(s ?? "")).ToLowerInvariant()));
            engine.SetValue("__lx_hex_to_b64", new Func<string, string>(s => Convert.ToBase64String(Convert.FromHexString(s ?? ""))));
            engine.SetValue("__lx_b64_to_latin1", new Func<string, string>(s => latin1.GetString(Convert.FromBase64String(s ?? ""))));
            engine.SetValue("__lx_latin1_to_b64", new Func<string, string>(s => Convert.ToBase64String(latin1.GetBytes(s ?? ""))));
            engine.SetValue("__lx_btoa", new Func<string, string>(s => Convert.ToBase64String(latin1.GetBytes(s ?? ""))));
            engine.SetValue("__lx_atob", new Func<string, string>(s => latin1.GetString(Convert.FromBase64String(s ?? ""))));
            engine.SetValue("__lx_utf8_to_bytes", new Func<string, string>(s => JsonSerializer.Serialize(Encoding.UTF8.GetBytes(s ?? ""))));
            engine.SetValue("__lx_bytes_to_utf8", new Func<string, string>(json => Encoding.UTF8.GetString(JsonSerializer.Deserialize<byte[]>(json ?? "[]") ?? Array.Empty<byte>())));
            engine.SetValue("__lx_bytes_to_b64", new Func<string, string>(json => Convert.ToBase64String(JsonSerializer.Deserialize<byte[]>(json ?? "[]") ?? Array.Empty<byte>())));
            engine.SetValue("__lx_b64_to_bytes", new Func<string, string>(b64 => JsonSerializer.Serialize(Convert.FromBase64String(b64 ?? ""))));
            engine.SetValue("__lx_b64_concat", new Func<string, string>(json =>
            {
                var parts = JsonSerializer.Deserialize<string[]>(json ?? "[]") ?? Array.Empty<string>();
                using var ms = new System.IO.MemoryStream();
                foreach (var p in parts)
                {
                    var b = Convert.FromBase64String(p ?? "");
                    ms.Write(b, 0, b.Length);
                }
                return Convert.ToBase64String(ms.ToArray());
            }));
            engine.SetValue("__lx_b64_slice", new Func<string, int, int, string>((b64, start, end) =>
            {
                var b = Convert.FromBase64String(b64 ?? "");
                if (start < 0) start = Math.Max(0, b.Length + start);
                if (end < 0) end = Math.Max(0, b.Length + end);
                start = Math.Min(start, b.Length);
                end = Math.Min(Math.Max(end, start), b.Length);
                return Convert.ToBase64String(b[start..end]);
            }));
        }

        private void HttpStart(string id, string url, string optionsJson)
        {
            Interlocked.Increment(ref _scriptRequestCount);
            var opt = ParseOptions(optionsJson);
            opt.DefaultCookie = _defaultCookie;
            var cts = new CancellationTokenSource();
            _httpInflight[id] = cts;
            _ = Task.Run(async () =>
            {
                try { await _httpGate.WaitAsync(cts.Token).ConfigureAwait(false); }
                catch
                {
                    _httpInflight.TryRemove(id, out _);
                    cts.Dispose();
                    return;
                }
                try
                {
                    var resp = await LxHttpExecutor.SendAsync(url, opt, cts.Token).ConfigureAwait(false);
                    _httpInflight.TryRemove(id, out _);
                    cts.Dispose();
                    Post(engine =>
                    {
                        string js;
                        if (resp.Error != null)
                        {
                            js = $"globalThis.__lx_http_complete({Js(id)},{Js(resp.Error)},null,null,false)";
                        }
                        else
                        {
                            var bodyB64 = Convert.ToBase64String(resp.Raw);
                            bool isBinary = ContainsNonUtf8Bytes(resp.Raw);
                            var respJson = BuildResponseJson(resp, isBinary);
                            js = $"globalThis.__lx_http_complete({Js(id)},null,{Js(respJson)},{Js(bodyB64)},{(isBinary ? "true" : "false")})";
                        }
                        engine.Execute(js);
                    });
                }
                finally
                {
                    _httpGate.Release();
                }
            });
        }

        private static LxHttpRequestOptions ParseOptions(string optionsJson)
        {
            var opt = new LxHttpRequestOptions();
            try
            {
                using var doc = JsonDocument.Parse(optionsJson ?? "{}");
                var root = doc.RootElement;
                if (root.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String)
                    opt.Method = m.GetString() ?? "GET";
                if (root.TryGetProperty("timeout", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var tv))
                    opt.TimeoutMs = tv;
                if (root.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Object)
                {
                    opt.Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in h.EnumerateObject())
                        opt.Headers[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
                }
                if (root.TryGetProperty("body", out var b))
                    opt.Body = b.ValueKind == JsonValueKind.String ? b.GetString() : b.GetRawText();
                if (root.TryGetProperty("form", out var f))
                    opt.Form = f.ValueKind == JsonValueKind.String ? f.GetString() : f.GetRawText();
                if (root.TryGetProperty("formData", out var fd))
                    opt.FormData = fd.ValueKind == JsonValueKind.String ? fd.GetString() : fd.GetRawText();
            }
            catch { /* ignore */ }
            return opt;
        }

        private static string BuildResponseJson(LxHttpResponse resp, bool isBinary)
        {
            using var ms = new System.IO.MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("statusCode", resp.StatusCode);
                w.WriteString("statusMessage", resp.StatusMessage);
                w.WriteNumber("bytes", resp.Raw.Length);
                w.WriteStartObject("headers");
                foreach (var h in resp.Headers) w.WriteString(h.Key, h.Value ?? "");
                w.WriteEndObject();
                if (!isBinary) w.WriteString("bodyText", Encoding.UTF8.GetString(resp.Raw));
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static bool ContainsNonUtf8Bytes(byte[] raw)
        {
            if (raw == null || raw.Length == 0) return false;
            int i = 0;
            while (i < raw.Length)
            {
                byte b = raw[i++];
                if (b < 0x80) continue;
                if (b < 0xC2) return true;
                int expect;
                if (b < 0xE0) expect = 1;
                else if (b < 0xF0) expect = 2;
                else if (b < 0xF8) expect = 3;
                else return true;
                if (raw.Length - i < expect) return true;
                for (int j = 0; j < expect; j++)
                {
                    byte x = raw[i++];
                    if (x < 0x80 || x >= 0xC0) return true;
                }
            }
            return false;
        }

        /// <summary>把字符串编码为 JS 字符串字面量（带引号）</summary>
        private static string Js(string? s) => JsonSerializer.Serialize(s ?? "");

        public void Dispose()
        {
            _disposed = true;
            foreach (var kv in _httpInflight) { try { kv.Value.Cancel(); kv.Value.Dispose(); } catch { } }
            _httpInflight.Clear();
            foreach (var kv in _pending) kv.Value.TrySetResult((false, "runtime disposed"));
            _pending.Clear();
            try { _work.CompleteAdding(); } catch { }
            ScriptMessage = null;
        }
    }

    /// <summary>JSON ↔ CLR 松散转换（脚本返回值还原为 Dictionary/Array/标量）</summary>
    internal static class LxJson
    {
        public static object? ToClr(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                return FromElement(doc.RootElement);
            }
            catch { return null; }
        }

        public static object? FromElement(JsonElement el) => el.ValueKind switch
        {
            JsonValueKind.Object => DictFromElement(el),
            JsonValueKind.Array => ArrayFromElement(el),
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };

        private static Dictionary<string, object?> DictFromElement(JsonElement el)
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var p in el.EnumerateObject()) dict[p.Name] = FromElement(p.Value);
            return dict;
        }

        private static object?[] ArrayFromElement(JsonElement el)
        {
            var list = new List<object?>();
            foreach (var item in el.EnumerateArray()) list.Add(FromElement(item));
            return list.ToArray();
        }

        public static string FromClr(object? value) => JsonSerializer.Serialize(value);
    }
}
