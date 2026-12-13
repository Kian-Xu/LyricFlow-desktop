using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.ViewModels;

namespace MusicPlayer
{
    /// <summary>设置页：主题/强调色/封面染色、背景图、设置目录联动。</summary>
    public partial class MainWindow
    {
        // ---- 外观设置（主题 / 强调色 / 封面主色染色）----

        private Color? _coverColor;

        /// <summary>按当前外观设置刷新全局配色，并同步设置页控件状态。</summary>
        private void ApplyAppearance()
        {
            // 强调色用"实际生效色"：开启封面染色时取自封面次要色，否则为用户自定义色
            ThemeService.SetComponentOpacity(_vm.EffectiveComponentOpacity);
            ThemeService.Apply(_vm.ThemeDark, _vm.EffectiveAccentHex, _vm.BackgroundStyle == "none");
            // 图片背景启用时染色不生效（CoverTintActive=false），界面回到纯主题色
            ThemeService.ApplyCoverTint(_coverColor, _vm.CoverTintActive);
            UpdateCoverGradient();
            RefreshLyricsFadeOverlay();
            ApplyAccentToLocalBrushes();
            // 导航栏选中态是代码赋的本地值，ThemeService 会替换画刷实例，
            // 必须重新赋值，否则要等切换页面才更新
            UpdateNavButtons();
            SyncAppearanceControls();
        }

        /// <summary>
        /// 歌词对齐：普通模式全部居中；进入歌词全屏后，正文/逐字行左对齐、对唱行右对齐。
        /// 对齐由 SkiaLyricsView 内部按全屏状态计算，这里只需同步控件状态。
        /// </summary>
        private void ApplyLyricAlignment()
        {
            LyricsView.SetFullscreen(_isLyricsFullscreen);
        }

        /// <summary>歌词字号随窗口长宽自动调节：分别按高度 4.5%、宽度 2.5% 计算，
        /// 取较小值以同时适配两个方向（默认 1440×870 ≈36px，最小 1060×700 ≈26px），
        /// 不设上限。窗口缩放时经 VM.LyricFontSize 触发 ApplyLyricFontSize 全量联动。</summary>
        private void UpdateAutoLyricFontSize()
        {
            double h = ActualHeight > 1 ? ActualHeight : Height;
            double w = ActualWidth > 1 ? ActualWidth : Width;
            if (h <= 1 || w <= 1) return;
            double size = Math.Min(h * 0.045, w * 0.025);
            _vm.LyricFontSize = (int)Math.Clamp(Math.Round(size),
                MainViewModel.MinLyricFontSize, MainViewModel.MaxLyricFontSize);
        }

        /// <summary>把当前字号/字重同步给 Skia 歌词控件。
        /// 字号由 UpdateAutoLyricFontSize 自动计算，行高/副行比例全部在控件内部计算。</summary>
        private void ApplyLyricFontSize()
        {
            LyricsView.SetFont(_vm.LyricFontSize, _vm.LyricFontWeight);
        }

        /// <summary>按设置页的"歌词字重"同步 Skia 歌词控件的字重（细/正常/粗）。</summary>
        private void ApplyLyricFontWeight()
        {
            LyricsView.SetFont(_vm.LyricFontSize, _vm.LyricFontWeight);

            if (LyricWeightThinBtn != null)
            {
                LyricWeightThinBtn.IsChecked = _vm.LyricFontWeight == 0;
                LyricWeightMediumBtn.IsChecked = _vm.LyricFontWeight == 1;
                LyricWeightHeavyBtn.IsChecked = _vm.LyricFontWeight == 2;
            }

            LyricsView.SetFont(_vm.LyricFontSize, _vm.LyricFontWeight);
        }

