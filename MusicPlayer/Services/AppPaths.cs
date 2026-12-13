using System;
using System.IO;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 应用数据的唯一路径入口。
    /// 历史原因数据曾分散在 %LOCALAPPDATA%\MusicPlayer 与 %LOCALAPPDATA%\LyricFlow 两处，
    /// 现在统一到 LyricFlow；启动时把旧目录里的配置与小规模数据迁移过来（缓存缺失会重建）。
    /// </summary>
    internal static class AppPaths
    {
        private static readonly string LocalAppData =
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        /// <summary>当前数据根目录：%LOCALAPPDATA%\LyricFlow。</summary>
        public static string Root { get; } = Path.Combine(LocalAppData, "LyricFlow");

        /// <summary>0.8.x 及更早版本使用的旧目录：%LOCALAPPDATA%\MusicPlayer。</summary>
        public static string LegacyRoot { get; } = Path.Combine(LocalAppData, "MusicPlayer");

        /// <summary>根目录下的文件路径。</summary>
        public static string FilePath(string fileName) => Path.Combine(Root, fileName);

        /// <summary>根目录下的子目录路径。</summary>
        public static string DirPath(string dirName) => Path.Combine(Root, dirName);

        public static void EnsureRoot()
        {
            try { Directory.CreateDirectory(Root); }
            catch (Exception ex) { DiagLog.Log("Paths", "create root failed: " + ex.Message); }
        }

        /// <summary>
        /// 一次性把旧目录的数据迁移到新目录：目标已存在则跳过（幂等）。
        /// 目录优先整体移动（同盘瞬间完成），失败再逐文件复制；任何一项失败都不阻断启动。
        /// </summary>
        public static void MigrateLegacyData()
        {
            try
            {
                if (!Directory.Exists(LegacyRoot)) return;
                EnsureRoot();

                string[] files =
                {
                    "ui-state.json",
                    "session.json",
                    "network-tracks.json",
                    "search-backends.json",
                    "agreement-accepted.txt",
                    "resolved-urls.bin"
                };
                foreach (var name in files)
                {
                    try
                    {
                        var src = Path.Combine(LegacyRoot, name);
                        var dst = Path.Combine(Root, name);
                        if (!System.IO.File.Exists(src) || System.IO.File.Exists(dst)) continue;
                        System.IO.File.Move(src, dst);
                    }
                    catch (Exception ex)
                    {
                        DiagLog.Log("Paths", $"migrate {name} failed: {ex.Message}");
                    }
                }

                string[] dirs = { "sources", "extensions", "covers", "thumbs" };
                foreach (var name in dirs)
                {
                    try
                    {
                        var src = Path.Combine(LegacyRoot, name);
                        var dst = Path.Combine(Root, name);
                        if (!Directory.Exists(src) || Directory.Exists(dst)) continue;
                        Directory.Move(src, dst);
                    }
                    catch (Exception ex)
                    {
                        DiagLog.Log("Paths", $"migrate {name}/ failed: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                DiagLog.Log("Paths", "migration failed: " + ex.Message);
            }
        }
    }
}
