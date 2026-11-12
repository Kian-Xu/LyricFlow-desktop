using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Services.Lx
{
    /// <summary>
    /// 搜索策略接口：LX 官方协议不含脚本侧搜索（官方用内置 musicSdk），
    /// 本播放器按「脚本声明 search 动作 → 用户自配搜索后端扩展」策略链兜底。
    /// 返回 null 表示本策略不适用，交给下一策略。
    /// 主程序不内置任何平台搜索接口与后端域名。
    /// </summary>
    internal interface ILxSearchProvider
    {
        Task<List<OnlineMusicItem>?> SearchAsync(SearchContext ctx, CancellationToken ct);
    }

    internal sealed class SearchContext
    {
        public required LxScriptRuntime Runtime;
        public required MusicSourceInfo Source;
        public required string SourceKey;
        public required string Keyword;
        public int Page = 1;
        public int Limit = 50;
    }

    /// <summary>策略 1：脚本声明了 search 动作 → 走脚本 request 事件</summary>
    internal sealed class ScriptSearchProvider : ILxSearchProvider
    {
        public async Task<List<OnlineMusicItem>?> SearchAsync(SearchContext ctx, CancellationToken ct)
        {
            var platform = ctx.Source.Platforms.FirstOrDefault(p => p.SourceKey == ctx.SourceKey);
            if (platform?.Actions.Contains(LxProtocol.ActionSearch, StringComparer.OrdinalIgnoreCase) != true)
                return null;

            var infoJson = LxJson.FromClr(new Dictionary<string, object>
            {
                ["page"] = ctx.Page, ["limit"] = ctx.Limit, ["name"] = ctx.Keyword
            });
            var result = await ctx.Runtime.EmitRequestAsync(ctx.SourceKey, LxProtocol.ActionSearch, infoJson, LxProtocol.SearchTimeout).ConfigureAwait(false);
            return result == null ? new List<OnlineMusicItem>() : LxSearchResultParser.ParseScriptResult(ctx.Source.Id, ctx.SourceKey, result);
        }
    }

    /// <summary>搜索结果 JSON 解析（脚本 search 返回 / 后端约定 API 返回，两种形态）</summary>
    internal static class LxSearchResultParser
    {
        public static List<OnlineMusicItem> ParseScriptResult(string sourceId, string sourceKey, object? result)
        {
            var list = new List<OnlineMusicItem>();
            if (result == null) return list;

            IEnumerable<IDictionary<string, object>> items = Enumerable.Empty<IDictionary<string, object>>();
            if (result is IDictionary<string, object> dict)
            {
                if (dict.TryGetValue("data", out var d)) items = AsDictArray(d);
                else if (dict.TryGetValue("list", out var l)) items = AsDictArray(l);
                else if (dict.TryGetValue("result", out var r)) items = AsDictArray(r);
                else if (dict.TryGetValue("body", out var b) && b is IDictionary<string, object> bd)
                {
                    if (bd.TryGetValue("list", out var bl)) items = AsDictArray(bl);
                    else if (bd.TryGetValue("data", out var bd2)) items = AsDictArray(bd2);
                }
            }
            else if (result is IEnumerable<object> en)
            {
                items = en.OfType<IDictionary<string, object>>();
            }

            foreach (var s in items)
            {
                // 扩展可逐项声明平台键（跨平台兜底时返回不同平台的结果），缺省沿用请求的平台
                var itemKey = ReadStr(s, "sourceKey", "sourcekey", "source");
                list.Add(new OnlineMusicItem
                {
                    SourceId = sourceId,
                    SourceKey = string.IsNullOrWhiteSpace(itemKey) ? sourceKey : itemKey,
                    MusicId = ReadStr(s, "hash", "songmid", "id", "cid", "musicId"),
                    Title = ReadStr(s, "name", "title", "songName", "songname", "musicName"),
                    Artist = ReadStr(s, "artist", "singer", "singerName", "artists"),
                    Album = ReadStr(s, "album", "albumName", "albumname", "albumId"),
                    DurationSeconds = (int)ReadNum(s, "interval", "duration", "duration_ms", "length"),
                    PicUrl = ReadStr(s, "pic", "cover", "img", "picUrl", "albumCover", "image"),
                    LyricUrl = ReadStr(s, "lrc", "lyric", "lyricUrl"),
                    AvailableQualities = ReadStrList(s, "qualities", "qualitys", "types"),
                    RawMusicInfo = s
                });
            }
            return list;
        }

        public static List<OnlineMusicItem> ParseBackendJson(string sourceId, string sourceKey, JsonElement root)
        {
            var list = new List<OnlineMusicItem>();
            JsonElement listArr = default;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array) listArr = d;
                else if (root.TryGetProperty("list", out var l) && l.ValueKind == JsonValueKind.Array) listArr = l;
                else if (root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Array) listArr = r;
                else if (root.TryGetProperty("res", out var res) && res.ValueKind == JsonValueKind.Array) listArr = res;
                else if (root.TryGetProperty("body", out var b))
                {
                    if (b.ValueKind == JsonValueKind.Array) listArr = b;
                    else if (b.ValueKind == JsonValueKind.Object)
                    {
                        if (b.TryGetProperty("list", out var bl) && bl.ValueKind == JsonValueKind.Array) listArr = bl;
                        else if (b.TryGetProperty("data", out var bd) && bd.ValueKind == JsonValueKind.Array) listArr = bd;
                    }
                }
            }
            else if (root.ValueKind == JsonValueKind.Array) listArr = root;
            if (listArr.ValueKind != JsonValueKind.Array) return list;

            foreach (var item in listArr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var raw = LxJson.FromElement(item);
                var title = JsonReadStr(item, "name", "title", "songName", "songname", "musicName");
                var artist = JsonReadStr(item, "artist", "singer", "singerName", "artists", "artistName");
                var dur = (int)JsonReadNum(item, "interval", "duration", "length", "timelen");
                if (item.TryGetProperty("duration_ms", out var dms) && dms.ValueKind == JsonValueKind.Number)
                    dur = (int)(dms.GetDouble() / 1000);

                if (string.IsNullOrWhiteSpace(artist) &&
                    (item.TryGetProperty("artists", out var arrArt) || item.TryGetProperty("singerList", out arrArt) || item.TryGetProperty("artistList", out arrArt)) &&
                    arrArt.ValueKind == JsonValueKind.Array)
                {
                    var parts = new List<string>();
                    foreach (var x in arrArt.EnumerateArray())
                    {
                        if (x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString())) parts.Add(x.GetString()!);
                        else if (x.ValueKind == JsonValueKind.Object)
                        {
                            var n = JsonReadStr(x, "name", "title", "artistName");
                            if (!string.IsNullOrWhiteSpace(n)) parts.Add(n);
                        }
                    }
                    if (parts.Count > 0) artist = string.Join(" / ", parts);
                }

                list.Add(new OnlineMusicItem
                {
                    SourceId = sourceId,
                    SourceKey = sourceKey,
                    MusicId = JsonReadStr(item, "hash", "songmid", "id", "cid", "musicId", "music_id"),
                    Title = title,
                    Artist = artist,
                    Album = JsonReadStr(item, "album", "albumName", "albumname", "album_id", "albumId"),
                    DurationSeconds = dur,
                    PicUrl = JsonReadStr(item, "img", "pic", "cover", "picUrl", "albumCover", "image", "picture", "albumpic_small", "albumpic_big", "smallPic", "bigPic"),
                    LyricUrl = JsonReadStr(item, "lrc", "lyric", "lyricUrl", "lrcUrl"),
                    AvailableQualities = JsonReadStrList(item, "qualities", "qualitys", "types", "qlist"),
                    RawMusicInfo = raw
                });
            }
            return list;
        }

        // ---- helpers ----
        private static IEnumerable<IDictionary<string, object>> AsDictArray(object? val)
        {
            if (val == null) return Enumerable.Empty<IDictionary<string, object>>();
            if (val is IDictionary<string, object> d) return new[] { d };
            if (val is IEnumerable<object> en) return en.OfType<IDictionary<string, object>>();
            return Enumerable.Empty<IDictionary<string, object>>();
        }

        private static string ReadStr(IDictionary<string, object> obj, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (!obj.TryGetValue(k, out var v) || v == null) continue;
                var s = Convert.ToString(v);
                if (!string.IsNullOrWhiteSpace(s)) return s!;
            }
            return "";
        }

        private static double ReadNum(IDictionary<string, object> obj, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (!obj.TryGetValue(k, out var v) || v == null) continue;
                try
                {
                    double num = Convert.ToDouble(v);
                    if (k.Contains("ms", StringComparison.Ordinal)) num /= 1000.0;
                    return num;
                }
                catch { /* skip */ }
            }
            return 0;
        }

        private static List<string> ReadStrList(IDictionary<string, object> obj, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (!obj.TryGetValue(k, out var v) || v == null) continue;
                if (v is IEnumerable<object> en)
                {
                    var r = en.Select(x => Convert.ToString(x)).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();
                    if (r.Count > 0) return r;
                }
                else if (v is string sv && !string.IsNullOrWhiteSpace(sv)) return new List<string> { sv };
            }
            return new List<string>();
        }

        private static string JsonReadStr(JsonElement el, params string[] keys)
        {
            foreach (var k in keys)
                if (el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                    return v.GetString()!;
            return "";
        }

        private static double JsonReadNum(JsonElement el, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (!el.TryGetProperty(k, out var v)) continue;
                if (v.ValueKind == JsonValueKind.Number) return v.GetDouble();
                if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var sl)) return sl;
            }
            return 0;
        }

        private static List<string> JsonReadStrList(JsonElement el, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (!el.TryGetProperty(k, out var v)) continue;
                if (v.ValueKind == JsonValueKind.Array)
                {
                    var r = v.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                        .Select(x => x.GetString()!).ToList();
                    if (r.Count > 0) return r;
                }
                else if (v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                    return new List<string> { v.GetString()! };
            }
            return new List<string>();
        }
    }
}
