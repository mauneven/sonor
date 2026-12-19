using System.Runtime.InteropServices;

namespace Sonor;

public readonly record struct TrayMenuState(bool HasTrack, bool IsPlaying);

/// Native zero-dependency Win32 Windows 11 system tray icon controller.
/// - Displays Sonor's high-DPI tray icon in the Windows notification area.
/// - Left-click or double-click restores/activates MainWindow; right-click opens a localized native menu.
/// - Automatically re-registers the icon if explorer.exe restarts (TaskbarCreated).
/// - Receives single-instance activation broadcasts so launching Sonor while hidden in tray brings it back.
public sealed class SystemTrayIcon : IDisposable
{
    public const string SingleInstanceShowMessageName = "Sonor_ActivateExistingInstance_Msg";

    private const uint WM_NULL = 0x0000;
    private const uint WM_ENDSESSION = 0x0016;
    private const uint WM_GETMINMAXINFO = 0x0024;
    private const uint WM_NCDESTROY = 0x0082;
    private const uint WM_NCLBUTTONDBLCLK = 0x00A3;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const int SC_MAXIMIZE = 0xF030;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 0x101;

    private const nuint SubclassId = 0x534F4E54; // "SONT"
    private const uint TrayIconId = 1;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private static readonly IntPtr IDI_APPLICATION = new(32512);
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    private const uint MF_STRING = 0x00000000;
    private const uint MF_GRAYED = 0x00000001;
    private const uint MF_DISABLED = 0x00000002;
    private const uint MF_SEPARATOR = 0x00000800;

    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint CmdOpen = 1001;
    private const uint CmdPlayPause = 1002;
    private const uint CmdPrev = 1003;
    private const uint CmdNext = 1004;
    private const uint CmdExit = 1005;

    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        nuint uIdSubclass, nuint dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    // Windows 10/11 dark-mode support for native Win32 tray context menus
    [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
    private static extern int SetPreferredAppMode(int preferredAppMode);

    [DllImport("uxtheme.dll", EntryPoint = "#136", SetLastError = true)]
    private static extern void FlushMenuThemes();

    private readonly IntPtr _hwnd;
    private readonly Func<TrayMenuState> _getMenuState;
    private readonly Action _onOpen;
    private readonly Action _onPlayPause;
    private readonly Action _onPrev;
    private readonly Action _onNext;
    private readonly Action _onExit;
    private readonly SubclassProc _proc; // Pinned delegate for lifetime of tray icon
    private readonly uint _wmTaskbarCreated;
    private readonly uint _wmSingleInstanceShow;
    private int _minWidthDip;
    private int _minHeightDip;
    private int _maxWidthDip;
    private int _maxHeightDip;
    private bool _preventMaximize;

    private IntPtr _hIcon;
    private bool _ownsIcon;
    private string _tooltip = "Sonor";
    private bool _iconAdded;
    private bool _subclassed;
    private bool _menuOpen;
    private bool _disposed;

    public SystemTrayIcon(
        IntPtr hwnd,
        string? iconPath,
        Func<TrayMenuState> getMenuState,
        Action onOpen,
        Action onPlayPause,
        Action onPrev,
        Action onNext,
        Action onExit,
        int minWidthDip = 420,
        int minHeightDip = 580)
    {
        _hwnd = hwnd;
        _getMenuState = getMenuState;
        _onOpen = onOpen;
        _onPlayPause = onPlayPause;
        _onPrev = onPrev;
        _onNext = onNext;
        _onExit = onExit;
        _minWidthDip = minWidthDip;
        _minHeightDip = minHeightDip;
        _proc = OnWndProc;

        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _wmSingleInstanceShow = RegisterWindowMessageW(SingleInstanceShowMessageName);

        try
        {
            SetPreferredAppMode(1); // AllowDark -> matches Windows 11 light/dark theme automatically
            FlushMenuThemes();
        }
        catch { }

        LoadTrayIcon(iconPath);

        if (_hwnd != IntPtr.Zero)
        {
            _subclassed = SetWindowSubclass(_hwnd, _proc, SubclassId, 0);
            AddIcon();
        }
    }

    /// Dynamically updates WM_GETMINMAXINFO min & max track size (max=0 means unrestricted).
    public void SetTrackSizeLimitsDip(int minWidthDip, int minHeightDip, int maxWidthDip = 0, int maxHeightDip = 0)
    {
        _minWidthDip = Math.Max(0, minWidthDip);
        _minHeightDip = Math.Max(0, minHeightDip);
        _maxWidthDip = Math.Max(0, maxWidthDip);
        _maxHeightDip = Math.Max(0, maxHeightDip);
    }

    /// Blocks non-client double-click maximize and SC_MAXIMIZE while in Mini Player mode.
    public void SetPreventMaximize(bool prevent)
    {
        _preventMaximize = prevent;
    }

    /// Broadcasts a wakeup message so an already-running Sonor instance (even hidden in tray) restores itself.
    public static void NotifyExistingInstance()
    {
        try
        {
            uint msg = RegisterWindowMessageW(SingleInstanceShowMessageName);
            if (msg != 0)
            {
                PostMessageW(HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch { }
    }

    public void UpdateTooltip(string? trackTitle, string? trackArtist)
    {
        if (_disposed) return;
        var next = TrayHelper.FormatTooltip(trackTitle, trackArtist);
        if (next == _tooltip) return;
        _tooltip = next;
        if (!_iconAdded || _hwnd == IntPtr.Zero) return;

        var nid = CreateBaseNotifyIconData();
        nid.uFlags = NIF_TIP;
        nid.szTip = _tooltip;
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    private void LoadTrayIcon(string? iconPath)
    {
        if (!string.IsNullOrEmpty(iconPath) && File.Exists(iconPath))
        {
            int cx = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
            int cy = Math.Max(16, GetSystemMetrics(SM_CYSMICON));
            IntPtr loaded = LoadImageW(IntPtr.Zero, iconPath, IMAGE_ICON, cx, cy, LR_LOADFROMFILE);
            if (loaded != IntPtr.Zero)
            {
                _hIcon = loaded;
                _ownsIcon = true;
                return;
            }
        }

        _hIcon = LoadIconW(IntPtr.Zero, IDI_APPLICATION);
        _ownsIcon = false;
    }

    private NOTIFYICONDATAW CreateBaseNotifyIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = TrayIconId,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private void AddIcon()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        var nid = CreateBaseNotifyIconData();
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        nid.uCallbackMessage = WM_TRAYICON;
        nid.hIcon = _hIcon;
        nid.szTip = _tooltip;
        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    private void RemoveIcon()
    {
        if (!_iconAdded || _hwnd == IntPtr.Zero) return;
        _iconAdded = false;
        var nid = CreateBaseNotifyIconData();
        Shell_NotifyIconW(NIM_DELETE, ref nid);
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WM_NCDESTROY)
        {
            RemoveIcon();
            if (_subclassed)
            {
                _subclassed = false;
                RemoveWindowSubclass(hWnd, _proc, uIdSubclass);
            }
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if (_preventMaximize)
        {
            if (uMsg == WM_NCLBUTTONDBLCLK)
                return IntPtr.Zero;
            if (uMsg == WM_SYSCOMMAND && ((wParam.ToInt64() & 0xFFF0) == SC_MAXIMIZE))
                return IntPtr.Zero;
        }

        if (uMsg == WM_GETMINMAXINFO && lParam != IntPtr.Zero
            && (_minWidthDip > 0 || _minHeightDip > 0 || _maxWidthDip > 0 || _maxHeightDip > 0))
        {
            var res = DefSubclassProc(hWnd, uMsg, wParam, lParam);
            try
            {
                uint dpi = GetDpiForWindow(hWnd);
                double scale = dpi > 0 ? dpi / 96.0 : 1.0;
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                if (_minWidthDip > 0)
                    mmi.ptMinTrackSize.X = Math.Max(mmi.ptMinTrackSize.X, (int)Math.Round(_minWidthDip * scale));
                if (_minHeightDip > 0)
                    mmi.ptMinTrackSize.Y = Math.Max(mmi.ptMinTrackSize.Y, (int)Math.Round(_minHeightDip * scale));
                if (_maxWidthDip > 0)
                    mmi.ptMaxTrackSize.X = (int)Math.Round(_maxWidthDip * scale);
                if (_maxHeightDip > 0)
                    mmi.ptMaxTrackSize.Y = (int)Math.Round(_maxHeightDip * scale);
                Marshal.StructureToPtr(mmi, lParam, false);
            }
            catch { }
            return res;
        }

        if (uMsg == WM_ENDSESSION && wParam != IntPtr.Zero)
        {
            RemoveIcon();
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if (_wmTaskbarCreated != 0 && uMsg == _wmTaskbarCreated && !_disposed)
        {
            AddIcon();
            return IntPtr.Zero;
        }

        if (_wmSingleInstanceShow != 0 && uMsg == _wmSingleInstanceShow && !_disposed)
        {
            try { _onOpen(); } catch { }
            return IntPtr.Zero;
        }

        if (uMsg == WM_TRAYICON && !_disposed)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                try { _onOpen(); } catch { }
                return IntPtr.Zero;
            }
            if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowContextMenu();
                return IntPtr.Zero;
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        if (_disposed || _menuOpen || _hwnd == IntPtr.Zero) return;
        _menuOpen = true;
        uint selectedCmd = 0;

        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            _menuOpen = false;
            return;
        }

        try
        {
            var state = _getMenuState();
            uint mediaFlags = state.HasTrack ? MF_STRING : (MF_STRING | MF_GRAYED | MF_DISABLED);
            string playPauseLabel = state.IsPlaying ? L10n.Get("tray_pause") : L10n.Get("tray_play");

            AppendMenuW(hMenu, MF_STRING, CmdOpen, L10n.Get("tray_open"));
            SetMenuDefaultItem(hMenu, CmdOpen, 0);
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, mediaFlags, CmdPlayPause, playPauseLabel);
            AppendMenuW(hMenu, mediaFlags, CmdPrev, L10n.Get("prev"));
            AppendMenuW(hMenu, mediaFlags, CmdNext, L10n.Get("next"));
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, CmdExit, L10n.Get("tray_exit"));

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            selectedCmd = TrackPopupMenuEx(
                hMenu,
                TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                pt.X,
                pt.Y,
                _hwnd,
                IntPtr.Zero);
            PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(hMenu);
            _menuOpen = false;
        }

        if (_disposed || selectedCmd == 0) return;

        try
        {
            switch (selectedCmd)
            {
                case CmdOpen: _onOpen(); break;
                case CmdPlayPause: _onPlayPause(); break;
                case CmdPrev: _onPrev(); break;
                case CmdNext: _onNext(); break;
                case CmdExit: _onExit(); break;
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"SystemTrayIcon menu command error: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        RemoveIcon();

        if (_subclassed && _hwnd != IntPtr.Zero)
        {
            _subclassed = false;
            try { RemoveWindowSubclass(_hwnd, _proc, SubclassId); } catch { }
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            _ownsIcon = false;
            try { DestroyIcon(_hIcon); } catch { }
            _hIcon = IntPtr.Zero;
        }
    }
}
