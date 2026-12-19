using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Sonor;

/// Lightweight left-to-right wrapping layout panel for multi-artist link rows.
public sealed class FlowWrapPanel : Panel
{
    public bool CenterLines { get; set; }
    public double LineSpacing { get; set; } = 2.0;
    public double HorizontalSpacing { get; set; }
    public double VerticalSpacing
    {
        get => LineSpacing;
        set => LineSpacing = value;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? double.PositiveInfinity
            : availableSize.Width;

        double lineWidth = 0;
        double lineHeight = 0;
        double totalHeight = 0;
        double maxLineWidth = 0;
        int lineCount = 0;

        foreach (var child in Children)
        {
            child.Measure(new Size(maxWidth, double.PositiveInfinity));
            if (child.Visibility == Visibility.Collapsed)
                continue;
            var desired = child.DesiredSize;
            double gap = lineCount > 0 ? HorizontalSpacing : 0;

            if (lineCount > 0 && lineWidth + gap + desired.Width > maxWidth)
            {
                maxLineWidth = System.Math.Max(maxLineWidth, lineWidth);
                totalHeight += lineHeight + LineSpacing;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
                lineCount = 1;
            }
            else
            {
                lineWidth += gap + desired.Width;
                lineHeight = System.Math.Max(lineHeight, desired.Height);
                lineCount++;
            }
        }

        if (lineHeight > 0 || lineWidth > 0)
        {
            maxLineWidth = System.Math.Max(maxLineWidth, lineWidth);
            totalHeight += lineHeight;
        }

        return new Size(
            double.IsInfinity(availableSize.Width) ? maxLineWidth : System.Math.Min(maxLineWidth, availableSize.Width),
            totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var lines = new System.Collections.Generic.List<(System.Collections.Generic.List<UIElement> Items, double Width, double Height)>();
        var currentItems = new System.Collections.Generic.List<UIElement>();
        double lineWidth = 0;
        double lineHeight = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
                continue;
            var desired = child.DesiredSize;
            double gap = currentItems.Count > 0 ? HorizontalSpacing : 0;
            if (currentItems.Count > 0 && lineWidth + gap + desired.Width > finalSize.Width + 0.5)
            {
                lines.Add((currentItems, lineWidth, lineHeight));
                currentItems = new System.Collections.Generic.List<UIElement> { child };
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                currentItems.Add(child);
                lineWidth += gap + desired.Width;
                lineHeight = System.Math.Max(lineHeight, desired.Height);
            }
        }

        if (currentItems.Count > 0)
        {
            lines.Add((currentItems, lineWidth, lineHeight));
        }

        double y = 0;
        foreach (var (items, width, height) in lines)
        {
            double x = CenterLines ? System.Math.Max(0, (finalSize.Width - width) / 2.0) : 0;
            for (int i = 0; i < items.Count; i++)
            {
                var child = items[i];
                var desired = child.DesiredSize;
                double yOffset = (height - desired.Height) / 2.0;
                child.Arrange(new Rect(x, y + yOffset, desired.Width, desired.Height));
                x += desired.Width + (i + 1 < items.Count ? HorizontalSpacing : 0);
            }
            y += height + LineSpacing;
        }

        return finalSize;
    }
}
