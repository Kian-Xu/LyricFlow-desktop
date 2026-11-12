using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;

namespace MusicPlayer.Services.Wallpaper
{
    /// <summary>
    /// 壁纸宿主：独占一个 STA 线程和自建消息循环，线程内创建 Win32 窗口与 WebView2 控制器。
    /// WebView2 的所有调用都发生在这条线程上（COM 亲和），外部只能通过消息队列投递数据。
    /// </summary>
    internal sealed class WallpaperHost : IDisposable
    {
        private const uint WM_QUIT = 0x0012;
        private const uint PM_NOREMOVE = 0x0000;
        private const uint PM_REMOVE = 0x0001;
        private const uint WM_APP_PUSH = 0x8000 + 1;
        private const uint WM_APP_SHOW = 0x8000 + 2;

        private const string VirtualHost = "wallpaper.local";

        // 壁纸窗口长期处于被遮挡状态，必须关闭 Chromium 的后台节流，否则动画会停摆。
        private const string BrowserArgs =
            "--use-angle=d3d11 --ignore-gpu-blocklist --disable-background-timer-throttling " +
            "--disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
            "--autoplay-policy=no-user-gesture-required";

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin,
            uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumChildProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        private delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

        private readonly ManualResetEventSlim _ready = new(false);
        private readonly object _stateLock = new();

        private Thread? _thread;
        private uint _threadId;
        private volatile WallpaperWindow? _window;
        private CoreWebView2Environment? _environment;
        private CoreWebView2Controller? _controller;
        private CoreWebView2? _core;

        private readonly Queue<string> _pending = new();
        private string? _latestJson;   // 状态类消息（频谱）只保留最新一条，不进队列
        private volatile bool _pageReady;
        private volatile bool _running;
        private bool _disposed;
        private System.Threading.Timer? _showFallback;

        private const int MaxPending = 16;

        public bool IsReady => _running;

        // ---------------- 对外接口 ----------------

        public bool Start(Color initialColor, int timeoutMs = 3000)
        {
            if (_running) return true;

            _thread = new Thread(ThreadProc)
            {
                IsBackground = true,
                Name = "LyricFlow.WallpaperHost",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();

            return _ready.Wait(timeoutMs) && _running;
        }

        /// <summary>投递一条 JSON 消息给页面；页面未就绪时排队等待（超容量丢最旧）。</summary>
        public void Push(string json)
        {
            lock (_stateLock)
            {
                _pending.Enqueue(json);
                while (_pending.Count > MaxPending) _pending.Dequeue();
            }

            var win = _window;
            if (win != null && win.Handle != IntPtr.Zero)
                PostMessage(win.Handle, WM_APP_PUSH, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>投递状态类消息（如频谱）：高频覆盖，只保留最新，不挤占事件队列。</summary>
        public void PushLatest(string json)
        {
            lock (_stateLock) _latestJson = json;

            var win = _window;
            if (win != null && win.Handle != IntPtr.Zero)
                PostMessage(win.Handle, WM_APP_PUSH, IntPtr.Zero, IntPtr.Zero);
        }

        /// <summary>重新加载壁纸包（切换包后调用）。</summary>
        public void ReloadPackage()
        {
            var win = _window;
            if (win != null && win.Handle != IntPtr.Zero)
                PostMessage(win.Handle, WM_APP_PUSH + 1, IntPtr.Zero, IntPtr.Zero);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_threadId != 0)
                PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);

            var thread = _thread;
            if (thread != null && thread.IsAlive) thread.Join(3000);

            _thread = null;
            _threadId = 0;
            _running = false;
            _ready.Dispose();
        }

        // ---------------- 线程主体 ----------------

        private void ThreadProc()
        {
            _threadId = GetCurrentThreadId();
            PeekMessage(out _, IntPtr.Zero, 0x0400, 0x0400, PM_NOREMOVE);

            var window = new WallpaperWindow();
            if (!window.Create())
            {
                _ready.Set();
                return;
            }

            _window = window;
            _running = true;
            window.SizeChanged = UpdateWebViewBounds;
            window.SetColor(Color.FromRgb(0x0E, 0x0E, 0x14));

            _ready.Set();          // 先让 Enable 返回，避免 WebView2 初始化阻塞 UI 线程
            TryInitWebView();      // 期间内部自行泵消息

            RunMessageLoop();

            _showFallback?.Dispose();
            _showFallback = null;
            _core = null;
            _controller?.Close();
            _controller = null;
            _environment = null;

            window.Destroy();
            _window = null;
            _running = false;
        }

        private void RunMessageLoop()
        {
            MSG msg;
            while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP_PUSH)
                {
                    if (_pageReady) DrainPending();
                    continue;
                }

                if (msg.message == WM_APP_PUSH + 1)
                {
                    try { _core?.Reload(); } catch { /* 页面重载失败不致命 */ }
                    continue;
                }

                if (msg.message == WM_APP_SHOW)
                {
                    ShowWindowOnce();
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }

        // ---------------- WebView2 ----------------

        private void TryInitWebView()
        {
            var window = _window;
            if (window == null) return;

            try
            {
                var options = new CoreWebView2EnvironmentOptions(BrowserArgs);
                var envTask = CoreWebView2Environment.CreateAsync(null, WallpaperPaths.WebViewDataDir, options);
                _environment = PumpUntilComplete(envTask);

                var controllerTask = _environment.CreateCoreWebView2ControllerAsync(window.Handle);
                _controller = PumpUntilComplete(controllerTask);

                int w = window.Width;
                int h = window.Height;
                _controller.Bounds = new System.Drawing.Rectangle(0, 0, w, h);
                _controller.DefaultBackgroundColor = System.Drawing.Color.Transparent;
                _controller.IsVisible = true;

                _core = _controller.CoreWebView2;

                // 固定映射 current 目录：换包只改目录内容 + Reload，不重复注册同一 host。
                _core.SetVirtualHostNameToFolderMapping(
                    VirtualHost, WallpaperPaths.CurrentDir,
                    CoreWebView2HostResourceAccessKind.DenyCors);

                _core.Settings.AreDefaultContextMenusEnabled = false;
                _core.Settings.IsStatusBarEnabled = false;
                _core.Settings.AreDevToolsEnabled = true;

                // 就绪握手：优先等页面主动上报 ready；NavigationCompleted 作为兜底
                //（默认页面的脚本同步注册监听器，导航完成时已可接收消息）。
                _core.NavigationCompleted += (_, e) =>
                {
                    if (!e.IsSuccess) { ShowWindowOnce(); return; }
                    _pageReady = true;
                    DrainPending();
                    ShowWindowOnce();   // 页面已可渲染，此时才把窗口显示出来（避免黑屏闪烁）
                };

                _core.NavigationStarting += (_, _) => _pageReady = false;

                _core.WebMessageReceived += (_, e) =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object
                            && doc.RootElement.TryGetProperty("type", out var t)
                            && t.GetString() == "ready")
                        {
                            _pageReady = true;
                            DrainPending();
                            ShowWindowOnce();
                        }
                    }
                    catch { /* 非法消息忽略 */ }
                };