        /// <summary>强调色/主题变化后，刷新 Skia 歌词视图的歌词颜色
        /// （已唱 = 强调色；未唱 = 强调色的同调淡底；译文再淡一档）。</summary>
        private void ApplyAccentToLocalBrushes()
        {
            // 歌词高亮必须用强调色本身；AccentHoverBrush 是按钮悬浮用的加深色，
            // 直接拿来染歌词会让高亮字整体偏暗、与主题强调色不一致。
            var accentColor = Color.FromRgb(0x4F, 0x46, 0xE5);
            if (TryFindResource("AccentBrush") is SolidColorBrush accent)
                accentColor = accent.Color;

            var card = TryFindResource("CardBrush") is SolidColorBrush cardBrush
                ? cardBrush.Color
                : Colors.White;

            var inactiveColor = Color.FromRgb(0x9A, 0xA0, 0xA6);
            var translationColor = inactiveColor;
            // 歌词实际叠在"半透明卡片 + 页面底色"上，先取歌词区中心的真实背景并把卡片合成进去；
            // 深浅主题都按这个真实底色推导未唱/译文色，换封面或图片背景时会自动跟着变。
            var backdrop = ColorMath.CompositeOver(card, GetLyricsBackdropPageColor());
            if (_vm.ThemeDark)
            {
                // 深色主题：不再用固定的中性灰（在彩色封面上会显得突兀），而是把强调色按比例
                // 混入歌词区真实背景，得到与背景同色相的暖/冷灰；深色底上再把明度抬到可读区间。
                inactiveColor = ColorMath.LiftForDark(ColorMath.Lerp(backdrop, accentColor, 0.30), 112);
                translationColor = ColorMath.LiftForDark(ColorMath.Lerp(backdrop, accentColor, 0.22), 96);
            }
            else
            {
                // 浅色主题（方案 A）：未唱色 = 强调色 28% 混入背景、译文 22%。
                // 这样底色与唱词同色相，像"未点亮的同一句话"，而不是一块中性灰。
                // 两个颜色都是不透明实色：逐字擦除的四段软边渐变与强调辉光都不经过
                // 颜色透明度，软边界宽度、辉光强度与修改前完全一致。
                inactiveColor = ColorMath.Lerp(backdrop, accentColor, 0.28);
                translationColor = ColorMath.Lerp(backdrop, accentColor, 0.22);
            }

            LyricsView.SetColors(accentColor, inactiveColor, translationColor);
            ApplyDesktopLyricsColors(accentColor, inactiveColor, translationColor, card);
            UpdateModeButtons();
        }

        /// <summary>把同一套歌词配色套到桌面歌词窗口，并把背景固定为软件整体页面背景。</summary>
        private void ApplyDesktopLyricsColors(Color accent, Color inactive, Color translation, Color card)
        {
            if (_desktopLyrics == null) return;
            _desktopLyrics.ApplyColors(accent, inactive, translation, card);
            _desktopLyrics.ApplyBackground(GetDesktopLyricsBackgroundBrush());
        }

        /// <summary>桌面歌词固定背景：封面颜色模式取页面 A→B 渐变的 A 色（单色），
        /// 其余用页面底色；与「组件透明度」无关，不透明。</summary>
        private Brush GetDesktopLyricsBackgroundBrush()
        {
            if (_vm.CoverTintActive && CoverGradientLayer.Visibility == Visibility.Visible &&
                CoverGradientLayer.Background is LinearGradientBrush coverGradient &&
                coverGradient.GradientStops.Count > 0)
            {
                var a = new SolidColorBrush(coverGradient.GradientStops[0].Color);
                a.Freeze();
                return a;
            }

            var page = TryFindResource("PageBrush") is SolidColorBrush pb ? pb.Color : Colors.White;
            if (_vm.BackgroundStyle == "image")
                page = GetLyricsBackdropPageColor();

            var brush = new SolidColorBrush(page);
            brush.Freeze();
            return brush;
        }

        /// <summary>按开关/全屏状态显示或隐藏桌面歌词窗口（全局只保留一个窗口）。</summary>
        private void UpdateDesktopLyricsVisibility()
        {
            if (_vm.DesktopLyricsEnabled && !_isLyricsFullscreen)
            {
                if (_desktopLyrics == null)
                {
                    _desktopLyrics = new DesktopLyricsWindow(_vm, _playback);
                    _desktopLyrics.Closed += (_, _) => _desktopLyrics = null;
                    ApplyAccentToLocalBrushes(); // 同步最新主题/强调色与不透明底色
                }
                _desktopLyrics.SetLocked(_vm.DesktopLyricsLocked);
                if (!_desktopLyrics.IsVisible) _desktopLyrics.Show();
            }
            else
            {
                _desktopLyrics?.Hide();
            }
        }

