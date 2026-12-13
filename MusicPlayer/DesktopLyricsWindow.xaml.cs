using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.ViewModels;

namespace MusicPlayer
{
    /// <summary>
    /// 桌面歌词窗口：固定 60% 透明度的页面背景、置顶、单行歌词 + 译文（伴唱也显示），
    /// 复用 SkiaLyricsView 的逐字擦除 / 辉光（无微升）。悬浮显示遮罩与播放控制。
    /// 位置/尺寸/锁定全局记忆。
    /// </summary>
    public partial class DesktopLyricsWindow : Window
    {
        private const int WM_NCHITTEST = 0x0084;
        private const int HTCLIENT = 1;
        private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTBOTTOM = 15;
        private const int HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
        private const double ResizeBorder = 8;

        private readonly MainViewModel _vm;
        private readonly PlaybackService _playback;
        private readonly DispatcherTimer _fitTimer;
        private readonly DispatcherTimer _saveTimer;

        private string? _lastFitText;
        private int _lastFitWeight = -1;
        private double _lastFitSize = double.NaN;
        private double _lastFitW = -1;
        private double _lastFitH = -1;
        private bool _locked;
        private bool _overlayShown;

        public DesktopLyricsWindow(MainViewModel vm, PlaybackService playback)
        {
            InitializeComponent();
            _vm = vm;
            _playback = playback;

            var st = DesktopLyricsStore.State;
            Width = Math.Clamp(st.Width, 300, 1300);
            Height = Math.Clamp(st.Height, 80, 200);

            var wa = SystemParameters.WorkArea;
            if (!double.IsNaN(st.Left) && !double.IsNaN(st.Top) &&
                st.Left + Width > SystemParameters.VirtualScreenLeft &&
                st.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth &&
                st.Top + Height > SystemParameters.VirtualScreenTop &&
                st.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
            {
                Left = st.Left;
                Top = st.Top;
            }
            else
            {
                Left = wa.Left + (wa.Width - Width) / 2;
                Top = wa.Bottom - Height - 80;
            }

            LyricsView.SetDesktopMode(true);
            LyricsView.PositionSeconds = () => _playback.Position.TotalSeconds - _vm.LyricsViewDelaySeconds;
            LyricsView.IsPlaying = () => _vm.IsPlaying;
            RefreshLyrics();
            _vm.CurrentLyrics.CollectionChanged += (_, _) => RefreshLyrics();

            // 主界面当前行/播放位置/切歌时同步桌面行、播放按钮与无歌词占位。
            _vm.PropertyChanged += (_, e) =>
            {
                switch (e.PropertyName)
                {
                    case nameof(MainViewModel.CurrentLyricIndex):
                    case nameof(MainViewModel.Position):
                        SyncDesktopLine();
                        UpdateFit();
                        break;
                    case nameof(MainViewModel.CurrentTrack):
                        RefreshLyrics();
                        SyncDesktopLine();
                        UpdateFit();
                        break;
                    case nameof(MainViewModel.IsPlaying):
                        UpdatePlayPauseGlyph();
                        break;
                }
            };

            SetLocked(_vm.DesktopLyricsLocked);

            // 当前行变化时做单行字号自适应（250ms 轮询），同时轮询悬浮态。
            _fitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _fitTimer.Tick += (_, _) =>
            {
                UpdateFit();
                UpdateHoverFromMouse();
            };
            _fitTimer.Start();

            // 拖动/改尺寸后合并保存。
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveGeometry(); };

            LocationChanged += (_, _) => ScheduleSave();
            SizeChanged += (_, _) =>
            {
                ScheduleSave();
                UpdateFit();
            };
            Loaded += (_, _) => UpdateFit();
            Closed += (_, _) =>
            {
                _fitTimer.Stop();
                _saveTimer.Stop();
                SaveGeometry();
            };

            PreviewMouseLeftButtonDown += OnPreviewMouseLeftDown;
            MouseEnter += (_, _) => ShowOverlay();
            MouseLeave += (_, _) => HideOverlay();
            RootGrid.MouseMove += (_, _) => ShowOverlay();
            RootGrid.MouseLeave += (_, _) => HideOverlay();
            UpdatePlayPauseGlyph();
        }

        public bool IsLocked => _locked;

        public void SetLocked(bool locked)
        {
            _locked = locked;
            Cursor = locked ? Cursors.Arrow : Cursors.SizeAll;
            // 锁定后同时锁定尺寸（不再响应边缘 resize）。
            ResizeMode = locked ? ResizeMode.NoResize : ResizeMode.CanResize;
        }

