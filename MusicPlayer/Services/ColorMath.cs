using System;
using System.Windows.Media;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 颜色运算的唯一实现处：主题调色、封面取色、歌词渐隐覆盖层共用。
    /// 两个混合函数的语义不同，命名上明确区分，避免再出现"参数顺序相反"的重复实现：
    /// - <see cref="Lerp"/>：from → to（t=0 取 from，t=1 取 to），用于"从 A 过渡到 B"。
    /// - <see cref="Mix"/>：把 color 按 t 叠到 base 上（t=0 取 base，t=1 取 color），用于"以 base 为底混入 color"。
    /// </summary>
    internal static class ColorMath
    {
        /// <summary>线性插值：t=0 返回 from，t=1 返回 to。</summary>
        public static Color Lerp(Color from, Color to, double t)
        {
            t = Math.Clamp(t, 0, 1);
            return Color.FromRgb(
                (byte)Math.Round(from.R + (to.R - from.R) * t),
                (byte)Math.Round(from.G + (to.G - from.G) * t),
                (byte)Math.Round(from.B + (to.B - from.B) * t));
        }

        /// <summary>以 base 为底混入 color：t 越大越接近 color（t=0 返回 base）。</summary>
        public static Color Mix(Color color, Color baseColor, double t)
        {
            t = Math.Clamp(t, 0, 1);
            double inv = 1 - t;
            return Color.FromRgb(
                (byte)Math.Round(color.R * t + baseColor.R * inv),
                (byte)Math.Round(color.G * t + baseColor.G * inv),
                (byte)Math.Round(color.B * t + baseColor.B * inv));
        }

        /// <summary>向白色线性混合：t=0 不变，t=1 为白。</summary>
        public static Color MixWithWhite(Color color, double t) =>
            Color.FromRgb(
                (byte)Math.Round(color.R + (255 - color.R) * t),
                (byte)Math.Round(color.G + (255 - color.G) * t),
                (byte)Math.Round(color.B + (255 - color.B) * t));

        /// <summary>按比例整体缩放 RGB（用于强调色 hover 等派生色）。</summary>
        public static Color Scale(Color color, double k) =>
            Color.FromRgb((byte)(color.R * k), (byte)(color.G * k), (byte)(color.B * k));

        public static Color WithAlpha(Color color, byte alpha) =>
            Color.FromArgb(alpha, color.R, color.G, color.B);

        /// <summary>把带 alpha 的 over 压到不透明的 below 上，得到合成后的不透明色。</summary>
        public static Color CompositeOver(Color over, Color below)
        {
            double a = over.A / 255.0;
            return Color.FromArgb(255,
                (byte)Math.Round(over.R * a + below.R * (1 - a)),
                (byte)Math.Round(over.G * a + below.G * (1 - a)),
                (byte)Math.Round(over.B * a + below.B * (1 - a)));
        }

        /// <summary>深色底上的最低可读亮度：把颜色沿白色方向抬到 minLuma（保持色相倾向）。</summary>
        public static Color LiftForDark(Color color, double minLuma)
        {
            double luma = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
            if (luma >= minLuma) return color;
            double t = (minLuma - luma) / Math.Max(1, 255 - luma);
            return Color.FromRgb(
                (byte)Math.Round(color.R + (255 - color.R) * t),
                (byte)Math.Round(color.G + (255 - color.G) * t),
                (byte)Math.Round(color.B + (255 - color.B) * t));
        }

        /// <summary>sRGB 相对亮度（WCAG），用于对比度计算。</summary>
        public static double RelativeLuminance(Color color)
        {
            static double Lin(byte v)
            {
                double s = v / 255.0;
                return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Lin(color.R) + 0.7152 * Lin(color.G) + 0.0722 * Lin(color.B);
        }

        /// <summary>WCAG 对比度（1~21）。</summary>
        public static double ContrastRatio(Color a, Color b)
        {
            double la = RelativeLuminance(a), lb = RelativeLuminance(b);
            double hi = Math.Max(la, lb), lo = Math.Min(la, lb);
            return (hi + 0.05) / (lo + 0.05);
        }
    }
}