        /// <summary>歌词区中心处、卡片下方的页面底色（纯色 / 封面双色渐变 / 图片背景）。</summary>
        private Color GetLyricsBackdropPageColor()
        {
            var fallback = TryFindResource("PageBrush") is SolidColorBrush page
                ? page.Color
                : Colors.White;
            try
            {
                if (BackdropRoot == null || LyricsView == null ||
                    LyricsView.ActualWidth <= 0 || LyricsView.ActualHeight <= 0)
                    return fallback;
                var center = LyricsView.TransformToAncestor(BackdropRoot)
                    .Transform(new Point(LyricsView.ActualWidth / 2, LyricsView.ActualHeight / 2));
                return GetPageBackdropColor(center);
            }
            catch (InvalidOperationException)
            {
                return fallback;
            }
        }

        private void OnCoverColorChanged(Color? c)
        {
            _coverColor = c;
            // 换歌后封面次要色可能变化，强调色也需要跟随，故整轮刷新外观
            ApplyAppearance();
        }

        // ---- 自定义图片背景 ----

        /// <summary>
        /// "封面颜色"背景：颜色 A 取当前生效的页面封面色（保持原有取色），
        /// 颜色 B 按设计稿规律由 A 推导并区分主题：
        /// 浅色主题：B 的明度固定 75%，饱和度按 A 的饱和度/明度规律推导；
        /// 深色主题：同色相、S=80%、L=25%。
        /// 两者组成从左上到右下的双色渐变。A 已由 ThemeService 按深浅主题混合过。
        /// </summary>
        private void UpdateCoverGradient()
        {
            if (CoverGradientLayer == null) return;

            if (!_vm.CoverTintActive || _coverColor == null ||
                TryFindResource("PageBrush") is not SolidColorBrush pageBrush)
            {
                CoverGradientLayer.Visibility = Visibility.Collapsed;
                CoverGradientLayer.Background = null;
                return;
            }

            var start = pageBrush.Color;
            var end = ColorSampler.MakeCoverGradientEnd(start, _vm.ThemeDark);
            var brush = new LinearGradientBrush(start, end, new Point(0, 0), new Point(1, 1));
            brush.Freeze();

            CoverGradientLayer.Background = brush;
            CoverGradientLayer.Visibility = Visibility.Visible;
        }

        private BitmapSource? _bgImage;
        private string? _bgImageLoadedPath;
        private string? _bgAccentKey; // 已采样强调色对应的图片路径（切回样式时触发重采样）
        private DispatcherTimer? _lyricAutoSizeTimer; // 歌词字号自适应防抖（合并连续 SizeChanged）

        /// <summary>图片路径/图片透明度变化：刷新图片层后，歌词卡片下方透出的页面底色也会变，
        /// 需要让渐隐覆盖层重新取色（卡片本身是半透明的）。</summary>
        private void OnBackgroundImageChanged()
        {
            ApplyBackgroundImage();
            RefreshLyricsFadeOverlay();
        }

        /// <summary>按当前设置刷新图片背景层：仅"图片背景"样式生效；路径与整体透明度。
        /// ImageBrush 按图片纵横比 UniformToFill 铺满整窗；换图后从图片自动采样强调色。</summary>
        private void ApplyBackgroundImage()
        {
            if (BgImageLayer == null) return;

            string? path = _vm.ImageBackdropActive ? _vm.BackgroundImagePath : null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                BgImageLayer.Visibility = Visibility.Collapsed;
                BgImageLayer.Background = null;
                _bgAccentKey = null; // 切走样式/移除图片会清掉采样色，切回时需重新采样
                _vm.SetBackgroundAccent(null, false);
                SyncBackgroundControls();
                return;
            }

