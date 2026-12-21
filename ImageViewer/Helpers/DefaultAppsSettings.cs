using Microsoft.Win32;
using System.Diagnostics;

namespace ImageViewer.Helpers;

/// <summary>Windowsの画像形式ごとの既定アプリ選択画面を開きます。</summary>
public static class DefaultAppsSettings
{
    public static void Open()
    {
        string uri = "ms-settings:defaultapps";
        using var registeredApps = Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications");
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22631)
            && registeredApps?.GetValue(AppInfo.RegisteredName) is string)
            uri += "?registeredAppUser=" + Uri.EscapeDataString(AppInfo.RegisteredName);

        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }
}
