using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 网络歌曲列表持久化：保存已加入"网络歌曲"分页的曲目（播放过的在线歌曲），
    /// 下次启动时恢复到歌曲列表。存储位置：%LocalAppData%\MusicPlayer\network-tracks.json
    /// </summary>
    public static class NetworkTracksStore
    {
        private static string StoreDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicPlayer");
        private static string StorePath => Path.Combine(StoreDir, "network-tracks.json");

        public sealed class Item
        {
            public string SourceId { get; set; } = "";
            public string SourceKey { get; set; } = "";
            public string MusicId { get; set; } = "";
            public string Title { get; set; } = "";
            public string Artist { get; set; } = "";
            public string Album { get; set; } = "";
            public int DurationSeconds { get; set; }
            public string Quality { get; set; } = "128k";
            public string PicUrl { get; set; } = "";
            public string LyricUrl { get; set; } = "";
            /// <summary>原始 musicInfo 的 JSON 文本（恢复时反序列化为 Dictionary 交还给脚本解析真实直链）。</summary>
            public string? MusicInfoJson { get; set; }
        }

        public static List<Item>? Load()
        {
            try
            {
                if (!File.Exists(StorePath)) return null;
                var json = File.ReadAllText(StorePath);
                var items = JsonSerializer.Deserialize<List<Item>>(json);
                return items is { Count: > 0 } ? items : null;
            }
            catch (Exception ex)
            {
                DiagLog.Log("NetStore", "load failed: " + ex.Message);
                return null;
            }
        }

        public static void Save(List<Item> items)
        {
            try
            {
                Directory.CreateDirectory(StoreDir);
                // 先写临时文件再替换，避免中途退出留下半截 JSON
                var tmp = StorePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(items));
                if (File.Exists(StorePath)) File.Delete(StorePath);
                File.Move(tmp, StorePath);
            }
            catch (Exception ex)
            {
                DiagLog.Log("NetStore", "save failed: " + ex.Message);
            }
        }
    }
}
