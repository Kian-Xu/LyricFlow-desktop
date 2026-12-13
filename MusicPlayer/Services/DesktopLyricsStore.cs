using System;
using System.IO;
using System.Text.Json;

namespace MusicPlayer.Services
{
    /// <summary>桌面歌词的全局状态（不按歌曲）：开关、锁定、字号与窗口位置。</summary>
    public sealed class DesktopLyricsState
    {
        public bool Enabled { get; set; }
        public bool Locked { get; set; }
        public double FontSize { get; set; } = 42;
        public double Left { get; set; } = double.NaN;
        public double Top { get; set; } = double.NaN;
        public double Width { get; set; } = 1000;
        public double Height { get; set; } = 170;
    }

    /// <summary>
    /// 桌面歌词状态持久化：%LOCALAPPDATA%\LyricFlow\desktop_lyrics.json。
    /// 全部是全局设置（桌面歌词只保留一个窗口位置），读写失败不影响播放。
    /// </summary>
    public static class DesktopLyricsStore
    {
        private static readonly string FilePath = AppPaths.FilePath("desktop_lyrics.json");

        private static readonly object Gate = new();

        public static DesktopLyricsState State { get; } = Load();

        public static void Save()
        {
            lock (Gate)
            {
                try
                {
                    AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(State));
                }
                catch { /* 持久化失败不影响功能 */ }
            }
        }

        private static DesktopLyricsState Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new DesktopLyricsState();
                var json = File.ReadAllText(FilePath);
                if (string.IsNullOrWhiteSpace(json)) return new DesktopLyricsState();
                return JsonSerializer.Deserialize<DesktopLyricsState>(json) ?? new DesktopLyricsState();
            }
            catch { return new DesktopLyricsState(); }
        }
    }
}