        /// <summary>主题/强调色变化时刷新歌词配色；背景由 ApplyBackground 单独固定。</summary>
        public void ApplyColors(Color accent, Color inactive, Color translation, Color background)
        {
            LyricsView.SetColors(accent, inactive, translation);
        }

        /// <summary>桌面歌词背景：套用软件整体页面背景（封面颜色模式为 A→B 渐变），不透明，
        /// 不随全局「组件透明度」设置。</summary>
        public void ApplyBackground(Brush brush)
        {
            if (brush.CanFreeze && !brush.IsFrozen) brush.Freeze();
            BackgroundLayer.Background = brush;
        }

        // ===================== 悬浮遮罩与按钮 =====================

        private void ShowOverlay()
        {
            if (_overlayShown) return;
            _overlayShown = true;
            UpdatePlayPauseGlyph();
            HoverOverlay.Visibility = Visibility.Visible;
            HoverOverlay.IsHitTestVisible = true;
            var anim = new DoubleAnimation(HoverOverlay.Opacity, 1, TimeSpan.FromMilliseconds(140))
            {
                FillBehavior = FillBehavior.HoldEnd
            };
            HoverOverlay.BeginAnimation(OpacityProperty, anim);
        }

        private void HideOverlay()
        {
            if (!_overlayShown) return;
            _overlayShown = false;
            var anim = new DoubleAnimation(HoverOverlay.Opacity, 0, TimeSpan.FromMilliseconds(140))
            {
                FillBehavior = FillBehavior.HoldEnd
            };
            anim.Completed += (_, _) =>
            {
                if (IsMouseOver) return;
                HoverOverlay.Visibility = Visibility.Collapsed;
                HoverOverlay.IsHitTestVisible = false;
                HoverOverlay.Opacity = 0;
            };
            HoverOverlay.BeginAnimation(OpacityProperty, anim);
        }

        private void UpdateHoverFromMouse()
        {
            if (IsMouseOver && !_overlayShown) ShowOverlay();
            else if (!IsMouseOver && _overlayShown) HideOverlay();
        }

        private void UpdatePlayPauseGlyph() =>
            PlayPauseButton.Content = _vm.IsPlaying ? "\uE769" : "\uE768";

        private void PrevButton_Click(object sender, RoutedEventArgs e) => _playback.Previous();

        private void NextButton_Click(object sender, RoutedEventArgs e) => _playback.Next();

        private void PlayPauseButton_Click(object sender, RoutedEventArgs e) => _playback.TogglePlayPause();

        private void CloseButton_Click(object sender, RoutedEventArgs e) => _vm.DesktopLyricsEnabled = false;

        // ===================== 拖动 / 缩放 =====================

        private static bool IsWithinButton(object? source)
        {
            if (source is not DependencyObject d) return false;
            for (var cur = d; cur != null; cur = VisualTreeHelper.GetParent(cur))
                if (cur is Button) return true;
            return false;
        }

        private void OnPreviewMouseLeftDown(object sender, MouseButtonEventArgs e)
        {
            if (_locked) return;
            // 点击遮罩上的按钮时不拖动窗口，交给按钮处理。
            if (IsWithinButton(e.OriginalSource)) return;
            try { DragMove(); } catch { /* 鼠标已松开等边界情况 */ }
            e.Handled = true;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (PresentationSource.FromVisual(this) is HwndSource src)
                src.AddHook(WndProc);
        }

        /// <summary>未锁定时窗口边缘交给系统做原生 resize；锁定时不拦截（无法缩放）。</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WM_NCHITTEST || _locked) return IntPtr.Zero;
            long lp = lParam.ToInt64();
            int sx = unchecked((short)(lp & 0xFFFF));
            int sy = unchecked((short)((lp >> 16) & 0xFFFF));
            Point local;
            try { local = PointFromScreen(new Point(sx, sy)); }
            catch { return IntPtr.Zero; }

            bool left = local.X <= ResizeBorder;
            bool right = local.X >= ActualWidth - ResizeBorder;
            bool top = local.Y <= ResizeBorder;
            bool bottom = local.Y >= ActualHeight - ResizeBorder;
            int ht = HTCLIENT;
            if (left && top) ht = HTTOPLEFT;
            else if (right && top) ht = HTTOPRIGHT;
            else if (left && bottom) ht = HTBOTTOMLEFT;
            else if (right && bottom) ht = HTBOTTOMRIGHT;
            else if (left) ht = HTLEFT;
            else if (right) ht = HTRIGHT;
            else if (top) ht = HTTOP;
            else if (bottom) ht = HTBOTTOM;
            if (ht == HTCLIENT) return IntPtr.Zero;

