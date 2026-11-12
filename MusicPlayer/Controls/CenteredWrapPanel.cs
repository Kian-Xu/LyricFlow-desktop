using System;
using System.Windows;
using System.Windows.Controls;

namespace MusicPlayer.Controls
{
    /// <summary>
    /// 换行规则与 <see cref="WrapPanel"/> 相同（按可用宽度逐项换行），但每一行都在面板宽度内水平居中。
    /// WPF 自带的 WrapPanel 只保证整块居中：一旦长句换行，每行仍从左边开始，
    /// 逐字歌词（TTML / lrcx）因此看起来是左对齐，而整行渲染的普通 LRC（TextAlignment=Center）
    /// 每行都居中。用这个面板替代后，两种渲染方式的行对齐一致。
    /// </summary>
    public sealed class CenteredWrapPanel : Panel
    {
        /// <summary>每一行在面板宽度内的对齐方式：Center（默认）/ Left / Right。
        /// 全屏歌词用 Left，对唱行用 Right；普通模式仍统一 Center。</summary>
        public static readonly DependencyProperty RowAlignmentProperty = DependencyProperty.Register(
            nameof(RowAlignment), typeof(HorizontalAlignment), typeof(CenteredWrapPanel),
            new FrameworkPropertyMetadata(HorizontalAlignment.Center,
                FrameworkPropertyMetadataOptions.AffectsArrange));

        public HorizontalAlignment RowAlignment
        {
            get => (HorizontalAlignment)GetValue(RowAlignmentProperty);
            set => SetValue(RowAlignmentProperty, value);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double limit = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : availableSize.Width;
            double rowWidth = 0, rowHeight = 0, maxWidth = 0, totalHeight = 0;

            for (int i = 0; i < InternalChildren.Count; i++)
            {
                var child = InternalChildren[i];
                child.Measure(new Size(limit, double.PositiveInfinity));
                double w = child.DesiredSize.Width;
                double h = child.DesiredSize.Height;

                if (rowWidth > 0 && rowWidth + w > limit)
                {
                    maxWidth = Math.Max(maxWidth, rowWidth);
                    totalHeight += rowHeight;
                    rowWidth = 0;
                    rowHeight = 0;
                }

                rowWidth += w;
                if (h > rowHeight) rowHeight = h;
            }

            maxWidth = Math.Max(maxWidth, rowWidth);
            totalHeight += rowHeight;
            return new Size(Math.Min(maxWidth, limit), totalHeight);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            double arrangeWidth = double.IsInfinity(finalSize.Width) ? 0 : finalSize.Width;
            double limit = double.IsInfinity(finalSize.Width) ? double.PositiveInfinity : finalSize.Width;
            double y = 0;
            int i = 0;

            while (i < InternalChildren.Count)
            {
                // 先按测量结果把同一行的词收拢，得到行宽后再从居中位置开始摆放。
                int first = i;
                double rowWidth = 0, rowHeight = 0;
                while (i < InternalChildren.Count)
                {
                    var d = InternalChildren[i].DesiredSize;
                    if (rowWidth > 0 && rowWidth + d.Width > limit) break;
                    rowWidth += d.Width;
                    if (d.Height > rowHeight) rowHeight = d.Height;
                    i++;
                }

                double x;
                switch (RowAlignment)
                {
                    case HorizontalAlignment.Right:
                        x = arrangeWidth - rowWidth;
                        break;
                    case HorizontalAlignment.Center:
                        x = (arrangeWidth - rowWidth) * 0.5;
                        break;
                    default:
                        x = 0;
                        break;
                }
                if (x < 0) x = 0;
                for (int j = first; j < i; j++)
                {
                    var d = InternalChildren[j].DesiredSize;
                    InternalChildren[j].Arrange(new Rect(x, y, d.Width, d.Height));
                    x += d.Width;
                }

                y += rowHeight;
            }

            return finalSize;
        }
    }
}
