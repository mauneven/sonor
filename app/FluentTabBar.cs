using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace Sonor;

internal sealed class FluentTabHost : Grid
{
    private readonly FluentTabItem _item;
    public FluentTabHost(FluentTabItem item) => _item = item;
    internal void InvokeFromAutomation() => _item.Owner?.SelectItem(_item, animate: true);
    internal string GetAccessibleName() => _item.Text;
    protected override AutomationPeer OnCreateAutomationPeer() => new FluentTabHostPeer(this);
}

internal sealed class FluentTabHostPeer : FrameworkElementAutomationPeer, IInvokeProvider
{
    private readonly FluentTabHost _host;
    public FluentTabHostPeer(FluentTabHost owner) : base(owner) => _host = owner;
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;
    protected override string GetNameCore() => _host.GetAccessibleName();
    protected override object? GetPatternCore(PatternInterface patternInterface)
        => patternInterface == PatternInterface.Invoke ? this : base.GetPatternCore(patternInterface);
    public void Invoke() => _host.InvokeFromAutomation();
}

/// Represents a single tab inside a <see cref="FluentTabBar"/>.
public sealed class FluentTabItem
{
    private static readonly SolidColorBrush _transparentBrush = new(Microsoft.UI.Colors.Transparent);
    private static readonly SolidColorBrush _darkPressedBrush = new(Windows.UI.Color.FromArgb(14, 255, 255, 255));
    private static readonly SolidColorBrush _lightPressedBrush = new(Windows.UI.Color.FromArgb(22, 0, 0, 0));
    private static readonly SolidColorBrush _darkHoverBrush = new(Windows.UI.Color.FromArgb(20, 255, 255, 255));
    private static readonly SolidColorBrush _lightHoverBrush = new(Windows.UI.Color.FromArgb(13, 0, 0, 0));
    private static readonly SolidColorBrush _darkActiveFg = new(Windows.UI.Color.FromArgb(255, 255, 255, 255));
    private static readonly SolidColorBrush _lightActiveFg = new(Windows.UI.Color.FromArgb(228, 0, 0, 0));
    private static readonly SolidColorBrush _darkInactiveFg = new(Windows.UI.Color.FromArgb(196, 255, 255, 255));
    private static readonly SolidColorBrush _lightInactiveFg = new(Windows.UI.Color.FromArgb(158, 0, 0, 0));

    private string _text = string.Empty;
    private string? _glyph;
    private bool _isSelected;
    private bool _isVisible = true;
    private bool _isPointerOver;
    private bool _isPressed;

    internal FluentTabBar? Owner { get; set; }
    internal FluentTabHost? Container { get; private set; }
    internal StackPanel? ContentPanel { get; private set; }
    internal FontIcon? IconControl { get; private set; }
    internal TextBlock? TextControl { get; private set; }

    public string Text
    {
        get => _text;
        set
        {
            if (_text == value) return;
            _text = value;
            if (TextControl is not null)
                TextControl.Text = value;
            if (Container is not null)
                AutomationProperties.SetName(Container, value);
            Owner?.RequestIndicatorSnap();
        }
    }

