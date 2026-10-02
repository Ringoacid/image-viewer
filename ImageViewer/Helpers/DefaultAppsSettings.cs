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
            && registeredApps?.GetValue("Image Viewer") is string)
            uri += "?registeredAppUser=" + Uri.EscapeDataString("Image Viewer");

        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }
}
