using System;
using System.Runtime.InteropServices;
using System.Windows.Media;

namespace MusicPlayer.Services.Wallpaper
{
    /// <summary>
    /// 壁纸窗口：纯 Win32 顶层窗口，挂到桌面 WorkerW 之下，鼠标穿透且不可激活。
    /// Phase 1 暂用 GDI 纯色填充用于验证层级/位置；Phase 2 起改由 WebView2 子窗口渲染壁纸包。
    /// </summary>
    internal sealed class WallpaperWindow
    {
        private const string ClassName = "LyricFlowWallpaperHost";

        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_CHILD = 0x40000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const int WM_DESTROY = 0x0002;
        private const int WM_SIZE = 0x0005;
        private const int WM_PAINT = 0x000F;
        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_NCHITTEST = 0x0084;
        private const int WM_DPICHANGED = 0x02E0;


        private const int HTTRANSPARENT = -1;
        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const int GWL_STYLE = -16;
        private const int GWL_EXSTYLE = -20;

        private static readonly IntPtr HWND_BOTTOM = new(1);

        // 单实例：本进程同时只存在一个壁纸窗口，WndProc 通过该静态字段分发。
        private static WallpaperWindow? _current;
        private static WndProcDelegate? _wndProc;   // 必须持有，否则委托被 GC 后窗口消息会崩
        private static uint _taskbarCreatedMsg;

        private IntPtr _hwnd;
        private IntPtr _brush;
        private IntPtr _desktopParent;
        private bool _attachedToDesktop;
        private bool _shown;
        private Color _color = Color.FromRgb(0x1A, 0x1A, 0x2E);

        /// <summary>窗口尺寸变化回调（宿主线程内触发，用于同步 WebView2 边界）。</summary>
        public Action? SizeChanged;

        public IntPtr Handle => _hwnd;

        // ---------------- Win32 声明 ----------------

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public int cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public int fErase;
            public RECT rcPaint;
            public int fRestore;
            public int fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName,
            int dwStyle, int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        private delegate bool EnumWindowsDelegate(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsDelegate lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsDelegate lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter,
            string? lpszClass, string? lpszWindow);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern void InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

        [DllImport("user32.dll")]
        private static extern bool UpdateWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        private static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int crColor);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        // ---------------- 生命周期 ----------------

        /// <summary>创建并显示壁纸窗口。必须在拥有消息循环的线程上调用。</summary>
        public bool Create()
        {
            _current = this;
            _wndProc ??= WndProc;
            _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = ClassName,
            };
            // 已注册（例如上一轮未完全清理）时忽略失败，直接尝试建窗。
            RegisterClassEx(ref wc);

            int w = Math.Max(GetSystemMetrics(SM_CXSCREEN), 640);
            int h = Math.Max(GetSystemMetrics(SM_CYSCREEN), 480);

            _hwnd = CreateWindowEx(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                ClassName, string.Empty, WS_POPUP,
                0, 0, w, h,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

            if (_hwnd == IntPtr.Zero)
            {
                _current = null;
                return false;
            }

            // 隐藏任务栏 / Alt-Tab 条目并禁止被激活。
            int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);

            _brush = CreateSolidBrush(ToColorRef(_color));

            AttachToDesktop();