    public string? Glyph
    {
        get => _glyph;
        set
        {
            if (_glyph == value) return;
            _glyph = value;
            if (IconControl is not null)
            {
                IconControl.Glyph = value ?? string.Empty;
                IconControl.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
            Owner?.RequestIndicatorSnap();
        }
    }

    public object? Tag { get; set; }

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            if (Container is not null)
                Container.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Owner?.RequestIndicatorSnap();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            if (value)
                Owner?.SelectItem(this, animate: true);
            else if (Owner?.SelectedItem == this)
                Owner.SelectItem(null, animate: true);
            else
                UpdateVisualState();
        }
    }

    internal void SetSelectedInternal(bool selected)
    {
        _isSelected = selected;
        UpdateVisualState();
    }

    internal FluentTabHost BuildElement(FluentTabBar owner)
    {
        Owner = owner;

        IconControl = new FontIcon
        {
            Glyph = _glyph ?? string.Empty,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = string.IsNullOrEmpty(_glyph) ? Visibility.Collapsed : Visibility.Visible
        };

        TextControl = new TextBlock
        {
            Text = _text,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        ContentPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center
        };
        ContentPanel.Children.Add(IconControl);
        ContentPanel.Children.Add(TextControl);

        Container = new FluentTabHost(this)
        {
            Padding = new Thickness(11, 7, 11, 10),
            CornerRadius = owner.TabCornerRadius,
            Background = _transparentBrush,
            Visibility = _isVisible ? Visibility.Visible : Visibility.Collapsed
        };
        Container.Children.Add(ContentPanel);
        AutomationProperties.SetName(Container, _text);

        Container.PointerEntered += (_, _) =>
        {
            _isPointerOver = true;
            UpdateVisualState();
        };
        Container.PointerExited += (_, _) =>
        {
            _isPointerOver = false;
            _isPressed = false;
            UpdateVisualState();
        };
        Container.PointerPressed += (_, e) =>
        {
            // Only left click (or touch/pen primary contact) activates tabs; ignore right/middle clicks
            var pt = e.GetCurrentPoint(Container);
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse
                && !pt.Properties.IsLeftButtonPressed)
                return;
            _isPressed = true;
            UpdateVisualState();
        };
        Container.PointerReleased += (_, _) =>
        {
            bool wasPressed = _isPressed;
            _isPressed = false;
            UpdateVisualState();
            if (wasPressed && _isPointerOver)
                Owner?.SelectItem(this, animate: true);
        };
        Container.PointerCaptureLost += (_, _) =>
        {
            _isPressed = false;
            UpdateVisualState();
        };
        Container.SizeChanged += (_, _) =>
        {
            if (_isSelected)
                Owner?.RequestIndicatorSnap();
        };

        UpdateVisualState();
        return Container;
    }

    internal void UpdateVisualState()
    {
        if (Container is null || TextControl is null || IconControl is null) return;

        bool isDark = Owner?.IsDarkTheme ?? (Container.ActualTheme == ElementTheme.Dark);

        Container.Background = _isPressed
            ? (isDark ? _darkPressedBrush : _lightPressedBrush)
            : _isPointerOver
                ? (isDark ? _darkHoverBrush : _lightHoverBrush)
                : _transparentBrush;

        var fgBrush = (_isSelected || _isPointerOver)
            ? (isDark ? _darkActiveFg : _lightActiveFg)
            : (isDark ? _darkInactiveFg : _lightInactiveFg);

        TextControl.Foreground = fgBrush;
        IconControl.Foreground = fgBrush;
    }
}

public sealed class FluentTabSelectionChangedEventArgs : EventArgs
{
    public FluentTabItem? SelectedItem { get; }
    public int OldIndex { get; }
    public int NewIndex { get; }

    public FluentTabSelectionChangedEventArgs(FluentTabItem? selectedItem, int oldIndex, int newIndex)
    {
        SelectedItem = selectedItem;
        OldIndex = oldIndex;
        NewIndex = newIndex;
    }
}

/// Custom Windows 11 Fluent tab strip with a full-width, smoothly gliding & morphing accent pill indicator.
/// Unlike WinUI's built-in SelectorBar (fixed 16px dash), the indicator spans the full icon+label width
/// and glides smoothly between tabs with Fluent exponential ease-out motion.
public sealed class FluentTabBar : Grid
{
    private readonly StackPanel _tabsPanel;
    private readonly Canvas _indicatorCanvas;
    private readonly Border _indicatorPill;
    private readonly TranslateTransform _indicatorTransform;
    private readonly List<FluentTabItem> _items = new();

    private FluentTabItem? _selectedItem;
    private Storyboard? _indicatorStoryboard;
    private Brush? _customIndicatorBrush;
    private bool? _themeOverrideDark;
    private bool _hasPositionedIndicator;
    private bool _snapQueued;

