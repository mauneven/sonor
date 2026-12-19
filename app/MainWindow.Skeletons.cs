using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Sonor;

public sealed partial class MainWindow
{
    private bool _isContentLoading;
    private UIElement? _activeSkeletonRoot;
    private Storyboard? _activeSkeletonStoryboard;

    private Brush SkeletonFillBrush =>
        GetThemeBrush(ThemeBrushKind.SkeletonFill);

    private Brush SkeletonCardBrush =>
        GetThemeBrush(ThemeBrushKind.SkeletonCard);

    private Brush SkeletonStrokeBrush =>
        GetThemeBrush(ThemeBrushKind.CardStroke);

    private Border MakeSkeletonBox(double width, double height, double radius = 6, HorizontalAlignment hAlign = HorizontalAlignment.Left, bool flexMax = false)
    {
        var b = new Border
        {
            Height = height,
            CornerRadius = new CornerRadius(radius),
            Background = SkeletonFillBrush,
            HorizontalAlignment = flexMax ? HorizontalAlignment.Stretch : hAlign
        };
        if (!double.IsNaN(width))
        {
            if (flexMax)
                b.MaxWidth = width;
            else
                b.Width = width;
        }
        return b;
    }

    private static Storyboard StartSkeletonPulse(UIElement target)
    {
        target.Opacity = 0.78;
        var anim = new DoubleAnimation
        {
            From = 0.82,
            To = 0.38,
            Duration = new Duration(TimeSpan.FromMilliseconds(820)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Opacity");
        sb.Children.Add(anim);
        try { sb.Begin(); } catch { }
        return sb;
    }

    private void ClearContentSkeleton()
    {
        try { _activeSkeletonStoryboard?.Stop(); } catch { }
        _activeSkeletonStoryboard = null;

        if (_activeSkeletonRoot is not null)
        {
            MainContentStack.Children.Remove(_activeSkeletonRoot);
            _activeSkeletonRoot = null;
        }
    }

    private void ShowPageSkeleton()
    {
        ClearContentSkeleton();

        UIElement skeleton = _activePage switch
        {
            "home" => BuildHomeSkeleton(),
            "explore" => BuildExploreSkeleton(),
            "library" => GetCurrentLibraryTabIndex() == 2
                ? BuildTrackListSkeleton(9)
                : BuildCardGridSkeleton(10),
            "collection" => BuildCollectionSkeleton(),
            "artist" => BuildArtistSkeleton(),
            "search" => BuildTrackListSkeleton(9),
            _ => BuildHomeSkeleton()
        };

        _activeSkeletonRoot = skeleton;
        MainContentStack.Children.Add(skeleton);
        _activeSkeletonStoryboard = StartSkeletonPulse(skeleton);
    }

    private FrameworkElement BuildTrackRowSkeleton(bool includeTrailingPill = false, int variantIndex = 0)
    {
        double titleW = variantIndex % 3 == 0 ? 210 : (variantIndex % 3 == 1 ? 168 : 244);
        double subW = variantIndex % 2 == 0 ? 132 : 164;

        var grid = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumb = MakeSkeletonBox(46, 46, radius: 6);
        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 7 };
        var titleBar = MakeSkeletonBox(titleW, 13, radius: 4, flexMax: true);
        titleBar.HorizontalAlignment = HorizontalAlignment.Left;
        titleBar.Width = double.NaN;
        var subBar = MakeSkeletonBox(subW, 10, radius: 4, flexMax: true);
        subBar.HorizontalAlignment = HorizontalAlignment.Left;
        subBar.Width = double.NaN;
        // Stretch inside a MaxWidth-capped bar so narrow windows shrink cleanly without clipping
        titleBar.HorizontalAlignment = HorizontalAlignment.Stretch;
        subBar.HorizontalAlignment = HorizontalAlignment.Stretch;
        textStack.Children.Add(titleBar);
        textStack.Children.Add(subBar);

        var rightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        rightStack.Children.Add(MakeSkeletonBox(34, 11, radius: 4));
        if (includeTrailingPill)
            rightStack.Children.Add(MakeSkeletonBox(78, 28, radius: 6));

        Grid.SetColumn(thumb, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(rightStack, 2);
        grid.Children.Add(thumb);
        grid.Children.Add(textStack);
        grid.Children.Add(rightStack);

        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 8, 14, 8),
            CornerRadius = new CornerRadius(6),
            Background = SkeletonCardBrush,
            BorderBrush = SkeletonStrokeBrush,
            BorderThickness = new Thickness(1),
            Child = grid
        };
    }

