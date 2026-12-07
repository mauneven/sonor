namespace Sonor;

/// Pure DPI-invariant coordinate & scroll step math for WheelScrollRouter.
public static class WheelScrollMath
{
    /// Converts Win32 client coordinates into exact XAML DIP coordinates using the
    /// live client-rect to XAML-root ratio. Completely immune to DPI scaling (100%..300%)
    /// and DPI virtualization mismatches.
    public static (double DipX, double DipY) ClientToDip(
        int clientX,
        int clientY,
        int clientWidth,
        int clientHeight,
        double xamlWidth,
        double xamlHeight)
    {
        if (clientWidth <= 0 || clientHeight <= 0 || xamlWidth <= 0 || xamlHeight <= 0)
            return (clientX, clientY);

        double dipX = clientX * (xamlWidth / clientWidth);
        double dipY = clientY * (xamlHeight / clientHeight);
        return (dipX, dipY);
    }

    /// Computes the next target vertical offset for a wheel delta (120 = one notch up, -120 = one notch down).
    public static double ComputeNextOffset(
        double currentOffset,
        double lastTargetOffset,
        double elapsedMs,
        int wheelDelta,
        double maxScroll,
        double pixelsPerNotch = 210.0)
    {
        if (maxScroll <= 0.5 || wheelDelta == 0)
            return Math.Clamp(currentOffset, 0.0, Math.Max(0.0, maxScroll));

        double step = -(wheelDelta / 120.0) * pixelsPerNotch;

        // If direction reversed mid-animation, immediately start from live offset for snappy feel;
        // otherwise accumulate smoothly during consecutive wheel flicks within 380ms.
        double activeDelta = lastTargetOffset - currentOffset;
        bool reversing = (activeDelta > 1.0 && step < 0) || (activeDelta < -1.0 && step > 0);
        double baseY = (elapsedMs < 380.0 && !reversing)
            ? lastTargetOffset
            : currentOffset;

        return Math.Clamp(baseY + step, 0.0, maxScroll);
    }
}
