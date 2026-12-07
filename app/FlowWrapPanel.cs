using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Sonor;

/// Lightweight left-to-right wrapping layout panel for multi-artist link rows.
public sealed class FlowWrapPanel : Panel
{
    public bool CenterLines { get; set; }
    public double LineSpacing { get; set; } = 2.0;

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? double.PositiveInfinity
            : availableSize.Width;

        double lineWidth = 0;
        double lineHeight = 0;
        double totalHeight = 0;
        double maxLineWidth = 0;

        foreach (var child in Children)
        {
            child.Measure(new Size(maxWidth, double.PositiveInfinity));
            var desired = child.DesiredSize;

            if (lineWidth > 0 && lineWidth + desired.Width > maxWidth)
            {
                maxLineWidth = System.Math.Max(maxLineWidth, lineWidth);
                totalHeight += lineHeight + LineSpacing;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineWidth += desired.Width;
                lineHeight = System.Math.Max(lineHeight, desired.Height);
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
            var desired = child.DesiredSize;
            if (currentItems.Count > 0 && lineWidth + desired.Width > finalSize.Width + 0.5)
            {
                lines.Add((currentItems, lineWidth, lineHeight));
                currentItems = new System.Collections.Generic.List<UIElement> { child };
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                currentItems.Add(child);
                lineWidth += desired.Width;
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
            foreach (var child in items)
            {
                var desired = child.DesiredSize;
                double yOffset = (height - desired.Height) / 2.0;
                child.Arrange(new Rect(x, y + yOffset, desired.Width, desired.Height));
                x += desired.Width;
            }
            y += height + LineSpacing;
        }

        return finalSize;
    }
}