            // 仅换图时才从磁盘解码（缓存原图，滑块拖动时不重复 IO）
            if (_bgImageLoadedPath != path)
            {
                try
                {
                    var bmp = ImageUtil.FromFile(path, ignoreColorProfile: true)
                        ?? throw new InvalidOperationException("背景图无法解码");
                    _bgImage = bmp;
                    _bgImageLoadedPath = path;
                }
                catch
                {
                    // 图片损坏/被占用：视为未设置，回退纯色背景
                    _bgImage = null;
                    _bgImageLoadedPath = null;
                    BgImageLayer.Visibility = Visibility.Collapsed;
                    BgImageLayer.Background = null;
                    _bgAccentKey = null;
                    _vm.SetBackgroundAccent(null, false);
                    SyncBackgroundControls();
                    return;
                }
            }

            // 强调色自动从图片选取：主色之外的次要色；黑白灰图用中性灰黑（随主题反转）。
            // 从其他背景样式切回时解码被缓存跳过，靠采样键判断需重新回填，避免强调色丢失。
            if (_bgImage != null && _bgAccentKey != path)
            {
                var dom = ColorSampler.ExtractDominantColor(_bgImage);
                var sec = ColorSampler.ExtractSecondaryColor(_bgImage, dom);
                _vm.SetBackgroundAccent(
                    sec.HasValue ? $"#{sec.Value.R:X2}{sec.Value.G:X2}{sec.Value.B:X2}" : null,
                    !sec.HasValue);
                _bgAccentKey = path;
            }

            if (_bgImage == null)
            {
                BgImageLayer.Visibility = Visibility.Collapsed;
                BgImageLayer.Background = null;
                SyncBackgroundControls();
                return;
            }

            // 拖动“图片透明度”时图片本身没变：只更新 Opacity，避免每次 Tick
            // 都新建 ImageBrush、重设 Background 并触发整层重绘。
            if (BgImageLayer.Background is ImageBrush currentBrush &&
                ReferenceEquals(currentBrush.ImageSource, _bgImage))
            {
                BgImageLayer.Opacity = _vm.BackgroundOpacity;
                BgImageLayer.Visibility = Visibility.Visible;
                SyncBackgroundControls();
                return;
            }

            var ib = new ImageBrush(_bgImage)
            {
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center,
            };
            ib.Freeze();

            BgImageLayer.Opacity = _vm.BackgroundOpacity;
            BgImageLayer.Background = ib;
            BgImageLayer.Visibility = Visibility.Visible;
            SyncBackgroundControls();
        }

