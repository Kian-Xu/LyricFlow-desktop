using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.ViewModels;

namespace MusicPlayer
{
    /// <summary>歌词全屏模式：进入/退出过渡、全屏封面缩放与渐隐覆盖层配色。</summary>
    public partial class MainWindow
    {
        // ==================== 歌词全屏模式 ====================

        /// <summary>点击封面切换歌词全屏：非全屏时进入（列表收起、背景随封面变色），
        /// 全屏时返回歌曲列表。</summary>
        private void ArtFullscreenBtn_Click(object sender, RoutedEventArgs e)
            => SetLyricsFullscreen(true);

        private void ExitFullscreenBtn_Click(object sender, RoutedEventArgs e)
            => SetLyricsFullscreen(false);

        /// <summary>按设置选择歌词全屏的呈现方式：fill=填充（旧版），immersive=沉浸式。</summary>
        private void SetLyricsFullscreen(bool fullscreen)
        {
            if (_isLyricsFullscreen == fullscreen) return;
            _isLyricsFullscreen = fullscreen;
            // 主界面全屏歌词时隐藏桌面歌词，退出后恢复。
            UpdateDesktopLyricsVisibility();
            if (fullscreen)
                _activeFullscreenMode = _vm.LyricsScreenMode;

            if (_activeFullscreenMode == "fill")
                SetLyricsFullscreenFill(fullscreen);
            else
                SetLyricsFullscreenImmersive(fullscreen);
        }

