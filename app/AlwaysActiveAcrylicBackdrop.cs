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
    private bool _isDisconnected;

    public AlwaysActiveAcrylicBackdrop(DesktopAcrylicKind kind = DesktopAcrylicKind.Base)
    {
        _kind = kind;
    }

    private void SyncConfigFromDefault(ICompositionSupportsSystemBackdrop? target, XamlRoot? xamlRoot)
    {
        if (_isDisconnected || _controller is null || _ownConfig is null || target is null || xamlRoot is null)
            return;

        try
        {
            var def = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
            if (def is null) return;
            _ownConfig.Theme = def.Theme;
            _ownConfig.IsHighContrast = def.IsHighContrast;
            _ownConfig.HighContrastBackgroundColor = def.HighContrastBackgroundColor;
            // CRITICAL: keep IsInputActive permanently true on our private config instance
            _ownConfig.IsInputActive = true;
            _controller.SetSystemBackdropConfiguration(_ownConfig);
        }
        catch
        {
            // Target or Composition controller may be tearing down during theme/backdrop switch
        }
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);

        if (_controller is not null || !DesktopAcrylicController.IsSupported())
            return;

        try
        {
            _isDisconnected = false;
            _controller = new DesktopAcrylicController { Kind = _kind };
            _ownConfig = new SystemBackdropConfiguration { IsInputActive = true };

            SyncConfigFromDefault(connectedTarget, xamlRoot);
            _controller.AddSystemBackdropTarget(connectedTarget);
        }
        catch
        {
            try { _controller?.Dispose(); } catch { }
            _controller = null;
            _ownConfig = null;
        }
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        // Do NOT call base (which would bind the mutable default config whose IsInputActive flips to false on deactivate)
        if (_isDisconnected) return;
        SyncConfigFromDefault(target, xamlRoot);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        _isDisconnected = true;
        base.OnTargetDisconnected(disconnectedTarget);

        var ctrl = _controller;
        _controller = null;
        _ownConfig = null;

        if (ctrl is not null)
        {
            try { ctrl.RemoveSystemBackdropTarget(disconnectedTarget); } catch { }
            try { ctrl.Dispose(); } catch { }
        }
    }
}
