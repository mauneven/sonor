using Windows.Services.Store;
using WinRT.Interop;

namespace Sonor;

public enum SupporterPurchaseOutcome
{
    Purchased,
    AlreadyPurchased,
    Cancelled,
    NotPackaged,
    Error
}

public sealed record SupporterPurchaseResult(
    SupporterPurchaseOutcome Outcome,
    string? Message = null
);

/// Manages the optional one-time lifetime "Sonor Supporter" ($2.99) Microsoft Store durable add-on.
/// - Packaged (Microsoft Store MSIX): verifies & purchases natively via Windows.Services.Store.StoreContext.
/// - Unpackaged (local build / GitHub release): never crashes; guides the user cleanly to Microsoft Store.
public sealed class SupporterStore
{
    /// Official Partner Center durable Add-on Store ID for "Sonor Supporter" ($2.99 lifetime, Product ID: sonor_supporter).
    public const string SupporterAddOnStoreId = "9PD1QZTL4831";
    public const string SupporterPriceDisplay = "$2.99";
    public const string StoreProductUrl = "ms-windows-store://pdp/?productid=9NKGLJC028NH";

    private bool _isSupporter;
    private string _formattedPrice = SupporterPriceDisplay;

    public bool IsSupporter => _isSupporter;
    public string FormattedPrice => _formattedPrice;

    public event Action<bool>? EntitlementChanged;

    private static bool HasPackageIdentity()
    {
        try
        {
            _ = Windows.ApplicationModel.Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// Checks Microsoft Store license silently on startup (no UI, safe when unpackaged).
    public async Task<bool> RefreshEntitlementAsync(IntPtr ownerHwnd)
    {
        if (!HasPackageIdentity())
        {
            SetSupporter(false);
            return false;
        }

        try
        {
            var context = StoreContext.GetDefault();
            if (ownerHwnd != IntPtr.Zero)
                InitializeWithWindow.Initialize(context, ownerHwnd);

            var license = await context.GetAppLicenseAsync();
            bool owned = false;
            if (license?.AddOnLicenses is not null)
            {
                foreach (var kv in license.AddOnLicenses)
                {
                    var addOn = kv.Value;
                    if (addOn is not null && addOn.IsActive)
                    {
                        if (string.Equals(addOn.SkuStoreId, SupporterAddOnStoreId, StringComparison.OrdinalIgnoreCase)
                            || (!string.IsNullOrEmpty(addOn.SkuStoreId) && addOn.SkuStoreId.StartsWith(SupporterAddOnStoreId, StringComparison.OrdinalIgnoreCase))
                            || kv.Key.StartsWith(SupporterAddOnStoreId, StringComparison.OrdinalIgnoreCase))
                        {
                            owned = true;
                            break;
                        }
                    }
                }
            }

            // Also fetch localized Store price (e.g. "$2.99", "COP 12.900", "2,99 €") when available
            try
            {
                var query = await context.GetStoreProductsAsync(
                    new[] { "Durable" },
                    new[] { SupporterAddOnStoreId });
                if (query?.Products is not null && query.Products.TryGetValue(SupporterAddOnStoreId, out var prod))
                {
                    var p = prod.Price?.FormattedPrice;
                    if (!string.IsNullOrWhiteSpace(p))
                        _formattedPrice = p;
                }
            }
            catch { }

            SetSupporter(owned);
            return owned;
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"SupporterStore RefreshEntitlement error: {ex.Message}");
            return _isSupporter;
        }
    }

    /// Launches the native Microsoft Store one-time purchase dialog for Sonor Supporter ($2.99).
    public async Task<SupporterPurchaseResult> PurchaseAsync(IntPtr ownerHwnd)
    {
        if (!HasPackageIdentity())
        {
            return new SupporterPurchaseResult(SupporterPurchaseOutcome.NotPackaged);
        }

        try
        {
            var context = StoreContext.GetDefault();
            if (ownerHwnd != IntPtr.Zero)
                InitializeWithWindow.Initialize(context, ownerHwnd);

            var res = await context.RequestPurchaseAsync(SupporterAddOnStoreId);
            switch (res.Status)
            {
                case StorePurchaseStatus.Succeeded:
                    SetSupporter(true);
                    return new SupporterPurchaseResult(SupporterPurchaseOutcome.Purchased);

                case StorePurchaseStatus.AlreadyPurchased:
                    SetSupporter(true);
                    return new SupporterPurchaseResult(SupporterPurchaseOutcome.AlreadyPurchased);

                case StorePurchaseStatus.NotPurchased:
                    return new SupporterPurchaseResult(SupporterPurchaseOutcome.Cancelled);

                default:
                    return new SupporterPurchaseResult(
                        SupporterPurchaseOutcome.Error,
                        res.ExtendedError?.Message ?? res.Status.ToString());
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"SupporterStore Purchase error: {ex.Message}");
            return new SupporterPurchaseResult(SupporterPurchaseOutcome.Error, ex.Message);
        }
    }

    private void SetSupporter(bool value)
    {
        if (_isSupporter == value) return;
        _isSupporter = value;
        EntitlementChanged?.Invoke(value);
    }
}
