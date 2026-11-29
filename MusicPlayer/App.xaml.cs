using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using MusicPlayer.Services;

namespace MusicPlayer
{
    public partial class App : Application
    {
        // 进程的 AppUserModelID：必须与开始菜单快捷方式里的 System.AppUserModel.ID 一致，
        // shell 才能把进程与"应用"关联起来，从而解析出显示名与图标。
        // 采用文档约定的 CompanyName.ProductName 形式。
        internal const string AppUserModelId = "LyricFlow.MusicPlayer";
        // 媒体卡片/任务栏上显示的应用名（= 开始菜单快捷方式的名字）
        private const string AppDisplayName = "LyricFlow";

        // 快捷方式的 System.AppUserModel.ID 属性键（PKEY_AppUserModelId）：
        // fmtid {9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3}, pid 5
        private static readonly PROPERTYKEY PKEY_AppUserModelId = new()
        {
            fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
            pid = 5
        };

        [DllImport("shell32.dll", SetLastError = true)]
        private static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SW_RESTORE = 9;
        private const string SingleInstanceId = "LyricFlow.MusicPlayer.SingleInstance";
        private Mutex? _instanceMutex;

        protected override void OnStartup(StartupEventArgs e)
        {
            // 单实例：同时启动两个进程会把 session/ui-state/playlists 等 JSON 互相覆盖。
            if (!TryAcquireSingleInstance())
            {
                ActivateExistingInstance();
                Shutdown();
                return;
            }

            InstallGlobalExceptionHandlers();

            try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); }
            catch { /* non-fatal */ }
            RegisterAppIdentity();
            base.OnStartup(e);
        }

        /// <summary>命名互斥量；已存在同名实例时返回 false。</summary>
        private bool TryAcquireSingleInstance()
        {
            try
            {
                _instanceMutex = new Mutex(true, SingleInstanceId, out bool createdNew);
                return createdNew;
            }
            catch { return true; /* 无法创建互斥量时不要阻止启动 */ }
        }

        /// <summary>把已有实例的主窗口还原并前置。</summary>
        private static void ActivateExistingInstance()
        {
            try
            {
                string? exe = Environment.ProcessPath;
                if (exe == null) return;
                string name = Path.GetFileNameWithoutExtension(exe);
                foreach (var p in Process.GetProcessesByName(name))
                {
                    if (p.MainWindowHandle != IntPtr.Zero)
                    {
                        ShowWindow(p.MainWindowHandle, SW_RESTORE);
                        SetForegroundWindow(p.MainWindowHandle);
                        break;
                    }
                }
            }
            catch { /* 激活失败时静默退出新实例 */ }
        }

        /// <summary>
        /// 兜底异常处理：所有未捕获异常都写入 diag.log，UI 线程异常还会询问用户是否继续，
        /// 避免"闪现退、无现场"。
        /// </summary>
        private void InstallGlobalExceptionHandlers()
        {
            DispatcherUnhandledException += (_, args) =>
            {
                DiagLog.Log("Crash", "UI exception: " + args.Exception);
                try
                {
                    var r = MessageBox.Show(
                        "程序遇到未处理的错误：\n" + args.Exception.Message + "\n\n是否继续运行？（选择否则退出）",
                        AppDisplayName, MessageBoxButton.YesNo, MessageBoxImage.Error);
                    if (r == MessageBoxResult.Yes) args.Handled = true;
                }
                catch { /* 弹窗失败则按未处理继续 */ }
            };

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                DiagLog.Log("Crash", "unhandled exception: " + args.ExceptionObject);

            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                DiagLog.Log("Crash", "unobserved task exception: " + args.Exception);
                args.SetObserved();
            };
        }

        /// <summary>
        /// 未打包（绿色）应用需要把"应用身份"登记到两个地方，shell 才能解析出显示名与图标：
        /// 1) HKCU\Software\Classes\AppUserModelId\&lt;AUMID&gt; 下的 DisplayName / IconUri；
        /// 2) 开始菜单快捷方式里的 System.AppUserModel.ID 属性（与进程 AUMID 一致）。
        /// 只做第 1 步时，Win11 媒体卡片仍会显示为空白（缺名称与图标）。
        /// </summary>
        private void RegisterAppIdentity()
        {
            try
            {
                string? iconPath = ExtractAppIcon();
                using var key = Registry.CurrentUser.CreateSubKey(
                    @"Software\Classes\AppUserModelId\" + AppUserModelId);
                if (key != null)
                {
                    key.SetValue("DisplayName", AppDisplayName, RegistryValueKind.String);
                    if (iconPath != null)
                        key.SetValue("IconUri", iconPath, RegistryValueKind.String);
                }
            }
            catch { /* 登记失败不影响播放 */ }

            EnsureStartMenuShortcut();
        }

        /// <summary>
        /// 在开始菜单建立（或修复）指向本程序的快捷方式，并写入 System.AppUserModel.ID。
        /// 这是未打包应用被 shell 识别为"一个应用"的标准做法（本机其它桌面应用亦如此）。
        /// 每次启动都重建，以便绿色版被移动后自动指向新路径。
        /// </summary>
        private void EnsureStartMenuShortcut()
        {
            try
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;

                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Windows\Start Menu\Programs");
                Directory.CreateDirectory(dir);
                string lnk = Path.Combine(dir, AppDisplayName + ".lnk");

                var link = (IShellLinkW)new ShellLink();
                link.SetPath(exe);
                link.SetWorkingDirectory(Path.GetDirectoryName(exe) ?? "");
                link.SetIconLocation(exe, 0);
                link.SetDescription(AppDisplayName);

                // 关键：写入 AUMID 属性，让 shell 把该快捷方式与进程关联成同一个应用
                var pv = new PropVariant
                {
                    vt = 31, // VT_LPWSTR
                    p = Marshal.StringToCoTaskMemUni(AppUserModelId)
                };
                try
                {
                    var key = PKEY_AppUserModelId;
                    var store = (IPropertyStore)link;
                    store.SetValue(ref key, ref pv);
                    store.Commit();
                }
                finally { Marshal.FreeCoTaskMem(pv.p); }

                ((IPersistFile)link).Save(lnk, true);
            }
            catch { /* 登记失败不影响播放 */ }
        }

        /// <summary>
        /// 把内嵌的 AppIcon.ico 转成 PNG 释放到 %LocalAppData%\LyricFlow 下并返回路径。
        /// 绿色版可能被移动，用固定路径登记 IconUri 才能长期有效；shell 的 IconUri
        /// 按惯例使用 PNG（本机其它应用的登记项亦如此）。
        /// </summary>
        private string? ExtractAppIcon()
        {
            try
            {
                var res = GetResourceStream(new Uri("AppIcon.ico", UriKind.Relative));
                if (res == null) return null;
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricFlow");
                Directory.CreateDirectory(dir);
                string target = Path.Combine(dir, "AppIcon.png");
                if (File.Exists(target) && new FileInfo(target).Length > 0) return target;

                using var src = res.Stream;
                using var icoStream = new MemoryStream();
                src.CopyTo(icoStream);
                icoStream.Position = 0;

                // 取 ico 中最大的一帧（通常是 256×256），重新编码为 PNG
                var decoder = new IconBitmapDecoder(icoStream,
                    BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(frame));
                using var dst = File.Create(target);
                encoder.Save(dst);

                return target;
            }
            catch { return null; }
        }
    }

    /// <summary>bool? 取反：true -> false, false -> true（用于 IsEnabled 绑定）</summary>
    public sealed class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool b = value is bool bl && bl;
            return !b;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool b = value is bool bl && bl;
            return !b;
        }
    }

    /// <summary>bool -> Visibility 取反：true -> Collapsed, false -> Visible</summary>
    public sealed class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool b = value is bool bl && bl;
            return b ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is Visibility v && v != Visibility.Visible;
        }
    }

    /// <summary>0–1 比例 ↔ 0–100 百分数（用于滑块按百分比显示/绑定）。</summary>
    public sealed class PercentConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double d = value is double dv ? dv : 0;
            return Math.Round(d * 100);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double d = value is double dv ? dv : 0;
            return d / 100.0;
        }
    }

    /// <summary>把 0–1 的不透明度转换成 0–100 的“透明度百分比”：数值越大越透明。</summary>
    public sealed class InversePercentConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double d = value is double dv ? dv : 1;
            return Math.Round((1 - d) * 100);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double d = value is double dv ? dv : 0;
            return 1 - d / 100.0;
        }
    }

    /// <summary>判断字符串是否包含失败/无版权/无法等关键词，返回 bool（用于状态文本着色）。</summary>
    public sealed class ContainsFailConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is string s && !string.IsNullOrWhiteSpace(s))
            {
                return s.IndexOf("失败", StringComparison.Ordinal) >= 0
                    || s.IndexOf("无版权", StringComparison.Ordinal) >= 0
                    || s.IndexOf("无法", StringComparison.Ordinal) >= 0
                    || s.IndexOf("异常", StringComparison.Ordinal) >= 0
                    || s.IndexOf("错误", StringComparison.Ordinal) >= 0;
            }
            return false;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => false;
    }

    // ---- Shell 快捷方式 COM 互操作 ----
    // 未打包应用要让 shell 识别"应用身份"，需在开始菜单快捷方式里写入
    // System.AppUserModel.ID 属性。ShellLink 组件同时实现了 IShellLinkW 与
    // IPropertyStore，因此可先按其接口设置链接目标，再 cast 成属性存储写入该键。

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    internal class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, Guid("0000010b-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PROPERTYKEY pkey);
        void GetValue(ref PROPERTYKEY key, out PropVariant pv);
        void SetValue(ref PROPERTYKEY key, ref PropVariant pv);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    /// <summary>PROPVARIANT 的最小可用布局：仅需 vt 与指针字段即可写入 VT_LPWSTR。</summary>
    [StructLayout(LayoutKind.Explicit)]
    internal struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(2)] public ushort wReserved1;
        [FieldOffset(4)] public ushort wReserved2;
        [FieldOffset(6)] public ushort wReserved3;
        [FieldOffset(8)] public IntPtr p;
    }
}