                _core.ProcessFailed += (_, _) => { /* 崩溃后由下一帧数据触发重建，Phase 5 处理 */ };

                _core.Navigate($"http://{VirtualHost}/index.html");

                // 兜底：页面迟迟不就绪（脚本异常等）也要在 4 秒后显示窗口，
                // 宁可先看到纯色背景，也不能让壁纸永远不出现。
                _showFallback = new System.Threading.Timer(_ =>
                {
                    var win = _window;
                    if (win != null && win.Handle != IntPtr.Zero)
                        PostMessage(win.Handle, WM_APP_SHOW, IntPtr.Zero, IntPtr.Zero);
                }, null, 4000, Timeout.Infinite);

                MakeWebViewClickThrough(window.Handle);
            }
            catch
            {
                // WebView2 不可用时保持纯色窗口，不阻断宿主线程。
                _core = null;
                ShowWindowOnce();   // 没有页面可等，直接显示纯色窗口
            }
        }

        /// <summary>显示壁纸窗口（幂等）：页面就绪或兜底触发时调用。</summary>
        private void ShowWindowOnce()
        {
            var timer = _showFallback;
            _showFallback = null;
            timer?.Dispose();
            _window?.Show();
        }

        private void TryPostToPage(string json)
        {
            try { _core?.PostWebMessageAsJson(json); }
            catch { /* 页面未就绪时忽略 */ }
        }

        /// <summary>窗口尺寸变化（分辨率/宿主变化）时同步 WebView2 控制器边界。</summary>
        private void UpdateWebViewBounds()
        {
            var win = _window;
            var controller = _controller;
            if (win == null || controller == null) return;
            controller.Bounds = new System.Drawing.Rectangle(0, 0, win.Width, win.Height);
        }

        /// <summary>页面就绪后把排队消息按序全部投递出去。</summary>
        private void DrainPending()
        {
            while (true)
            {
                string? json = null;
                lock (_stateLock) { if (_pending.Count > 0) json = _pending.Dequeue(); }
                if (json == null) break;
                TryPostToPage(json);
            }

            string? latest = null;
            lock (_stateLock) { latest = _latestJson; _latestJson = null; }
            if (latest != null) TryPostToPage(latest);
        }

        /// <summary>
        /// 在拥有消息循环的自建线程上等待 WebView2 的异步结果。
        /// 不能直接 await（续体会跑到线程池，破坏 COM 线程亲和），必须在等待期间持续泵消息。
        /// </summary>
        private T PumpUntilComplete<T>(System.Threading.Tasks.Task<T> task)
        {
            while (!task.IsCompleted)
            {
                if (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(ref msg);
                    DispatchMessage(ref msg);
                }
                else
                {
                    Thread.Sleep(1);
                }
            }
            return task.GetAwaiter().GetResult();
        }

        /// <summary>WebView2 的子窗口会吃掉鼠标，逐个追加 WS_EX_TRANSPARENT 让其穿透。</summary>
        private void MakeWebViewClickThrough(IntPtr parent)
        {
            const int GWL_EXSTYLE = -20;
            const int WS_EX_TRANSPARENT = 0x00000020;
            const int WS_EX_NOACTIVATE = 0x08000000;

            try
            {
                EnumChildWindows(parent, (child, _) =>
                {
                    var sb = new System.Text.StringBuilder(256);
                    GetClassName(child, sb, sb.Capacity);
                    if (sb.ToString().StartsWith("Chrome_WidgetWin", StringComparison.Ordinal))
                    {
                        int ex = GetWindowLong(child, GWL_EXSTYLE);
                        SetWindowLong(child, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE);
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { /* 穿透失败不影响渲染 */ }
        }
    }
}
