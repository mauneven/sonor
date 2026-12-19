namespace Sonor;

/// Immutable snapshot of a visited page in Sonor's navigation history stack.
public sealed record NavHistoryEntry(
    string Page,
    double ScrollY = 0,
    int LibraryTabIndex = 0,
    string? Query = null,
    string? SearchFilter = null,
    string? BrowseId = null,
    string? Title = null,
    string? ArtistBrowseId = null,
    string? ArtistName = null,
    string? MoodBrowseId = null,
    string? MoodParams = null,
    string? MoodTitle = null)
{
    public static NavHistoryEntry Home(double scrollY = 0) => new("home", ScrollY: scrollY);
    public static NavHistoryEntry Explore(double scrollY = 0) => new("explore", ScrollY: scrollY);
    public static NavHistoryEntry Library(int tabIndex = 0, double scrollY = 0) => new("library", ScrollY: scrollY, LibraryTabIndex: tabIndex);
    public static NavHistoryEntry Search(string query, string filter, double scrollY = 0) =>
        new("search", ScrollY: scrollY, Query: query, SearchFilter: filter);
    public static NavHistoryEntry Collection(string browseId, string title, double scrollY = 0) =>
        new("collection", ScrollY: scrollY, BrowseId: browseId, Title: title);
    public static NavHistoryEntry Artist(string? browseId, string name, double scrollY = 0) =>
        new("artist", ScrollY: scrollY, ArtistBrowseId: browseId, ArtistName: name);
    public static NavHistoryEntry Mood(string browseId, string @params, string title, double scrollY = 0) =>
        new("mood", ScrollY: scrollY, MoodBrowseId: browseId, MoodParams: @params, MoodTitle: title);
    public static NavHistoryEntry Settings(double scrollY = 0) => new("settings", ScrollY: scrollY);

    public bool IsSameDestination(NavHistoryEntry other)
    {
        if (!string.Equals(Page, other.Page, StringComparison.OrdinalIgnoreCase))
            return false;

        return Page.ToLowerInvariant() switch
        {
            "home" or "explore" or "library" or "settings" => true,
            "search" => string.Equals(Query?.Trim(), other.Query?.Trim(), StringComparison.OrdinalIgnoreCase),
            "collection" => string.Equals(NormalizeId(BrowseId), NormalizeId(other.BrowseId), StringComparison.OrdinalIgnoreCase),
            "artist" => (!string.IsNullOrWhiteSpace(ArtistBrowseId) && !string.IsNullOrWhiteSpace(other.ArtistBrowseId))
                ? string.Equals(ArtistBrowseId, other.ArtistBrowseId, StringComparison.OrdinalIgnoreCase)
                : string.Equals(ArtistName?.Trim(), other.ArtistName?.Trim(), StringComparison.OrdinalIgnoreCase),
            "mood" => string.Equals(MoodBrowseId, other.MoodBrowseId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(MoodParams, other.MoodParams, StringComparison.OrdinalIgnoreCase)
                && string.Equals(MoodTitle, other.MoodTitle, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    internal static string NormalizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return string.Empty;
        return id.StartsWith("VL", StringComparison.OrdinalIgnoreCase) ? id[2..] : id;
    }
}

/// Bounded multi-level browser-style navigation history stack preserving exact page & scroll state.
public sealed class NavigationHistory
{
    private const int MaxBackEntries = 32;
    private readonly List<NavHistoryEntry> _backStack = new();

    public NavHistoryEntry Current { get; private set; } = NavHistoryEntry.Home();

    public int BackCount => _backStack.Count;
    public bool CanGoBack => _backStack.Count > 0;

    /// Records forward navigation to a new destination, pushing the outgoing page (with its live scroll offset)
    /// onto the back stack unless navigating to the exact same destination (in-place refresh / filter change).
    public void NavigateForward(NavHistoryEntry next, double currentScrollY)
    {
        double clampedY = Math.Max(0, currentScrollY);
        if (next.IsSameDestination(Current))
        {
            // In-place update (e.g. changing Search filter tab, refreshing Settings, reloading edited playlist)
            Current = next with { ScrollY = clampedY };
            return;
        }

        _backStack.Add(Current with { ScrollY = clampedY });
        if (_backStack.Count > MaxBackEntries)
            _backStack.RemoveAt(0);

        Current = next;
    }

    /// Updates the current root tab (Home / Explore / Library) and clears the detail back stack.
    public void ResetToRoot(NavHistoryEntry root)
    {
        _backStack.Clear();
        Current = root;
    }

    /// Updates Library sub-tab index on the active Library entry without modifying the back stack.
    public void UpdateCurrentLibraryTab(int tabIndex)
    {
        if (Current.Page == "library")
            Current = Current with { LibraryTabIndex = tabIndex };
    }

    /// Pops and returns the most recent entry from the back stack, or null if at root.
    public NavHistoryEntry? PopBack()
    {
        if (_backStack.Count == 0)
            return null;

        var target = _backStack[^1];
        _backStack.RemoveAt(_backStack.Count - 1);
        Current = target;
        return target;
    }

    /// Removes any back-stack entries pointing to a deleted playlist so Back never returns to a dead page.
    public void RemoveCollection(string? browseId)
    {
        string norm = NavHistoryEntry.NormalizeId(browseId);
        if (string.IsNullOrEmpty(norm)) return;
        _backStack.RemoveAll(e =>
            e.Page == "collection" &&
            string.Equals(NavHistoryEntry.NormalizeId(e.BrowseId), norm, StringComparison.OrdinalIgnoreCase));
    }
}
