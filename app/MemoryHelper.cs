using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Sonor;

/// Deterministic memory hygiene helpers for WinUI 3 + .NET 8:
/// bounds decoded bitmap dimensions, detaches native Direct2D/WIC textures before page clears,
/// and trims inactive working-set pages when navigating or hiding to the system tray.
public static class MemoryHelper
{
    private const int MaxCachedBitmaps = 28;
    private static readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _bitmapCache = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string Key, BitmapImage Image)> _bitmapLru = new();
    private static DateTime _lastSoftTrimUtc = DateTime.MinValue;
    private static DateTime _lastWorkingSetTrimUtc = DateTime.MinValue;
    private static int _trimInFlight;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint flags);

    /// Creates or reuses a bounded BitmapImage (LRU-cached for HTTPS thumbnails so navigating back
    /// renders artwork on frame 0 with zero re-download or WIC re-decode).
    public static BitmapImage CreateBoundedBitmap(Uri uri, int logicalDecodeWidth)
    {
        int width = Math.Max(16, logicalDecodeWidth);
        bool cacheable = !uri.IsFile;
        string cacheKey = cacheable ? $"{width}|{uri.AbsoluteUri}" : string.Empty;

        if (cacheable && _bitmapCache.TryGetValue(cacheKey, out var existing))
        {
            _bitmapLru.Remove(existing);
            _bitmapLru.AddFirst(existing);
            return existing.Value.Image;
        }

        var bmp = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Logical,
            DecodePixelWidth = width,
            UriSource = uri
        };

        if (cacheable)
        {
            var node = new LinkedListNode<(string, BitmapImage)>((cacheKey, bmp));
            _bitmapLru.AddFirst(node);
            _bitmapCache[cacheKey] = node;

            // Evict failed images from LRU so transient network errors never stay permanently blank
            bmp.ImageFailed += (_, _) =>
            {
                if (_bitmapCache.TryGetValue(cacheKey, out var failedNode)
                    && ReferenceEquals(failedNode.Value.Image, bmp))
                {
                    _bitmapCache.Remove(cacheKey);
                    if (failedNode.List is not null)
                        _bitmapLru.Remove(failedNode);
                }
            };

            while (_bitmapLru.Count > MaxCachedBitmaps && _bitmapLru.Last is { } oldest)
            {
                _bitmapLru.RemoveLast();
                _bitmapCache.Remove(oldest.Value.Key);
            }
        }

        return bmp;
    }

    /// Clears the UI-thread BitmapImage LRU cache (call only on UI thread during sign-out or explicit purge).
    public static void ClearBitmapCache()
    {
        _bitmapCache.Clear();
        _bitmapLru.Clear();
    }

    /// Walks a departing XAML subtree and detaches Image / ImageBrush sources so native
    /// Direct2D/WIC bitmap surfaces can be reclaimed immediately instead of waiting for Gen2 GC.
    public static void DetachImagesRecursive(DependencyObject? root)
    {
        if (root is null) return;
        try
        {
            if (root is Image img)
            {
                img.Source = null;
                return;
            }
            if (root is Shape shape && shape.Fill is ImageBrush sb)
            {
                sb.ImageSource = null;
            }
            else if (root is Border border)
            {
                if (border.Background is ImageBrush bb) bb.ImageSource = null;
                if (border.Child is not null) DetachImagesRecursive(border.Child);
                return;
            }
            else if (root is Panel panel)
            {
                if (panel.Background is ImageBrush pb) pb.ImageSource = null;
                for (int i = 0; i < panel.Children.Count; i++)
                    DetachImagesRecursive(panel.Children[i]);
                return;
            }
            else if (root is ContentControl cc)
            {
                if (cc.Content is DependencyObject contentDep)
                    DetachImagesRecursive(contentDep);
                return;
            }
            else if (root is ScrollView sv)
            {
                if (sv.Content is DependencyObject svContent)
                    DetachImagesRecursive(svContent);
                return;
            }
            else if (root is ItemsRepeater repeater)
            {
                if (repeater.ItemsSource is System.Collections.IEnumerable seq)
                {
                    foreach (var item in seq)
                    {
                        if (item is DependencyObject dep)
                            DetachImagesRecursive(dep);
                    }
                }
                repeater.ItemsSource = null;
                return;
            }

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
                DetachImagesRecursive(VisualTreeHelper.GetChild(root, i));
        }
        catch { }
    }

    /// Detaches native image surfaces from a Panel and clears all children cleanly.
    public static void ClearPanelAndReleaseImages(Panel panel)
    {
        for (int i = 0; i < panel.Children.Count; i++)
            DetachImagesRecursive(panel.Children[i]);
        panel.Children.Clear();
    }

    /// Reclaims managed Gen2/LOH memory and asks Windows to trim inactive working-set pages.
    /// Soft trims are throttled so page transitions stay 100% smooth and jank-free.
    /// When trimWorkingSet is true (e.g. post-startup settle or idle hygiene), performs a non-blocking
    /// optimized GC followed by a lightweight OS working-set trim with zero UI hitch!
    public static void TrimMemory(bool aggressive, bool trimWorkingSet = false)
    {
        var now = DateTime.UtcNow;
        if (!aggressive)
        {
            if (trimWorkingSet)
            {
                if ((now - _lastWorkingSetTrimUtc).TotalSeconds < 5.0)
                    return;
            }
            else if ((now - _lastSoftTrimUtc).TotalSeconds < 15.0)
            {
                return;
            }
        }
        if (System.Threading.Interlocked.Exchange(ref _trimInFlight, 1) == 1)
            return;
        _lastSoftTrimUtc = now;
        if (aggressive || trimWorkingSet)
            _lastWorkingSetTrimUtc = now;

        _ = Task.Run(() =>
        {
            try
            {
                if (aggressive)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
                }
                else
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                    if (trimWorkingSet)
                        SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
                }
            }
            catch { }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _trimInFlight, 0);
            }
        });
    }
}
