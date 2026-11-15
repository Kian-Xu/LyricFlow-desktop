using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Media.Imaging;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 本地缩略图磁盘缓存：%LOCALAPPDATA%\MusicPlayer\thumbs\&lt;hash&gt;.jpg（200px，约 15KB）。
    ///
    /// 动机（MemDiag 实测）：滚一遍 405 首的曲库，99 秒内 alloc 上涨 2.2GB，
    /// 管理堆从 45MB 顶到 126MB、碎片 27MB —— 每张封面都要"读整段 ID3 标签 + 解码
    /// 1000px 原图再缩到 240px"，而同一首会被反复滚到，等于重复付同样的代价。
    /// 改成命中即读 15KB 缩略图后，每张的分配从数 MB 降到几十 KB，滚动也更跟手。
    ///
    /// 失效：缩略图写入时间早于音频文件修改时间就重新生成。
    /// 任何 IO 失败（如受限环境写不了 AppData）都静默回退到原路径，不影响显示。
    /// </summary>
    internal static class ThumbCache
    {
        private const int ThumbWidth = 200;
        private const int JpegQuality = 86;

        private static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusicPlayer", "thumbs");

        private static bool _dirReady;
        private static int _hits, _misses;

        /// <summary>诊断用：命中/未命中次数（见 MemDiag 的 covers thumb= 字段）。</summary>
        internal static int Hits => Volatile.Read(ref _hits);
        internal static int Misses => Volatile.Read(ref _misses);

        /// <summary>命中返回缩略图 JPEG 字节；未命中或已过期返回 null。</summary>
        public static byte[]? TryRead(string audioPath)
        {
            try
            {
                var p = PathFor(audioPath);
                var info = new FileInfo(p);
                if (!info.Exists || info.Length == 0) { Interlocked.Increment(ref _misses); return null; }

                // 音频文件被重新编码/替换后，旧缩略图失效
                var src = new FileInfo(audioPath);
                if (src.Exists && src.LastWriteTimeUtc > info.LastWriteTimeUtc)
                {
                    Interlocked.Increment(ref _misses);
                    return null;
                }

                var bytes = File.ReadAllBytes(p);
                if (bytes.Length == 0) { Interlocked.Increment(ref _misses); return null; }
                Interlocked.Increment(ref _hits);
                return bytes;
            }
            catch
            {
                Interlocked.Increment(ref _misses);
                return null;
            }
        }

        /// <summary>把已解码的缩略图编码成 JPEG 落盘（失败静默）。</summary>
        public static void Save(string audioPath, BitmapSource? bmp)
        {
            if (bmp == null || bmp.PixelWidth <= 0) return;
            try
            {
                EnsureDir();
                var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
                encoder.Frames.Add(BitmapFrame.Create(bmp));

                var target = PathFor(audioPath);
                var tmp = target + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    encoder.Save(fs);
                File.Move(tmp, target, overwrite: true);
            }
            catch { /* 缓存写失败不影响封面显示 */ }
        }

        private static void EnsureDir()
        {
            if (_dirReady) return;
            Directory.CreateDirectory(Dir);
            _dirReady = true;
        }

        private static string PathFor(string audioPath) => Path.Combine(Dir, Hash(audioPath) + ".jpg");

        /// <summary>路径哈希做文件名：中文与特殊字符都不适合直接落盘，且长度可控。</summary>
        private static string Hash(string path)
        {
            var bytes = SHA1.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
            return Convert.ToHexString(bytes)[..16];
        }
    }
}