    public bool IsDarkTheme => _themeOverrideDark ?? (ActualTheme == ElementTheme.Dark);

    public void SetThemeOverride(bool? isDark)
    {
        _themeOverrideDark = isDark;
        RefreshTheme();
    }

    public void RefreshTheme()
    {
        ApplyIndicatorBrush();
        foreach (var item in _items)
            item.UpdateVisualState();
    }

    public void SetIndicatorBrush(Brush? customBrush)
    {
        _customIndicatorBrush = customBrush;
        ApplyIndicatorBrush();
    }

    public event Action<FluentTabBar, FluentTabSelectionChangedEventArgs>? SelectionChanged;
    public event Action<FluentTabBar, FluentTabItem>? ItemReselected;

    public CornerRadius TabCornerRadius { get; set; } = new CornerRadius(6);

    public IReadOnlyList<FluentTabItem> Items => _items;

    public int SelectedIndex => _selectedItem is null ? -1 : _items.IndexOf(_selectedItem);

    public FluentTabItem? SelectedItem
    {
        get => _selectedItem;
        set => SelectItem(value, animate: true);
    }

    public FluentTabBar()
    {
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Center;

        _tabsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };

        _indicatorTransform = new TranslateTransform();
        _indicatorPill = new Border
        {
            Height = 3,
            Width = 0,
            CornerRadius = new CornerRadius(1.5),
            Opacity = 0,
            RenderTransform = _indicatorTransform
        };
        ApplyIndicatorBrush();

        _indicatorCanvas = new Canvas
        {
            Height = 3,
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false
        };
        _indicatorCanvas.Children.Add(_indicatorPill);

        Children.Add(_tabsPanel);
        Children.Add(_indicatorCanvas);

