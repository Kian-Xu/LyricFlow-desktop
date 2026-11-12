using System;
using System.IO;
using System.Linq;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 模块 H：封面本地缓存 covers/{source}_{trackId}.jpg。
    /// 脚本/公开 API 拿到封面字节后落盘，重复播放同一首时直接读文件，避免重复网络请求。
    /// </summary>
    internal static class CoverCache
    {
        private static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MusicPlayer", "covers");

        static CoverCache() { try { Directory.CreateDirectory(Dir); } catch { /* ignore */ } }

        private static string PathFor(string sourceKey, string trackId)
        {
            var src = Sanitize(string.IsNullOrWhiteSpace(sourceKey) ? "unknown" : sourceKey);
            var tid = Sanitize(string.IsNullOrWhiteSpace(trackId) ? "unknown" : trackId);
            // _hd：高清版封面（URL 升级为 1024px 原图后换缓存键，旧 300px 缩略图缓存自然失效）
            return Path.Combine(Dir, $"{src}_{tid}_hd.jpg");
        }

        private static string Sanitize(string s)
        {
            var invalid = Path.GetInvalidFileNameChars();
            return new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        }

        /// <summary>命中返回本地文件路径，未命中返回 null</summary>
        public static string? TryGet(string sourceKey, string trackId)
        {
            try
            {
                var p = PathFor(sourceKey, trackId);
                return File.Exists(p) && new FileInfo(p).Length > 0 ? p : null;
            }
            catch { return null; }
        }

        /// <summary>保存封面字节；返回文件路径（失败返回 null）</summary>
        public static string? Save(string sourceKey, string trackId, byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                var p = PathFor(sourceKey, trackId);
                File.WriteAllBytes(p, bytes);
                return p;
            }
            catch { return null; }
        }
    }
}