        /// <summary>填充模式（旧版全屏）：保留顶部标题栏/导航栏/底部播放栏，
        /// 左侧歌曲列表收起，歌词卡片占满歌曲页；退出时全部还原。</summary>
        private void SetLyricsFullscreenFill(bool fullscreen)
        {
            _vm.SetLyricsFullscreen(fullscreen);
            // 全屏：正文/逐字行左对齐、对唱行右对齐；退出恢复全部居中。
            ApplyLyricAlignment();

            var dur = TimeSpan.FromMilliseconds(420);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            var leftTo = fullscreen ? new GridLength(0, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
            var sepTo = new GridLength(fullscreen ? 0 : 20, GridUnitType.Pixel);

            var leftAnim = new GridLengthAnimation { To = leftTo, Duration = new Duration(dur), EasingFunction = ease };
            var sepAnim = new GridLengthAnimation { To = sepTo, Duration = new Duration(dur), EasingFunction = ease };

            // 进入动画期间禁用尺寸变化重定位，防止打断过渡动画
            _coverLayoutReady = false;

            // 过渡期间临时隐藏渐隐覆盖层（几百毫秒，仅上下渐隐边临时变硬）；
            // 过渡结束后恢复——覆盖层配色已按卡片坐标系对齐，全屏无需再隐藏。
            SuspendLyricMask();

            if (fullscreen) SongsListColumn.MinWidth = 0;

            // 若上一次动画尚未结束，先把当前视觉值固化为基础值，避免反向动画跳变。
            FreezeColumnValue(SongsListColumn);
            FreezeColumnValue(SongsSeparatorColumn);
            var leftFrom = SongsListColumn.Width;
            var sepFrom = SongsSeparatorColumn.Width;
            double minFrom = SongsListColumn.MinWidth;

            // 歌词框当前可视几何（卡片坐标系，已计入正在进行的障眼法变换）
            var (lyrFromLead, lyrFromWidth) = CaptureLyricsVisualRect();

            // 封面飞入/飞出（纯变换动画，不触发布局），并返回歌词框的目标边距
            var marginTo = AnimateCoverFullscreen(fullscreen);
            int token = _coverAnimToken;

            // 终态几何：临时切到终态强制一次 UpdateLayout 读出目标左缘/宽度，
            // 随后立刻恢复起始列宽——读取与恢复都在同一个事件里完成，不会产生中间画面，
            // 也不需要手工推算 1*/1.1* 的分配。
            var (lyrToLead, lyrToWidth) = MeasureLyricsTarget(fullscreen, marginTo, leftFrom, sepFrom, minFrom);

            // 宽度障眼法：歌词框宽度固定为终态、左对齐，用 [缩放 × 平移] 以左缘为锚把起始几何
            // 还原出来，终值收敛到 Scale=1 / Translate=0。420ms 内只有合成变换在动，
            // 歌词的换行/行高/文本裁剪一次都不重算。
            StartLyricsIllusion(lyrFromLead, lyrFromWidth, lyrToLead, lyrToWidth, marginTo,
                dur, new LyricsIllusionEase(ease, 1.35, fullscreen), () => token == _coverAnimToken);

            // 列宽 + 占位文字边距由同一 Storyboard 推进；歌词边距已瞬时写为终值（见 StartLyricsIllusion），
            // 不再参与逐帧动画，否则每帧都会改变歌词框尺寸、触发 Skia 全量重排版。
            var marginAnimPlaceholder = new ThicknessAnimation(marginTo, dur) { EasingFunction = ease };
            var storyboard = new Storyboard();
            AddStoryboardAnimation(storyboard, leftAnim, SongsListColumn, ColumnDefinition.WidthProperty);
            AddStoryboardAnimation(storyboard, sepAnim, SongsSeparatorColumn, ColumnDefinition.WidthProperty);
            AddStoryboardAnimation(storyboard, marginAnimPlaceholder, PlaceholderText, FrameworkElement.MarginProperty);

            // 动画结束后移除动画并固化终值，避免残留 HoldEnd 动画影响后续布局。
            storyboard.Completed += (_, _) =>
            {
                // 快速反向时旧动画的回调作废，只让最新一代固化
                if (token != _coverAnimToken) return;

                SongsListColumn.BeginAnimation(ColumnDefinition.WidthProperty, null);
                SongsListColumn.Width = leftTo;
                if (!fullscreen) SongsListColumn.MinWidth = 300;
                SongsSeparatorColumn.BeginAnimation(ColumnDefinition.WidthProperty, null);
                SongsSeparatorColumn.Width = sepTo;
                PlaceholderText.BeginAnimation(FrameworkElement.MarginProperty, null);
                PlaceholderText.Margin = marginTo;

                // 撤掉固定宽度/左对齐/变换，恢复 Width=NaN + Stretch：
                // 终态宽度与动画期间一致，换行不会重算。
                EndLyricsIllusion(marginTo);

                // 过渡结束：恢复渐隐覆盖层（进出全屏都恢复）；下一布局回合（此时终态边距
                // 已完成排布）再按真实几何重算配色映射，避免用到过渡中的旧坐标。
                RestoreLyricMask();
                Dispatcher.BeginInvoke(new Action(UpdateLyricsFadeOverlayFill), DispatcherPriority.Loaded);

                // 进入全屏完成：布局稳定后允许尺寸变化重定位，并按当前卡片尺寸重算一次
                // 封面/歌词位置（与动画终值一致，同时固化本地值）
                if (fullscreen)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _coverLayoutReady = true;
                        if (_isLyricsFullscreen)
                            ApplyCoverAutoLayout();
                    }), DispatcherPriority.Loaded);
                }
            };

            storyboard.Begin(this);
        }


        /// <summary>进入/退出沉浸式歌词全屏：只保留歌词组件（封面/歌词 + 播放栏），
        /// 隐藏顶部标题栏、导航栏与独立播放栏；播放栏移入歌词卡片底部，卡片按常规 17px 外边距占满内容区。
        /// 过渡为 0.3s 交叉淡入淡出：先抓切换前画面覆盖在新布局上，再淡出旧画面。</summary>
        private void SetLyricsFullscreenImmersive(bool fullscreen)
        {
            // 快速反复切换时丢弃上一轮未完成的快照。
            RemoveTransitionSnapshot();
            _coverLayoutReady = false;
            RootGrid.BeginAnimation(OpacityProperty, null);
            RootGrid.Opacity = 1;

            // 先抓切换前画面；随后布局在快照下方瞬间切换。
            var snapshot = CaptureTransitionSnapshot();
            ApplyImmersiveLayout(fullscreen);

            if (snapshot != null)
            {
                // 旧画面淡出，新布局在下方同步显现，形成交叉淡入淡出。
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(300))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
                };
                fade.Completed += (_, _) =>
                {
                    if (ReferenceEquals(_transitionSnapshot, snapshot))
                        RemoveTransitionSnapshot();
                };
                snapshot.BeginAnimation(OpacityProperty, fade);
            }
        }

        /// <summary>抓取整个窗口内容作为过渡快照，覆盖在 BackdropRoot 最上层。</summary>
        private Image? CaptureTransitionSnapshot()
        {
            double w = BackdropRoot.ActualWidth;
            double h = BackdropRoot.ActualHeight;
            if (w <= 0 || h <= 0) return null;

            var dpi = VisualTreeHelper.GetDpi(BackdropRoot);
            var bmp = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Ceiling(w * dpi.DpiScaleX)),
                Math.Max(1, (int)Math.Ceiling(h * dpi.DpiScaleY)),
                96.0 * dpi.DpiScaleX,
                96.0 * dpi.DpiScaleY,
                PixelFormats.Pbgra32);
            bmp.Render(BackdropRoot);
            bmp.Freeze();

            var img = new Image
            {
                Source = bmp,
                Stretch = Stretch.Fill,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            Panel.SetZIndex(img, 1000);
            BackdropRoot.Children.Add(img);
            _transitionSnapshot = img;
            return img;
        }

        private void RemoveTransitionSnapshot()
        {
            if (_transitionSnapshot == null) return;
            _transitionSnapshot.BeginAnimation(OpacityProperty, null);
            if (_transitionSnapshot.Parent is Panel parent)
                parent.Children.Remove(_transitionSnapshot);
            _transitionSnapshot.Source = null;
            _transitionSnapshot = null;
        }

        /// <summary>在淡出到全透明时切换布局：进入时隐藏标题栏/导航栏/独立播放栏，
        /// 让歌词卡片按常规 17px 外边距占满内容区并把播放栏移入卡片；退出时全部还原。</summary>
        private void ApplyImmersiveLayout(bool fullscreen)
        {
            _vm.SetLyricsFullscreen(fullscreen);

            if (fullscreen)
            {
                TopBar.Visibility = Visibility.Collapsed;
                NavSidebar.Visibility = Visibility.Collapsed;
                NavSeparatorColumn.Width = new GridLength(0);
                RootGrid.Margin = new Thickness(17);
                SongsListColumn.MinWidth = 0;
                SongsListColumn.Width = new GridLength(0, GridUnitType.Star);
                SongsSeparatorColumn.Width = new GridLength(0);

                FullscreenPlayerHost.Visibility = Visibility.Visible;
                MovePlayerBarToCard(true);

                ArtFullscreenBtn.Visibility = Visibility.Collapsed;
                ExitFullscreenBtn.Visibility = Visibility.Visible;
                ExitFullscreenBtn.Opacity = 1;
                ImmersiveTopBar.Visibility = Visibility.Visible;
                ImmersiveWindowButtons.BeginAnimation(OpacityProperty, null);
                ImmersiveWindowButtons.Opacity = 0;
                ImmersiveWindowButtons.IsHitTestVisible = false;
                SwapFullscreenCover(_vm.AlbumArtLarge ?? _vm.AlbumArt, false);
                FullscreenCover.Visibility = Visibility.Visible;

                UpdateLayout();
                ApplyCoverAutoLayout();
                _coverLayoutReady = true;
            }
            else
            {
                FullscreenCover.Visibility = Visibility.Collapsed;
                ExitFullscreenBtn.Visibility = Visibility.Collapsed;
                ArtFullscreenBtn.Visibility = Visibility.Visible;
                ArtFullscreenBtn.Opacity = 1;
                ImmersiveTopBar.Visibility = Visibility.Collapsed;
                ImmersiveWindowButtons.BeginAnimation(OpacityProperty, null);
                ImmersiveWindowButtons.Opacity = 0;
                ImmersiveWindowButtons.IsHitTestVisible = false;

                MovePlayerBarToCard(false);
                FullscreenPlayerHost.Visibility = Visibility.Collapsed;

                RootGrid.Margin = new Thickness(17);
                TopBar.Visibility = Visibility.Visible;
                NavSidebar.Visibility = Visibility.Visible;
                NavSeparatorColumn.Width = new GridLength(17);
                SongsListColumn.MinWidth = 300;
                SongsListColumn.Width = new GridLength(1, GridUnitType.Star);
                SongsSeparatorColumn.Width = new GridLength(20);

                LyricsView.BeginAnimation(MarginProperty, null);
                LyricsView.Margin = new Thickness(12, 0, 12, 4);
                PlaceholderText.BeginAnimation(MarginProperty, null);
                PlaceholderText.Margin = new Thickness(12, 0, 12, 4);
                _coverLayoutReady = false;
                UpdateLayout();
            }

            ApplyLyricAlignment();
            _lyricsFadeGeom = default;
            Dispatcher.BeginInvoke(new Action(UpdateLyricsFadeOverlayFill), DispatcherPriority.Loaded);
        }

        /// <summary>全屏时把独立播放栏移入歌词卡片底部；退出时移回窗口底部。</summary>
        private void MovePlayerBarToCard(bool intoCard)
        {
            // 先与当前父级解绑，重复调用也安全。
            if (PlayerBar.Parent is Panel parent) parent.Children.Remove(PlayerBar);

            if (intoCard)
            {
                Grid.SetRow(PlayerBar, 0);
                FullscreenPlayerHost.Children.Add(PlayerBar);
                PlayerBar.CornerRadius = new CornerRadius(0);
                PlayerBar.Background = Brushes.Transparent;
                PlayerBar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
                PlayerBar.BorderThickness = new Thickness(0, 1, 0, 0);
                // 与窗口底部播放栏使用相同内边距，保证移入卡片后主要控件位置不跳动。
                PlayerBar.Padding = new Thickness(16, 10, 16, 10);
                PlayerBar.Margin = new Thickness(0);
            }
            else
            {
                Grid.SetRow(PlayerBar, 2);
                RootGrid.Children.Add(PlayerBar);
                PlayerBar.CornerRadius = new CornerRadius(10);
                PlayerBar.SetResourceReference(Border.BackgroundProperty, "CardBrush");
                PlayerBar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
                PlayerBar.BorderThickness = new Thickness(0);
                PlayerBar.Padding = new Thickness(16, 10, 16, 10);
                PlayerBar.Margin = new Thickness(0, 17, 0, 0);
            }
        }

        /// <summary>读歌词框当前在卡片坐标系里的可视左缘与宽度（已计入正在进行的障眼法变换）。</summary>
        private (double Lead, double Width) CaptureLyricsVisualRect()
        {
            double w = LyricsView.ActualWidth;
            if (w <= 0) return (0, 0);
            bool transformed = ReferenceEquals(LyricsView.RenderTransform, _lyricsIllusionGroup);
            double lead = LyricsView.Margin.Left + (transformed ? _lyricsIllusionTranslate.X : 0);
            double width = transformed ? w * _lyricsIllusionScale.ScaleX : w;
            return (lead, width);
        }

        /// <summary>量测歌词框在终态布局下的左缘/宽度（卡片坐标系）：临时把列宽与边距切到终态、
        /// 强制一次 UpdateLayout 读数，再立刻把列宽恢复为动画当前值——读取与恢复在同一个事件里
        /// 完成，不会渲染出中间画面，也无需手工推算 1*/1.1* 的分配。</summary>
        private (double Lead, double Width) MeasureLyricsTarget(bool fullscreen, Thickness marginTo,
            GridLength leftFrom, GridLength sepFrom, double minFrom)
        {
            // 基座先回到"无固定宽度、无变换"的自然拉伸状态
            EndLyricsIllusion(marginTo);

            SongsListColumn.MinWidth = fullscreen ? 0 : 300;
            SongsListColumn.Width = fullscreen ? new GridLength(0, GridUnitType.Star) : new GridLength(1, GridUnitType.Star);
            SongsSeparatorColumn.Width = new GridLength(fullscreen ? 0 : 20, GridUnitType.Pixel);
            UpdateLayout();

            var result = CaptureLyricsVisualRect();

            // 恢复动画起点：列宽回到固化后的当前值，歌词框随后由 StartLyricsIllusion 接管
            SongsListColumn.Width = leftFrom;
            SongsListColumn.MinWidth = minFrom;
            SongsSeparatorColumn.Width = sepFrom;
            return result;
        }

        /// <summary>歌词框宽度障眼法：过渡期间把宽度固定为终态、左对齐，用 [缩放, 平移]（原点在左缘）
        /// 把起始几何还原出来，并随列宽动画一起收敛到 Scale=1 / Translate=0。
        /// 全程只有合成变换，歌词的换行/行高/文本裁剪一次都不重算。</summary>
        private void StartLyricsIllusion(double fromLead, double fromWidth, double toLead, double toWidth,
            Thickness marginTo, TimeSpan dur, IEasingFunction ease, Func<bool> isValid)
        {
            // 卡片尚未布局、量不出几何时退化为直接应用终态
            if (toWidth <= 0.5 || fromWidth <= 0.5)
            {
                EndLyricsIllusion(marginTo);
                return;
            }

            LyricsView.BeginAnimation(FrameworkElement.MarginProperty, null);
            LyricsView.Margin = marginTo;
            LyricsView.Width = toWidth;
            LyricsView.HorizontalAlignment = HorizontalAlignment.Left;
            LyricsView.RenderTransformOrigin = new Point(0, 0);
            LyricsView.RenderTransform = _lyricsIllusionGroup;

            double scaleFrom = Math.Clamp(fromWidth / toWidth, 0.05, 20);
            SetTransformInstant(_lyricsIllusionScale, ScaleTransform.ScaleXProperty, scaleFrom);
            SetTransformInstant(_lyricsIllusionTranslate, TranslateTransform.XProperty, fromLead - toLead);

            AnimateTransformProp(_lyricsIllusionScale, ScaleTransform.ScaleXProperty, 1, dur, ease, isValid: isValid);
            AnimateTransformProp(_lyricsIllusionTranslate, TranslateTransform.XProperty, 0, dur, ease, isValid: isValid);
        }

        /// <summary>结束障眼法：撤掉固定宽度/左对齐/变换，恢复 Width=NaN + Stretch 自适应
        /// （终态宽度与动画期间一致，换行不会重算）。</summary>
        private void EndLyricsIllusion(Thickness margin)
        {
            LyricsView.BeginAnimation(FrameworkElement.WidthProperty, null);
            LyricsView.ClearValue(FrameworkElement.WidthProperty);
            LyricsView.HorizontalAlignment = HorizontalAlignment.Stretch;
            LyricsView.BeginAnimation(FrameworkElement.MarginProperty, null);
            LyricsView.Margin = margin;
            _lyricsIllusionScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _lyricsIllusionTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            LyricsView.RenderTransform = null;
        }

        /// <summary>障眼法的进度曲线：在标准缓动（与列宽动画同一条）之后再叠加幂函数，
        /// 让歌词的横向变换略滞后/领先于列宽的 Star 分配。Star 列转成像素是非线性的——
        /// 卡片前半程扩缩得更快，若两者同速插值，歌词可视右缘会在中途冲出卡片被裁掉。</summary>
        private sealed class LyricsIllusionEase : IEasingFunction
        {
            private readonly IEasingFunction _base;
            private readonly double _power;
            private readonly bool _entering;

            public LyricsIllusionEase(IEasingFunction baseEase, double power, bool entering)
            {
                _base = baseEase;
                _power = power;
                _entering = entering;
            }

            public double Ease(double normalizedTime)
            {
                double p = Math.Clamp(_base.Ease(normalizedTime), 0, 1);
                // 进入：先慢后快（滞后于卡片扩张）；退出：先快后慢（提前把右缘收回来）
                return _entering ? Math.Pow(p, _power) : 1 - Math.Pow(1 - p, _power);
            }
        }

        // ---- 全屏封面：84px → 设计稿基准 400px，随内容区尺寸等比缩放 ----
        private const double CoverSmallSize = 84;
        // 全屏封面的视觉圆角半径（静止态）。飞入/飞出缩放时按比例反向补偿，保证视觉上始终是这么大。
        private const double FullCoverCornerRadius = 10;
        private const double CoverMinSize = 400;      // 封面最小逻辑像素（高度极小时除外，硬底 240）
        private const double CoverFloorSize = 240;    // 高度极小时的封面硬底
        // 设计稿基准：3×130 边距 + 封面 400 + 歌词 600 = 1390；上下对称留白 150，基准高 900
        private const double FsBaseW = 1390;
        private const double FsBaseH = 900;
        private const double FsMargin = 130;
        private const double FsCover = 400;
        private const double FsVMargin = 150;
        private const double FsCoverRatio = FsCover / FsBaseW; // ≈0.2878，大窗口封面占比上限

        /// <summary>全屏布局度量（margin/cover 已 Math.Round，LyricsWidth 取余量吸收圆整误差）。
        /// 恒等式：3*Margin + CoverWidth + LyricsWidth = W；
        /// 封面垂直位置由 ComputeCoverTopY 以整张卡片为基准居中，不在这里计算。
        /// MarginLeft == Gap == MarginRight 恒成立（同一个圆整值）。</summary>
        private readonly struct FullscreenLayout
        {
            public readonly double CoverWidth;
            public readonly double CoverHeight;
            public readonly double MarginLeft;
            public readonly double Gap;
            public readonly double MarginRight;
            public readonly double LyricsWidth;
            public FullscreenLayout(double coverWidth, double coverHeight, double marginLeft, double gap,
                double marginRight, double lyricsWidth)
            { CoverWidth = coverWidth; CoverHeight = coverHeight; MarginLeft = marginLeft; Gap = gap;
              MarginRight = marginRight; LyricsWidth = lyricsWidth; }
        }

        /// <summary>按卡片内容区实际尺寸 W/H（已扣标题栏、底部栏、内边距）计算全屏布局。
        /// 三个水平边距始终相等：scale=W/1390、margin=130·scale、cover=400·scale；
        /// cover&lt;400 时锁 400 并等比压缩 margin（歌词≥25%W）；W≥1390 时 cover≤W·0.2878；
        /// vMargin=clamp(150H/900,40,180) 仅用于高度约束；
        /// 高度极小时 cover=max(240,H-2vMargin) 允许跌破 400；
        /// lyrics=W-3margin-cover（最终保底 120）；全部 Math.Round。</summary>
        private static FullscreenLayout ComputeFullscreenLayout(double W, double H)
        {
            double scale = W / FsBaseW;
            double margin0 = FsMargin * scale;
            double cover0 = FsCover * scale;

            // 规则：大窗口封面不超设计稿占比（等比公式天然等于该占比，显式钳制定保险）。
            if (W >= FsBaseW && cover0 > W * FsCoverRatio)
                cover0 = W * FsCoverRatio;
            bool widthLocked = cover0 < CoverMinSize;
            if (widthLocked) cover0 = CoverMinSize;

            // 垂直：上下对称留白 vMargin；放不下时封面让到 max(240, H-2vMargin)。
            double vMargin0 = Math.Clamp(FsVMargin * H / FsBaseH, 40, 180);
            double fitH = H - 2.0 * vMargin0;
            bool heightClipped = cover0 > fitH;
            if (heightClipped) cover0 = Math.Max(CoverFloorSize, fitH);

            // 水平边距：宽度不足封面锁 400 时按比例压缩，预算内为歌词保留 ≥25%W。
            double margin;
            if (widthLocked)
            {
                double lyricsReserve = 0.25 * W;
                double budget = W - cover0 - lyricsReserve;
                double f = margin0 > 0 ? Math.Clamp(budget / (3.0 * margin0), 0, 1) : 0;
                margin = margin0 * f;
            }
            else
            {
                margin = margin0;
            }

            // 圆整。LyricsWidth 取余量保证 3*margin+cover+lyrics=W 精确成立。
            double rMargin = Math.Round(margin);
            double rCover = Math.Round(cover0);
            double rVMargin = Math.Round(vMargin0);

            double lyrics = W - 3.0 * rMargin - rCover;
            // 歌词最终保底 120：继续压缩三个相等边距（不动已受约束的封面）。
            if (lyrics < 120 && rMargin > 0)
            {
                double shrink = Math.Ceiling((120 - lyrics) / 3.0);
                rMargin = Math.Max(0, rMargin - shrink);
                lyrics = W - 3.0 * rMargin - rCover;
            }

            double dpi = 1;
            try
            {
                if (Application.Current?.MainWindow is Visual v)
                    dpi = VisualTreeHelper.GetDpi(v).PixelsPerDip;
            }
            catch { }
            System.Diagnostics.Debug.WriteLine(
                $"[FullscreenLayout] W={W:F1} H={H:F1} scale={scale:F3} vMargin={rVMargin:F0} fitH={fitH:F1} " +
                $"widthLocked400={widthLocked} heightClipped={heightClipped} " +
                $"margin={rMargin:F0}(x3) C={rCover:F0} lyrics={lyrics:F1} " +
                $"RasterizationScale={dpi:F2}");

            return new FullscreenLayout(rCover, rCover, rMargin, rMargin, rMargin, lyrics);
        }

        /// <summary>最大可能封面逻辑像素：按窗口最大化估算卡片内容区 W/H
        /// （扣 RootGrid 边距/导航列/卡片边框，窗口标题与底部栏约 160，卡片标题栏约 110），
        /// 套同一布局公式推算，供封面高清解码宽度（× RasterizationScale × 1.5）使用。</summary>
        public static double MaxPossibleCoverWidth()
        {
            double workW = SystemParameters.WorkArea.Width;
            double workH = SystemParameters.WorkArea.Height;
            double W = workW - 34 - 172 - 17 - 2;
            double H = workH - 34 - 160 - 110;
            if (W <= 0 || H <= 0) return CoverMinSize;
            return ComputeFullscreenLayout(W, H).CoverWidth;
        }

        /// <summary>瞬时写回全屏封面真实布局尺寸（不做动画）：Border 宽高与圆角 Clip 同步；
        /// 内部双图未设显式尺寸，随父级 Grid 自动填满。resize 与进入动画起始均调用。</summary>
        private void ApplyFullscreenCoverSize(double c)
        {
            FullscreenCover.Width = c;
            FullscreenCover.Height = c;
            if (FullCoverClip != null)
            {
                FullCoverClip.Rect = new Rect(0, 0, c, c);
                // 半径先复位为静止态；随后的起始缩放写入会触发逐帧补偿重新计算
                FullCoverClip.RadiusX = FullCoverCornerRadius;
                FullCoverClip.RadiusY = FullCoverCornerRadius;
            }
        }

        /// <summary>飞入/飞出期间逐帧补偿封面圆角：Clip 的圆角在 RenderTransform 之前生效，
        /// 会随封面一起被缩放——半径固定 10 时，缩到 84px（scale≈0.21）视觉圆角只剩约 2px，
        /// 看起来就是直角。让视觉圆角恒为 FullCoverCornerRadius：本地半径 = 半径 / 当前缩放。</summary>
        private void OnCoverRadiusRendering(object? sender, EventArgs e) => UpdateFullCoverRadius();

        private void UpdateFullCoverRadius()
        {
            if (FullCoverClip == null) return;
            double scale = FullCoverScale.ScaleX;
            double r = scale > 0.01 ? FullCoverCornerRadius / scale : FullCoverCornerRadius;
            FullCoverClip.RadiusX = r;
            FullCoverClip.RadiusY = r;
        }

        private void StartCoverRadiusSync()
        {
            if (_coverRadiusSync) return;
            CompositionTarget.Rendering += OnCoverRadiusRendering;
            _coverRadiusSync = true;
        }

        private void StopCoverRadiusSync()
        {
            if (!_coverRadiusSync) return;
            CompositionTarget.Rendering -= OnCoverRadiusRendering;
            _coverRadiusSync = false;
            // 定格到当前缩放对应的半径（动画已到终值时即静止态半径）
            UpdateFullCoverRadius();
        }

        /// <summary>全屏封面飞入/飞出（纯变换动画，不触发布局）。返回歌词框/占位文字应有的
        /// 目标边距，由调用方的同一个 Storyboard 与列宽一起驱动。</summary>
        private Thickness AnimateCoverFullscreen(bool entering)
        {
            var dur = TimeSpan.FromMilliseconds(420);
            var ease = new CubicEase { EasingMode = EasingMode.EaseInOut };

            // 原封面位置：小封面与退出按钮互斥占位、位置完全相同；
            // 动画中途快速反向时其中一个可能仍是折叠状态，故取当前可见的那个测量
            var originSrc = ArtFullscreenBtn.IsVisible ? (FrameworkElement)ArtFullscreenBtn : ExitFullscreenBtn;
            var origin = originSrc.TransformToAncestor(NowPlayingCard).Transform(new Point(0, 0));

            // 代次令牌：本次动画结束回调只对最新一代生效，防止快速反向时
            // 旧回调固化旧值、杀掉新动画
            int token = ++_coverAnimToken;

            Func<bool> stillCurrent = () => token == _coverAnimToken;
            Thickness marginTo;
            if (entering)
            {
                // 目标位置必须按"列宽收起后的最终卡片尺寸"计算：此刻卡片 ActualWidth 仍为
                // 旧的窄宽度，父容器（三列 Grid）宽度减去卡片 1px 边框×2 就是最终内容宽 W；
                // 列宽动画不影响行高，内容行高 H 直接读卡片当前的 Row1 实际高度。
                // 若用旧 ActualWidth，飞入结束后重定位会把封面瞬间挪到正确位置，产生割裂跳变。
                var host = (FrameworkElement)NowPlayingCard.Parent;
                double finalW = host.ActualWidth - 2.0;
                double contentH = NowPlayingContentRow.ActualHeight;
                var layout = ComputeFullscreenLayout(finalW, contentH);
                double targetY = ComputeCoverTopY(layout.CoverWidth);

                // 先瞬时把封面真实尺寸改为本次目标 C，起始缩放才对应"84px 小封面"；
                // 否则 startScale 会按旧尺寸计算，飞入起点大小错误。
                ApplyFullscreenCoverSize(layout.CoverWidth);
                double startScale = CoverSmallSize / layout.CoverWidth;

                // 小封面隐去；全屏封面以 startScale 缩放（视觉 84px）出现在原位置，再飞入目标位置
                ArtFullscreenBtn.Visibility = Visibility.Collapsed;
                // 进入前同步当前封面（无动画），保证飞入的就是当前歌曲封面
                SwapFullscreenCover(_vm.AlbumArtLarge ?? _vm.AlbumArt, false);
                FullscreenCover.Visibility = Visibility.Visible;
                SetTransformInstant(FullCoverScale, ScaleTransform.ScaleXProperty, startScale);
                SetTransformInstant(FullCoverScale, ScaleTransform.ScaleYProperty, startScale);
                SetTransformInstant(FullCoverTranslate, TranslateTransform.XProperty, origin.X);
                SetTransformInstant(FullCoverTranslate, TranslateTransform.YProperty, origin.Y);
                // 起始缩放对应 84px 小封面，圆角同步按缩放反向补偿（否则视觉上几乎无圆角），
                // 过渡期间逐帧跟随缩放重新计算
                StartCoverRadiusSync();
                UpdateFullCoverRadius();

                AnimateTransformProp(FullCoverScale, ScaleTransform.ScaleXProperty, 1, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverScale, ScaleTransform.ScaleYProperty, 1, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverTranslate, TranslateTransform.XProperty, layout.MarginLeft, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverTranslate, TranslateTransform.YProperty, targetY, dur, ease,
                    completed: StopCoverRadiusSync, isValid: stillCurrent);

                // 歌词：左缘距 = 边距 + 封面C + 间距G（=2*margin+C），右缘距 = margin
                marginTo = new Thickness(layout.MarginLeft + layout.CoverWidth + layout.Gap, 0, layout.MarginRight, 4);
                FadeExitButton(true);
            }
            else
            {
                // 起始缩放按当前真实封面尺寸（动态 C）反算，保证视觉恰好缩回 84px。
                double startScale = CoverSmallSize / FullscreenCover.Width;
                // 缩小时 Clip 圆角会一起缩小，同样逐帧补偿，缩回 84px 时圆角仍与静态小封面一致
                StartCoverRadiusSync();
                UpdateFullCoverRadius();
                // 全屏封面从当前位置飞回原封面位置并缩回 84px；
                // 到位后与退出按钮、小封面做同步互换（标题布局不发生跳变）
                AnimateTransformProp(FullCoverScale, ScaleTransform.ScaleXProperty, startScale, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverScale, ScaleTransform.ScaleYProperty, startScale, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverTranslate, TranslateTransform.XProperty, origin.X, dur, ease,
                    isValid: stillCurrent);
                AnimateTransformProp(FullCoverTranslate, TranslateTransform.YProperty, origin.Y, dur, ease,
                    () =>
                    {
                        StopCoverRadiusSync();
                        FullscreenCover.Visibility = Visibility.Collapsed;
                        ExitFullscreenBtn.BeginAnimation(OpacityProperty, null);
                        ExitFullscreenBtn.Opacity = 1;
                        ExitFullscreenBtn.Visibility = Visibility.Collapsed;
                        ArtFullscreenBtn.Visibility = Visibility.Visible;
                    }, stillCurrent);

                // 非全屏终态：左右各 12px 外边距 + 行容器 8px 内边距 = 歌词距卡片边缘 20px
                marginTo = new Thickness(12, 0, 12, 4);
                FadeExitButton(false);
            }

            // 歌词框边距不再单独起动画：由调用方把它并入同一个 Storyboard，
            // 与列宽共用时钟，避免两套动画分别触发布局。
            // 歌词框与"聆听好音乐"占位文字（无歌词曲目）互斥显示，同步应用同一偏移，
            // 保证无歌词曲目进入全屏后文字也移到封面右侧的对应位置。
            return marginTo;
        }

        /// <summary>把动画挂到 Storyboard 的指定目标/属性（同一时钟推进，单帧统一写入）。</summary>
        private static void AddStoryboardAnimation(Storyboard sb, AnimationTimeline anim,
            DependencyObject target, DependencyProperty property)
        {
            sb.Children.Add(anim);
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, new PropertyPath(property));
        }

        /// <summary>全屏封面换图：双图叠层交叉渐变。
        /// active 为当前显示层，inactive 层先装入新封面再淡入，active 同时淡出；
        /// animate=false 时直接瞬时切换（进入全屏时同步当前封面用）。
        /// 动画不指定 From，从各自当前透明度起，快速连续换歌时渐变也能自然接续。</summary>
        private void SwapFullscreenCover(System.Windows.Media.Imaging.BitmapImage? art, bool animate)
        {
            var active = _fullCoverActive ?? FullCoverImageA;
            var incoming = ReferenceEquals(active, FullCoverImageA) ? FullCoverImageB : FullCoverImageA;
            incoming.Source = art;

            if (!animate)
            {
                active.BeginAnimation(OpacityProperty, null);
                incoming.BeginAnimation(OpacityProperty, null);
                active.Opacity = 0;
                incoming.Opacity = 1;
            }
            else
            {
                var fadeDur = TimeSpan.FromMilliseconds(300);
                incoming.BeginAnimation(OpacityProperty, new DoubleAnimation(1, fadeDur));
                active.BeginAnimation(OpacityProperty, new DoubleAnimation(0, fadeDur));
            }

            _fullCoverActive = incoming;
        }

        /// <summary>头部退出按钮的淡入/淡出（200ms）。
        /// 进入：淡入并显示占位；退出：仅视觉淡出、Visibility 保持 Visible 继续占位，
        /// 由封面飞回完成回调（420ms）与小封面同步互换，避免标题两次布局跳变（歌曲名闪现）。</summary>
        private void FadeExitButton(bool visible)
        {
            var fadeDur = TimeSpan.FromMilliseconds(200);
            ExitFullscreenBtn.BeginAnimation(OpacityProperty, null);
            if (visible)
            {
                ExitFullscreenBtn.Opacity = 0;
                ExitFullscreenBtn.Visibility = Visibility.Visible;
                // 进入全屏时退出按钮延迟 0.25 秒开始淡入，让封面飞入动画先落位
                ExitFullscreenBtn.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, fadeDur) { BeginTime = TimeSpan.FromMilliseconds(250) });
            }
            else
            {
                ExitFullscreenBtn.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(1, 0, fadeDur));
            }
        }

        /// <summary>全屏状态下卡片尺寸变化（含最大化/还原）时，按当前卡片尺寸重算封面位置和歌词边距。</summary>
        private void NowPlayingCard_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateLyricsFadeOverlayFill();
            if (!_isLyricsFullscreen || !_coverLayoutReady) return;
            ApplyCoverAutoLayout();
        }

        /// <summary>全屏封面在整张卡片内垂直居中：以卡片内部总高度为基准，
        /// 再钳制在标题栏下方、内容行底部以上，避免遮挡标题/退出按钮或播放栏。</summary>
        private double ComputeCoverTopY(double cover)
        {
            double headerH = NowPlayingHeader.ActualHeight;
            double contentH = NowPlayingContentRow.ActualHeight;
            double cardH = NowPlayingCardInner.ActualHeight;
            if (cardH <= 0 || contentH <= 0) return headerH;

            double minY = headerH;
            double maxY = headerH + contentH - cover;
            if (maxY < minY) maxY = minY;
            return Math.Clamp((cardH - cover) / 2.0, minY, maxY);
        }

        /// <summary>
        /// 按当前卡片内容区域（内层 Grid 宽 / Row1 内容行高，已天然扣除卡片边框、标题栏）
        /// 自动布局全屏封面与歌词；窗口尺寸变化时全部瞬时重算（无动画）。
        /// </summary>
        private void ApplyCoverAutoLayout()
        {
            // 用内层 Grid 与内容行的真实度量，不手工扣减，避免边框/标题栏估算误差。
            double w = NowPlayingCardInner.ActualWidth;
            double h = NowPlayingContentRow.ActualHeight;
            if (w <= 0 || h <= 0) return;

            var layout = ComputeFullscreenLayout(w, h);
            // 封面在整张卡片内垂直居中（并避开标题栏/播放栏）。
            double targetY = ComputeCoverTopY(layout.CoverHeight);

            // resize 瞬时写回：封面真实尺寸/圆角 Clip 与变换，不做动画避免高亮区漂移。
            ApplyFullscreenCoverSize(layout.CoverWidth);
            SetTransformInstant(FullCoverScale, ScaleTransform.ScaleXProperty, 1);
            SetTransformInstant(FullCoverScale, ScaleTransform.ScaleYProperty, 1);
            SetTransformInstant(FullCoverTranslate, TranslateTransform.XProperty, layout.MarginLeft);
            SetTransformInstant(FullCoverTranslate, TranslateTransform.YProperty, targetY);

            // 歌词/占位文字：左缘距 = 边距 + 封面C + 间距G（=2*margin+C），右缘距 = margin
            var margin = new Thickness(layout.MarginLeft + layout.CoverWidth + layout.Gap, 0, layout.MarginRight, 4);
            LyricsView.BeginAnimation(MarginProperty, null);
            LyricsView.Margin = margin;
            PlaceholderText.BeginAnimation(MarginProperty, null);
            PlaceholderText.Margin = margin;
        }

        private static void SetTransformInstant(Animatable target, DependencyProperty prop, double value)
        {
            target.BeginAnimation(prop, null);
            target.SetValue(prop, value);
        }

        /// <summary>对变换属性做平滑动画；先固化当前值避免快速反复切换时跳变，结束后写回本地值。
        /// 可选 completed 回调在终值固化后触发（用于动画到位后的可见性切换）。
        /// isValid：结束回调提交前的代次校验，返回 false（已有更新的动画）时放弃提交。</summary>
        private static void AnimateTransformProp(Animatable target, DependencyProperty prop,
            double to, TimeSpan dur, IEasingFunction ease, Action? completed = null,
            Func<bool>? isValid = null)
        {
            var cur = (double)target.GetValue(prop);
            target.BeginAnimation(prop, null);
            target.SetValue(prop, cur);

            var anim = new DoubleAnimation(cur, to, dur) { EasingFunction = ease };
            // 不能在 Completed 事件内直接提交终值：此时时钟仍占用属性，提交不可靠，
            // 等时钟被清理后属性会回退到动画前的本地值（封面瞬间跳回原位）。
            // 延迟到下一帧再移除时钟并写回终值。
            anim.Completed += (_, _) =>
                target.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (isValid != null && !isValid()) return;
                    target.BeginAnimation(prop, null);
                    target.SetValue(prop, to);
                    // 终值固化核验：确认无 1.0001/0.9999 残留（仅调试输出）
                    System.Diagnostics.Debug.WriteLine($"[CoverTransform] settle {prop.Name} = {to}");
                    completed?.Invoke();
                }), DispatcherPriority.Render);
            target.BeginAnimation(prop, anim);
        }

        /// <summary>移除列宽上的动画并把当前（可能被动画持有的）值固化为基础值。</summary>
        private void FreezeColumnValue(ColumnDefinition column)
        {
            var current = column.Width; // 被动画持有时 GetValue 返回动画当前值
            column.BeginAnimation(ColumnDefinition.WidthProperty, null);
            column.Width = current;
        }

        /// <summary>歌词卡片使用与其它组件相同的 CardBrush 表面（透明度统一由「组件透明度」控制）。
        /// 透明度/页面底色变化后重算歌词区渐隐覆盖层，保证它始终等于卡片实际显示的颜色。</summary>
        private void RefreshLyricsFadeOverlay()
        {
            _lyricsFadeGeom = default;
            UpdateLyricsFadeOverlayFill();
        }

        // ---- 歌词区顶/底渐隐覆盖层（LyricsFadeOverlay）的配色 ----
        // 覆盖层与歌词框同矩形，用不透明的“卡片最终颜色”盖住上下边缘的歌词。
        // 卡片本身是半透明的：最终颜色 = CardBrush over 卡片下方页面底色。
        // 页面底色按窗口坐标取（纯色页面 / 封面渐变 / 图片背景），避免上下渐隐边出现色差带。
        private LinearGradientBrush? _lyricsFadeBrush;
        private (double X, double Y, double W, double H) _lyricsFadeGeom;

        private void UpdateLyricsFadeOverlayFill()
        {
            if (LyricsFadeOverlay == null) return;
            // 折叠/尚未布局时没有有效矩形，保持上一次的画刷即可
            if (LyricsFadeOverlay.ActualWidth <= 0 || LyricsFadeOverlay.ActualHeight <= 0) return;

            // 背景层与页面共用 BackdropRoot 坐标系，用它换算覆盖层在窗口中的真实位置
            Point overlayOrigin;
            try { overlayOrigin = LyricsFadeOverlay.TransformToAncestor(BackdropRoot).Transform(new Point(0, 0)); }
            catch (InvalidOperationException) { return; } // 尚未接入视觉树

            var key = (Math.Round(overlayOrigin.X, 2), Math.Round(overlayOrigin.Y, 2),
                       Math.Round(LyricsFadeOverlay.ActualWidth, 2),
                       Math.Round(LyricsFadeOverlay.ActualHeight, 2));
            if (_lyricsFadeBrush != null && _lyricsFadeGeom == key) return;
            _lyricsFadeGeom = key;

            var card = TryFindResource("CardBrush") is SolidColorBrush cb ? cb.Color : Colors.White;

            // 封面颜色背景：页面是 A→B 的"对角"渐变。覆盖层如果只用竖直线性渐变近似，
            // 左右两侧的底色会与卡片实际颜色不同；半透明卡片下这块差异就会显成一个矩形遮罩。
            // 这里直接复用封面渐变的两个端点（换算到覆盖层局部坐标）再叠卡片色，
            // 覆盖层颜色与卡片逐像素一致，只保留上/下的透明渐变，不再出现色块。
            if (_vm.CoverTintActive && CoverGradientLayer.Visibility == Visibility.Visible &&
                CoverGradientLayer.Background is LinearGradientBrush coverBrush &&
                coverBrush.GradientStops.Count >= 2)
            {
                double bw = BackdropRoot.ActualWidth, bh = BackdropRoot.ActualHeight;
                if (bw > 1 && bh > 1)
                {
                    var absStart = coverBrush.MappingMode == BrushMappingMode.Absolute
                        ? coverBrush.StartPoint
                        : new Point(coverBrush.StartPoint.X * bw, coverBrush.StartPoint.Y * bh);
                    var absEnd = coverBrush.MappingMode == BrushMappingMode.Absolute
                        ? coverBrush.EndPoint
                        : new Point(coverBrush.EndPoint.X * bw, coverBrush.EndPoint.Y * bh);

                    var coverFill = new LinearGradientBrush
                    {
                        MappingMode = BrushMappingMode.Absolute,
                        StartPoint = new Point(absStart.X - overlayOrigin.X, absStart.Y - overlayOrigin.Y),
                        EndPoint = new Point(absEnd.X - overlayOrigin.X, absEnd.Y - overlayOrigin.Y),
                    };
                    coverFill.GradientStops.Add(new GradientStop(
                        ColorMath.CompositeOver(card, coverBrush.GradientStops[0].Color), 0));
                    coverFill.GradientStops.Add(new GradientStop(
                        ColorMath.CompositeOver(card, coverBrush.GradientStops[coverBrush.GradientStops.Count - 1].Color), 1));
                    LyricsFadeOverlay.Fill = coverFill;
                    return;
                }
            }

            double cx = overlayOrigin.X + LyricsFadeOverlay.ActualWidth / 2;
            var pageTop = GetPageBackdropColor(new Point(cx, overlayOrigin.Y));
            var pageBottom = GetPageBackdropColor(
                new Point(cx, overlayOrigin.Y + LyricsFadeOverlay.ActualHeight));

            var brush = _lyricsFadeBrush ??= new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            brush.GradientStops.Clear();
            brush.GradientStops.Add(new GradientStop(ColorMath.CompositeOver(card, pageTop), 0));
            brush.GradientStops.Add(new GradientStop(ColorMath.CompositeOver(card, pageBottom), 1));
            LyricsFadeOverlay.Fill = brush;
        }

        /// <summary>卡片是半透明的：计算窗口坐标处、卡片下方实际可见的页面底色
        /// （纯色页面 / 封面双色渐变 / 图片背景），供渐隐覆盖层把半透明卡片背景
        /// 合成成不透明同色值，避免上下渐隐边出现色差带。</summary>
        private Color GetPageBackdropColor(Point backdropPoint)
        {
            var page = TryFindResource("PageBrush") is SolidColorBrush pb ? pb.Color : Colors.White;
            double w = BackdropRoot.ActualWidth, h = BackdropRoot.ActualHeight;
            if (w <= 1 || h <= 1) return page;

            // 封面颜色背景：直接取 CoverGradientLayer 上真实生效的 A→B 对角渐变
            if (_vm.CoverTintActive && CoverGradientLayer.Visibility == Visibility.Visible &&
                CoverGradientLayer.Background is LinearGradientBrush coverBrush &&
                coverBrush.GradientStops.Count >= 2)
            {
                var gs = coverBrush.StartPoint;
                var ge = coverBrush.EndPoint;
                double dx = (ge.X - gs.X) * w, dy = (ge.Y - gs.Y) * h;
                double denom = dx * dx + dy * dy;
                double t = denom > 0
                    ? ((backdropPoint.X - gs.X * w) * dx + (backdropPoint.Y - gs.Y * h) * dy) / denom
                    : 0;
                t = Math.Clamp(t, 0, 1);
                var first = coverBrush.GradientStops[0].Color;
                var last = coverBrush.GradientStops[coverBrush.GradientStops.Count - 1].Color;
                return ColorMath.Lerp(first, last, t);
            }

            // 图片背景：按 ImageBrush(UniformToFill) 的映射取局部平均色，
            // 再按图层透明度压在页面纯色上
            if (_vm.ImageBackdropActive && BgImageLayer.Visibility == Visibility.Visible &&
                _bgImage != null && BgImageLayer.Opacity > 0)
            {
                var sample = SampleBackgroundImageColor(backdropPoint);
                return ColorMath.Lerp(page, sample, Math.Clamp(BgImageLayer.Opacity, 0, 1));
            }

            return page;
        }

        /// <summary>图片背景模式下，取窗口坐标处图片（UniformToFill 居中铺满）的局部平均色。</summary>
        private Color SampleBackgroundImageColor(Point backdropPoint)
        {
            var image = _bgImage;
            double w = BackdropRoot.ActualWidth, h = BackdropRoot.ActualHeight;
            if (image == null || w <= 1 || h <= 1 || image.PixelWidth <= 0 || image.PixelHeight <= 0)
                return TryFindResource("PageBrush") is SolidColorBrush pb ? pb.Color : Colors.White;

            double scale = Math.Max(w / image.PixelWidth, h / image.PixelHeight);
            double offsetX = (w - image.PixelWidth * scale) / 2;
            double offsetY = (h - image.PixelHeight * scale) / 2;
            int cx = (int)Math.Clamp((backdropPoint.X - offsetX) / scale, 0, image.PixelWidth - 1);
            int cy = (int)Math.Clamp((backdropPoint.Y - offsetY) / scale, 0, image.PixelHeight - 1);

            const int Radius = 8; // 16×16 源像素，避免单像素噪点/极端值
            int x = Math.Max(0, cx - Radius);
            int y = Math.Max(0, cy - Radius);
            int rw = Math.Min(Radius * 2, image.PixelWidth - x);
            int rh = Math.Min(Radius * 2, image.PixelHeight - y);
            return ColorSampler.AverageColor(image, new Int32Rect(x, y, rw, rh));
        }

        /// <summary>过渡期间是否暂挂了歌词区渐隐覆盖层（原为摘除 OpacityMask，现改为隐藏覆盖层）。</summary>
        private bool _lyricMaskSuspended;

        /// <summary>过渡期间隐藏歌词区渐隐覆盖层：过渡只有几百毫秒，隐藏后仅上下渐隐边变硬，
        /// 几乎无感。过渡结束（进出全屏都）必须调用 <see cref="RestoreLyricMask"/> 恢复，
        /// 否则上下渐隐消失，歌词顶部会出现硬边界。</summary>
        private void SuspendLyricMask()
        {
            if (_lyricMaskSuspended) return;
            _lyricMaskSuspended = true;
            LyricsFadeOverlay.Visibility = Visibility.Hidden;
        }

        private void RestoreLyricMask()
        {
            if (!_lyricMaskSuspended) return;
            // 清除本地值而非写 Visible：让 HasLyrics=False 的 Collapsed 触发器继续生效。
            LyricsFadeOverlay.ClearValue(UIElement.VisibilityProperty);
            _lyricMaskSuspended = false;
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t) return t;
                var r = FindVisualChild<T>(child);
                if (r != null) return r;
            }
            return null;
        }

        /// <summary>按可视化树顺序收集全部 T 子元素（用于区分同一模板内的多个 ItemsControl）。
        /// 命中后不再向下递归：目标控件之间是兄弟关系，其内部不会再有需要收集的同类型宿主。</summary>
        private static List<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            var list = new List<T>();
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t) { list.Add(t); continue; }
                list.AddRange(FindVisualChildren<T>(child));
            }
            return list;
        }
    }
}
