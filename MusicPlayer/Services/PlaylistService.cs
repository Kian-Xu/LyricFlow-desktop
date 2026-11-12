using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MusicPlayer.Models;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 歌单的持久化管理：读写 %LOCALAPPDATA%\LyricFlow\playlists.json。
    /// 歌单保存名称、关联文件夹路径、曲目路径列表，启动时由 MainViewModel 重新扫描。
    /// 写入走临时文件 + 原子替换，并保留一份 .bak；读取失败时保留损坏文件现场再尝试备份，
    /// 避免"半截 JSON → 读成空列表 → 回写空列表"造成歌单永久丢失。
    /// </summary>
    public sealed class PlaylistService
    {
        private static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LyricFlow");
        private static readonly string DataFile = Path.Combine(DataDir, "playlists.json");
        private static readonly string FoldersFile = Path.Combine(DataDir, "folders.json");

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = null
        };

        public List<Playlist> LoadAll() => LoadList<Playlist>(DataFile, "playlists");

        public void SaveAll(IEnumerable<Playlist> playlists)
        {
            try
            {
                AtomicFile.WriteAllText(DataFile, JsonSerializer.Serialize(playlists, JsonOpts));
            }
            catch (Exception ex)
            {
                DiagLog.Log("Store", "save playlists failed: " + ex.Message);
            }
        }

        /// <summary>加载上次保存的"已添加文件夹"列表。</summary>
        public List<string> LoadFolders() => LoadList<string>(FoldersFile, "folders");

        /// <summary>持久化"已添加文件夹"列表。</summary>
        public void SaveFolders(IEnumerable<string> folders)
        {
            try
            {
                AtomicFile.WriteAllText(FoldersFile, JsonSerializer.Serialize(folders, JsonOpts));
            }
            catch (Exception ex)
            {
                DiagLog.Log("Store", "save folders failed: " + ex.Message);
            }
        }

        /// <summary>读主文件；失败则保留损坏现场并回退到 .bak，最后才返回空列表。</summary>
        private static List<T> LoadList<T>(string path, string label)
        {
            var primary = TryRead<List<T>>(path);
            if (primary != null) return primary;

            if (File.Exists(path))
            {
                try
                {
                    File.Copy(path, $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmss}", overwrite: false);
                }
                catch { /* 保留现场失败不阻断恢复 */ }
                DiagLog.Log("Store", $"{label}: unreadable, preserved a copy and trying backup");
            }

            var backup = TryRead<List<T>>(path + ".bak");
            if (backup != null)
            {
                DiagLog.Log("Store", $"{label}: recovered from backup");
                return backup;
            }
            return new List<T>();
        }

        private static T? TryRead<T>(string path) where T : class
        {
            try
            {
                if (!File.Exists(path)) return null;
                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return null;
                return JsonSerializer.Deserialize<T>(json, JsonOpts);
            }
            catch (Exception ex)
            {
                DiagLog.Log("Store", $"read {Path.GetFileName(path)} failed: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// 小型原子写工具：先写 .tmp，再把旧文件备份成 .bak，最后原子替换。
    /// 断电/崩溃时主文件要么是旧的完整内容、要么是新的完整内容，不会留下半截 JSON。
    /// </summary>
    internal static class AtomicFile
    {
        public static void WriteAllText(string path, string content)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tmp = path + ".tmp";
            File.WriteAllText(tmp, content);
            if (File.Exists(path))
            {
                try { File.Copy(path, path + ".bak", overwrite: true); } catch { /* 备份失败不阻断写入 */ }
                File.Move(tmp, path, overwrite: true);
            }
            else
            {
                File.Move(tmp, path);
            }
        }
    }
}
