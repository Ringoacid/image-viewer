using System.ComponentModel;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Interop;
using ImageViewer.Models;
using ImageViewer.ViewModels.Windows;
using Microsoft.Win32;

namespace ImageViewer.Helpers;

internal sealed class ViewerThemeController : IDisposable
{
    private const int SettingChange = 0x001A;
    private const int ThemeChange = 0x031A;
    private readonly Window window;
    private readonly ViewerViewModel viewModel;
    private readonly Func<bool> systemUsesLightTheme;
    private ResourceDictionary? paletteResources;
    private HwndSource? source;
    private bool hasAppliedTheme;
    private bool isDisposed;

    internal bool IsDark { get; private set; }

    internal ViewerThemeController(Window window, ViewerViewModel viewModel, Func<bool>? systemUsesLightTheme = null)
    {
        this.window = window;
        this.viewModel = viewModel;
        this.systemUsesLightTheme = systemUsesLightTheme ?? ReadSystemUsesLightTheme;
        ApplyTheme();
        viewModel.PropertyChanged += ViewModel_PropertyChanged;
        window.SourceInitialized += Window_SourceInitialized;
        window.Closed += Window_Closed;
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) AttachSource();
    }

    internal void RefreshSystemTheme()
    {
        if (!isDisposed && viewModel.Theme == ThemePreference.System) ApplyTheme();
    }

    private void ApplyTheme()
    {
        bool isDark = viewModel.Theme switch
        {
            ThemePreference.Light => false,
            ThemePreference.Dark => true,
            _ => !systemUsesLightTheme(),
        };
        if (hasAppliedTheme && IsDark == isDark) return;
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/ImageViewer;component/Themes/Viewer{(isDark ? "Dark" : "Light")}Palette.xaml"),
        };
        // Replace at the window lookup level so existing DynamicResources are invalidated.
        if (paletteResources is null) window.Resources.MergedDictionaries.Add(palette);
        else window.Resources.MergedDictionaries[window.Resources.MergedDictionaries.IndexOf(paletteResources)] = palette;
        paletteResources = palette;
        IsDark = isDark;
        hasAppliedTheme = true;
        DarkTitleBar.Apply(window, isDark);
    }

    private static bool ReadSystemUsesLightTheme()
    {
        try
        {
            return Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is not int value || value != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return true;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!isDisposed && e.PropertyName == nameof(ViewerViewModel.Theme)) ApplyTheme();
    }

    private void Window_SourceInitialized(object? sender, EventArgs e) => AttachSource();

    private void AttachSource()
    {
        source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        source?.AddHook(WindowProc);
        DarkTitleBar.Apply(window, IsDark);
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Re-read on the dispatcher after Windows finishes sending the settings notification.
        if (!isDisposed && (message == SettingChange || message == ThemeChange)
            && viewModel.Theme == ThemePreference.System)
            window.Dispatcher.BeginInvoke(new Action(RefreshSystemTheme));
        return IntPtr.Zero;
    }

    private void Window_Closed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;
        viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        window.SourceInitialized -= Window_SourceInitialized;
        window.Closed -= Window_Closed;
        source?.RemoveHook(WindowProc);
        source = null;
    }
}
