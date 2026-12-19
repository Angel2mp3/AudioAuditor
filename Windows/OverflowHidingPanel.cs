using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace AudioQualityChecker
{
    /// <summary>
    /// A horizontal row that shows as many children as fit, in order, and never draws half of one. Whatever
    /// doesn't fit is hidden and a "+N" child (marked with <see cref="IsIndicatorProperty"/>, and given a
    /// fixed Width) takes its place; hovering the row lists everything via each child's
    /// <see cref="LabelProperty"/>. A plain clipped StackPanel cuts words mid-letter instead.
    /// </summary>
    public sealed class OverflowHidingPanel : Panel
    {
        public static readonly DependencyProperty IsIndicatorProperty =
            DependencyProperty.RegisterAttached("IsIndicator", typeof(bool), typeof(OverflowHidingPanel), new PropertyMetadata(false));

        public static readonly DependencyProperty LabelProperty =
            DependencyProperty.RegisterAttached("Label", typeof(string), typeof(OverflowHidingPanel), new PropertyMetadata(null));

        public static bool GetIsIndicator(DependencyObject element) => (bool)element.GetValue(IsIndicatorProperty);
        public static void SetIsIndicator(DependencyObject element, bool value) => element.SetValue(IsIndicatorProperty, value);
        public static string? GetLabel(DependencyObject element) => (string?)element.GetValue(LabelProperty);
        public static void SetLabel(DependencyObject element, string? value) => element.SetValue(LabelProperty, value);

        /// <summary>How many items are currently shown (not counting the indicator).</summary>
        public int ShownCount { get; private set; }

        /// <summary>How many items are currently hidden.</summary>
        public int HiddenCount { get; private set; }

        private IEnumerable<UIElement> Items => InternalChildren.Cast<UIElement>().Where(c => !GetIsIndicator(c));
        private UIElement? Indicator => InternalChildren.Cast<UIElement>().FirstOrDefault(GetIsIndicator);

        protected override Size MeasureOverride(Size available)
        {
            var items = Items.ToList();
            var tight = new Size(double.PositiveInfinity, available.Height);
            foreach (var item in items) item.Measure(tight);

            var indicator = Indicator;
            double indicatorWidth = indicator is FrameworkElement { Width: > 0 and var w } ? w : 0;

            ShownCount = items.Count;
            if (!double.IsInfinity(available.Width) && items.Sum(i => i.DesiredSize.Width) > available.Width)
            {
                double budget = available.Width - indicatorWidth, used = 0;
                ShownCount = 0;
                foreach (var item in items)
                {
                    if (used + item.DesiredSize.Width > budget) break;
                    used += item.DesiredSize.Width;
                    ShownCount++;
                }
            }
            HiddenCount = items.Count - ShownCount;

            if (indicator != null)
            {
                if (indicator is TextBlock text)
                {
                    string label = "+" + HiddenCount;
                    if (text.Text != label) text.Text = label;
                }
                indicator.Measure(tight);
            }

            double width = items.Take(ShownCount).Sum(i => i.DesiredSize.Width) + (HiddenCount > 0 ? indicatorWidth : 0);
            double height = items.Count == 0 ? 0 : items.Max(i => i.DesiredSize.Height);
            return new Size(Math.Min(width, double.IsInfinity(available.Width) ? width : available.Width), height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var items = Items.ToList();
            double x = 0;
            for (int i = 0; i < items.Count; i++)
            {
                bool shown = i < ShownCount;
                // Hidden, not collapsed: a collapsed child measures to zero and the next pass would think it shrank.
                items[i].Visibility = shown ? Visibility.Visible : Visibility.Hidden;
                if (shown)
                {
                    items[i].Arrange(new Rect(x, 0, items[i].DesiredSize.Width, finalSize.Height));
                    x += items[i].DesiredSize.Width;
                }
                else
                {
                    items[i].Arrange(new Rect(0, 0, 0, 0));
                }
            }

            if (Indicator is { } indicator)
            {
                bool show = HiddenCount > 0;
                indicator.Visibility = show ? Visibility.Visible : Visibility.Hidden;
                indicator.Arrange(show ? new Rect(x, 0, indicator.DesiredSize.Width, finalSize.Height) : new Rect(0, 0, 0, 0));
            }

            ToolTip = HiddenCount > 0
                ? string.Join("   •   ", items.Select(GetLabel).Where(l => !string.IsNullOrEmpty(l)))
                : null;
            return finalSize;
        }
    }
}
