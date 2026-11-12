using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 模块 J：自定义音源持久化（JSON 存储）。
    /// - 源脚本原文 + 元数据 + 启用状态 + 平台快照持久化到 %LocalAppData%\MusicPlayer\sources\
    /// - 启动时自动重新加载所有已启用源（沙箱运行时对象仍在内存，按 Id 重建）
    /// </summary>
    internal sealed class SourceRepository
    {
        private static readonly string StoreDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusicPlayer", "sources");
        private static readonly string ScriptsDir = Path.Combine(StoreDir, "scripts");
        private static readonly string IndexPath = Path.Combine(StoreDir, "index.json");

        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

        /// <summary>持久化记录（与 MusicSourceInfo 对应的存储形态）</summary>
        public sealed class StoredSource
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string Author { get; set; } = "";
            public string Version { get; set; } = "";
            public string Description { get; set; } = "";
            public string Homepage { get; set; } = "";
            public string OriginalPath { get; set; } = "";   // 导入来源（本地路径或 URL）
            public string OriginalUrl { get; set; } = "";
            public bool Enabled { get; set; } = true;
            public string ScriptFile { get; set; } = "";     // scripts/{id}.js
            public string ImportTime { get; set; } = "";
            public Dictionary<string, string> SourceMetadata { get; set; } = new();
        }

        public SourceRepository()
        {
            try { Directory.CreateDirectory(ScriptsDir); } catch { /* ignore */ }
        }

        public List<StoredSource> LoadAll()
        {
            try
            {
                if (!File.Exists(IndexPath)) return new List<StoredSource>();
                var json = File.ReadAllText(IndexPath);
                return JsonSerializer.Deserialize<List<StoredSource>>(json) ?? new List<StoredSource>();
            }
            catch { return new List<StoredSource>(); }
        }

        public string? ReadCode(StoredSource s)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(s.ScriptFile)) return null;
                var p = Path.Combine(ScriptsDir, s.ScriptFile);
                return File.Exists(p) ? File.ReadAllText(p) : null;
            }
            catch { return null; }
        }

        /// <summary>保存/更新一个源（写脚本文件 + 更新索引）</summary>
        public void Save(MusicSourceInfo info, string code, string? originalUrl = null)
        {
            try
            {
                var fileName = $"{info.Id}.js";
                File.WriteAllText(Path.Combine(ScriptsDir, fileName), code);

                var list = LoadAll();
                var existing = list.FirstOrDefault(x => x.Id == info.Id);
                if (existing == null)
                {
                    existing = new StoredSource { Id = info.Id, ImportTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
                    list.Add(existing);
                }
                existing.Name = info.Name;
                existing.Author = info.Author;
                existing.Version = info.Version;
                existing.Description = info.Description;
                existing.Homepage = info.Homepage;
                existing.OriginalPath = info.SourceFilePath;
                existing.OriginalUrl = originalUrl ?? existing.OriginalUrl;
                existing.Enabled = info.Enabled;
                existing.ScriptFile = fileName;
                existing.SourceMetadata = new Dictionary<string, string>(info.SourceMetadata, StringComparer.OrdinalIgnoreCase);
                File.WriteAllText(IndexPath, JsonSerializer.Serialize(list, JsonOpts));
            }
            catch (Exception ex)
            {
                DiagLog.Log("LxRepo", $"Save failed for {info.Name}: {ex.Message}");
            }
        }

        public void SetEnabled(string id, bool enabled)
        {
            try
            {
                var list = LoadAll();
                var s = list.FirstOrDefault(x => x.Id == id);
                if (s == null) return;
                s.Enabled = enabled;
                File.WriteAllText(IndexPath, JsonSerializer.Serialize(list, JsonOpts));
            }
            catch { /* ignore */ }
        }

        /// <summary>RemoveSource 时同时清持久化（脚本文件 + 索引记录）</summary>
        public void Remove(string id)
        {
            try
            {
                var list = LoadAll();
                var s = list.FirstOrDefault(x => x.Id == id);
                if (s != null)
                {
                    list.Remove(s);
                    File.WriteAllText(IndexPath, JsonSerializer.Serialize(list, JsonOpts));
                    if (!string.IsNullOrWhiteSpace(s.ScriptFile))
                    {
                        var p = Path.Combine(ScriptsDir, s.ScriptFile);
                        if (File.Exists(p)) File.Delete(p);
                    }
                }
            }
            catch (Exception ex)
            {
                DiagLog.Log("LxRepo", $"Remove failed for {id}: {ex.Message}");
            }
        }
    }
}
