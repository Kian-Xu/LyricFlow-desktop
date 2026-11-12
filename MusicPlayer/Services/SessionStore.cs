using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 播放会话持久化：记住上次关闭前的播放列表与当前曲目，
    /// 下次启动时恢复（不自动播放）。
    /// 存储位置：%LocalAppData%\MusicPlayer\session.json
    /// </summary>
    public static class SessionStore
    {
        private static string StoreDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusicPlayer");
        private static string StorePath => Path.Combine(StoreDir, "session.json");

        /// <summary>队列中的一首歌（本地/网络两种形态的并集，按 Kind 区分）。</summary>
        public sealed class TrackItem
        {
            /// <summary>"local" 或 "online"。</summary>
            public string Kind { get; set; } = "local";
            /// <summary>曲目唯一键：本地为文件路径，网络为 online://… </summary>
            public string Path { get; set; } = "";
            public string Title { get; set; } = "";
            public string Artist { get; set; } = "";
            public string Album { get; set; } = "";
            public int DurationSeconds { get; set; }
            /// <summary>本地曲目的 .lrc 路径。</summary>
            public string? LyricPath { get; set; }

            // 网络曲目字段
            public string SourceId { get; set; } = "";
            public string SourceKey { get; set; } = "";
            public string MusicId { get; set; } = "";
            public string Quality { get; set; } = "128k";
            public string PicUrl { get; set; } = "";
            public string LyricUrl { get; set; } = "";
            public string? MusicInfoJson { get; set; }
        }

        public sealed class State
        {
            public List<TrackItem> Queue { get; set; } = new();
            /// <summary>当前曲目的 <see cref="TrackItem.Path"/>。</summary>
            public string? CurrentPath { get; set; }
            /// <summary>播放队列来源标识（用于插播覆盖提示判断）。</summary>
            public string? QueueSourceKey { get; set; }
        }

        public static State? Load()
        {
            try
            {
                if (!File.Exists(StorePath)) return null;
                var json = File.ReadAllText(StorePath);
                var state = JsonSerializer.Deserialize<State>(json);
                return state is { Queue.Count: > 0 } ? state : null;
            }
            catch (Exception ex)
            {
                DiagLog.Log("Session", "load failed: " + ex.Message);
                return null;
            }
        }

        public static void Save(State state)
        {
            try
            {
                Directory.CreateDirectory(StoreDir);
                // 先写临时文件再替换，避免中途退出留下半截 JSON
                var tmp = StorePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(state));
                if (File.Exists(StorePath)) File.Delete(StorePath);
                File.Move(tmp, StorePath);
            }
            catch (Exception ex)
            {
                DiagLog.Log("Session", "save failed: " + ex.Message);
            }
        }
    }
}
