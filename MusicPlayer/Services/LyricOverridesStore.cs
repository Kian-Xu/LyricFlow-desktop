using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MusicPlayer.Services
{
    /// <summary>单曲歌词覆盖项：显示延迟（秒，正=推迟，负=提前）、歌词来源与手动搜索后固定的歌词。</summary>
    public sealed class LyricOverride
    {
        public double Delay { get; set; }
        /// <summary>LyricsSourceMode 名称；null/空表示跟随全局设置。</summary>
        public string? Source { get; set; }
        /// <summary>通过「重新搜索歌词」应用的歌词原文（TTML 或 LRC）。</summary>
        public string? ManualLyrics { get; set; }
        /// <summary>ManualLyrics 的格式："TTML" / "LRC"。</summary>
        public string? ManualLyricsFormat { get; set; }
        public string? ManualLyricsTitle { get; set; }
        public string? ManualLyricsArtist { get; set; }
        public string? ManualLyricsAlbum { get; set; }
    }

    /// <summary>
    /// 单曲歌词设置（显示延迟、歌词来源）的持久化存储：
    /// %LOCALAPPDATA%\LyricFlow\lyric_overrides.json，以曲目唯一键（Track.Path）为键。
    /// 读写都吞掉异常，缓存/权限问题不影响播放。
    /// </summary>
    public static class LyricOverridesStore
    {
        private static readonly string FilePath = AppPaths.FilePath("lyric_overrides.json");

        private static readonly object Gate = new();
        private static Dictionary<string, LyricOverride>? _map;

        /// <summary>读取某曲目的覆盖项；没有返回 null。</summary>
        public static LyricOverride? Get(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            lock (Gate)
            {
                EnsureLoaded();
                return _map!.TryGetValue(key, out var v) ? v : null;
            }
        }

        /// <summary>写入/删除某曲目的覆盖项；两项都是默认值时删除该条目。</summary>
        public static void Set(string key, LyricOverride value)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (Gate)
            {
                EnsureLoaded();
                if (IsDefault(value)) _map!.Remove(key);
                else _map![key] = value;
                Save();
            }
        }

        private static bool IsDefault(LyricOverride v) =>
            Math.Abs(v.Delay) < 1e-9 && string.IsNullOrEmpty(v.Source) &&
            string.IsNullOrEmpty(v.ManualLyrics);

        private static void EnsureLoaded()
        {
            if (_map != null) return;
            _map = new Dictionary<string, LyricOverride>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(FilePath)) return;
                var json = File.ReadAllText(FilePath);
                if (string.IsNullOrWhiteSpace(json)) return;
                var data = JsonSerializer.Deserialize<Dictionary<string, LyricOverride>>(json);
                if (data != null) _map = data;
            }
            catch { /* 文件损坏/无权限：当作没有覆盖项 */ }
        }

        private static void Save()
        {
            try
            {
                AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(_map));
            }
            catch { /* 写失败不影响播放 */ }
        }
    }
}
