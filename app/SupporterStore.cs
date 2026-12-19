using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
/// - Packaged (Microsoft Store MSIX): verifies & purchases natively via Windows.Services.Store.StoreContext,
///   and keeps a Windows DPAPI-encrypted startup hint bound to the current Windows user + Store PackageFamilyName
///   so legitimate paying Supporters get instant Frame-1 theme rendering (zero flash/pop-in) while live StoreContext
///   verification still runs on every launch as the authoritative source of truth.
/// - Unpackaged (local build / GitHub release): never reads/writes the cache, never unlocks, and guides users cleanly to Microsoft Store.
public sealed class SupporterStore
{
    /// Official Partner Center durable Add-on Store ID for "Sonor Supporter" ($2.99 lifetime, Product ID: sonor_supporter).
    public const string SupporterAddOnStoreId = "9PD1QZTL4831";
    public const string SupporterPriceDisplay = "$2.99";
    public const string StoreProductUrl = "ms-windows-store://pdp/?productid=9NKGLJC028NH";

    private const uint CryptProtectUiForbidden = 0x1;

    private bool _isSupporter;
    private string _formattedPrice = SupporterPriceDisplay;

    public bool IsSupporter => _isSupporter;
    public string FormattedPrice => _formattedPrice;

    public event Action<bool>? EntitlementChanged;

    public SupporterStore()
    {
        // Only official packaged Microsoft Store installs may restore the DPAPI startup hint
        // (eliminating the visible theme flash before StoreContext.GetAppLicenseAsync completes).
        if (TryGetPackageFamilyName(out var familyName) && TryReadDpapiEntitlementHint(familyName))
        {
            _isSupporter = true;
        }
    }

    private static bool TryGetPackageFamilyName(out string familyName)
    {
        try
        {
            var id = Windows.ApplicationModel.Package.Current.Id;
            if (!string.IsNullOrWhiteSpace(id.FamilyName))
            {
                familyName = id.FamilyName;
                return true;
            }
        }
        catch { }
        familyName = string.Empty;
        return false;
    }

    private static bool HasPackageIdentity() => TryGetPackageFamilyName(out _);

    private static string? GetEntitlementHintPath()
    {
        try
        {
            var folder = Windows.Storage.ApplicationData.Current.LocalFolder.Path;
            if (string.IsNullOrWhiteSpace(folder)) return null;
            return Path.Combine(folder, "store_entitlement.dpapi");
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadDpapiEntitlementHint(string familyName)
    {
        try
        {
            var path = GetEntitlementHintPath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            var protectedBytes = File.ReadAllBytes(path);
            if (protectedBytes.Length == 0 || protectedBytes.Length > 4096) return false;
            var entropy = Encoding.UTF8.GetBytes($"sonor|{familyName}|{SupporterAddOnStoreId}");
            var plain = UnprotectUserBytes(protectedBytes, entropy);
            if (plain is null) return false;
            var payload = Encoding.UTF8.GetString(plain);
            return string.Equals(payload, $"active|{familyName}|{SupporterAddOnStoreId}", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void PersistDpapiEntitlementHint(string familyName, bool active)
    {
        try
        {
            var path = GetEntitlementHintPath();
            if (string.IsNullOrEmpty(path)) return;
            if (!active)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            var payload = Encoding.UTF8.GetBytes($"active|{familyName}|{SupporterAddOnStoreId}");
            var entropy = Encoding.UTF8.GetBytes($"sonor|{familyName}|{SupporterAddOnStoreId}");
            var protectedBytes = ProtectUserBytes(payload, entropy);
            if (protectedBytes is not null)
                File.WriteAllBytes(path, protectedBytes);
        }
        catch { }
    }

    /// Checks Microsoft Store license silently on startup (no UI, safe when unpackaged).
    public async Task<bool> RefreshEntitlementAsync(IntPtr ownerHwnd)
    {
        if (!TryGetPackageFamilyName(out var familyName))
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

            // Live StoreContext result is always authoritative: persist when active, revoke immediately if inactive.
            PersistDpapiEntitlementHint(familyName, owned);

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
        if (!TryGetPackageFamilyName(out var familyName))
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
                    PersistDpapiEntitlementHint(familyName, true);
                    SetSupporter(true);
                    return new SupporterPurchaseResult(SupporterPurchaseOutcome.Purchased);

                case StorePurchaseStatus.AlreadyPurchased:
                    PersistDpapiEntitlementHint(familyName, true);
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

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[]? ProtectUserBytes(byte[] plain, byte[] entropy)
    {
        DATA_BLOB inBlob = default, entBlob = default, outBlob = default;
        try
        {
            inBlob.cbData = plain.Length;
            inBlob.pbData = Marshal.AllocHGlobal(plain.Length);
            Marshal.Copy(plain, 0, inBlob.pbData, plain.Length);

            entBlob.cbData = entropy.Length;
            entBlob.pbData = Marshal.AllocHGlobal(entropy.Length);
            Marshal.Copy(entropy, 0, entBlob.pbData, entropy.Length);

            if (!CryptProtectData(ref inBlob, "SonorStoreHint", ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                return null;

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (entBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[]? UnprotectUserBytes(byte[] cipher, byte[] entropy)
    {
        DATA_BLOB inBlob = default, entBlob = default, outBlob = default;
        try
        {
            inBlob.cbData = cipher.Length;
            inBlob.pbData = Marshal.AllocHGlobal(cipher.Length);
            Marshal.Copy(cipher, 0, inBlob.pbData, cipher.Length);

            entBlob.cbData = entropy.Length;
            entBlob.pbData = Marshal.AllocHGlobal(entropy.Length);
            Marshal.Copy(entropy, 0, entBlob.pbData, entropy.Length);

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                return null;

            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (entBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}