    private FrameworkElement BuildPlaylistDialogRowSkeleton(int variantIndex)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cb = MakeSkeletonBox(18, 18, radius: 4);
        cb.VerticalAlignment = VerticalAlignment.Center;
        var thumb = MakeSkeletonBox(36, 36, radius: 6);
        var title = MakeSkeletonBox(variantIndex % 2 == 0 ? 150 : 120, 13, radius: 4);
        title.VerticalAlignment = VerticalAlignment.Center;

        Grid.SetColumn(cb, 0);
        Grid.SetColumn(thumb, 1);
        Grid.SetColumn(title, 2);
        grid.Children.Add(cb);
        grid.Children.Add(thumb);
        grid.Children.Add(title);

        return new Border
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(8, 6, 10, 6),
            CornerRadius = new CornerRadius(6),
            Child = grid
        };
    }

    private StackPanel BuildTrackListSkeleton(int count, bool includeTrailingPill = false)
    {
        var list = new StackPanel { Spacing = 4 };
        for (int i = 0; i < count; i++)
            list.Children.Add(BuildTrackRowSkeleton(includeTrailingPill, i));
        return list;
    }

    private FrameworkElement BuildShelfSkeleton(double titleWidth, int cards = 6)
    {
        const double cardW = 156.0;
        const double coverDim = cardW - 18.0; // Exact match to BuildMediaCard (138x138)

        var shelf = new StackPanel { Spacing = 10 };
        shelf.Children.Add(MakeSkeletonBox(titleWidth, 20, radius: 5));

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Padding = new Thickness(0, 2, 0, 4)
        };

        for (int i = 0; i < cards; i++)
        {
            var cardInner = new StackPanel { Spacing = 8 };
            cardInner.Children.Add(MakeSkeletonBox(coverDim, coverDim, radius: 6));
            cardInner.Children.Add(MakeSkeletonBox(i % 2 == 0 ? 112 : 94, 13, radius: 4));
            cardInner.Children.Add(MakeSkeletonBox(i % 2 == 0 ? 80 : 98, 10, radius: 4));

            var card = new Border
            {
                Width = cardW,
                Padding = new Thickness(9),
                CornerRadius = new CornerRadius(8),
                Background = SkeletonCardBrush,
                BorderBrush = SkeletonStrokeBrush,
                BorderThickness = new Thickness(1),
                Child = cardInner
            };
            row.Children.Add(card);
        }

        // Clip cleanly so fixed 156px cards never force horizontal overflow on narrow windows
        var clipHost = new Grid { Clip = new RectangleGeometry() };
        clipHost.Children.Add(row);
        clipHost.SizeChanged += (_, _) =>
        {
            if (clipHost.Clip is RectangleGeometry rg)
                rg.Rect = new Windows.Foundation.Rect(0, 0, Math.Max(0, clipHost.ActualWidth), Math.Max(0, clipHost.ActualHeight));
        };

        shelf.Children.Add(clipHost);
        return shelf;
    }

    private StackPanel BuildHomeSkeleton()
    {
        const int cols = 8;
        var root = new StackPanel { Spacing = 26 };
        root.Children.Add(BuildShelfSkeleton(185, cols));
        root.Children.Add(BuildShelfSkeleton(155, cols));
        root.Children.Add(BuildShelfSkeleton(170, cols));
        return root;
    }

    private StackPanel BuildExploreSkeleton()
    {
        const int cols = 8;
        var root = new StackPanel { Spacing = 24 };

        var moodSection = new StackPanel { Spacing = 12 };
        moodSection.Children.Add(MakeSkeletonBox(160, 20, radius: 5));

        var chipGrid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        int chipCols = _windowWidth < 760 ? 2 : 4;
        int chipRows = _windowWidth < 760 ? 6 : 4;
        for (int c = 0; c < chipCols; c++)
            chipGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < chipRows; r++)
            chipGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int r = 0; r < chipRows; r++)
        {
            for (int c = 0; c < chipCols; c++)
            {
                var chipContent = new Grid { ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
                chipContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                chipContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var dot = MakeSkeletonBox(7, 7, radius: 4);
                dot.VerticalAlignment = VerticalAlignment.Center;
                var label = MakeSkeletonBox(((r + c) % 2 == 0) ? 84 : 66, 12, radius: 4, flexMax: true);
                label.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(dot, 0);
                Grid.SetColumn(label, 1);
                chipContent.Children.Add(dot);
                chipContent.Children.Add(label);
                var chip = new Border
                {
                    Height = 40,
                    Padding = new Thickness(14, 0, 14, 0),
                    CornerRadius = new CornerRadius(8),
                    Background = SkeletonCardBrush,
                    BorderBrush = SkeletonStrokeBrush,
                    BorderThickness = new Thickness(1),
                    Child = chipContent
                };
                Grid.SetRow(chip, r);
                Grid.SetColumn(chip, c);
                chipGrid.Children.Add(chip);
            }
        }
        moodSection.Children.Add(chipGrid);
        root.Children.Add(moodSection);
        root.Children.Add(BuildShelfSkeleton(190, cols));
        return root;
    }

    private StackPanel BuildCardGridSkeleton(int totalCards)
    {
        int cols = _windowWidth < 680 ? 2 : (_windowWidth < 1020 ? 3 : (_windowWidth < 1260 ? 4 : 5));
        int rows = (totalCards + cols - 1) / cols;
        var root = new StackPanel { Spacing = 14 };
        for (int r = 0; r < rows; r++)
        {
            var grid = new Grid { ColumnSpacing = 12 };
            for (int c = 0; c < cols; c++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var inner = new StackPanel { Spacing = 8 };
                inner.Children.Add(MakeSkeletonBox(double.NaN, 148, radius: 6, hAlign: HorizontalAlignment.Stretch));
                inner.Children.Add(MakeSkeletonBox(((r + c) % 2 == 0) ? 105 : 86, 13, radius: 4, flexMax: true));
                inner.Children.Add(MakeSkeletonBox(72, 10, radius: 4, flexMax: true));

                var card = new Border
                {
                    Padding = new Thickness(10),
                    CornerRadius = new CornerRadius(8),
                    Background = SkeletonCardBrush,
                    BorderBrush = SkeletonStrokeBrush,
                    BorderThickness = new Thickness(1),
                    Child = inner
                };
                Grid.SetColumn(card, c);
                grid.Children.Add(card);
            }
            root.Children.Add(grid);
        }
        return root;
    }

    private StackPanel BuildCollectionSkeleton()
    {
        bool compactHero = _windowWidth < 1060;
        double coverDim = compactHero ? 104.0 : 160.0;

        var root = new StackPanel { Spacing = 22 };
        var heroGrid = new Grid { ColumnSpacing = compactHero ? 14 : 20 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(coverDim) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cover = MakeSkeletonBox(coverDim, coverDim, radius: 10);
        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 10 };
        infoStack.Children.Add(MakeSkeletonBox(compactHero ? 180 : 260, compactHero ? 22 : 28, radius: 6, flexMax: true));
        infoStack.Children.Add(MakeSkeletonBox(150, 13, radius: 4, flexMax: true));
        var pillsWrap = new FlowWrapPanel
        {
            HorizontalSpacing = 10,
            VerticalSpacing = 8,
            Margin = new Thickness(0, 6, 0, 0)
        };
        pillsWrap.Children.Add(MakeSkeletonBox(128, 34, radius: 6));
        pillsWrap.Children.Add(MakeSkeletonBox(96, 34, radius: 6));
        pillsWrap.Children.Add(MakeSkeletonBox(112, 34, radius: 6));
        infoStack.Children.Add(pillsWrap);

        Grid.SetColumn(cover, 0);
        Grid.SetColumn(infoStack, 1);
        heroGrid.Children.Add(cover);
        heroGrid.Children.Add(infoStack);

        root.Children.Add(heroGrid);
        root.Children.Add(BuildTrackListSkeleton(8));
        return root;
    }

    private StackPanel BuildArtistSkeleton()
    {
        bool compactHero = _windowWidth < 1060;
        const int cols = 8;
        var root = new StackPanel { Spacing = 22 };

        // Matches OpenArtistAsync's real frameless open-typography hero floating over the full-bleed backdrop
        // (no boxed rectangle border card!) so title, bio, buttons, Top songs & shelves align 1:1 with zero shift.
        var infoStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Spacing = 8,
            MaxWidth = compactHero ? 500 : 620,
            Margin = new Thickness(0, compactHero ? 92 : 156, 0, 4),
            Children =
            {
                MakeSkeletonBox(compactHero ? 210 : 300, compactHero ? 32 : 44, radius: 8),
                MakeSkeletonBox(148, 14, radius: 4),
                new Border { Height = 2 },
                MakeSkeletonBox(compactHero ? 340 : 500, 12, radius: 4),
                MakeSkeletonBox(compactHero ? 230 : 350, 12, radius: 4),
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = compactHero ? 6 : 10,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children =
                    {
                        MakeSkeletonBox(compactHero ? 104 : 148, 34, radius: 6),
                        MakeSkeletonBox(compactHero ? 92 : 112, 34, radius: 6)
                    }
                }
            }
        };
        root.Children.Add(infoStack);

        var topSection = new StackPanel { Spacing = 10 };
        topSection.Children.Add(MakeSkeletonBox(138, 20, radius: 5));
        topSection.Children.Add(BuildTrackListSkeleton(5));
        root.Children.Add(topSection);

        root.Children.Add(BuildShelfSkeleton(150, cols));
        return root;
    }
}
