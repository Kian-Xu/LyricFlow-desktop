using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MusicPlayer.Services;

namespace TtmlFetcher
{
    /// <summary>
    /// ttmlfetch：按歌名/歌手搜索 AMLL TTML 歌词库，把命中的 TTML 原文保存到本地。
    /// 与主程序共用同一个客户端与磁盘缓存（%LOCALAPPDATA%\LyricFlow\amll），
    /// 因此这里搜到的结果，软件内播放同一首歌时会直接复用。
    /// </summary>
    internal static class Program
    {
        private static async Task<int> Main(string[] args)
        {
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { /* 输出被重定向时忽略 */ }

            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }
            if (args.Any(a => a is "-h" or "--help" or "/?"))
            {
                PrintUsage();
                return 0;
            }

            string? artist = null, album = null, output = null;
            bool force = false, overwrite = false, fromCache = false;
            var words = new List<string>();

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "-a" or "--artist":
                        artist = TakeValue(args, ref i, "--artist");
                        if (artist == null) return 1;
                        break;
                    case "-l" or "--album":
                        album = TakeValue(args, ref i, "--album");
                        if (album == null) return 1;
                        break;
                    case "-o" or "--out":
                        output = TakeValue(args, ref i, "--out");
                        if (output == null) return 1;
                        break;
                    case "-f" or "--force":
                        force = true;
                        break;
                    case "-c" or "--from-cache":
                        fromCache = true;
                        break;
                    case "--overwrite":
                        overwrite = true;
                        break;
                    default:
                        if (args[i].StartsWith("-", StringComparison.Ordinal))
                        {
                            Console.Error.WriteLine($"未知参数：{args[i]}");
                            PrintUsage();
                            return 1;
                        }
                        words.Add(args[i]);
                        break;
                }
            }

            string title = string.Join(' ', words).Trim();
            if (title.Length == 0)
            {
                Console.Error.WriteLine("缺少歌名。");
                PrintUsage();
                return 1;
            }

            Console.WriteLine($"搜索：{title}{(artist == null ? "" : " / " + artist)}"
                              + $"{(album == null ? "" : " / " + album)}{(force ? "（忽略缓存）" : "")}");

            if (force) AmllLyricsService.InvalidateCache(title, artist, album);

            string? ttml = await AmllLyricsService.FindTtmlAsync(title, artist, album);
            bool fromLocalCache = false;
            if (string.IsNullOrWhiteSpace(ttml) && fromCache)
            {
                // 在线这条路走不通（没网 / 搜不到 / 歌名写法与缓存键不一致）时，
                // 回到本地缓存按 amll:meta 里的歌名、歌手重新找一遍。
                var (cached, candidateCount) = FindCachedTtml(title, artist, album);
                if (cached != null)
                {
                    ttml = cached.Text;
                    fromLocalCache = true;
                    Console.WriteLine($"在线未命中，改用本地缓存：{cached.Caption}");
                    if (candidateCount > 1)
                        Console.WriteLine($"（缓存中共有 {candidateCount} 条候选，已取最匹配的一条）");
                }
            }
            if (string.IsNullOrWhiteSpace(ttml))
            {
                Console.Error.WriteLine("未找到匹配的 TTML（也可能是网络不可用；可稍后重试或加 --force）。");
                if (!fromCache)
                    Console.Error.WriteLine("提示：加 -c / --from-cache 可在在线搜不到时导出本地已缓存的 TTML。");
                return 2;
            }

            string path = ResolveOutputPath(output, title, artist);
            if (File.Exists(path) && !overwrite)
            {
                Console.Error.WriteLine($"目标文件已存在：{path}");
                Console.Error.WriteLine("如需覆盖请加 --overwrite。");
                return 3;
            }

            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, ttml, new UTF8Encoding(false));

            var info = new FileInfo(path);
            Console.WriteLine($"已保存{(fromLocalCache ? "（来自本地缓存）" : "")}：{info.FullName}");
            Console.WriteLine($"大小：{info.Length:N0} 字节"
                              + $"　行数：{Regex.Matches(ttml, "<p ").Count}"
                              + $"{(TryReadMeta(ttml, "musicName") is { } name ? "　曲名：" + name : "")}");
            return 0;
        }

        /// <summary>读取参数值；缺值时报错并返回 null。</summary>
        private static string? TakeValue(string[] args, ref int i, string name)
        {
            if (i + 1 >= args.Length || args[i + 1].StartsWith("-", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"参数 {name} 缺少取值。");
                PrintUsage();
                return null;
            }
            return args[++i];
        }

        /// <summary>默认输出到当前目录："歌名 - 歌手.ttml"；-o 以 .ttml 结尾视为文件，否则视为目录。</summary>
        private static string ResolveOutputPath(string? output, string title, string? artist)
        {
            string fileName = Sanitize(string.IsNullOrWhiteSpace(artist) ? title : $"{title} - {artist}") + ".ttml";

            if (string.IsNullOrWhiteSpace(output))
                return Path.Combine(Directory.GetCurrentDirectory(), fileName);

            bool looksLikeFile = Path.GetExtension(output)?.Equals(".ttml", StringComparison.OrdinalIgnoreCase) == true;
            return looksLikeFile ? output : Path.Combine(output, fileName);
        }

        /// <summary>去掉文件名非法字符（歌名里常见 / : ? 等）。</summary>
        private static string Sanitize(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name) sb.Append(invalid.Contains(c) ? '_' : c);
            var result = sb.ToString().Trim().TrimEnd('.');
            return result.Length == 0 ? "lyrics" : result;
        }

        // ---- 本地缓存反查 ----
        // 缓存文件名是缓存键（歌名\u0001歌手\u0001专辑）的 SHA256，无法从文件名还原歌曲；
        // 只能逐个读 TTML 里的 amll:meta，再按归一化后的歌名/歌手比较，规则与在线搜索保持一致。

        /// <summary>缓存里的一条 TTML 及其元数据，用于回显命中了哪一版。</summary>
        private sealed record CachedTtml(string MusicName, IReadOnlyList<string> Artists, string? Album,
                                         string Text, DateTime Modified)
        {
            public string Caption
                => MusicName
                   + (Artists.Count == 0 ? "" : " / " + string.Join(" / ", Artists))
                   + (string.IsNullOrEmpty(Album) ? "" : "　专辑：" + Album)
                   + $"　（{Modified.ToLocalTime():yyyy-MM-dd}）";
        }

        /// <summary>在缓存目录里按歌名/歌手找一条已缓存的 TTML；找不到返回 null。
        /// 歌名必须模糊包含；提供了歌手时，候选歌手也必须模糊包含（与在线搜索同样宁缺毋滥）。</summary>
        private static (CachedTtml? Best, int Candidates) FindCachedTtml(string title, string? artist, string? album)
        {
            string dir = AmllLyricsService.CacheDirectory;
            if (!Directory.Exists(dir)) return (null, 0);

            var titleVariants = TitleVariants(title).ToList();
            string artistNorm = Normalize(artist);
            string albumNorm = Normalize(album);
            if (titleVariants.Count == 0) return (null, 0);

            var hits = new List<(CachedTtml Item, int Score)>();
            foreach (string path in Directory.EnumerateFiles(dir, "*.ttml", SearchOption.TopDirectoryOnly))
            {
                string text;
                try { text = File.ReadAllText(path, Encoding.UTF8); }
                catch { continue; }   // 正被主程序写入/删除的文件直接跳过
                if (string.IsNullOrWhiteSpace(text)) continue;

                string? musicName = ReadMeta(text, "musicName").FirstOrDefault();
                if (string.IsNullOrWhiteSpace(musicName)) continue;

                string musicNameNorm = Normalize(musicName);
                int score = titleVariants.Select(v => MatchScore(v, musicNameNorm, 6, 4))
                                         .DefaultIfEmpty(0).Max();
                if (score == 0) continue;

                var artists = ReadMeta(text, "artists");
                if (artistNorm.Length > 0)
                {
                    int artistScore = artists.Select(a => MatchScore(artistNorm, Normalize(a), 4, 2))
                                             .DefaultIfEmpty(0).Max();
                    if (artistScore == 0) continue;
                    score += Math.Min(4, artistScore);
                }

                string? albumValue = ReadMeta(text, "album").FirstOrDefault();
                score += Math.Min(2, MatchScore(albumNorm, Normalize(albumValue), 2, 1));

                hits.Add((new CachedTtml(musicName, artists, albumValue, text, File.GetLastWriteTimeUtc(path)), score));
            }

            if (hits.Count == 0) return (null, 0);
            var best = hits.OrderByDescending(h => h.Score)
                           .ThenByDescending(h => h.Item.Modified)
                           .First();
            return (best.Item, hits.Count);
        }

        /// <summary>读取 TTML 里某个 amll:meta 的全部取值（artists 可能有多条）。</summary>
        private static List<string> ReadMeta(string ttml, string key)
        {
            var values = new List<string>();
            foreach (Match m in Regex.Matches(ttml, $"<amll:meta key=\"{Regex.Escape(key)}\" value=\"([^\"]*)\""))
                if (m.Groups[1].Value.Length > 0) values.Add(m.Groups[1].Value);
            return values;
        }

        /// <summary>从 TTML 的 amll:meta 里取一个元数据值（用于回显命中的是哪个版本）。</summary>
        private static string? TryReadMeta(string ttml, string key) => ReadMeta(ttml, key).FirstOrDefault();

        /// <summary>与在线搜索同一套归一化：忽略大小写、空白、标点与符号。空串表示"没提供"。</summary>
        private static string Normalize(string? value)
            => string.IsNullOrWhiteSpace(value) ? "" : NonWordChars.Replace(value.Trim().ToLowerInvariant(), "");

        /// <summary>歌名的候选形态（归一化后去重）：原文 / 去掉括号后缀 / 去掉 feat. 及其后内容。
        /// 缓存里的曲名往往比用户敲的短（如 "水龙吟 Samudrartha"），需要退化成 "水龙吟" 才能对上。</summary>
        private static IEnumerable<string> TitleVariants(string title)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in RawTitleVariants(title))
            {
                string norm = Normalize(raw);
                if (norm.Length > 0 && seen.Add(norm)) yield return norm;
            }
        }

        private static IEnumerable<string> RawTitleVariants(string title)
        {
            yield return title;

            // "(feat. 优素)"、"(Live)"、"（中文括号）" 这类后缀：不论括号前有没有空格都截断。
            int cut = title.IndexOfAny(['(', '（', '[', '【']);
            if (cut > 0) yield return title[..cut].Trim();

            // 没有括号的 "feat." 写法：从 feat/ft 起截断。
            var m = Regex.Match(title, @"(?:feat|ft)\.?\s*\S", RegexOptions.IgnoreCase);
            if (m.Success && m.Index > 0) yield return title[..m.Index].Trim();
        }

        private static readonly Regex NonWordChars = new(@"[\s\p{P}\p{S}]", RegexOptions.Compiled);

        /// <summary>完全相等给 exactScore，互相包含给 containsScore，否则 0（视为不匹配）。</summary>
        private static int MatchScore(string? targetNorm, string? candidateNorm, int exactScore, int containsScore)
        {
            if (string.IsNullOrEmpty(targetNorm) || string.IsNullOrEmpty(candidateNorm)) return 0;
            if (string.Equals(targetNorm, candidateNorm, StringComparison.Ordinal)) return exactScore;
            return candidateNorm.Contains(targetNorm, StringComparison.Ordinal)
                || targetNorm.Contains(candidateNorm, StringComparison.Ordinal)
                    ? containsScore
                    : 0;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("""
                ttmlfetch - 搜索 AMLL TTML 歌词并保存为本地文件

                用法：
                  ttmlfetch <歌名> [选项]

                选项：
                  -a, --artist <歌手>    用于在候选结果里择优（推荐提供）
                  -l, --album <专辑>     同上
                  -o, --out <路径>       输出目录，或以 .ttml 结尾的完整文件路径
                                         （默认：当前目录\<歌名> - <歌手>.ttml）
                  -c, --from-cache       在线搜不到时，改为从本地缓存
                                         (%LOCALAPPDATA%\LyricFlow\amll) 里按歌名/歌手
                                         模糊匹配，导出已被主程序缓存过的 TTML
                  -f, --force            忽略本地缓存，重新联网搜索
                      --overwrite        允许覆盖已存在的目标文件
                  -h, --help             显示本帮助

                示例：
                  ttmlfetch 复梦天使 -a Sān-Z
                  ttmlfetch "ReDreaming Angel" -a "HOYO-MiX" -o "E:\Lyrics"
                  ttmlfetch 晴天 -a 周杰伦 -o "E:\Lyrics\晴天.ttml" --overwrite
                  ttmlfetch 水龙吟(feat. 优素) -a HOYO-MiX -c

                说明：
                  -c 只在"在线没拿到"时兜底，不会改变在线搜索的优先级；
                  缓存按歌名/歌手模糊匹配（忽略大小写、空格、标点），
                  命中后会把命中的曲名、歌手、专辑和缓存日期打在输出里。

                结果同时写入 %LOCALAPPDATA%\LyricFlow\amll 缓存，软件内播放同一首歌时直接复用。
                """);
        }
    }
}
