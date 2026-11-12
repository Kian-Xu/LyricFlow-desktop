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
            bool force = false, overwrite = false;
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
            if (string.IsNullOrWhiteSpace(ttml))
            {
                Console.Error.WriteLine("未找到匹配的 TTML（也可能是网络不可用；可稍后重试或加 --force）。");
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
            Console.WriteLine($"已保存：{info.FullName}");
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

        /// <summary>从 TTML 的 amll:meta 里取一个元数据值（用于回显命中的是哪个版本）。</summary>
        private static string? TryReadMeta(string ttml, string key)
        {
            var m = Regex.Match(ttml, $"<amll:meta key=\"{Regex.Escape(key)}\" value=\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : null;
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
                  -f, --force            忽略本地缓存，重新联网搜索
                      --overwrite        允许覆盖已存在的目标文件
                  -h, --help             显示本帮助

                示例：
                  ttmlfetch 复梦天使 -a Sān-Z
                  ttmlfetch "ReDreaming Angel" -a "HOYO-MiX" -o "E:\Lyrics"
                  ttmlfetch 晴天 -a 周杰伦 -o "E:\Lyrics\晴天.ttml" --overwrite

                结果同时写入 %LOCALAPPDATA%\LyricFlow\amll 缓存，软件内播放同一首歌时直接复用。
                """);
        }
    }
}
