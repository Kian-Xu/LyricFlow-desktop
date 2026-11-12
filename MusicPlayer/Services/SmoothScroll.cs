using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MusicPlayer.Services
{
    /// <summary>
    /// 滚轮平滑滚动：拦截 PreviewMouseWheel，用缓动动画把 ScrollViewer 的垂直偏移
    /// 过渡到目标位置，产生惯性感；连续滚动时动画从当前实际偏移自然接续。
    /// 单次滚轮滚动 5 行（系统默认 3 行）。
    /// 用法（XAML）：services:SmoothScroll.IsEnabled="True"
    /// 可挂在 ScrollViewer 自身，也可挂在 ListView/ListBox 等内含 ScrollViewer 的控件上。
    /// </summary>
    public static class SmoothScroll
    {
        public static readonly DependencyProperty IsEnabledProperty =
            DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(SmoothScroll),
                new PropertyMetadata(false, OnIsEnabledChanged));

        public static bool GetIsEnabled(DependencyObject o) => (bool)o.GetValue(IsEnabledProperty);
        public static void SetIsEnabled(DependencyObject o, bool v) => o.SetValue(IsEnabledProperty, v);

        /// <summary>滚动动画时长（毫秒）。</summary>
        private static readonly TimeSpan ScrollDuration = TimeSpan.FromMilliseconds(300);

        /// <summary>单次滚轮（一格）滚动的行数。</summary>
        private const double LinesPerNotch = 5.0;

        /// <summary>
        /// 驱动滚动的附加 DP。ScrollViewer.VerticalOffset 是只读的，
        /// 借这个属性的变化回调调用 ScrollToVerticalOffset。
        /// </summary>
        private static readonly DependencyProperty AnimatedOffsetProperty =
            DependencyProperty.RegisterAttached("AnimatedOffset", typeof(double), typeof(SmoothScroll),
                new PropertyMetadata(0.0, OnAnimatedOffsetChanged));

        /// <summary>当前滚动动画的代次令牌：新动画启动时递增，旧动画 Completed 时据此判断是否已被取代。</summary>
        private static readonly DependencyProperty AnimTokenProperty =
            DependencyProperty.RegisterAttached("AnimToken", typeof(int), typeof(SmoothScroll),
                new PropertyMetadata(0));

        private static void OnAnimatedOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ScrollViewer sv)
            {
                try { sv.ScrollToVerticalOffset((double)e.NewValue); }
                catch { /* 滚动范围变化期间可能抛异常，忽略即可 */ }
            }
        }

        private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not UIElement el) return;
            if ((bool)e.NewValue)
                el.PreviewMouseWheel += OnPreviewMouseWheel;
            else
                el.PreviewMouseWheel -= OnPreviewMouseWheel;
        }

        private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is not DependencyObject d) return;
            // 直接挂在 ScrollViewer 上时用自身；挂在 ListView 上时在模板里找
            var sv = d as ScrollViewer ?? FindDescendant<ScrollViewer>(d);
            if (sv == null || !sv.IsLoaded || sv.ScrollableHeight <= 0) return;

            e.Handled = true;

            // 以当前实际偏移为动画起点（兼容用户拖动滚动条后的位置，避免从上一次动画值跳变）
            double start = sv.VerticalOffset;
            sv.SetCurrentValue(AnimatedOffsetProperty, start);

            // 一格滚轮（Delta=120）滚 5 行；高精度触摸板按 Delta 比例折算
            double notches = e.Delta / 120.0;
            double lineHeight = GuessLineHeight(sv);
            double target = start - notches * LinesPerNotch * lineHeight;
            if (target < 0) target = 0;
            if (target > sv.ScrollableHeight) target = sv.ScrollableHeight;

            // 代次令牌：旧动画被新动画替换时其 Completed 仍会触发，用令牌识别并跳过
            int token = (int)sv.GetValue(AnimTokenProperty) + 1;
            sv.SetValue(AnimTokenProperty, token);

            var anim = new DoubleAnimation
            {
                From = start,
                To = target,
                Duration = ScrollDuration,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd
            };
            // 动画结束后清除动画时钟并把终值写回本地属性，
            // 否则附加属性回退到初始值 0 会触发 ScrollToVerticalOffset(0)，导致页面跳回顶部
            anim.Completed += (_, _) =>
            {
                if ((int)sv.GetValue(AnimTokenProperty) != token) return; // 已被更新的滚动取代
                sv.ApplyAnimationClock(AnimatedOffsetProperty, null);
                sv.SetCurrentValue(AnimatedOffsetProperty, target);
                try { sv.ScrollToVerticalOffset(target); } catch { /* ignore */ }
            };
            sv.BeginAnimation(AnimatedOffsetProperty, anim);
        }

        /// <summary>
        /// 估算行高：优先取列表中第一个可见容器（ListViewItem/ListBoxItem）的实际高度，
        /// 取不到时回退 48px。
        /// </summary>
        private static double GuessLineHeight(ScrollViewer sv)
        {
            // ListViewItem 派生自 ListBoxItem，可一并匹配
            if (FindDescendant<ListBoxItem>(sv) is FrameworkElement fe && fe.ActualHeight > 0)
                return fe.ActualHeight;
            return 48.0;
        }

        private static T? FindDescendant<T>(DependencyObject? parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T t) return t;
                var result = FindDescendant<T>(child);
                if (result != null) return result;
            }
            return null;
        }
    }
}