            // 此处不显示窗口：WebView2 页面尚未渲染，提前显示会用纯色刷盖住桌面造成"黑屏一下"。
            // 由宿主在页面就绪（或兜底超时）后调用 Show()。
            return true;
        }

        /// <summary>显示窗口（幂等）。页面就绪后调用，避免开启壁纸时的黑屏闪烁。</summary>
        public void Show()
        {
            if (_hwnd == IntPtr.Zero || _shown) return;
            _shown = true;
            ShowWindow(_hwnd, 8 /* SW_SHOWNA：显示但不激活 */);
            InvalidateRect(_hwnd, IntPtr.Zero, true);
        }

        public void Destroy()
        {
            var parent = _attachedToDesktop ? _desktopParent : IntPtr.Zero;

            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            if (_brush != IntPtr.Zero)
            {
                DeleteObject(_brush);
                _brush = IntPtr.Zero;
            }

            // 窗口销毁后宿主（WorkerW）不一定自行重绘壁纸，强制刷新一次，
            // 避免关闭动态壁纸时出现黑屏、也不需要再走 SPI 重设壁纸（那会闪黑）。
            if (parent != IntPtr.Zero)
            {
                InvalidateRect(parent, IntPtr.Zero, true);
                UpdateWindow(parent);
            }

            if (ReferenceEquals(_current, this)) _current = null;
        }

        /// <summary>设置填充色（Phase 1 的可视化手段）。</summary>
        public void SetColor(Color color)
        {
            _color = color;
            if (_hwnd == IntPtr.Zero) return;

            var old = _brush;
            _brush = CreateSolidBrush(ToColorRef(color));
            if (old != IntPtr.Zero) DeleteObject(old);
            InvalidateRect(_hwnd, IntPtr.Zero, false);
        }

        // ---------------- 尺寸与可见性 ----------------

        /// <summary>
        /// 桌面层级挂载：把窗口作为子窗口放进壁纸宿主 WorkerW。
        /// 23H2 实测：图标层（含 SHELLDLL_DefView 的 WorkerW）之下还有一个可见 WorkerW
        /// 承载壁纸，挂进去后位于"壁纸之上、图标之下"，应用窗口正常盖在其上。
        /// 找不到宿主时回退为普通顶层全屏窗口。
        /// </summary>
        private void AttachToDesktop()
        {
            var host = FindWallpaperHost();
            if (host == IntPtr.Zero)
            {
                // 没有可见的 WorkerW 宿主（本机实测常见：WorkerW 全部不可见，
                // 壁纸由 Progman 自己绘制）：直接挂 Progman。
                // 注意：不要用 WM_SPAWN_WORKER 生成新 WorkerW——生成出来的宿主不绘制壁纸，
                // 会盖住 Progman 的壁纸层，窗口销毁后桌面留下永久黑屏。
                host = FindWindow("Progman", null);
            }

            if (host != IntPtr.Zero)
            {
                _desktopParent = host;
                _attachedToDesktop = true;

                SetParent(_hwnd, host);
                int style = GetWindowLong(_hwnd, GWL_STYLE);
                style = (style & ~WS_POPUP) | WS_CHILD;
                SetWindowLong(_hwnd, GWL_STYLE, style);

                // 放到宿主子窗口 Z 序最底：避免盖住桌面图标层（SHELLDLL_DefView）。
                SetWindowPos(_hwnd, HWND_BOTTOM, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

                ResizeToHost();
                return;
            }

            _desktopParent = IntPtr.Zero;
            _attachedToDesktop = false;
            ResizeToScreen();
            // 回退为顶层全屏形态时压到 Z 序最底，否则窗口会盖住所有应用，
            // 桌面看起来"被壁纸占据"、只能 Alt-Tab 切回软件。
            SetWindowPos(_hwnd, HWND_BOTTOM, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        /// <summary>按 Z 序找到壁纸宿主；候选优先级见注释。</summary>
        private static IntPtr FindWallpaperHost()
        {
            var workerWs = new System.Collections.Generic.List<IntPtr>();
            EnumWindows((h, _) =>
            {
                if (ClassNameEquals(h, "WorkerW") && IsWindowVisible(h)) workerWs.Add(h);
                return true;
            }, IntPtr.Zero);
            if (workerWs.Count == 0) return IntPtr.Zero;

            // 1) 经典宿主：带 "Win32 Desktop" 子窗口的 WorkerW
            foreach (var h in workerWs)
                if (HasChildOfClass(h, "Win32 Desktop")) return h;

            // 2) 23H2 布局：图标层之下第一个可见 WorkerW
            int iconIdx = workerWs.FindIndex(h => HasChildOfClass(h, "SHELLDLL_DefView"));
            if (iconIdx >= 0 && iconIdx + 1 < workerWs.Count) return workerWs[iconIdx + 1];

            // 3) 图标层不可见等异常布局：第一个不含 DefView 的 WorkerW
            foreach (var h in workerWs)
                if (!HasChildOfClass(h, "SHELLDLL_DefView")) return h;

            // 4) 经典 Win10：壁纸直接在 Progman 下
            var progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero && HasChildOfClass(progman, "Win32 Desktop"))
                return progman;

            return IntPtr.Zero;
        }

        private static bool ClassNameEquals(IntPtr hWnd, string name)
        {
            var sb = new System.Text.StringBuilder(64);
            GetClassName(hWnd, sb, sb.Capacity);
            return sb.ToString() == name;
        }

        private static bool HasChildOfClass(IntPtr parent, string className)
        {
            bool found = false;
            EnumChildWindows(parent, (h, _) =>
            {
                if (ClassNameEquals(h, className)) { found = true; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private void ResizeToHost()
        {
            if (_hwnd == IntPtr.Zero || _desktopParent == IntPtr.Zero) return;
            if (!GetClientRect(_desktopParent, out var rc)) return;

            int w = Math.Max(rc.Right - rc.Left, 640);
            int h = Math.Max(rc.Bottom - rc.Top, 480);
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        /// <summary>按当前挂载形态重设尺寸：宿主内用父窗口客户区，顶层用屏幕。</summary>
        private void ResizeToCurrentSurface()
        {
            if (_attachedToDesktop) ResizeToHost();
            else ResizeToScreen();
        }

        public int Width
        {
            get
            {
                if (_attachedToDesktop && _desktopParent != IntPtr.Zero &&
                    GetClientRect(_desktopParent, out var rc))
                    return Math.Max(rc.Right - rc.Left, 640);
                return Math.Max(GetSystemMetrics(SM_CXSCREEN), 640);
            }
        }

        public int Height
        {
            get
            {
                if (_attachedToDesktop && _desktopParent != IntPtr.Zero &&
                    GetClientRect(_desktopParent, out var rc))
                    return Math.Max(rc.Bottom - rc.Top, 480);
                return Math.Max(GetSystemMetrics(SM_CYSCREEN), 480);
            }
        }

        // ---------------- 消息处理 ----------------

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            var self = _current;
            if (self == null) return DefWindowProc(hWnd, msg, wParam, lParam);

            switch (msg)
            {
                case WM_NCHITTEST:
                    return (IntPtr)HTTRANSPARENT;

                case WM_ERASEBKGND:
                    return (IntPtr)1;

                case WM_PAINT:
                    {
                        var hdc = BeginPaint(hWnd, out var ps);
                        GetClientRect(hWnd, out var client);
                        var rc = new RECT { Left = 0, Top = 0, Right = client.Right, Bottom = client.Bottom };
                        if (self._brush != IntPtr.Zero) FillRect(hdc, ref rc, self._brush);
                        EndPaint(hWnd, ref ps);
                        return IntPtr.Zero;
                    }

                case WM_SIZE:
                    self.SizeChanged?.Invoke();
                    InvalidateRect(hWnd, IntPtr.Zero, true);
                    return IntPtr.Zero;

                case WM_DISPLAYCHANGE:
                    self.ResizeToCurrentSurface();
                    InvalidateRect(hWnd, IntPtr.Zero, true);
                    return IntPtr.Zero;

                case WM_DPICHANGED:
                    if (self._attachedToDesktop)
                    {
                        // 子窗口形态：跟随宿主客户区，系统建议矩形不适用。
                        self.ResizeToHost();
                    }
                    else if (lParam != IntPtr.Zero)
                    {
                        // lParam 指向系统建议的新矩形，按它重排即可。
                        var r = Marshal.PtrToStructure<RECT>(lParam);
                        SetWindowPos(hWnd, IntPtr.Zero, r.Left, r.Top,
                            r.Right - r.Left, r.Bottom - r.Top,
                            SWP_NOZORDER | SWP_NOACTIVATE);
                    }
                    InvalidateRect(hWnd, IntPtr.Zero, true);
                    return IntPtr.Zero;

                case WM_DESTROY:
                    PostQuitMessage(0);
                    return IntPtr.Zero;
            }

            // explorer 重启后桌面层级会重建，这里重新找宿主并落位一次。
            if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
            {
                self.AttachToDesktop();
                self.SizeChanged?.Invoke();
                InvalidateRect(hWnd, IntPtr.Zero, true);
                return IntPtr.Zero;
            }

            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private void ResizeToScreen()
        {
            if (_hwnd == IntPtr.Zero) return;
            int w = Math.Max(GetSystemMetrics(SM_CXSCREEN), 640);
            int h = Math.Max(GetSystemMetrics(SM_CYSCREEN), 480);
            SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        private static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);
    }
}