        /// <summary>同步设置页"图片背景"控件状态：路径文本、移除按钮、两个滑块的显隐。</summary>
        private void SyncBackgroundControls()
        {
            if (BgImagePickBtn == null) return;
            bool has = _vm.ImageBackdropActive
                       && !string.IsNullOrWhiteSpace(_vm.BackgroundImagePath) && File.Exists(_vm.BackgroundImagePath);
            BgImagePathText.Text = has ? Path.GetFileName(_vm.BackgroundImagePath!) : "";
            BgImageClearBtn.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BgImagePick_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择背景图片",
                Filter = "图片文件 (*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp|所有文件 (*.*)|*.*",
            };
            if (!string.IsNullOrWhiteSpace(_vm.BackgroundImagePath))
            {
                try { dlg.InitialDirectory = Path.GetDirectoryName(_vm.BackgroundImagePath); } catch { /* 忽略 */ }
            }
            if (dlg.ShowDialog(this) == true)
                _vm.BackgroundImagePath = dlg.FileName;
        }

        private void BgImageClear_Click(object sender, RoutedEventArgs e) => _vm.BackgroundImagePath = null;

        /// <summary>背景样式下拉切换：无 / 封面颜色 / 图片背景。</summary>
        private void BgStyle_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_vm == null) return;
            if (sender is ComboBox cb && cb.SelectedItem is ComboBoxItem it && it.Tag is string tag)
                _vm.BackgroundStyle = tag;
        }

        /// <summary>歌词界面模式下拉切换：全屏中先退出当前全屏，下次点击封面按新模式进入。</summary>
        private void LyricsScreenMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLyricsFullscreen)
                SetLyricsFullscreen(false);
        }

        /// <summary>同步设置页外观控件（主题分段按钮、强调色十六进制输入框）。</summary>
        private void SyncAppearanceControls()
        {
            if (ThemeLightBtn == null) return;
            ThemeLightBtn.IsChecked = _vm.ThemeMode == AppThemeMode.Light;
            ThemeDarkBtn.IsChecked = _vm.ThemeMode == AppThemeMode.Dark;
            ThemeSystemBtn.IsChecked = _vm.ThemeMode == AppThemeMode.System;
            LyricWeightThinBtn.IsChecked = _vm.LyricFontWeight == 0;
            LyricWeightMediumBtn.IsChecked = _vm.LyricFontWeight == 1;
            LyricWeightHeavyBtn.IsChecked = _vm.LyricFontWeight == 2;
            if (!AccentHexBox.IsFocused)
                AccentHexBox.Text = NormalizeHex(_vm.AccentHex);
            BgStyleCombo.SelectedIndex = _vm.BackgroundStyle switch { "cover" => 1, "image" => 2, _ => 0 };
        }

        private static string NormalizeHex(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return ThemeService.DefaultAccentHex;
            var s = hex.Trim();
            if (!s.StartsWith("#")) s = "#" + s;
            return s.ToUpperInvariant();
        }

        // ---- 设置页左侧目录 ----

        private Button? _settingsTocActive;
        // 点击目录触发的程序化滚动会引发 ScrollChanged；抑制一次，避免高亮被
        // “当前视口顶部所在分区”覆盖（例如内容末尾的分区无法滚到顶部）。
        private bool _suppressSettingsTocScrollSpy;

        /// <summary>设置页目录点击：滚动到对应分区；"外观"回到页面顶部。</summary>
        private void SettingsToc_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || SettingsScroll == null) return;

            FrameworkElement? target = (btn.Tag as string) switch
            {
                "library" => SettingsSectionLibrary,
                "sources" => SettingsSectionSources,
                "extensions" => SettingsSectionExtensions,
                "smtc" => SettingsSectionSmtc,
                "share" => SettingsSectionShare,
                "about" => SettingsSectionAbout,
                _ => null // appearance：没有独立分区标题，直接回顶部
            };

            SuppressSettingsTocScrollSpy();

            if (target == null)
            {
                SettingsScroll.ScrollToTop();
                UpdateSettingsTocSelection(SettingsTocAppearance);
                return;
            }

            try
            {
                SettingsScroll.UpdateLayout();
                Point pos = target.TransformToAncestor(SettingsScroll).Transform(new Point(0, 0));
                double offset = SettingsScroll.VerticalOffset + pos.Y - 12;
                SettingsScroll.ScrollToVerticalOffset(
                    Math.Clamp(offset, 0, Math.Max(0, SettingsScroll.ScrollableHeight)));
            }
            catch
            {
                target.BringIntoView();
            }
            UpdateSettingsTocSelection(btn);
        }

        /// <summary>阻止随后的 ScrollChanged 覆盖本次点击的选中项（下一次滚动时恢复）。</summary>
        private void SuppressSettingsTocScrollSpy()
        {
            _suppressSettingsTocScrollSpy = true;
            Dispatcher.BeginInvoke(new Action(() => _suppressSettingsTocScrollSpy = false),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private void SettingsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_suppressSettingsTocScrollSpy) return;
            if (e.VerticalChange == 0 && e.ExtentHeightChange == 0) return;
            UpdateSettingsTocFromScroll();
        }

        private void SettingsPage_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!PageSettings.IsVisible) return;
            // 页面刚显示时布局尚未完成，延后到 Loaded 优先级再计算高亮。
            Dispatcher.BeginInvoke(new Action(UpdateSettingsTocFromScroll),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>按当前滚动位置高亮目录中对应的分区。</summary>
        private void UpdateSettingsTocFromScroll()
        {
            if (SettingsScroll == null || !PageSettings.IsVisible) return;

            var sections = new (Button Btn, FrameworkElement? Anchor)[]
            {
                (SettingsTocAppearance, SettingsPageTitle),
                (SettingsTocLibrary, SettingsSectionLibrary),
                (SettingsTocSources, SettingsSectionSources),
                (SettingsTocExtensions, SettingsSectionExtensions),
                (SettingsTocSmtc, SettingsSectionSmtc),
                (SettingsTocShare, SettingsSectionShare),
                (SettingsTocAbout, SettingsSectionAbout)
            };

            Button active = SettingsTocAppearance;
            // 滚到底部时最后几个分区无法滚到视口顶部，直接高亮最后一项。
            if (SettingsScroll.ScrollableHeight > 0 &&
                SettingsScroll.VerticalOffset >= SettingsScroll.ScrollableHeight - 0.5)
            {
                UpdateSettingsTocSelection(SettingsTocAbout);
                return;
            }

            double threshold = SettingsScroll.VerticalOffset + 48;
            foreach (var (sectionBtn, anchor) in sections)
            {
                if (anchor == null) continue;
                try
                {
                    double y = anchor.TransformToAncestor(SettingsScroll).Transform(new Point(0, 0)).Y
                               + SettingsScroll.VerticalOffset;
                    if (y <= threshold) active = sectionBtn;
                }
                catch { /* 尚未参与布局时忽略 */ }
            }
            UpdateSettingsTocSelection(active);
        }

        /// <summary>目录选中态：强调色文字 + 浅强调色底。
        /// 用动态资源引用而不是缓存画刷实例：封面染色/图片背景采样色/深浅主题切换时，
        /// ThemeService 会替换或改色这些资源，动态引用才能立即跟随。</summary>
        private void UpdateSettingsTocSelection(Button active)
        {
            if (ReferenceEquals(_settingsTocActive, active)) return;
            _settingsTocActive = active;

            foreach (var b in new[] { SettingsTocAppearance, SettingsTocLibrary, SettingsTocSources,
                                      SettingsTocExtensions, SettingsTocSmtc, SettingsTocShare, SettingsTocAbout })
            {
                if (ReferenceEquals(b, active))
                {
                    b.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
                    b.SetResourceReference(Control.BackgroundProperty, "AccentSoftBrush");
                }
                else
                {
                    b.SetResourceReference(Control.ForegroundProperty, "TextSecondary");
                    b.Background = Brushes.Transparent;
                }
            }
        }

        private void ThemeLight_Click(object sender, RoutedEventArgs e)
        {
            _vm.ThemeMode = AppThemeMode.Light;
            SyncAppearanceControls();
        }

        private void ThemeDark_Click(object sender, RoutedEventArgs e)
        {
            _vm.ThemeMode = AppThemeMode.Dark;
            SyncAppearanceControls();
        }

        private void ThemeSystem_Click(object sender, RoutedEventArgs e)
        {
            _vm.ThemeMode = AppThemeMode.System;
            SyncAppearanceControls();
        }

        private void LyricWeightThin_Click(object sender, RoutedEventArgs e) => _vm.LyricFontWeight = 0;
        private void LyricWeightMedium_Click(object sender, RoutedEventArgs e) => _vm.LyricFontWeight = 1;
        private void LyricWeightHeavy_Click(object sender, RoutedEventArgs e) => _vm.LyricFontWeight = 2;

        private void AccentSwatch_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string hex)
                _vm.AccentHex = hex;
        }

        private void AccentHexBox_LostFocus(object sender, RoutedEventArgs e) => CommitAccentHex();

        private void AccentHexBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitAccentHex();
                Keyboard.ClearFocus();
            }
        }

        /// <summary>提交十六进制强调色输入；非法输入回退为当前值。</summary>
        private void CommitAccentHex()
        {
            var text = AccentHexBox.Text?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(text)) { SyncAppearanceControls(); return; }
            if (!text.StartsWith("#")) text = "#" + text;
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(text)!;
                _vm.AccentHex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            }
            catch { /* 非法输入：保留当前强调色 */ }
            SyncAppearanceControls();
        }
    }
}
