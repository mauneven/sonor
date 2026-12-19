using Microsoft.Win32;
using System.IO;
using System.Runtime.InteropServices;

namespace Sonor;

/// Registers Sonor's explicit Windows AppUserModelID (AUMID) at process, window, registry,
/// and Start Menu shortcut levels so Windows 11 SMTC (media flyout) displays "Sonor" and its icon
/// instead of "Unknown app".
public static class AppIdentity
{
    public const string AppUserModelId = "Sonor.Music.Desktop";
    public const string AppDisplayName = "Sonor";

    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid FmtIdAppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    private static readonly PROPERTYKEY PkeyAppUserModelRelaunchCommand = new(FmtIdAppUserModel, 2);
    private static readonly PROPERTYKEY PkeyAppUserModelRelaunchIconResource = new(FmtIdAppUserModel, 3);
    private static readonly PROPERTYKEY PkeyAppUserModelRelaunchDisplayNameResource = new(FmtIdAppUserModel, 4);
    private static readonly PROPERTYKEY PkeyAppUserModelId = new(FmtIdAppUserModel, 5);

    private const uint STGM_READWRITE = 0x00000002;
    private const ushort VT_LPWSTR = 31;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
        public PROPERTYKEY(Guid fmtid, uint pid) { this.fmtid = fmtid; this.pid = pid; }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptrVal;

        public static PROPVARIANT FromString(string value) => new()
        {
            vt = VT_LPWSTR,
            ptrVal = Marshal.StringToCoTaskMemUni(value)
        };
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(
        IntPtr hwnd,
        ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore propertyStore);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        [PreserveSig] int Commit();
    }

    [ComImport]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        [PreserveSig] int Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        [PreserveSig] int SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        [PreserveSig] int GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        [PreserveSig] int GetIDList(out IntPtr ppidl);
        [PreserveSig] int SetIDList(IntPtr pidl);
        [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig] int GetHotkey(out ushort pwHotkey);
        [PreserveSig] int SetHotkey(ushort wHotkey);
        [PreserveSig] int GetShowCmd(out int piShowCmd);
        [PreserveSig] int SetShowCmd(int iShowCmd);
        [PreserveSig] int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig] int Resolve(IntPtr hwnd, uint fFlags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    private static void SetPropertyString(IPropertyStore store, PROPERTYKEY key, string value)
    {
        var pv = PROPVARIANT.FromString(value);
        try
        {
            store.SetValue(ref key, ref pv);
        }
        finally
        {
            PropVariantClear(ref pv);
        }
    }

    /// Must be called early during app startup (before creating MainWindow or SMTC).
    /// Sets the process AUMID synchronously (<1ms) and defers HKCU registry + Start Menu COM shortcut work
    /// to a background thread so window launch is never blocked!
    public static void RegisterProcessIdentity()
    {
        // Packaged Microsoft Store (MSIX) builds already carry an authoritative Package Family AUMID
        // and Store-managed Start Menu entry; never override them or drop an unpackaged .lnk shortcut!
        if (StartupManager.IsPackaged())
            return;

        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch { }

        // Shell COM (CLSID_ShellLink) requires an STA thread; run on a background STA thread so UI startup stays non-blocking.
        var thread = new Thread(() =>
        {
            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Sonor.exe");
            string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Sonor.ico");
            string iconUri = File.Exists(icoPath) ? icoPath : exePath;

            // 1. Register AUMID display name and icon in HKCU so Windows 11 SMTC resolves "Sonor" + icon immediately
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}");
                if (key is not null)
                {
                    key.SetValue("DisplayName", AppDisplayName, RegistryValueKind.String);
                    key.SetValue("IconUri", iconUri, RegistryValueKind.String);
                    key.SetValue("IconBackgroundColor", "0", RegistryValueKind.String);
                }
            }
            catch { }

            // 2. Ensure the Start Menu shortcut carries the matching System.AppUserModel.ID property
            try
            {
                string startMenuPrograms = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                if (!string.IsNullOrWhiteSpace(startMenuPrograms))
                {
                    string lnkPath = Path.Combine(startMenuPrograms, $"{AppDisplayName}.lnk");
                    EnsureShortcutAppUserModelId(lnkPath, exePath, iconUri);
                }
            }
            catch { }
        })
        {
            IsBackground = true,
            Name = "Sonor-AppIdentity-STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// Stamps AUMID and relaunch display metadata directly onto the main Win32 HWND used for SMTC.
    public static void ApplyWindowIdentity(IntPtr hwnd, string? iconPath)
    {
        if (hwnd == IntPtr.Zero || StartupManager.IsPackaged()) return;
        try
        {
            var iid = IidPropertyStore;
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) == 0 && store is not null)
            {
                try
                {
                    SetPropertyString(store, PkeyAppUserModelId, AppUserModelId);
                    SetPropertyString(store, PkeyAppUserModelRelaunchDisplayNameResource, AppDisplayName);

                    string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Sonor.exe");
                    SetPropertyString(store, PkeyAppUserModelRelaunchCommand, exePath);

                    string iconRes = !string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath)
                        ? $"{iconPath},0"
                        : $"{exePath},0";
                    SetPropertyString(store, PkeyAppUserModelRelaunchIconResource, iconRes);

                    store.Commit();
                }
                finally
                {
                    Marshal.ReleaseComObject(store);
                }
            }
        }
        catch { }
    }

    private static void EnsureShortcutAppUserModelId(string lnkPath, string exePath, string iconPath)
    {
        object? shellLinkObj = null;
        try
        {
            var shellLinkType = Type.GetTypeFromCLSID(ClsidShellLink);
            if (shellLinkType is null) return;
            shellLinkObj = Activator.CreateInstance(shellLinkType);
            if (shellLinkObj is not IShellLinkW link || shellLinkObj is not IPersistFile persistFile || shellLinkObj is not IPropertyStore propStore)
                return;

            bool exists = File.Exists(lnkPath);
            if (exists)
            {
                if (persistFile.Load(lnkPath, STGM_READWRITE) != 0)
                    return;
            }
            // Always keep target path, working dir, and icon synced (even if unpackaged app moved folders)
            link.SetPath(exePath);
            link.SetWorkingDirectory(Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory);
            link.SetDescription("Sonor - Native Windows 11 YouTube Music Client");
            link.SetIconLocation(iconPath, 0);

            SetPropertyString(propStore, PkeyAppUserModelId, AppUserModelId);
            propStore.Commit();
            persistFile.Save(lnkPath, true);
        }
        catch { }
        finally
        {
            if (shellLinkObj is not null)
            {
                try { Marshal.ReleaseComObject(shellLinkObj); } catch { }
            }
        }
    }
}
