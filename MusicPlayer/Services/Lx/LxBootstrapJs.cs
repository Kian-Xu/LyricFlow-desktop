namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// 注入到 Jint 引擎的宿主引导 JS。严格对齐 lx-music-desktop 官方 preload.js 协议：
    ///   lx.EVENT_NAMES / lx.version='2.0.0' / lx.env='desktop' / lx.currentScriptInfo
    ///   lx.request(url, options, callback) —— 真异步（C# 后台线程执行 HTTP，完成后回到引擎线程触发回调）
    ///   lx.send('inited'|'updateAlert', data) —— 各仅允许一次，返回 Promise
    ///   lx.on('request', handler) —— 单 handler
    ///   lx.utils.crypto（rsaEncrypt = RSA_NO_PADDING + 左填充）/ buffer / zlib
    /// 另提供 Jint 缺失的宿主设施：setTimeout/setInterval 定时器（由引擎线程泵驱动）、
    /// Buffer（constructor.name === 'Buffer'）、btoa/atob、TextEncoder/TextDecoder、console。
    /// </summary>
    internal static class LxBootstrapJs
    {
        public static string Source => """
(function () {
if (typeof globalThis === 'undefined') globalThis = this;

// ================= 内部状态 =================
var __lx_events = { request: null };
var __lx_http_callbacks = {};
var __lx_http_next_id = 1;
var __lx_inited_sent = false;
var __lx_update_alert_sent = false;

// ================= 定时器（Jint 无事件循环，由 CLR 泵 __lx_pump 驱动） =================
var __lx_timers = [];
var __lx_timer_next_id = 1;
function __scheduleTimer(fn, ms, interval) {
    if (typeof fn !== 'function') return 0;
    ms = Math.max(0, Number(ms) || 0);
    var id = __lx_timer_next_id++;
    __lx_timers.push({ id: id, due: Date.now() + ms, interval: interval ? ms : 0, fn: fn, cancelled: false });
    return id;
}
globalThis.setTimeout = function (fn, ms) { return __scheduleTimer(fn, ms, false); };
globalThis.setInterval = function (fn, ms) { return __scheduleTimer(fn, ms, true); };
globalThis.clearTimeout = globalThis.clearInterval = function (id) {
    for (var i = 0; i < __lx_timers.length; i++) if (__lx_timers[i] && __lx_timers[i].id === id) __lx_timers[i].cancelled = true;
};
globalThis.setImmediate = function (fn) { return __scheduleTimer(fn, 0, false); };
globalThis.clearImmediate = globalThis.clearTimeout;
globalThis.queueMicrotask = function (fn) { Promise.resolve().then(fn); };

globalThis.__lx_pump = function () {
    var now = Date.now();
    var ran = 0;
    for (var i = 0; i < __lx_timers.length; i++) {
        var t = __lx_timers[i];
        if (!t || t.cancelled || t.due > now) continue;
        ran++;
        if (t.interval) t.due = now + t.interval;
        else __lx_timers[i] = null;
        try { t.fn(); } catch (e) { __lx_log('error', 'timer: ' + ((e && e.message) || e)); }
    }
    if (ran > 0) {
        var rest = [];
        for (var j = 0; j < __lx_timers.length; j++) if (__lx_timers[j]) rest.push(__lx_timers[j]);
        __lx_timers = rest;
    }
    return ran;
};

// ================= console =================
if (typeof console === 'undefined') globalThis.console = {};
(function () {
    var levels = ['log', 'info', 'warn', 'error', 'debug'];
    for (var li = 0; li < levels.length; li++) {
        (function (level) {
            console[level] = function () {
                var parts = [];
                for (var i = 0; i < arguments.length; i++) {
                    var a = arguments[i];
                    try { parts.push(typeof a === 'string' ? a : JSON.stringify(a)); }
                    catch (e) { parts.push(String(a)); }
                }
                try { __lx_log(level, parts.join(' ')); } catch (e) { }
            };
        })(levels[li]);
    }
})();

// ================= base64（浏览器语义，latin1） =================
globalThis.btoa = function (s) { return __lx_btoa(String(s == null ? '' : s)); };
globalThis.atob = function (s) { return __lx_atob(String(s == null ? '' : s)); };

// ================= Buffer =================
// constructor.name === 'Buffer' 且 instanceof 可用（部分脚本据此识别二进制响应体）
function Buffer() { }

function __makeBuf(b64) {
    var o = Object.create(Buffer.prototype);
    o.__b64 = b64 || '';
    o.length = __b64Len(o.__b64);
    return o;
}
function __b64Len(b64) {
    if (!b64) return 0;
    var pad = 0;
    if (b64.charAt(b64.length - 1) === '=') pad++;
    if (b64.length > 1 && b64.charAt(b64.length - 2) === '=') pad++;
    return Math.floor(b64.length * 3 / 4) - pad;
}
function __bufFromString(s, enc) {
    enc = String(enc || 'utf8').toLowerCase();
    if (enc === 'base64') return __makeBuf(String(s).replace(/\s+/g, ''));
    if (enc === 'hex') return __makeBuf(__lx_hex_to_b64(String(s)));
    if (enc === 'binary' || enc === 'latin1' || enc === 'ascii') return __makeBuf(__lx_latin1_to_b64(String(s)));
    return __makeBuf(__lx_utf8_to_b64(String(s)));
}
function __bytesOf(x) {
    if (x == null) return [];
    if (Buffer.isBuffer(x)) return JSON.parse(__lx_b64_to_bytes(x.__b64));
    if (typeof ArrayBuffer !== 'undefined' && x instanceof ArrayBuffer) x = new Uint8Array(x);
    if (typeof ArrayBuffer !== 'undefined' && ArrayBuffer.isView && ArrayBuffer.isView(x)) {
        var a = new Array(x.length);
        for (var i = 0; i < x.length; i++) a[i] = x[i] & 0xFF;
        return a;
    }
    if (Array.isArray(x)) return x;
    if (typeof x === 'object' && Array.isArray(x.data)) return x.data;
    return [];
}
function __toB64(data) {
    if (data == null) return '';
    if (Buffer.isBuffer(data)) return data.__b64;
    if (typeof data === 'string') return __lx_utf8_to_b64(data);
    return __lx_bytes_to_b64(JSON.stringify(__bytesOf(data)));
}

Buffer.isBuffer = function (o) { return o instanceof Buffer; };
Buffer.from = function (data, enc) {
    if (data == null) return __makeBuf('');
    if (Buffer.isBuffer(data)) return __makeBuf(data.__b64);
    if (typeof data === 'string') return __bufFromString(data, enc);
    return __makeBuf(__lx_bytes_to_b64(JSON.stringify(__bytesOf(data))));
};
Buffer.alloc = function (n) {
    n = Math.max(0, Number(n) || 0);
    var a = new Array(n);
    for (var i = 0; i < n; i++) a[i] = 0;
    return __makeBuf(__lx_bytes_to_b64(JSON.stringify(a)));
};
Buffer.concat = function (list) {
    var arr = [];
    if (Array.isArray(list)) for (var i = 0; i < list.length; i++) arr.push(__toB64(list[i]));
    return __makeBuf(__lx_b64_concat(JSON.stringify(arr)));
};
Buffer.byteLength = function (s, enc) { return Buffer.from(String(s), enc).length; };

Buffer.prototype.toString = function (enc) {
    enc = String(enc || 'utf8').toLowerCase();
    if (enc === 'base64') return this.__b64;
    if (enc === 'hex') return __lx_b64_to_hex(this.__b64);
    if (enc === 'binary' || enc === 'latin1' || enc === 'ascii') return __lx_b64_to_latin1(this.__b64);
    return __lx_b64_to_utf8(this.__b64);
};
Buffer.prototype.slice = function (start, end) {
    return __makeBuf(__lx_b64_slice(this.__b64, Number(start) || 0, end == null ? this.length : Number(end)));
};
Buffer.prototype.toJSON = function () {
    return { type: 'Buffer', data: JSON.parse(__lx_b64_to_bytes(this.__b64)) };
};
Buffer.prototype.indexOf = function (v) {
    var d = JSON.parse(__lx_b64_to_bytes(this.__b64));
    return d.indexOf(typeof v === 'number' ? v : -1);
};
Object.defineProperty(Buffer.prototype, 'data', {
    get: function () {
        if (!this.__dataCache) this.__dataCache = JSON.parse(__lx_b64_to_bytes(this.__b64));
        return this.__dataCache;
    }
});
globalThis.Buffer = Buffer;

// ================= TextEncoder / TextDecoder =================
if (typeof TextEncoder === 'undefined') {
    globalThis.TextEncoder = function () { };
    TextEncoder.prototype.encode = function (str) {
        return new Uint8Array(JSON.parse(__lx_utf8_to_bytes(String(str == null ? '' : str))));
    };
}
if (typeof TextDecoder === 'undefined') {
    globalThis.TextDecoder = function (enc) { this.encoding = enc || 'utf-8'; };
    TextDecoder.prototype.decode = function (buf) {
        return __lx_bytes_to_utf8(JSON.stringify(__bytesOf(buf)));
    };
}

// ================= lx 命名空间 =================
var lx = {};
globalThis.lx = lx;

lx.EVENT_NAMES = {
    request: 'request',
    inited: 'inited',
    updateAlert: 'updateAlert'
};
lx.version = '2.0.0';
lx.env = 'desktop';
try { lx.currentScriptInfo = JSON.parse(globalThis.__lx_script_info_json || '{}'); }
catch (e) { lx.currentScriptInfo = {}; }

// ---------- lx.request（真异步：CLR 后台线程执行 HTTP，完成后回引擎线程触发回调） ----------
lx.request = function (url, options, callback) {
    options = options || {};
    var id = String(__lx_http_next_id++);
    __lx_http_callbacks[id] = { cb: callback, ctx: this };
    __lx_http_start(id, String(url), JSON.stringify({
        method: options.method || 'get',
        timeout: options.timeout,
        headers: options.headers,
        body: options.body,
        form: options.form,
        formData: options.formData
    }));
    var cancelled = false;
    return function () {
        if (cancelled) return;
        cancelled = true;
        delete __lx_http_callbacks[id];
        try { __lx_http_cancel(id); } catch (e) { }
    };
};

// CLR → JS：HTTP 完成回调（在引擎线程执行）
globalThis.__lx_http_complete = function (id, errMsg, respJson, bodyB64, isBinary) {
    var entry = __lx_http_callbacks[id];
    if (!entry) return;
    delete __lx_http_callbacks[id];
    try {
        if (errMsg) { entry.cb.call(entry.ctx, new Error(errMsg), null, null); return; }
        var resp = JSON.parse(respJson);
        var rawText = isBinary ? __lx_b64_to_latin1(bodyB64) : resp.bodyText;
        resp.raw = rawText;
        var body = rawText;
        if (isBinary) body = __makeBuf(bodyB64);
        else { try { body = JSON.parse(rawText); } catch (_) { } }
        resp.body = body;
        entry.cb.call(entry.ctx, null, resp, body);
    } catch (e) {
        __lx_log('error', 'lx.request callback: ' + ((e && e.message) || e));
    }
};

// ---------- lx.send / lx.on ----------
lx.send = function (eventName, data) {
    return new Promise(function (resolve, reject) {
        if (eventName === 'inited') {
            if (__lx_inited_sent) return reject(new Error('Script is inited'));
            __lx_inited_sent = true;
        } else if (eventName === 'updateAlert') {
            if (__lx_update_alert_sent) return reject(new Error('The update alert can only be called once.'));
            __lx_update_alert_sent = true;
            if (!data || typeof data !== 'object' || typeof data.log !== 'string')
                return reject(new Error('log is required.'));
        } else {
            return reject(new Error('The event is not supported: ' + eventName));
        }
        try {
            __lx_send(eventName, JSON.stringify(data === undefined ? null : data));
            resolve();
        } catch (e) { reject(e); }
    });
};

lx.on = function (eventName, handler) {
    if (eventName === 'request') {
        __lx_events.request = handler;
        return Promise.resolve();
    }
    return Promise.reject(new Error('The event is not supported: ' + eventName));
};

// ---------- lx.utils.crypto ----------
lx.utils = lx.utils || {};
lx.utils.crypto = {
    md5: function (data) { return __lx_md5(__toB64(data)); },
    aesEncrypt: function (buffer, a2, a3, a4) {
        // 官方签名 (buffer, mode, key, iv)；兼容 (buffer, key, iv, mode)
        var mode, key, iv;
        if (typeof a2 === 'string' && /^aes-\d+-(ecb|cbc)$/i.test(a2)) { mode = a2; key = a3; iv = a4; }
        else { key = a2; iv = a3; mode = a4; }
        var r = JSON.parse(__lx_aes(__toB64(buffer), __toB64(key), __toB64(iv || ''), String(mode || 'aes-128-cbc')));
        if (r.__err) throw new Error(r.__err);
        return __makeBuf(r.b64);
    },
    rsaEncrypt: function (buffer, key) {
        var r = JSON.parse(__lx_rsa(__toB64(buffer), String(key || '')));
        if (r.__err) throw new Error(r.__err);
        return __makeBuf(r.b64);
    },
    randomBytes: function (size) { return __makeBuf(__lx_random(Math.max(0, Number(size) | 0))); },
    createHash: function (alg) {
        var id = __lx_hash_create(String(alg || 'md5'));
        return {
            update: function (d) { __lx_hash_update(id, __toB64(d)); return this; },
            digest: function (enc) { return __lx_hash_digest(id, enc === 'base64' ? 'base64' : 'hex'); }
        };
    }
};

// ---------- lx.utils.buffer ----------
lx.utils.buffer = {
    from: function () { return Buffer.from.apply(null, arguments); },
    bufToString: function (buf, format) {
        if (Buffer.isBuffer(buf)) return buf.toString(format || 'utf8');
        return Buffer.from(buf, 'binary').toString(format || 'utf8');
    }
};

// ---------- lx.utils.zlib（官方为异步 Promise） ----------
lx.utils.zlib = {
    inflate: function (buf) {
        return new Promise(function (resolve, reject) {
            try { resolve(__makeBuf(__lx_zlib_inflate(__toB64(buf)))); } catch (e) { reject(e); }
        });
    },
    deflate: function (data) {
        return new Promise(function (resolve, reject) {
            try { resolve(__makeBuf(__lx_zlib_deflate(__toB64(data)))); } catch (e) { reject(e); }
        });
    }
};

// ---------- 常用便捷转换（部分社区脚本使用） ----------
lx.utils.str2b64 = function (str) { return __lx_utf8_to_b64(String(str == null ? '' : str)); };
lx.utils.b64Decode = function (str) { return __lx_b64_to_utf8(String(str == null ? '' : str)); };

// ================= 宿主 → 脚本：request 事件派发 =================
globalThis.__lx_has_request_handler = function () {
    return typeof __lx_events.request === 'function';
};

globalThis.__lx_dispatch_request = function (key, source, action, infoJson) {
    var handler = __lx_events.request;
    if (typeof handler !== 'function') {
        __lx_settle(key, false, 'Request event is not defined');
        return;
    }
    var info = {};
    try { info = JSON.parse(infoJson); } catch (e) { }
    Promise.resolve().then(function () {
        return handler.call(lx, { source: source, action: action, info: info });
    }).then(function (resp) {
        var out;
        try { out = JSON.stringify(resp === undefined ? null : resp); }
        catch (e) { out = 'null'; }
        __lx_settle(key, true, out);
    }, function (err) {
        __lx_settle(key, false, String((err && err.message) || err || 'unknown'));
    });
};

})();
"""
        .Replace("\r\n", "\n");
    }
}
