using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Foundation;

namespace Sonor;

/// Automatic, DPI-invariant Win32 + WinUI 3 mouse-wheel & touchpad scroll router.
/// - Handles BOTH WM_MOUSEWHEEL (0x020A) and WM_POINTERWHEEL (0x024E) across MainWindow & all WinUI child HWNDs.
/// - Converts client coordinates via exact GetClientRect -> Root.ActualSize ratio (immune to 125%/150%/200% DPI & virtualization!).
/// - Automatically discovers the exact visible ScrollView / ScrollViewer under the cursor (innermost first) with ZERO manual registration.
/// - Provides a deduplicated XAML PointerWheelChanged fallback for precision touchpads / virtual wheel drivers.
/// - Leaves open Popups (ComboBox, AutoSuggestBox, ContentDialog, MenuFlyout) completely native, and guarantees 0% bleed across panels.
public sealed class WheelScrollRouter : IDisposable
{
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_POINTERWHEEL = 0x024E;
    private const uint WM_PARENTNOTIFY = 0x0210;
    private const uint WM_CREATE = 0x0001;
    private const uint WM_NCDESTROY = 0x0082;
    private const int VK_CONTROL = 0x11;
    private const nint SubclassId = 0x4D454C53; // "MELS"

    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        nuint uIdSubclass, nuint dwRefData);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    private sealed class ScrollAnimState
    {
        public double TargetY;
        public long LastTick;
    }

    private readonly IntPtr _mainHwnd;
    private readonly Func<UIElement?> _getRoot;
    private readonly ConditionalWeakTable<DependencyObject, ScrollAnimState> _animStates = new();
    private readonly HashSet<IntPtr> _hookedHwnds = new();
    private readonly SubclassProc _proc; // Pin delegate for lifetime of router!
    private readonly PointerEventHandler _xamlWheelHandler;
    private FrameworkElement? _attachedRootFe;
    private long _lastWin32WheelTick;
    private bool _disposed;

    public WheelScrollRouter(IntPtr mainHwnd, Func<UIElement?> getRoot)
    {
        _mainHwnd = mainHwnd;
        _getRoot = getRoot;
        _proc = OnWndProc;
        _xamlWheelHandler = OnXamlPointerWheelChanged;
        AttachToWindowTree();
    }

    public void ResetTarget(DependencyObject target)
    {
        _animStates.Remove(target);
    }

    /// Hooks MainWindow, all WinUI child input HWNDs, and the XAML root fallback.
    /// Safe to call repeatedly after Loaded, Activated, or SizeChanged.
    public void AttachToWindowTree()
    {
        if (_disposed || _mainHwnd == IntPtr.Zero) return;
        HookHwnd(_mainHwnd);
        EnumChildWindows(_mainHwnd, (child, _) =>
        {
            HookHwnd(child);
            return true;
        }, IntPtr.Zero);

        if (_attachedRootFe is null && _getRoot() is FrameworkElement rootFe)
        {
            _attachedRootFe = rootFe;
            rootFe.AddHandler(UIElement.PointerWheelChangedEvent, _xamlWheelHandler, false);
        }
    }

    private void HookHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _hookedHwnds.Contains(hwnd)) return;
        if (SetWindowSubclass(hwnd, _proc, (nuint)SubclassId, 0))
        {
            _hookedHwnds.Add(hwnd);
        }
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WM_NCDESTROY)
        {
            _hookedHwnds.Remove(hWnd);
            RemoveWindowSubclass(hWnd, _proc, uIdSubclass);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if (uMsg == WM_PARENTNOTIFY && !_disposed)
        {
            // Only hook newly created child HWNDs (WM_CREATE); ignore WM_LBUTTONDOWN/RBUTTONDOWN mouse clicks!
            uint notifyEvent = (uint)(wParam.ToInt64() & 0xFFFF);
            if (notifyEvent == WM_CREATE && lParam != IntPtr.Zero)
                HookHwnd(lParam);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if ((uMsg == WM_MOUSEWHEEL || uMsg == WM_POINTERWHEEL) && !_disposed)
        {
            try
            {
                if (TryHandleWin32Wheel(uMsg, wParam, lParam))
                {
                    _lastWin32WheelTick = Stopwatch.GetTimestamp();
                    return IntPtr.Zero;
                }
            }
            catch { }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private bool TryHandleWin32Wheel(uint uMsg, IntPtr wParam, IntPtr lParam)
    {
        if (_getRoot() is not FrameworkElement rootFe || rootFe.XamlRoot is null)
            return false;

        long wp = wParam.ToInt64();
        if (uMsg == WM_MOUSEWHEEL)
        {
            int keyState = (int)(wp & 0xFFFF);
            if ((keyState & 0x0008) != 0) return false; // Ctrl+Wheel zoom -> pass through
        }
        else if ((GetKeyState(VK_CONTROL) & 0x8000) != 0)
        {
            return false;
        }

        short delta = (short)((wp >> 16) & 0xFFFF);
        if (delta == 0) return false;

        long lp = lParam.ToInt64();
        var pt = new POINT
        {
            X = (short)(lp & 0xFFFF),
            Y = (short)((lp >> 16) & 0xFFFF)
        };
        if (lp == 0)
            GetCursorPos(out pt);

        if (!ScreenToClient(_mainHwnd, ref pt)) return false;
        if (!GetClientRect(_mainHwnd, out var clientRect)) return false;

        int cw = clientRect.Right - clientRect.Left;
        int ch = clientRect.Bottom - clientRect.Top;
        if (cw <= 0 || ch <= 0 || rootFe.ActualWidth <= 0 || rootFe.ActualHeight <= 0)
            return false;

        // Exact DPI-invariant client-pixel -> XAML DIP coordinate conversion
        var (dipX, dipY) = WheelScrollMath.ClientToDip(pt.X, pt.Y, cw, ch, rootFe.ActualWidth, rootFe.ActualHeight);
        return RouteWheelAtDip(rootFe, new Point(dipX, dipY), delta);
    }

    private void OnXamlPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_disposed || _attachedRootFe is null || e.Handled) return;

        // Deduplicate: if Win32 already handled this wheel event in the last 30ms, do nothing!
        long now = Stopwatch.GetTimestamp();
        if (_lastWin32WheelTick > 0)
        {
            double sinceWin32Ms = (now - _lastWin32WheelTick) * 1000.0 / Stopwatch.Frequency;
            if (sinceWin32Ms < 30.0) return;
        }

        // Precision touchpad / XAML-only wheel fallback
        if ((GetKeyState(VK_CONTROL) & 0x8000) != 0) return;

        var point = e.GetCurrentPoint(_attachedRootFe);
        if (point.Properties.IsHorizontalMouseWheel) return;
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0) return;

        if (RouteWheelAtDip(_attachedRootFe, point.Position, delta))
        {
            e.Handled = true;
        }
    }

    private bool RouteWheelAtDip(FrameworkElement rootFe, Point dipPt, int delta)
    {
        if (rootFe.XamlRoot is null) return false;

        // 1. If any Popup/ComboBox/AutoSuggestBox/ContentDialog/MenuFlyout is open under the cursor,
        //    let WinUI scroll inside that popup natively!
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(rootFe.XamlRoot);
        foreach (var popup in popups)
        {
            if (popup.Child is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                try
                {
                    var bounds = fe.TransformToVisual(rootFe).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
                    if (bounds.Contains(dipPt))
                        return false;
                }
                catch { }
            }
        }

        // 2. Automatically find the innermost visible ScrollView or ScrollViewer containing dipPt
        var bestTarget = FindScrollableTargetAt(rootFe, dipPt);
        if (bestTarget is null)
        {
            // Cursor is over non-scrollable chrome (cover art, transport controls, title bar):
            // consume cleanly so wheeling over one column NEVER bleeds into another!
            return true;
        }

        if (bestTarget is ScrollView sv)
        {
            double maxScroll = sv.ScrollableHeight;
            if (maxScroll <= 0.5) return true;

            double nextY = AdvanceAnimTarget(sv, sv.VerticalOffset, delta, maxScroll);
            sv.ScrollTo(sv.HorizontalOffset, nextY, new ScrollingScrollOptions(
                ScrollingAnimationMode.Enabled,
                ScrollingSnapPointsMode.Ignore));
            return true;
        }

        if (bestTarget is ScrollViewer svLegacy)
        {
            double maxScroll = svLegacy.ScrollableHeight;
            if (maxScroll <= 0.5) return true;

            double nextY = AdvanceAnimTarget(svLegacy, svLegacy.VerticalOffset, delta, maxScroll);
            svLegacy.ChangeView(null, nextY, null, disableAnimation: false);
            return true;
        }

        return true;
    }

    private double AdvanceAnimTarget(DependencyObject key, double currentOffset, int delta, double maxScroll)
    {
        long now = Stopwatch.GetTimestamp();
        if (!_animStates.TryGetValue(key, out var state))
        {
            state = new ScrollAnimState { TargetY = currentOffset, LastTick = 0 };
            _animStates.AddOrUpdate(key, state);
        }

        double elapsedMs = state.LastTick > 0
            ? (now - state.LastTick) * 1000.0 / Stopwatch.Frequency
            : 9999.0;

        double nextY = WheelScrollMath.ComputeNextOffset(currentOffset, state.TargetY, elapsedMs, delta, maxScroll);
        state.TargetY = nextY;
        state.LastTick = now;
        return nextY;
    }

    /// Walks the visual tree to find the deepest visible ScrollView or ScrollViewer under dipPt.
    private static FrameworkElement? FindScrollableTargetAt(FrameworkElement rootFe, Point dipPt)
    {
        FrameworkElement? best = null;
        int bestDepth = -1;

        var stack = new Stack<(DependencyObject Node, int Depth)>(64);
        stack.Push((rootFe, 0));

        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();

            if (node is UIElement uie)
            {
                if (uie.Visibility != Visibility.Visible || uie.Opacity <= 0.001)
                    continue;
            }

            if (node is ScrollView sv)
            {
                if (sv.ActualWidth > 0 && sv.ActualHeight > 0 && ContainsPoint(rootFe, sv, dipPt))
                {
                    if (sv.ScrollableHeight > 0.5 && depth >= bestDepth)
                    {
                        best = sv;
                        bestDepth = depth;
                    }
                    // Continue descending into Content so nested ScrollView/ScrollViewer controls work!
                    if (sv.Content is DependencyObject contentDo)
                        stack.Push((contentDo, depth + 1));
                    continue;
                }
                else
                {
                    // Point is outside this ScrollView's viewport -> prune entire subtree!
                    continue;
                }
            }

            if (node is ScrollViewer svLegacy)
            {
                if (svLegacy.ActualWidth > 0 && svLegacy.ActualHeight > 0 && ContainsPoint(rootFe, svLegacy, dipPt))
                {
                    if (svLegacy.ScrollableHeight > 0.5 && depth >= bestDepth)
                    {
                        best = svLegacy;
                        bestDepth = depth;
                    }
                    if (svLegacy.Content is DependencyObject contentDo)
                        stack.Push((contentDo, depth + 1));
                    continue;
                }
                else
                {
                    continue;
                }
            }

            int childCount = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < childCount; i++)
            {
                stack.Push((VisualTreeHelper.GetChild(node, i), depth + 1));
            }
        }

        return best;
    }

    private static bool ContainsPoint(FrameworkElement rootFe, FrameworkElement target, Point dipPt)
    {
        try
        {
            var bounds = target.TransformToVisual(rootFe).TransformBounds(new Rect(0, 0, target.ActualWidth, target.ActualHeight));
            return bounds.Contains(dipPt);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_attachedRootFe is not null)
        {
            try { _attachedRootFe.RemoveHandler(UIElement.PointerWheelChangedEvent, _xamlWheelHandler); } catch { }
            _attachedRootFe = null;
        }
        foreach (var hwnd in _hookedHwnds.ToList())
        {
            try { RemoveWindowSubclass(hwnd, _proc, (nuint)SubclassId); } catch { }
        }
        _hookedHwnds.Clear();
        _animStates.Clear();
    }
}
