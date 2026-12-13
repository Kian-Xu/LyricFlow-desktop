using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 位图构建与尺寸探测的统一入口。
    /// 全应用只有这一处调用 <see cref="BitmapImage.BeginInit"/>：封面/缩略图/背景图都走这里，
    /// 保证解码尺寸上限、OnLoad 缓存策略与 Freeze（跨线程安全）行为一致。
    /// </summary>
    internal static class ImageUtil
    {
        /// <summary>由图片字节构建冻结位图。</summary>
        /// <param name="decodeWidth">解码宽度上限（等比缩放）；&lt;= 0 表示按原始尺寸解码。</param>
        public static BitmapImage? FromBytes(byte[]? bytes, int decodeWidth = 0)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                if (decodeWidth > 0) bmp.DecodePixelWidth = decodeWidth;
                using (var ms = new MemoryStream(bytes, writable: false))
                {
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                }
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        /// <summary>由本地图片文件构建冻结位图（背景图用，可忽略颜色配置）。</summary>
        public static BitmapImage? FromFile(string path, bool ignoreColorProfile = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                if (ignoreColorProfile) bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch { return null; }
        }

        /// <summary>只读图片元数据（DelayCreation 不解码像素），取源图原始像素宽；失败返回 0。</summary>
        public static int GetSourcePixelWidth(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                var frame = BitmapFrame.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                return frame.PixelWidth;
            }
            catch { return 0; }
        }

        /// <summary>诊断用：源图 "宽x高"（只读元数据，不解码像素）。</summary>
        public static string DescribeSourceSize(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                var frame = BitmapFrame.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                return $"{frame.PixelWidth}x{frame.PixelHeight}";
            }
            catch { return "unreadable"; }
        }

        /// <summary>诊断用：位图 "宽x高"。</summary>
        public static string Describe(BitmapImage? bmp)
            => bmp == null ? "null" : $"{bmp.PixelWidth}x{bmp.PixelHeight}";
    }
}
