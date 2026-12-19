namespace Sonor;

/// Pure, allocation-free normalization helpers for Sonor's free layout & top-bar position preferences.
public static class LayoutPreferencesHelper
{
    public const string LayoutLeft = "left";
    public const string LayoutRight = "right";
    public const string LayoutBottom = "bottom";

    public const string AccountRight = "right";
    public const string AccountLeft = "left";

    public static string NormalizePlayerLayout(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return LayoutLeft;
        return value.Trim().ToLowerInvariant() switch
        {
            LayoutRight => LayoutRight,
            LayoutBottom => LayoutBottom,
            _ => LayoutLeft
        };
    }

    public static string NormalizeAccountPosition(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return AccountRight;
        return value.Trim().ToLowerInvariant() switch
        {
            AccountLeft => AccountLeft,
            _ => AccountRight
        };
    }
}