        Loaded += (_, _) =>
        {
            RefreshTheme();
            RequestIndicatorSnap();
        };
        SizeChanged += (_, _) => RequestIndicatorSnap();
        ActualThemeChanged += (_, _) => RefreshTheme();
    }

    public FluentTabItem AddTab(string text, string? glyph = null, object? tag = null, bool isSelected = false)
    {
        var item = new FluentTabItem
        {
            Text = text,
            Glyph = glyph,
            Tag = tag
        };
        _items.Add(item);
        _tabsPanel.Children.Add(item.BuildElement(this));

        if (isSelected)
        {
            _selectedItem = item;
            item.SetSelectedInternal(true);
            RequestIndicatorSnap();
        }
        return item;
    }

    public void SelectItem(FluentTabItem? item, bool animate = true)
    {
        if (item is not null && !_items.Contains(item))
            return;

        var previous = _selectedItem;
        if (ReferenceEquals(previous, item))
        {
            if (item is not null)
                ItemReselected?.Invoke(this, item);
            return;
        }

        int oldIndex = previous is null ? -1 : _items.IndexOf(previous);
        int newIndex = item is null ? -1 : _items.IndexOf(item);

        _selectedItem = item;
        foreach (var tab in _items)
            tab.SetSelectedInternal(ReferenceEquals(tab, item));

        AnimateIndicator(animate && _hasPositionedIndicator && previous is not null && item is not null);
        SelectionChanged?.Invoke(this, new FluentTabSelectionChangedEventArgs(item, oldIndex, newIndex));
    }

    internal void RequestIndicatorSnap()
    {
        if (_snapQueued) return;
        _snapQueued = true;

        if (DispatcherQueue is not null)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                _snapQueued = false;
                AnimateIndicator(animateSlide: false);
            });
        }
        else
        {
            _snapQueued = false;
            AnimateIndicator(animateSlide: false);
        }
    }

    private void ApplyIndicatorBrush()
    {
        if (_customIndicatorBrush is not null)
        {
            _indicatorPill.Background = _customIndicatorBrush;
            return;
        }

        bool isDark = IsDarkTheme;
        string colorKey = isDark ? "SystemAccentColorLight2" : "SystemAccentColorDark1";
        if (Application.Current.Resources.TryGetValue(colorKey, out var raw) && raw is Windows.UI.Color accentColor)
        {
            _indicatorPill.Background = new SolidColorBrush(accentColor);
            return;
        }

        _indicatorPill.Background = new SolidColorBrush(isDark
            ? Windows.UI.Color.FromArgb(255, 96, 205, 255)
            : Windows.UI.Color.FromArgb(255, 0, 103, 192));
    }

    private bool TryMeasureTarget(FluentTabItem item, out double targetX, out double targetWidth)
    {
        targetX = 0;
        targetWidth = 0;

        if (item.ContentPanel is null || item.Container is null)
            return false;

        double contentW = item.ContentPanel.ActualWidth;
        if (contentW <= 1.0)
            return false;

        try
        {
            var pt = item.ContentPanel.TransformToVisual(this).TransformPoint(new Point(0, 0));
            targetX = pt.X;
            targetWidth = contentW;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void AnimateIndicator(bool animateSlide)
    {
        try
        {
            double currentX = _indicatorTransform.X;
            double currentW = double.IsNaN(_indicatorPill.Width) ? 0 : _indicatorPill.Width;
            double currentOp = _indicatorPill.Opacity;

            _indicatorStoryboard?.Stop();
            _indicatorStoryboard = null;

            _indicatorTransform.X = currentX;
            _indicatorPill.Width = currentW;
            _indicatorPill.Opacity = currentOp;

            if (_selectedItem is null)
            {
                if (currentOp <= 0.01)
                {
                    _indicatorPill.Opacity = 0;
                    return;
                }

                var fadeOutSb = new Storyboard();
                var fadeOut = new DoubleAnimation
                {
                    From = currentOp,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(150)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(fadeOut, _indicatorPill);
                Storyboard.SetTargetProperty(fadeOut, "Opacity");
                fadeOutSb.Children.Add(fadeOut);
                _indicatorStoryboard = fadeOutSb;
                fadeOutSb.Begin();
                return;
            }

            if (!TryMeasureTarget(_selectedItem, out double targetX, out double targetW))
                return;

            bool wasHidden = !_hasPositionedIndicator || currentOp <= 0.05 || currentW <= 1.0;
            _hasPositionedIndicator = true;

            if (!animateSlide || wasHidden)
            {
                _indicatorTransform.X = targetX;
                _indicatorPill.Width = targetW;

                if (wasHidden && IsLoaded)
                {
                    var fadeInSb = new Storyboard();
                    var fadeIn = new DoubleAnimation
                    {
                        From = 0,
                        To = 1,
                        Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    };
                    Storyboard.SetTarget(fadeIn, _indicatorPill);
                    Storyboard.SetTargetProperty(fadeIn, "Opacity");
                    fadeInSb.Children.Add(fadeIn);
                    _indicatorStoryboard = fadeInSb;
                    fadeInSb.Begin();
                }
                else
                {
                    _indicatorPill.Opacity = 1;
                }
                return;
            }

            // Smooth Fluent glide + width morph spanning exact icon+label width
            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var dur = new Duration(TimeSpan.FromMilliseconds(260));
            var sb = new Storyboard();

            var moveX = new DoubleAnimation
            {
                From = currentX,
                To = targetX,
                Duration = dur,
                EasingFunction = ease
            };
            Storyboard.SetTarget(moveX, _indicatorTransform);
            Storyboard.SetTargetProperty(moveX, "X");
            sb.Children.Add(moveX);

            var morphW = new DoubleAnimation
            {
                From = currentW,
                To = targetW,
                Duration = dur,
                EasingFunction = ease,
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(morphW, _indicatorPill);
            Storyboard.SetTargetProperty(morphW, "Width");
            sb.Children.Add(morphW);

            if (currentOp < 0.99)
            {
                var fadeIn = new DoubleAnimation
                {
                    From = currentOp,
                    To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(150)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(fadeIn, _indicatorPill);
                Storyboard.SetTargetProperty(fadeIn, "Opacity");
                sb.Children.Add(fadeIn);
            }

            _indicatorStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }
}
