using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 封面取色工具。统计封�?32×32 缩略图得到主色（背景染色）与次要色（强调色）�?
    /// 与具体渲染实现解耦，供主界面染色、全屏歌词背景、动态壁纸共用�?
    /// </summary>
    internal static class ColorSampler
    {
        internal static readonly Color DefaultBg = Color.FromRgb(0x1A, 0x1A, 0x2E);

        internal static Color ExtractDominantColor(BitmapSource? source)
        {
            var pixels = Downsample32(source);
            return pixels == null ? DefaultBg : DominantFromPixels(pixels);
        }

        /// <summary>把封面缩略到 32×32 BGRA 并取出像素（两次取色共用，避免重复转换/缩放）。</summary>
        private static byte[]? Downsample32(BitmapSource? source)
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
                return pixels;
            }
            catch { return null; }
        }

        /// <summary>由 32×32 像素求主色：过滤过暗/过亮/半透明像素后取均值并提饱和。</summary>
        private static Color DominantFromPixels(byte[] pixels)
        {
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

        /// <summary>封面"次要�?：封面上最醒目、最适合做界面强调色的一类颜色�?
        /// 采样 32×32 缩略图，按每通道 4bit 分桶统计；先排除中性色（灰/�?黑）�?
        /// 再按"像素�?× 饱和度�?给每个色桶打分（只按像素数会让人物肤色、暖色高光这�?
        /// 大面积低饱和色压过封面真正的品牌色，例如深色底上的高饱和红字）；
        /// 明度过高的色桶（天空/水面高光）额外降权，避免取到刺眼的亮�?亮黄�?
        /// 取不到时再放宽阈值重取一遍（保证暗调封面也有结果），
        /// 最后统一把饱和度/明度夹到"可做强调�?的区间；�?蓝的明度上限更低�?
        /// 让浅蓝封面得到稳重的深蓝而不是荧光青�?/summary>
        internal static Color? ExtractSecondaryColor(BitmapSource? source, Color? dominant = null)
        {
            if (source == null || source.PixelWidth <= 0 || source.PixelHeight <= 0) return null;

            try
            {
                var pixels = Downsample32(source);
                if (pixels == null) return null;

                var main = dominant ?? DominantFromPixels(pixels);

                // 黑白灰风格封面（整张封面几乎没有彩色像素）：色相无意义，强行取色只会得到
                // 灰色被提饱和后的褐色/橄榄色。直接返�?null，由上层改用中性灰黑强调色�?
                if (IsNearGrayscale(pixels)) return null;

                // 两遍取色：先严格（足够鲜艳、且不与主色同调）；失败再放宽阈值，
                // 否则几乎全黑/低饱和的封面会直接取不到颜色，强调色退回自定义色，
                // 看起来就与封�?毫不相干"（暗色封面上很常见）�?
                var avg = PickAccentBucket(pixels, main, 40, 0.22, 6);  // 严格：鲜艳、与主色区分
                bool relaxed = false;
                if (!avg.HasValue)
                {
                    avg = PickAccentBucket(pixels, main, 12, 0.08, 3);   // 宽松：暗�?/ 低饱和封�?
                    relaxed = true;
                }
                if (!avg.HasValue) return null;

                var (h, s, l) = ToHsl(avg.Value);
                // 接近灰阶（黑白灰风格封面）：色相没有意义，若强行提饱和会得到与封面无关的
                // 褐色/橄榄色。此时返�?null，由上层改用中性的灰黑强调色�?
                if (s < 0.18) return null;
                if (relaxed)
                {
                    // 暗调封面取到的原色本身很暗很闷，只做"够看得清"的提亮，
                    // 饱和度也压低一些，避免变成刺眼的荧光色�?
                    s = Math.Min(Math.Max(s, 0.45), 0.70);
                    l = Math.Min(Math.Max(l, 0.47), 0.58);
                }
                else
                {
                    s = Math.Min(Math.Max(s, 0.58), 0.92);             // 提饱和，避免发灰
                    // �?蓝在浅色背景上视觉最亮（浅蓝封面常取到刺眼的亮青），
                    // 明度上限再压一档，取色偏向更稳的深蓝；其它色相保持原上限，
                    // 避免把红/橙等本来合适的强调色一并压暗�?
                    double hueDeg = h * 360.0;
                    double maxL = hueDeg >= 165.0 && hueDeg <= 265.0 ? 0.46 : 0.62;
                    l = Math.Min(Math.Max(l, 0.44), maxL);
                }
                // �?青等高亮度色即使 HSL 明度不高，实际视觉仍然刺眼（浅色背景上的歌词尤其明显）�?
                // 取色规则不变，只在最终输出前压一下过亮颜色�?
                var accent = ToneAccentForReadability(FromHsl(h, s, l));

                // 极亮强调色（典型金色/亮黄）在浅色卡片上对比不足时，优�?换一个封面里的颜�?�?
                // 从同一张封面的其它色桶里挑一个压深后仍够醒目的（排除背景主色），
                // 而不是把原色直接压暗成图中不存在的颜色。找不到合适候选时才保留原色�?
                if (!relaxed)
                {
                    var surface = EstimateLightSurface(main);
                    if (IsTooLightOnSurface(accent, surface))
                    {
                        var alternative = PickReadableAlternative(pixels, main, surface);
                        if (alternative.HasValue) return alternative.Value;
                    }
                }
                return accent;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>强调色用于文�?歌词时，把感知亮度过高的颜色整体压暗（保持色相）�?
        /// 只处理封�?图片自动取色的结果，用户自定义强调色不受影响�?/summary>
        internal static Color ToneAccentForReadability(Color color)
        {
            // 感知亮度�?�?55。超过阈值的颜色（黄、青、亮绿）在浅色背景上对比度不足�?
            const double MaxLuma = 200.0;
            double luma = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
            if (luma <= MaxLuma) return color;

            double scale = MaxLuma / luma;
            return Color.FromRgb(
                (byte)Math.Round(color.R * scale),
                (byte)Math.Round(color.G * scale),
                (byte)Math.Round(color.B * scale));
        }

        /// <summary>封面渐变第二色（颜色 B）：保持颜色 A 的色相�?
        /// 浅色主题（依据设计稿的多�?A/B 取色样本）：B 的明度固�?75%�?
        /// 饱和度按“A 越浅、越鲜艳，B 越饱和”的规律�?27 + 0.36×A_S + (100−A_L)�?
        /// 深色主题：S=80% / L=25%。灰阶色没有有效色相，只按目标明度取灰，避免凭空出现偏色�?/summary>
        internal static Color MakeCoverGradientEnd(Color color, bool dark)
        {
            var (h, s, l) = ToHsl(color);
            // 取色面板以整数色相展示（A �?H 324.3 显示�?324），
            // 按整数色相推导才能得到与设计稿一致的 B�?
            h = Math.Round(h * 360.0) / 360.0;

            double lightness = dark ? 0.25 : 0.75;
            if (s < 0.04) return FromHsl(0, 0, lightness);

            double saturation;
            if (dark)
            {
                saturation = 0.80;
            }
            else
            {
                double sPct = 27.0 + 0.36 * (s * 100.0) + (100.0 - l * 100.0);
                saturation = Math.Clamp(sPct, 0, 100) / 100.0;
            }
            return FromHsl(h, saturation, lightness);
        }

        /// <summary>取源图指定像素区域的平均颜色（忽略全透明像素）�?
        /// 供图片背景模式下让歌词渐隐覆盖层取到卡片下方实际透出的图片底色�?/summary>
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

        /// <summary>判断封面是否�?黑白灰风�?：不透明像素里明显带彩色的占比极�?
        /// （过�?过白的像素本身没有色相，不计入）。这类封面取任何颜色都只能靠"提饱�?�?
        /// 结果与封面无关，应改用中性灰黑强调色�?/summary>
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

        /// <summary>�?12bit 颜色直方图（每通道 4bit）里挑最适合做强调色的桶并求均值�?
        /// 阈值由调用方给出：越宽松越能覆盖暗调封面�?
        /// 选桶规则：像素数开方后乘以饱和度平方（<c>√count × sat²</c>）—�?
        /// 既不会让几颗噪点胜出，也不会让大面积但偏灰的肤色/高光淹没封面真正鲜艳的颜色；
        /// 明度超过 0.62 的亮部再按超出量降权，优先选更深、更实的颜色�?
        /// 与主�?同色相同�?的桶会排除，否则强调色会和背景融在一起；
        /// 但同色相、更鲜艳的颜色保留，因为封面的品牌色往往就是主色的高饱和版本�?
        /// 取不到返�?null�?/summary>
        private static Color? PickAccentBucket(byte[] pixels, Color main,
            int minMax, double minSat, int minCount)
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

                int key = (r >> 4) << 8 | (g >> 4) << 4 | (b >> 4);
                counts[key]++;
                sumR[key] += r; sumG[key] += g; sumB[key] += b;
            }

            var (mainH, mainS, mainL) = ToHsl(main);
            int best = -1;
            double bestScore = 0;
            for (int k = 0; k < Buckets; k++)
            {
                if (counts[k] < minCount) continue;                // 像素太少视为噪点

                var c = Color.FromRgb(
                    (byte)(sumR[k] / counts[k]),
                    (byte)(sumG[k] / counts[k]),
                    (byte)(sumB[k] / counts[k]));
                var (h, s, l) = ToHsl(c);

                // 同色相且饱和/明度都贴近主色：强调色与背景会糊成一片，跳过�?
                if (HueDistance(h, mainH) <= 15.0 / 360.0 &&
                    Math.Abs(s - mainS) <= 0.10 && Math.Abs(l - mainL) <= 0.15)
                    continue;

                double score = Math.Sqrt(counts[k]) * s * s;
                // 明度很高的色桶多是天�?水面/反光高光，做强调色会刺眼�?
                // 按超出量降权，让�?�?、更深的颜色胜出（例如浅蓝封面取到深蓝而不是亮青）�?
                if (l > 0.62)
                    score *= Math.Max(0.25, 1.0 - (l - 0.62) * 2.4);
                if (best < 0 || score > bestScore)
                {
                    best = k;
                    bestScore = score;
                }
            }
            if (best < 0) return null;

            return Color.FromRgb(
                (byte)(sumR[best] / counts[best]),
                (byte)(sumG[best] / counts[best]),
                (byte)(sumB[best] / counts[best]));
        }

        /// <summary>
        /// 极亮强调色（典型金色/亮黄）在浅色卡片上对比不足时，改取封面里的另一个颜色：
        /// 只从与背景同色系（色相接近）的色块里挑，避免换成互补色后与背景过于突兀�?
        /// 候选需要压深后仍有足够对比，按原评分取最醒目的一档。找不到合适候选时返回 null�?
        /// </summary>
        private static Color? PickReadableAlternative(byte[] pixels, Color main, Color surface)
        {
            const int Buckets = 4096;
            const double MinContrast = 3.5;
            const double MaxHueDistance = 25.0 / 360.0;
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
                if (max < 40 || min > 235) continue;
                double sat = max <= 0 ? 0 : (double)(max - min) / max;
                if (sat < 0.22) continue;
                int key = (r >> 4) << 8 | (g >> 4) << 4 | (b >> 4);
                counts[key]++;
                sumR[key] += r; sumG[key] += g; sumB[key] += b;
            }

            var (mainH, mainS, mainL) = ToHsl(main);
            int best = -1;
            double bestScore = 0;
            for (int k = 0; k < Buckets; k++)
            {
                if (counts[k] < 3) continue; // 备选允许来自更小的点缀色块
                var c = Color.FromRgb(
                    (byte)(sumR[k] / counts[k]),
                    (byte)(sumG[k] / counts[k]),
                    (byte)(sumB[k] / counts[k]));
                var (h, s, l) = ToHsl(c);

                // 与背景主色同色同调：换过去仍然会和背景融在一起，跳过�?
                if (HueDistance(h, mainH) <= 15.0 / 360.0 &&
                    Math.Abs(s - mainS) <= 0.10 && Math.Abs(l - mainL) <= 0.15)
                    continue;

                // 只换同色系的颜色：跨色相（如暖粉底配青绿）虽然对比高，但看起来最突兀�?
                if (HueDistance(h, mainH) > MaxHueDistance) continue;

                var candidate = FinalizeAlternativeColor(h, s, l);
                if (ColorMath.ContrastRatio(candidate, surface) < MinContrast) continue;

                double score = Math.Sqrt(counts[k]) * s * s;
                if (l > 0.62) score *= Math.Max(0.25, 1.0 - (l - 0.62) * 2.4);
                if (best < 0 || score > bestScore)
                {
                    best = k;
                    bestScore = score;
                }
            }
            if (best < 0) return null;

            var (bh, bs, bl) = ToHsl(Color.FromRgb(
                (byte)(sumR[best] / counts[best]),
                (byte)(sumG[best] / counts[best]),
                (byte)(sumB[best] / counts[best])));
            return FinalizeAlternativeColor(bh, bs, bl);
        }

        /// <summary>备用强调色的收尾：饱和度夹到可读区间，明度允许比主取色更深（低至 0.26）�?/summary>
        private static Color FinalizeAlternativeColor(double h, double s, double l)
        {
            double maxL = h * 360.0 >= 165.0 && h * 360.0 <= 265.0 ? 0.46 : 0.62;
            return ToneAccentForReadability(
                FromHsl(h, Math.Min(Math.Max(s, 0.58), 0.92), Math.Min(Math.Max(l, 0.26), maxL)));
        }

        /// <summary>按浅色主题估算歌词卡片表面色：封面主�?�?染色页面 �?50% 白色卡片�?/summary>
        private static Color EstimateLightSurface(Color main)
        {
            var tint = ColorMath.MixWithWhite(main, 0.55);
            var page = ColorMath.Mix(tint, Color.FromRgb(0xF5, 0xF6, 0xF8), 0.55);
            return ColorMath.Mix(page, Colors.White, 0.5);
        }

        /// <summary>极亮且与浅色表面几乎融在一起：需要改用其它封面色或做压深</summary>
        private static bool IsTooLightOnSurface(Color accent, Color surface)
        {
            double luma = 0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B;
            return luma >= 185.0 && ColorMath.ContrastRatio(accent, surface) < 2.0;
        }

        /// <summary>色相环上的最短距离（0~0.5）</summary>
        private static double HueDistance(double h1, double h2)
        {
            double d = Math.Abs(h1 - h2);
            return Math.Min(d, 1.0 - d);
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
