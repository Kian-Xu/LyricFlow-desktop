using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 模块 F：搜索降级后 musicInfo 字段映射适配器。
    /// 公开 API / 后端 API 返回的字段名与 LX 音源脚本期望的 musicInfo 字段不一致，
    /// 若不做映射，播放时 action=musicUrl 会因缺少 songmid/hash/albumId 等字段而失败。
    /// 输出统一 musicInfo：在原始 RawMusicInfo 基础上补齐标准字段（保留原始字段，避免破坏脚本依赖）。
    /// </summary>
    internal static class LxMusicInfoAdapter
    {
        /// <summary>
        /// 对一批搜索结果统一应用适配（在 ParseSearchResult / ParseBackendSearchJson / 公开 API 构建后调用）。
        /// </summary>
        public static void Apply(List<OnlineMusicItem> items)
        {
            if (items == null) return;
            foreach (var item in items)
            {
                try
                {
                    var merged = Build(item.SourceKey, item);
                    if (merged != null) item.RawMusicInfo = merged;
                }
                catch { /* 单条失败不影响整体 */ }
            }
        }

        /// <summary>构建统一 musicInfo：原始字段 + 平台标准字段（标准字段优先，保证脚本关键字段存在）</summary>
        public static Dictionary<string, object?> Build(string sourceKey, OnlineMusicItem item)
        {
            var raw = item.RawMusicInfo as IDictionary<string, object>;
            var dict = raw == null
                ? new Dictionary<string, object?>(StringComparer.Ordinal)
                : raw.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal);

            switch (sourceKey)
            {
                case "wy":
                    SetIfNotEmpty(dict, "id", GetStr(raw, "id", "songId", "musicId") ?? item.MusicId);
                    SetIfNotEmpty(dict, "songmid", GetStr(raw, "id", "songId", "musicId") ?? item.MusicId);
                    SetIfNotEmpty(dict, "hash", GetStr(raw, "hash"));
                    SetIfNotEmpty(dict, "albumId", GetStr(raw, "albumId") ?? GetNested(raw, "album.id") ?? GetNumAsStr(raw, "album.id", "albumId"));
                    SetIfNotEmpty(dict, "albumName", GetStr(raw, "albumName") ?? GetNested(raw, "album.name") ?? item.Album);
                    SetIfNotEmpty(dict, "name", GetStr(raw, "name", "songName", "title") ?? item.Title);
                    SetIfNotEmpty(dict, "singer", GetSinger(raw, "singer", "artists", "artist") ?? item.Artist);
                    SetIfNotEmpty(dict, "interval", GetNumAsStr(raw, "interval", "duration") ?? (item.DurationSeconds > 0 ? item.DurationSeconds.ToString() : null));
                    break;

                case "tx":
                    SetIfNotEmpty(dict, "songmid", GetStr(raw, "songmid", "mid", "songId", "id") ?? item.MusicId);
                    SetIfNotEmpty(dict, "albumId", GetStr(raw, "albumId", "albumMid") ?? GetNested(raw, "album.mid") ?? GetNested(raw, "album.id"));
                    SetIfNotEmpty(dict, "id", GetStr(raw, "songid", "songId", "id") ?? GetStr(raw, "songmid"));
                    SetIfNotEmpty(dict, "albumName", GetStr(raw, "albumName", "albumname") ?? GetNested(raw, "album.name") ?? item.Album);
                    SetIfNotEmpty(dict, "name", GetStr(raw, "songname", "name", "songName") ?? item.Title);
                    SetIfNotEmpty(dict, "singer", GetSinger(raw, "singer", "singerName", "artists") ?? item.Artist);
                    SetIfNotEmpty(dict, "interval", GetNumAsStr(raw, "interval", "duration") ?? (item.DurationSeconds > 0 ? item.DurationSeconds.ToString() : null));
                    break;

                case "kg":
                    SetIfNotEmpty(dict, "hash", GetStr(raw, "hash", "hashlower", "320hash", "Hash") ?? item.MusicId);
                    SetIfNotEmpty(dict, "albumId", GetStr(raw, "albumId", "album_id") ?? GetNumAsStr(raw, "albumId", "album_id"));
                    SetIfNotEmpty(dict, "id", GetStr(raw, "album_audio_id", "audioId", "id", "musicId", "albumId") ?? item.MusicId);
                    SetIfNotEmpty(dict, "albumName", GetStr(raw, "album_name", "albumName", "album") ?? item.Album);
                    SetIfNotEmpty(dict, "name", GetStr(raw, "songname", "name", "oriSongName", "songName") ?? item.Title);
                    SetIfNotEmpty(dict, "singer", GetSinger(raw, "singername", "singer", "tagName") ?? item.Artist);
                    SetIfNotEmpty(dict, "interval", GetNumAsStr(raw, "duration", "interval") ?? (item.DurationSeconds > 0 ? item.DurationSeconds.ToString() : null));
                    break;

                case "kw":
                    SetIfNotEmpty(dict, "songmid", GetStr(raw, "musicrid", "rid", "id") ?? item.MusicId);
                    SetIfNotEmpty(dict, "id", GetStr(raw, "rid", "musicrid", "id") ?? item.MusicId);
                    SetIfNotEmpty(dict, "rid", GetStr(raw, "rid", "musicrid") ?? item.MusicId);
                    SetIfNotEmpty(dict, "albumId", GetStr(raw, "albumId", "albumid", "album") ?? GetNumAsStr(raw, "albumId", "albumid"));
                    SetIfNotEmpty(dict, "albumName", GetStr(raw, "album", "albumName") ?? item.Album);
                    SetIfNotEmpty(dict, "name", GetStr(raw, "name", "SONGNAME", "songName", "songname") ?? item.Title);
                    SetIfNotEmpty(dict, "singer", GetSinger(raw, "artist", "ARTIST", "singer") ?? item.Artist);
                    SetIfNotEmpty(dict, "interval", GetNumAsStr(raw, "duration", "DURATION", "interval") ?? (item.DurationSeconds > 0 ? item.DurationSeconds.ToString() : null));
                    break;

                case "mg":
                    SetIfNotEmpty(dict, "id", GetStr(raw, "id", "copyrightId", "songId", "contentId") ?? item.MusicId);
                    SetIfNotEmpty(dict, "albumId", GetStr(raw, "albumId", "album", "albumName") ?? item.Album);
                    SetIfNotEmpty(dict, "albumName", GetStr(raw, "albumName", "album") ?? item.Album);
                    SetIfNotEmpty(dict, "name", GetStr(raw, "name", "songName", "title") ?? item.Title);
                    SetIfNotEmpty(dict, "singer", GetSinger(raw, "singer", "artistName", "artists", "artist") ?? item.Artist);
                    SetIfNotEmpty(dict, "interval", GetNumAsStr(raw, "duration", "interval") ?? (item.DurationSeconds > 0 ? item.DurationSeconds.ToString() : null));
                    break;
            }
            return dict;
        }

        // ---------------- helpers ----------------

        private static void SetIfNotEmpty(Dictionary<string, object?> dict, string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            // 标准字段优先：已有同名字段但值为空对象/空串时也覆盖
            dict[key] = value;
        }

        /// <summary>从原始字典按候选键取字符串（大小写不敏感回退）</summary>
        private static string? GetStr(IDictionary<string, object>? raw, params string[] keys)
        {
            if (raw == null) return null;
            foreach (var k in keys)
            {
                if (raw.TryGetValue(k, out var v) && v != null)
                {
                    var s = Convert.ToString(v)?.Trim();
                    if (!string.IsNullOrWhiteSpace(s)) return s;
                }
            }
            return null;
        }

        /// <summary>支持点路径的取值（如 album.id），中间值可以是字典或 JsonElement</summary>
        private static string? GetNested(IDictionary<string, object>? raw, string path)
        {
            if (raw == null) return null;
            object? cur = raw;
            foreach (var part in path.Split('.'))
            {
                if (cur is IDictionary<string, object> d)
                {
                    if (!d.TryGetValue(part, out var next) && !TryCaseInsensitive(d, part, out next)) return null;
                    cur = next;
                }
                else return null;
            }
            var s = Convert.ToString(cur)?.Trim();
            // album.id 之类取到的可能是对象名（如 "[object Object]"）则视为无效
            if (string.IsNullOrWhiteSpace(s) || s!.StartsWith("[object")) return null;
            return s;
        }

        private static bool TryCaseInsensitive(IDictionary<string, object> d, string key, out object? v)
        {
            foreach (var kv in d)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    v = kv.Value;
                    return true;
                }
            }
            v = null;
            return false;
        }

        /// <summary>数字字段转字符串（避免 id 之类被 JSON 反序列化为 long 而被 GetStr 误判）</summary>
        private static string? GetNumAsStr(IDictionary<string, object>? raw, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (raw == null || !raw.TryGetValue(k, out var v) || v == null) continue;
                if (v is short or int or long or float or double or decimal)
                {
                    var s = Convert.ToString(v);
                    if (!string.IsNullOrWhiteSpace(s) && s != "0") return s;
                }
            }
            return null;
        }

        /// <summary>歌手字段兼容字符串与对象数组（[{name:...}]）</summary>
        private static string? GetSinger(IDictionary<string, object>? raw, params string[] keys)
        {
            if (raw == null) return null;
            foreach (var k in keys)
            {
                if (!raw.TryGetValue(k, out var v) || v == null) continue;
                if (v is string s && !string.IsNullOrWhiteSpace(s)) return s;
                if (v is IEnumerable list and not IDictionary<string, object>)
                {
                    var names = new List<string>();
                    foreach (var e in list)
                    {
                        if (e is string es && !string.IsNullOrWhiteSpace(es)) { names.Add(es); continue; }
                        if (e is IDictionary<string, object> ed)
                        {
                            var n = GetStr(ed, "name", "artistName", "title");
                            if (!string.IsNullOrWhiteSpace(n)) names.Add(n!);
                        }
                    }
                    if (names.Count > 0) return string.Join(" / ", names);
                }
                if (v is IDictionary<string, object> single)
                {
                    var n2 = GetStr(single, "name", "artistName");
                    if (!string.IsNullOrWhiteSpace(n2)) return n2;
                }
            }
            return null;
        }
    }
}
