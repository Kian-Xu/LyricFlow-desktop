using System;
using System.IO;

namespace MusicPlayer.Services.Wallpaper
{
    /// <summary>壁纸相关目录布局，统一收口在这里，避免各处拼路径。</summary>
    internal static class WallpaperPaths
    {
        public static string Root { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusicPlayer", "wallpaper");

        /// <summary>当前生效壁纸包的解压目录（虚拟主机映射到这里）。</summary>
        public static string CurrentDir => Path.Combine(Root, "current");

        /// <summary>解压过程中的暂存目录，完成后原子替换到 CurrentDir。</summary>
        public static string StagingDir => Path.Combine(Root, "current.staging");

        /// <summary>用户导入的外置壁纸包原始文件存放位置。</summary>
        public static string PackagesDir => Path.Combine(Root, "packages");

        /// <summary>WebView2 用户数据目录，与主程序隔离，避免互相影响。</summary>
        public static string WebViewDataDir => Path.Combine(Root, "webview");

        /// <summary>内置包版本戳，用于判断是否需要重新解压。</summary>
        public static string BuiltinStampFile => Path.Combine(Root, "builtin.version");

        public static void EnsureDirectories()
        {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(CurrentDir);
            Directory.CreateDirectory(PackagesDir);
            Directory.CreateDirectory(WebViewDataDir);
        }
    }
}
