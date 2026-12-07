using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Sonor;

/// Custom WinUI 3 DesktopAcrylic SystemBackdrop that owns a private SystemBackdropConfiguration
/// with IsInputActive permanently pinned to true. Unlike GetDefaultSystemBackdropConfiguration(),
/// WinUI's Window.Activated handler cannot mutate this private config when focus moves to another app,
/// so the floating Mini Player keeps its live Windows 11 Acrylic blur 100% of the time.
public sealed class AlwaysActiveAcrylicBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? _controller;
    private SystemBackdropConfiguration? _ownConfig;
    private readonly DesktopAcrylicKind _kind;

    public AlwaysActiveAcrylicBackdrop(DesktopAcrylicKind kind = DesktopAcrylicKind.Base)
    {
        _kind = kind;
    }

    private void SyncConfigFromDefault(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        if (_controller is null || _ownConfig is null) return;

        var def = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        _ownConfig.Theme = def.Theme;
        _ownConfig.IsHighContrast = def.IsHighContrast;
        _ownConfig.HighContrastBackgroundColor = def.HighContrastBackgroundColor;
        // CRITICAL: keep IsInputActive permanently true on our private config instance
        _ownConfig.IsInputActive = true;
        _controller.SetSystemBackdropConfiguration(_ownConfig);
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);

        if (_controller is not null || !DesktopAcrylicController.IsSupported())
            return;

        _controller = new DesktopAcrylicController { Kind = _kind };
        _ownConfig = new SystemBackdropConfiguration { IsInputActive = true };

        SyncConfigFromDefault(connectedTarget, xamlRoot);
        _controller.AddSystemBackdropTarget(connectedTarget);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        // Do NOT call base (which would bind the mutable default config whose IsInputActive flips to false on deactivate)
        SyncConfigFromDefault(target, xamlRoot);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);

        if (_controller is not null)
        {
            _controller.RemoveSystemBackdropTarget(disconnectedTarget);
            _controller.Dispose();
            _controller = null;
        }
        _ownConfig = null;
    }
}
