using System;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using MusicPlayer.Models;
using Windows.UI.Notifications;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 系统播放通知：在用户主动切歌时弹出一个 Toast，显示歌曲名、艺术家与封面。
    /// 未打包（绿色）应用已由 App.RegisterAppIdentity 登记 AUMID，可直接使用 WinRT Toast，
    /// 无需额外 NuGet 依赖。任何失败都只忽略，绝不影响播放。
    /// </summary>
    internal static class PlayNotificationService
    {
        // 通知封面落盘目录：%LocalAppData%\LyricFlow\notify-cover\
        private static readonly string CoverDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LyricFlow", "notify-cover");
        /// <summary>通知封面缓存上限：超过后只保留最近的一部分，避免长期使用磁盘只增不减。</summary>
        private const int MaxCachedCovers = 40;

        /// <summary>弹出播放通知。cover 为 null 或编码失败时不显示封面图。</summary>
        public static void Show(Track track, BitmapImage? cover)
        {
            try
            {
                string? coverPath = SaveCover(track, cover);
                string imageNode = coverPath == null
                    ? ""
                    : $"<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"{SecurityElement.Escape(ToFileUri(coverPath))}\"/>";

                string artistNode = string.IsNullOrWhiteSpace(track.Artist)
                    ? ""
                    : $"<text>{SecurityElement.Escape(track.Artist)}</text>";

                string xml =
                    "<toast><visual><binding template=\"ToastGeneric\">" +
                    $"<text>{SecurityElement.Escape(track.Title)}</text>" +
                    artistNode +
                    imageNode +
                    "</binding></visual></toast>";

                var doc = new Windows.Data.Xml.Dom.XmlDocument();
                doc.LoadXml(xml);
                var toast = new ToastNotification(doc)
                {
                    Tag = "nowplaying",
                    Group = "playback"
                };
                // 直接使用已登记的 AUMID，无需先创建 ToastNotifier 的显示名映射
                ToastNotificationManager.CreateToastNotifier(App.AppUserModelId).Show(toast);
            }
            catch { /* 通知失败不影响播放 */ }
        }

        /// <summary>把封面按曲目身份编码为固定路径的 JPEG，返回路径；失败或封面为空返回 null。</summary>
        private static string? SaveCover(Track track, BitmapImage? cover)
        {
            if (cover == null) return null;
            try
            {
                Directory.CreateDirectory(CoverDir);
                string file = Path.Combine(CoverDir, TrackHash(track) + ".jpg");
                // 同一曲目复用同一文件，避免重复编码；总量超过上限时清理最旧的一批。
                if (File.Exists(file))
                {
                    TryTouch(file);
                    return file;
                }
                CleanupOldCovers();

                var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
                encoder.Frames.Add(BitmapFrame.Create(cover));
                using var fs = new FileStream(file, FileMode.Create, FileAccess.Write);
                encoder.Save(fs);
                return file;
            }
            catch { return null; }
        }

        /// <summary>复用已有封面时刷新时间戳，让"最近使用"的文件不被当成最旧清理掉。</summary>
        private static void TryTouch(string path)
        {
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { /* ignore */ }
        }

        /// <summary>超过上限时删除最旧的一半，保留最近使用的封面。</summary>
        private static void CleanupOldCovers()
        {
            try
            {
                var files = Directory.GetFiles(CoverDir, "*.jpg");
                if (files.Length < MaxCachedCovers) return;
                int remove = files.Length - MaxCachedCovers / 2;
                foreach (var f in files.OrderBy(File.GetLastWriteTimeUtc).Take(remove))
                {
                    try { File.Delete(f); } catch { /* 被占用则跳过 */ }
                }
            }
            catch { /* 清理失败不影响通知 */ }
        }

        /// <summary>由曲目身份生成稳定短哈希，作为封面文件名（同一曲目始终映射到同一文件）。</summary>
        private static string TrackHash(Track track)
        {
            string key = track.SourceKind == TrackSourceKind.LocalFile
                ? "local|" + track.Path
                : $"net|{track.OnlineSourceId}|{track.OnlineSourceKey}|{track.OnlineMusicId}|{track.Title}|{track.Artist}";
            return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..16];
        }

        /// <summary>把本地路径转成 Toast 可用的 file:/// URI（反斜杠转正斜杠）。</summary>
        private static string ToFileUri(string path) => "file:///" + path.Replace('\\', '/');
    }
}
