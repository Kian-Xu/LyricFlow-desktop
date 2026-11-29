using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 封面取色工具。统计封面 32×32 缩略图得到主色（背景染色）与次要色（强调色）。
    /// 与具体渲染实现解耦，供主界面染色、全屏歌词背景、动态壁纸共用。
    /// </summary>
    internal static class ColorSampler
    {
        internal static readonly Color DefaultBg = Color.FromRgb(0x1A, 0x1A, 0x2E);

        internal static Color ExtractDominantColor(BitmapSource? source)
        {
            if (source == null || source.PixelWidth <= 0 || source.PixelHeight <= 0)
                return DefaultBg;

            try
            {
                const int S = 32;
                var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                var scaled = new TransformedBitmap(converted,
                    new ScaleTransform((double)S / source.PixelWidth, (double)S / source.PixelHeight));
                scaled.Freeze();

                var pixels = new byte[S * S * 4];
                scaled.CopyPixels(pixels, S * 4, 0);

                long r = 0, g = 0, b = 0, count = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    if (pixels[i + 3] < 128) continue;
                    int red = pixels[i + 2], green = pixels[i + 1], blue = pixels[i];
                    int brightness = (red + green + blue) / 3;
                    if (brightness < 25 || brightness > 235) continue;
                    r += red; g += green; b += blue; count++;
                }

                if (count == 0) return DefaultBg;

                double avgR = (double)r / count;
                double avgG = (double)g / count;
                double avgB = (double)b / count;

                // Boost saturation aggressively for a vivid background.
                double mean = (avgR + avgG + avgB) / 3;
                avgR += (avgR - mean) * 0.80;
                avgG += (avgG - mean) * 0.80;
                avgB += (avgB - mean) * 0.80;

                return Color.FromRgb(
                    (byte)Math.Clamp(avgR, 0, 255),
                    (byte)Math.Clamp(avgG, 0, 255),
                    (byte)Math.Clamp(avgB, 0, 255));
            }
            catch
            {
                return DefaultBg;
            }
        }

        /// <summary>封面"次要色"：与主色差异明显的一类颜色，用作强调色。
        /// 采样 32×32 缩略图，按每通道 4bit 分桶统计；先排除中性色（灰/白/黑）与过于接近主色的
        /// 像素取权重最高的桶，取不到时再放宽阈值重取一遍（保证暗调封面也有结果），
        /// 最后统一把饱和度/明度夹到"可做强调色"的区间，保证浅色/深色主题下都够亮、够醒目。</summary>
        internal static Color? ExtractSecondaryColor(BitmapSource? source, Color? dominant = null)
        {
            if (source == null || source.PixelWidth <= 0 || source.PixelHeight <= 0) return null;

            try
            {
                const int S = 32;
                var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                var scaled = new TransformedBitmap(converted,
                    new ScaleTransform((double)S / source.PixelWidth, (double)S / source.PixelHeight));
                scaled.Freeze();

                var pixels = new byte[S * S * 4];
                scaled.CopyPixels(pixels, S * 4, 0);

                var main = dominant ?? ExtractDominantColor(source);

                // 黑白灰风格封面（整张封面几乎没有彩色像素）：色相无意义，强行取色只会得到
                // 灰色被提饱和后的褐色/橄榄色。直接返回 null，由上层改用中性灰黑强调色。
                if (IsNearGrayscale(pixels)) return null;

                // 两遍取色：先严格（鲜艳、且与主色有明显区分）；失败再放宽阈值，
                // 否则几乎全黑/低饱和的封面会直接取不到颜色，强调色退回自定义色，
                // 看起来就与封面"毫不相干"（暗色封面上很常见）。
                var avg = PickBucket(pixels, main, 40, 0.22, 160, 3);  // 严格：饱和度高、与主色区分大
                bool relaxed = false;
                if (!avg.HasValue)
                {
                    avg = PickBucket(pixels, main, 12, 0.05, 40, 2);    // 宽松：暗调 / 低饱和封面
                    relaxed = true;
                }
                if (!avg.HasValue) return null;

                var (h, s, l) = ToHsl(avg.Value);
                // 接近灰阶（黑白灰风格封面）：色相没有意义，若强行提饱和会得到与封面无关的
                // 褐色/橄榄色。此时返回 null，由上层改用中性的灰黑强调色。
                if (s < 0.18) return null;
                if (relaxed)
                {
                    // 暗调封面取到的原色本身很暗很闷，只做"够看得清"的提亮，
                    // 饱和度也压低一些，避免变成刺眼的荧光色。
                    s = Math.Min(Math.Max(s, 0.45), 0.70);
                    l = Math.Min(Math.Max(l, 0.47), 0.58);
                }
                else
                {
                    s = Math.Min(Math.Max(s, 0.58), 0.92);             // 提饱和，避免发灰
                    l = Math.Min(Math.Max(l, 0.44), 0.62);             // 夹明度，深色主题也看得清
                }
                // 黄/青等高亮度色即使 HSL 明度不高，实际视觉仍然刺眼（浅色背景上的歌词尤其明显）。
                // 取色规则不变，只在最终输出前压一下过亮颜色。
                return ToneAccentForReadability(FromHsl(h, s, l));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>强调色用于文字/歌词时，把感知亮度过高的颜色整体压暗（保持色相）。
        /// 只处理封面/图片自动取色的结果，用户自定义强调色不受影响。</summary>
        internal static Color ToneAccentForReadability(Color color)
        {
            // 感知亮度：0–255。超过阈值的颜色（黄、青、亮绿）在浅色背景上对比度不足。
            const double MaxLuma = 200.0;
            double luma = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
            if (luma <= MaxLuma) return color;

            double scale = MaxLuma / luma;
            return Color.FromRgb(
                (byte)Math.Round(color.R * scale),
                (byte)Math.Round(color.G * scale),
                (byte)Math.Round(color.B * scale));
        }

        /// <summary>封面渐变第二色（颜色 B）：保持颜色 A 的色相，按主题取饱和度/明度：
        /// 浅色 S=100% / L=80%（如 HSL 324,63%,88% → 324,100%,80%），
        /// 深色 S=80% / L=25%（如 HSL 308,12%,25% → 308,80%,25%）。
        /// 灰阶色没有有效色相，只按目标明度取灰，避免凭空出现偏色。</summary>
        internal static Color MakeCoverGradientEnd(Color color, bool dark)
        {
            var (h, s, _) = ToHsl(color);
            double saturation = dark ? 0.80 : 1.00;
            double lightness = dark ? 0.25 : 0.80;
            return s < 0.04
                ? FromHsl(0, 0, lightness)
                : FromHsl(h, saturation, lightness);
        }

        /// <summary>取源图指定像素区域的平均颜色（忽略全透明像素）。
        /// 供图片背景模式下让歌词渐隐覆盖层取到卡片下方实际透出的图片底色。</summary>
        internal static Color AverageColor(BitmapSource source, Int32Rect region)
        {
            try
            {
                if (region.Width <= 0 || region.Height <= 0) return Colors.Gray;
                var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
                var cropped = new CroppedBitmap(converted, region);
                int stride = region.Width * 4;
                var pixels = new byte[stride * region.Height];
                cropped.CopyPixels(pixels, stride, 0);

                long r = 0, g = 0, b = 0, count = 0;
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    if (pixels[i + 3] < 128) continue;
                    b += pixels[i];
                    g += pixels[i + 1];
                    r += pixels[i + 2];
                    count++;
                }
                if (count == 0) return Colors.Gray;
                return Color.FromRgb((byte)(r / count), (byte)(g / count), (byte)(b / count));
            }
            catch { return Colors.Gray; }
        }

        /// <summary>判断封面是否为"黑白灰风格"：不透明像素里明显带彩色的占比极低
        /// （过黑/过白的像素本身没有色相，不计入）。这类封面取任何颜色都只能靠"提饱和"，
        /// 结果与封面无关，应改用中性灰黑强调色。</summary>
        private static bool IsNearGrayscale(byte[] pixels)
        {
            long opaque = 0, chromatic = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] < 128) continue;
                opaque++;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                if (max < 40 || min > 235) continue;              // 过黑 / 过白：无色相可言
                if ((double)(max - min) / max >= 0.20) chromatic++;
            }
            return opaque == 0 || chromatic < opaque * 0.03;
        }

        /// <summary>在 12bit 颜色直方图（每通道 4bit）里挑权重最高的桶并求均值。
        /// 阈值由调用方给出：越宽松越能覆盖暗调封面。取不到返回 null。</summary>
        private static Color? PickBucket(byte[] pixels, Color main,
            int minMax, double minSat, int minMainDist, int minCount)
        {
            const int Buckets = 4096;
            var counts = new int[Buckets];
            var sumR = new int[Buckets];
            var sumG = new int[Buckets];
            var sumB = new int[Buckets];

            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] < 128) continue;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                int max = Math.Max(r, Math.Max(g, b));
                int min = Math.Min(r, Math.Min(g, b));
                if (max < minMax || min > 235) continue;          // 过黑 / 过白
                double sat = max <= 0 ? 0 : (double)(max - min) / max;
                if (sat < minSat) continue;                        // 中性色（灰、白、黑）不做强调色
                // 与主色太接近的像素排除，否则强调色会和背景融在一起
                if (Math.Abs(r - main.R) + Math.Abs(g - main.G) + Math.Abs(b - main.B) < minMainDist) continue;

                int key = (r >> 4) << 8 | (g >> 4) << 4 | (b >> 4);
                counts[key]++;
                sumR[key] += r; sumG[key] += g; sumB[key] += b;
            }

            int best = -1;
            for (int k = 0; k < Buckets; k++)
            {
                if (counts[k] < minCount) continue;                // 像素太少视为噪点
                if (best < 0 || counts[k] > counts[best]) best = k;
            }
            if (best < 0) return null;

            return Color.FromRgb(
                (byte)(sumR[best] / counts[best]),
                (byte)(sumG[best] / counts[best]),
                (byte)(sumB[best] / counts[best]));
        }

        private static (double h, double s, double l) ToHsl(Color c)
        {
            double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            double l = (max + min) / 2;
            if (max == min) return (0, 0, l);
            double d = max - min;
            double s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            double h;
            if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            return (h / 6, s, l);
        }

        private static Color FromHsl(double h, double s, double l)
        {
            if (s <= 0) return Color.FromRgb((byte)(l * 255), (byte)(l * 255), (byte)(l * 255));
            double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            double p = 2 * l - q;
            return Color.FromRgb(Channel(p, q, h + 1.0 / 3), Channel(p, q, h), Channel(p, q, h - 1.0 / 3));

            static byte Channel(double p, double q, double t)
            {
                if (t < 0) t += 1;
                if (t > 1) t -= 1;
                double v = t < 1.0 / 6 ? p + (q - p) * 6 * t
                         : t < 0.5 ? q
                         : t < 2.0 / 3 ? p + (q - p) * (2.0 / 3 - t) * 6
                         : p;
                return (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
            }
        }

        internal static Color ScaleColor(Color c, double factor) =>
            Color.FromRgb((byte)(c.R * factor), (byte)(c.G * factor), (byte)(c.B * factor));
    }
}
