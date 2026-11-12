using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MusicPlayer.Services.Wallpaper;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 动态壁纸服务（对外门面）。
    /// 内部由独立 STA 线程承载纯 Win32 窗口 + WebView2，页面资源来自壁纸包；
    /// 线程与渲染细节见 <see cref="WallpaperHost"/>，包管理见 <see cref="WallpaperPackageManager"/>。
    /// </summary>
    public sealed class WallpaperService : IDisposable
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SystemParametersInfo(int uAction, int uParam, string lpvParam, int fuWinIni);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfo(int uAction, int uParam, StringBuilder lpvParam, int fuWinIni);

        private const int SPI_SETDESKWALLPAPER = 0x0014;
        private const int SPI_GETDESKWALLPAPER = 0x0073;
        private const int SPIF_UPDATEINIFILE = 0x01;
        private const int SPIF_SENDCHANGE = 0x02;

        private const string CoverRelativePath = "runtime/cover.png";

        /// <summary>壁纸激活标记：Enable 写入、Disable 删除；启动时若残留说明上次会话被强杀。</summary>
        private static string ActiveFlagPath => Path.Combine(WallpaperPaths.Root, "active.flag");

        private bool _enabled;
        private string? _savedWallpaper;
        private WallpaperHost? _host;
        private SpectrumService? _spectrum;

        private string? _currentTitle;
        private string? _currentArtist;
        private string? _currentLyric;
        private BitmapSource? _lastCover;
        private Color _currentColor = ColorSampler.DefaultBg;
        private Color _currentAccent = ColorSampler.DefaultBg;
        private int _coverVersion;

        // 用户对壁纸包自定义选项的修改值：optionId -> 原始 JSON 文本（未修改的走 manifest 默认值）
        private readonly Dictionary<string, string> _optionValues =
            new(StringComparer.OrdinalIgnoreCase);

        public bool IsEnabled => _enabled;

        /// <summary>期望使用的壁纸包标识（"default" 或外置包文件名）。Enable 前由持久化状态写入。</summary>
        public string? SelectedPackageId { get; set; }

        /// <summary>用户修改过的选项值（供持久化）。</summary>
        public IReadOnlyDictionary<string, string> OptionValues => _optionValues;

        /// <summary>当前生效的壁纸包 manifest（供设置页生成自定义项）。</summary>
        internal WallpaperManifest Manifest => WallpaperPackageManager.CurrentManifest;

        /// <summary>开启动态壁纸。返回 false 表示宿主未能启动，此时保持关闭状态。</summary>
        public bool Enable()
        {
            if (_enabled) return true;

            if (!WallpaperPackageManager.EnsureAvailable(SelectedPackageId)) return false;

            var sb = new StringBuilder(260);
            SystemParametersInfo(SPI_GETDESKWALLPAPER, sb.Capacity, sb, 0);
            _savedWallpaper = sb.ToString();

            var host = new WallpaperHost();
            if (!host.Start(Color.FromRgb(0x0E, 0x0E, 0x14)))
            {
                host.Dispose();
                return false;
            }

            _host = host;
            _enabled = true;
            try { File.WriteAllText(ActiveFlagPath, _savedWallpaper ?? ""); } catch { /* 标记写入失败不致命 */ }

            // 立刻推一次当前状态，保证开启后页面不是空白
            PushSnapshot(trackChanged: true);
            PushOptions();

            // 真实频谱：WASAPI loopback 采集失败（无输出设备等）就静默降级为页面待机波形。
            try
            {
                var spectrum = new SpectrumService();
                spectrum.Start(PushSpectrumBands);
                _spectrum = spectrum;
            }
            catch { _spectrum = null; }

            return true;
        }

        public void Disable()
        {
            if (!_enabled) return;
            _enabled = false;

            var host = _host;
            _host = null;
            var spectrum = _spectrum;
            _spectrum = null;

            try { host?.Dispose(); } catch { /* 关闭失败不影响禁用状态 */ }
            try { spectrum?.Dispose(); } catch { /* 同上 */ }

            _currentTitle = null;
            _currentArtist = null;
            _currentLyric = null;

            // 不再用 SPI_SETDESKWALLPAPER 重设壁纸：该 API 会让 explorer 重新加载并重绘壁纸，
            // 桌面会黑一下。窗口销毁路径已强制宿主（WorkerW）重绘壁纸；
            // 异常退出留下的黑屏由下次启动的 RecoverAfterCrash 兜底。
            try { if (File.Exists(ActiveFlagPath)) File.Delete(ActiveFlagPath); } catch { /* 删除失败不致命 */ }
        }

        /// <summary>
        /// 崩溃恢复：上次会话在壁纸激活时被强杀（残留 active.flag），桌面可能仍被黑窗口盖住，
        /// 重新应用一次系统壁纸强制 shell 重绘。启动时调用一次。
        /// </summary>
        public static void RecoverAfterCrash()
        {
            try
            {
                if (!File.Exists(ActiveFlagPath)) return;

                string path = File.ReadAllText(ActiveFlagPath);
                File.Delete(ActiveFlagPath);

                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    var sb = new StringBuilder(260);
                    SystemParametersInfo(SPI_GETDESKWALLPAPER, sb.Capacity, sb, 0);
                    path = sb.ToString();
                }

                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, path,
                        SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
            }
            catch { /* 恢复失败不影响启动 */ }
        }

        /// <summary>切换壁纸包（.zip / .lwp）。成功后页面会重新加载。</summary>
        public bool LoadPackage(string zipPath)
        {
            if (!WallpaperPackageManager.LoadPackage(zipPath)) return false;

            SelectedPackageId = WallpaperPackageManager.CurrentPackageId;
            OnPackageChanged();
            return true;
        }

        /// <summary>切换到 packages 目录中已留存的壁纸包。</summary>
        public bool ApplyPackage(string packageId)
        {
            if (!WallpaperPackageManager.LoadPackageById(packageId)) return false;

            SelectedPackageId = WallpaperPackageManager.CurrentPackageId;
            OnPackageChanged();
            return true;
        }

        /// <summary>包内容已整体替换：重灌封面与选项，并让页面重新加载。</summary>
        private void OnPackageChanged()
        {
            var host = _host;
            if (!_enabled || host == null) return;

            WriteCover(_lastCover);
            PushSnapshot(trackChanged: true);
            PushOptions();
            host.ReloadPackage();
        }

        /// <summary>记录一个选项的用户修改值（原始 JSON 文本）并即时推送。</summary>
        public void SetOptionValue(string optionId, string rawJson)
        {
            _optionValues[optionId] = rawJson;
            PushOptions();
        }

        /// <summary>批量恢复持久化的选项值（不推送，供启动时写入）。</summary>
        public void LoadOptionValues(IEnumerable<KeyValuePair<string, string>> values)
        {
            foreach (var kv in values) _optionValues[kv.Key] = kv.Value;
        }

        /// <summary>读取选项当前生效值：用户值优先，否则 manifest 默认值。</summary>
        public string GetOptionValue(string optionId)
        {
            if (_optionValues.TryGetValue(optionId, out var saved) && !string.IsNullOrEmpty(saved))
                return saved;

            var options = WallpaperPackageManager.CurrentManifest.Options;
            var o = options?.FirstOrDefault(x => string.Equals(x.Id, optionId, StringComparison.OrdinalIgnoreCase));
            return o != null && o.Default.ValueKind != JsonValueKind.Undefined
                ? o.Default.GetRawText()
                : "null";
        }

        /// <summary>
        /// 把用户选择的图片复制进当前包 runtime 目录，返回页面可用的相对 URL；失败返回 null。
        /// </summary>
        public string? ImportBackgroundImage(string filePath)
        {
            try
            {
                var ext = Path.GetExtension(filePath).ToLowerInvariant();
                if (ext is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp")) return null;

                var dir = Path.Combine(WallpaperPaths.CurrentDir, "runtime");
                Directory.CreateDirectory(dir);

                // 清掉旧的自定义背景，避免累积
                foreach (var old in Directory.EnumerateFiles(dir, "bg-*"))
                    try { File.Delete(old); } catch { /* 被占用则跳过 */ }

                using (var md5 = System.Security.Cryptography.MD5.Create())
                using (var stream = File.OpenRead(filePath))
                {
                    string hash = Convert.ToHexString(md5.ComputeHash(stream)).ToLowerInvariant();
                    string name = "bg-" + hash.Substring(0, 10) + ext;
                    File.Copy(filePath, Path.Combine(dir, name), overwrite: true);
                    return "runtime/" + name;
                }
            }
            catch { return null; }
        }

        /// <summary>推送壁纸包自定义选项（用户值覆盖 manifest 默认值；与曲目消息同队列按序投递）。</summary>
        private void PushOptions()
        {
            var host = _host;
            if (host == null) return;

            var options = WallpaperPackageManager.CurrentManifest.Options;
            if (options == null || options.Count == 0) return;

            var values = new Dictionary<string, JsonElement>();
            foreach (var o in options)
            {
                if (string.IsNullOrEmpty(o.Id)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(GetOptionValue(o.Id!));
                    values[o.Id!] = doc.RootElement.Clone();
                }
                catch { /* 非法值跳过 */ }
            }
            if (values.Count == 0) return;

            var message = new WallpaperMessage { Type = "options", Options = values };
            host.Push(JsonSerializer.Serialize(message));
        }

        /// <summary>推送播放/暂停状态，页面据此调整频谱与动效强度。</summary>
        public void SetPlaying(bool playing)
        {
            var host = _host;
            if (!_enabled || host == null) return;

            var message = new WallpaperMessage { Type = "playback", Playing = playing };
            host.Push(JsonSerializer.Serialize(message));
        }

        /// <summary>推送一帧真实频谱（由 SpectrumService 定时器回调，非 UI 线程）。</summary>
        private void PushSpectrumBands(double[] bands)
        {
            var host = _host;
            if (host == null || !_enabled) return;

            var message = new WallpaperMessage { Type = "spectrum", Values = bands };
            host.PushLatest(JsonSerializer.Serialize(message));
        }

        /// <summary>推送当前曲目信息。曲目变化会重新写封面；仅歌词变化时复封面。</summary>
        public void Update(BitmapSource? cover, string? title, string? artist,
            string? lyric, bool force = false)
        {
            if (!_enabled || _host == null) return;

            bool trackChanged =
                force
                || !string.Equals(_currentTitle, title, StringComparison.Ordinal)
                || !string.Equals(_currentArtist, artist, StringComparison.Ordinal);

            if (!trackChanged && string.Equals(_currentLyric, lyric, StringComparison.Ordinal))
                return;

            _currentLyric = lyric;
            if (trackChanged)
            {
                _currentTitle = title;
                _currentArtist = artist;
                _lastCover = cover;
                WriteCover(cover);
                _currentColor = ColorSampler.ExtractDominantColor(cover);
                _currentAccent = ColorSampler.ExtractSecondaryColor(cover, _currentColor) ?? _currentColor;
            }

            PushSnapshot(trackChanged);
        }

        private void PushSnapshot(bool trackChanged)
        {
            var host = _host;
            if (host == null) return;

            var message = new WallpaperMessage
            {
                Type = "track",
                Title = _currentTitle,
                Artist = _currentArtist,
                Lyric = _currentLyric,
                Cover = _coverVersion > 0 ? $"{CoverRelativePath}?v={_coverVersion}" : null,
                Color = ToHex(_currentColor),
                Accent = ToHex(_currentAccent),
            };

            host.Push(JsonSerializer.Serialize(message));
        }

        /// <summary>把当前封面写成 PNG，页面通过虚拟主机按 URL 加载，避免走大体积 base64。</summary>
        private void WriteCover(BitmapSource? cover)
        {
            if (cover == null) { _coverVersion = 0; return; }

            try
            {
                var dir = Path.Combine(WallpaperPaths.CurrentDir, "runtime");
                Directory.CreateDirectory(dir);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(cover));
                using var stream = File.Create(Path.Combine(WallpaperPaths.CurrentDir, CoverRelativePath));
                encoder.Save(stream);

                _coverVersion = Environment.TickCount;
            }
            catch
            {
                _coverVersion = 0;
            }
        }

        private static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

        public void Dispose()
        {
            if (_enabled) Disable();
        }
    }
}
