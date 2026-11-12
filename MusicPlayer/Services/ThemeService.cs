using System;
using System.Windows;
using System.Windows.Media;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 全局主题配色：浅色/深色两套基础调色板 + 可自定义强调色，并支持用当前歌曲封面主色
    /// 给界面背景/卡片做柔和染色。
    /// 通过在运行时替换 Application.Resources 中的画刷资源生效——XAML 里这些 key 使用
    /// DynamicResource 引用，资源被替换后会自动重新解析并刷新界面。
    /// </summary>
    public static class ThemeService
    {
        private readonly struct Palette
        {
            public readonly Color Page, Card, Subtle, Border, TextPrimary, TextSecondary,
                                Hover, HoverStrong, AltRow, ToggleOff, ScrollThumb, ScrollThumbHover;
            public Palette(Color page, Color card, Color subtle, Color border, Color textPrimary, Color textSecondary,
                           Color hover, Color hoverStrong, Color altRow, Color toggleOff, Color scrollThumb, Color scrollThumbHover)
            {
                Page = page; Card = card; Subtle = subtle; Border = border;
                TextPrimary = textPrimary; TextSecondary = textSecondary;
                Hover = hover; HoverStrong = hoverStrong; AltRow = altRow; ToggleOff = toggleOff;
                ScrollThumb = scrollThumb; ScrollThumbHover = scrollThumbHover;
            }
        }

        private static readonly Palette Light = new(
            page: Hex("#F5F6F8"), card: Hex("#FFFFFF"), subtle: Hex("#F5F6F8"), border: Hex("#E6E8EC"),
            textPrimary: Hex("#1F1F23"), textSecondary: Hex("#6B7280"), hover: Hex("#F0F1F5"),
            hoverStrong: Hex("#E3E4E8"), altRow: Hex("#FAFAFB"), toggleOff: Hex("#D9DCE1"),
            scrollThumb: Hex("#CBD0D8"), scrollThumbHover: Hex("#9AA0A6"));

        private static readonly Palette Dark = new(
            page: Hex("#16171B"), card: Hex("#1E1F24"), subtle: Hex("#24262D"), border: Hex("#2C2E36"),
            textPrimary: Hex("#F2F3F5"), textSecondary: Hex("#9BA1AC"), hover: Hex("#2A2C33"),
            hoverStrong: Hex("#33363E"), altRow: Hex("#1B1C21"), toggleOff: Hex("#3A3D45"),
            scrollThumb: Hex("#4A4D57"), scrollThumbHover: Hex("#6B6F7A"));

        public const string DefaultAccentHex = "#6366F1";

        private static bool _dark;
        private static Color _accent = Hex(DefaultAccentHex);
        private static Color? _cover;
        private static bool _coverEnabled;
        private static bool _imageBackdrop;

        /// <summary>应用主题与强调色。</summary>
        public static void Apply(bool dark, string? accentHex)
        {
            _dark = dark;
            var a = TryParse(accentHex);
            if (a.HasValue) _accent = a.Value;
            Refresh();
        }

        /// <summary>应用/取消封面主色染色（cover 为 null 或 enabled=false 时恢复纯主题色）。</summary>
        public static void ApplyCoverTint(Color? cover, bool enabled)
        {
            // 值与开关都未变化时跳过，避免每次换歌都重刷整套画刷
            if (_coverEnabled == enabled && Nullable.Equals(_cover, cover)) return;
            _cover = cover;
            _coverEnabled = enabled;
            Refresh();
        }

        /// <summary>图片背景启用时，卡片/工具条/列表行等表面组件整体略增透明度，
        /// 让背景图片微微透出；关闭后恢复不透明。</summary>
        public static void ApplyImageBackdrop(bool enabled)
        {
            if (_imageBackdrop == enabled) return;
            _imageBackdrop = enabled;
            Refresh();
        }

        private static void Refresh()
        {
            var pal = _dark ? Dark : Light;
            var page = pal.Page;
            var card = pal.Card;
            var subtle = pal.Subtle;
            var altRow = pal.AltRow;
            var border = pal.Border;
            var hover = pal.Hover;
            var hoverStrong = pal.HoverStrong;
            var toggleOff = pal.ToggleOff;
            var scrollThumb = pal.ScrollThumb;
            var scrollThumbHover = pal.ScrollThumbHover;

            if (_coverEnabled && _cover.HasValue)
            {
                // 封面染色源为"全屏歌词背景色"（已向白色混出的柔和色调），
                // 浅色主题下可较明显染色，深色主题下降低比例避免发灰。
                double t = _dark ? 0.20 : 0.55;
                page = Blend(_cover.Value, pal.Page, t);
                card = Blend(_cover.Value, pal.Card, t * 0.70);
                subtle = Blend(_cover.Value, pal.Subtle, t * 0.88);
                // 交替行同样染色，否则会呈现"一行染色、一行白"的突兀效果
                altRow = Blend(_cover.Value, pal.AltRow, t * 0.80);
                // 边框、悬停、控件底色等同属"表面色"，必须一起染色，
                // 否则会残留染色前的灰白（表现为各组件边框颜色不跟随主题）。
                // 组件边缘线已不渲染边框，此处的混色仅作用于共用 BorderBrush 的表面元素（如进度条轨道）。
                border = Blend(_cover.Value, pal.Border, t * 0.70);
                hover = Blend(_cover.Value, pal.Hover, t * 0.80);
                hoverStrong = Blend(_cover.Value, pal.HoverStrong, t * 0.80);
                toggleOff = Blend(_cover.Value, pal.ToggleOff, t * 0.80);
                scrollThumb = Blend(_cover.Value, pal.ScrollThumb, t * 0.80);
                scrollThumbHover = Blend(_cover.Value, pal.ScrollThumbHover, t * 0.80);
            }

            // 图片背景启用：表面组件加约 12% 透明度（回调 10%），透出背景图又不影响文字可读性
            if (_imageBackdrop)
            {
                card = WithAlpha(card, 225);
                subtle = WithAlpha(subtle, 225);
                altRow = WithAlpha(altRow, 225);
                hover = WithAlpha(hover, 225);
                hoverStrong = WithAlpha(hoverStrong, 225);
            }

            SetBrush("PageBrush", page);
            SetBrush("CardBrush", card);
            SetBrush("SubtleBrush", subtle);
            SetBrush("BorderBrush", border);
            SetBrush("TextPrimary", pal.TextPrimary);
            SetBrush("TextSecondary", pal.TextSecondary);
            SetBrush("HoverBrush", hover);
            SetBrush("HoverStrongBrush", hoverStrong);
            SetBrush("AltRowBrush", altRow);
            SetBrush("ToggleOffBrush", toggleOff);
            SetBrush("ScrollThumbBrush", scrollThumb);
            SetBrush("ScrollThumbHoverBrush", scrollThumbHover);

            // 强调色：悬停色更深，柔和色与卡片底色混合
            SetBrush("AccentBrush", _accent);
            SetBrush("AccentHoverBrush", Scale(_accent, 0.86));
            SetBrush("AccentSoftBrush", Blend(_accent, card, 0.14));
        }

        /// <summary>"正在播放"卡片/歌词区背景的渐变色：与主题、封面染色共用同一套取色逻辑，
        /// 因此全屏与非全屏一致、深色模式会同步变暗；未开启染色时取主题卡片色。</summary>
        public static (Color top, Color bottom) GetNowPlayingBackground()
        {
            var pal = _dark ? Dark : Light;
            if (_coverEnabled && _cover.HasValue)
            {
                double t = _dark ? 0.20 : 0.55;
                return (Blend(_cover.Value, pal.Card, t * 0.70), Blend(_cover.Value, pal.Card, t * 0.36));
            }
            return (pal.Card, pal.Card);
        }

        /// <summary>替换颜色的 alpha 分量（RGB 不变）。</summary>
        private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

        /// <summary>就地修改共享画刷；异常情况下（已冻结）退化为替换资源。</summary>
        private static void SetBrush(string key, Color c)
        {
            var res = Application.Current?.Resources;
            if (res == null) return;
            if (res[key] is SolidColorBrush b && !b.IsFrozen)
            {
                b.Color = c;
                return;
            }
            res[key] = new SolidColorBrush(c);
        }

        private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex)!;

        private static Color? TryParse(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;
            try
            {
                var s = hex.Trim();
                if (!s.StartsWith("#")) s = "#" + s;
                return (Color)ColorConverter.ConvertFromString(s)!;
            }
            catch { return null; }
        }

        /// <summary>按比例调暗（scale&lt;1 变暗）。</summary>
        private static Color Scale(Color c, double k) =>
            Color.FromRgb((byte)(c.R * k), (byte)(c.G * k), (byte)(c.B * k));

        /// <summary>把 c 以比例 t 混入 base（t 越大越接近 c）。</summary>
        private static Color Blend(Color c, Color baseColor, double t)
        {
            double inv = 1 - t;
            return Color.FromRgb(
                (byte)(c.R * t + baseColor.R * inv),
                (byte)(c.G * t + baseColor.G * inv),
                (byte)(c.B * t + baseColor.B * inv));
        }
    }
}