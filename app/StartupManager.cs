using System.Runtime.InteropServices;
using Microsoft.Win32;
using Windows.ApplicationModel;

namespace Sonor;

public readonly record struct StartupStatus(bool IsEnabled, bool IsBlockedByPolicyOrUser, bool IsPackaged);

/// Native Windows 11 Startup manager:
/// - Uses WinRT `StartupTask` ("SonorStartupTask") when packaged as MSIX / Microsoft Store.
/// - Cleanly falls back to `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` when running unpackaged.
public static class StartupManager
{
    public const string StartupTaskId = "SonorStartupTask";
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RegistryValueName = "Sonor";

    private const int APPMODEL_ERROR_NO_PACKAGE = 15700;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);

    public static bool IsPackaged()
    {
        try
        {
            int len = 0;
            int rc = GetCurrentPackageFullName(ref len, null);
            return rc != APPMODEL_ERROR_NO_PACKAGE;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<StartupStatus> GetStatusAsync()
    {
        if (IsPackaged())
        {
            try
            {
                var task = await StartupTask.GetAsync(StartupTaskId);
                return task.State switch
                {
                    StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy =>
                        new StartupStatus(true, false, true),
                    StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy =>
                        new StartupStatus(false, true, true),
                    _ => new StartupStatus(false, false, true)
                };
            }
            catch
            {
                return new StartupStatus(false, false, true);
            }
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            var raw = key?.GetValue(RegistryValueName) as string;
            bool enabled = !string.IsNullOrWhiteSpace(raw);
            return new StartupStatus(enabled, false, false);
        }
        catch
        {
            return new StartupStatus(false, false, false);
        }
    }

    public static async Task<StartupStatus> SetEnabledAsync(bool enable)
    {
        if (IsPackaged())
        {
            try
            {
                var task = await StartupTask.GetAsync(StartupTaskId);
                if (enable)
                {
                    var state = await task.RequestEnableAsync();
                    return state switch
                    {
                        StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy =>
                            new StartupStatus(true, false, true),
                        StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy =>
                            new StartupStatus(false, true, true),
                        _ => new StartupStatus(false, false, true)
                    };
                }
                else
                {
                    task.Disable();
                    return task.State switch
                    {
                        StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy =>
                            new StartupStatus(true, task.State == StartupTaskState.EnabledByPolicy, true),
                        StartupTaskState.DisabledByUser or StartupTaskState.DisabledByPolicy =>
                            new StartupStatus(false, true, true),
                        _ => new StartupStatus(false, false, true)
                    };
                }
            }
            catch
            {
                return new StartupStatus(false, false, true);
            }
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
            if (key is null)
                return new StartupStatus(false, false, false);

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(RegistryValueName, $"\"{exePath}\"", RegistryValueKind.String);
                    return new StartupStatus(true, false, false);
                }
                return new StartupStatus(false, false, false);
            }
            else
            {
                key.DeleteValue(RegistryValueName, throwOnMissingValue: false);
                return new StartupStatus(false, false, false);
            }
        }
        catch
        {
            return new StartupStatus(false, false, false);
        }
    }
}