            handled = true;
            return (IntPtr)ht;
        }

        // ===================== 歌词内容 =====================

        /// <summary>有歌词用歌词；没有歌词时用"歌曲名 + 艺术家"占位。</summary>
        private void RefreshLyrics()
        {
            if (_vm.CurrentLyrics.Count > 0)
            {
                LyricsView.SetLyrics(_vm.CurrentLyrics, _vm.Interludes);
                return;
            }

            var track = _vm.CurrentTrack;
            if (track == null)
            {
                LyricsView.SetLyrics(Array.Empty<LyricLine>(), Array.Empty<LyricInterlude>());
                return;
            }

            var fallback = new LyricLine(TimeSpan.Zero, track.Title, null, track.Artist);
            LyricsView.SetLyrics(new[] { fallback }, Array.Empty<LyricInterlude>());
        }

        /// <summary>按"播放位置 − 单曲显示延迟"从曲目歌词中找当前行（与主歌词界面的时间一致）。</summary>
        private int GetDelayedTrackLineIndex()
        {
            var track = _vm.CurrentTrack;
            if (track == null || track.Lyrics.Count == 0) return -1;
            double t = _vm.Position.TotalSeconds - _vm.LyricsViewDelaySeconds;
            int idx = -1;
            var lyrics = track.Lyrics;
            for (int i = 0; i < lyrics.Count; i++)
            {
                if (lyrics[i].Time.TotalSeconds <= t + 0.0001) idx = i;
                else break;
            }
            return idx;
        }

        /// <summary>把桌面歌词行同步到主界面当前行。
        /// CurrentLyrics 比 Track.Lyrics 多一行占位 "......"，所以视图索引 = 曲目行索引 + 1。
        /// 第一句歌词开始前强制显示省略号（占位行 0），避免残留上一首/末尾的行。</summary>
        private void SyncDesktopLine()
        {
            var track = _vm.CurrentTrack;
            if (track == null || track.Lyrics.Count == 0)
            {
                LyricsView.SetDesktopLineOverride(-1);
                return;
            }

            double t = _vm.Position.TotalSeconds - _vm.LyricsViewDelaySeconds;
            if (t < track.Lyrics[0].Time.TotalSeconds - 0.0001)
            {
                // 强制省略号占位（CurrentLyrics[0] = "......"）。
                LyricsView.SetDesktopLineOverride(0);
                return;
            }

            int idx = GetDelayedTrackLineIndex();
            LyricsView.SetDesktopLineOverride(idx >= 0 ? idx + 1 : 0);
        }

        private void UpdateFit()
        {
            // 以主界面当前行为准；此处每次刷新也补一次同步（事件漏发时兜底）。
            SyncDesktopLine();

            if (!LyricsView.TryGetDesktopLineText(out var main, out _) || string.IsNullOrWhiteSpace(main))
                return;

            int weight = _vm.LyricFontWeight;
            if (string.Equals(main, _lastFitText, StringComparison.Ordinal) &&
                weight == _lastFitWeight &&
                Math.Abs(ActualWidth - _lastFitW) < 1 &&
                Math.Abs(ActualHeight - _lastFitH) < 1 &&
                !double.IsNaN(_lastFitSize))
                return;

            _lastFitText = main;
            _lastFitWeight = weight;
            _lastFitW = ActualWidth;
            _lastFitH = ActualHeight;

            double maxW = Math.Max(120, LyricsView.ActualWidth - 56);
            double baseSize = Math.Min(ActualHeight * 0.25, ActualWidth / 18.0);
            baseSize = Math.Clamp(baseSize, 14, 96);
            double size = baseSize;
            while (size > 10 && LyricsView.MeasureTextWidth(main, size, weight) > maxW)
                size -= 1;

            if (double.IsNaN(_lastFitSize) || Math.Abs(size - _lastFitSize) > 0.1)
            {
                _lastFitSize = size;
                LyricsView.SetFont(size, weight);
            }
        }

        private void ScheduleSave()
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        private void SaveGeometry()
        {
            if (IsVisible)
            {
                DesktopLyricsStore.State.Left = Left;
                DesktopLyricsStore.State.Top = Top;
            }
            DesktopLyricsStore.State.Width = Width;
            DesktopLyricsStore.State.Height = Height;
            DesktopLyricsStore.Save();
        }
    }
}
