using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageViewer.Helpers;
using ImageViewer.Models;
using ImageViewer.ViewModels.Windows;
using ImageViewer.Views.UserControls;
using ImageViewer.Views.Windows;

namespace ViewerChecks;

internal static class ThemeChecks
{
    private static readonly Uri ThemeUri = new("pack://application:,,,/ImageViewer;component/Themes/ViewerTheme.xaml");

    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return Case("theme preferences default, persist, and restore", PreferencesAsync);
        yield return Case("theme radios update rendered windows and reopen without saving", WindowsAsync);
        yield return Case("system theme notifications update only the system preference", SystemNotificationsAsync);
    }

    private static (string Name, Func<Task> Run) Case(string name, Func<ThemeFixture, Task> run)
        => (name, async () =>
        {
            var fixture = new ThemeFixture();
            try
            {
                await run(fixture);
                fixture.Cleanup();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{ex.Message} Theme artifacts: {fixture.RootDirectory}", ex);
            }
        });

    private static Task PreferencesAsync(ThemeFixture fixture)
    {
        var store = fixture.CreateStore();
        Check(store.Load().Theme == ThemePreference.System, "missing settings default to the system theme");
        File.WriteAllText(store.FilePath, "{\"restoreLastImage\":true,\"playAnimations\":false,\"lastImagePath\":\"remembered.png\"}");
        var legacy = new ViewerViewModel(store);
        try
        {
            Check(legacy.Theme == ThemePreference.System && legacy.IsSystemTheme,
                "JSON without a theme keeps the system default");
            Check(legacy.RestoreLastImage && !legacy.PlayAnimations,
                "old JSON retains the existing preferences");
            foreach (var preference in new[] { ThemePreference.Light, ThemePreference.Dark, ThemePreference.System })
            {
                legacy.Theme = preference;
                var saved = store.Load();
                Check(saved.Theme == preference && saved.RestoreLastImage && !saved.PlayAnimations
                    && saved.LastImagePath == "remembered.png", "theme changes save immediately and retain other settings");
                using var json = JsonDocument.Parse(File.ReadAllText(store.FilePath));
                Check(json.RootElement.GetProperty("theme").GetString() == preference.ToString(),
                    "theme settings use readable JSON strings");
                var before = File.ReadAllText(store.FilePath);
                var writeTime = File.GetLastWriteTimeUtc(store.FilePath);
                var restarted = new ViewerViewModel(store);
                try
                {
                    Check(restarted.Theme == preference, "a restarted viewer restores the selected theme");
                    Check(new[] { restarted.IsSystemTheme, restarted.IsLightTheme, restarted.IsDarkTheme }.Count(value => value) == 1,
                        "the view model exposes one selected theme");
                    restarted.IsSystemTheme = false;
                    restarted.IsLightTheme = false;
                    restarted.IsDarkTheme = false;
                    Check(restarted.Theme == preference && File.ReadAllText(store.FilePath) == before
                        && File.GetLastWriteTimeUtc(store.FilePath) == writeTime,
                        "unchecked radio bindings and initialization do not change or save the theme");
                }
                finally { restarted.Close(); }
            }
            legacy.Theme = (ThemePreference)999;
            Check(legacy.Theme == ThemePreference.System, "undefined theme values normalize to system");
        }
        finally { legacy.Close(); }
        return Task.CompletedTask;
    }

    private static async Task WindowsAsync(ThemeFixture fixture)
    {
        EnsureApplication();
        var store = fixture.CreateStore();
        store.Save(new ViewerSettings { Theme = ThemePreference.Light, PlayAnimations = false });
        var owner = new ViewerWindow([fixture.ImagePath], store);
        PrepareWindow(owner);
        var retained = new List<ViewerSettingsWindow>();
        try
        {
            owner.Show();
            await WaitAsync(() => owner.IsLoaded && owner.ViewModel.HasImage && !owner.ViewModel.IsBusy,
                "theme viewer did not finish loading");
            await LayoutAsync(owner);
            for (var cycle = 0; cycle < 3; cycle++)
            {
                var before = File.ReadAllText(store.FilePath);
                var writeTime = File.GetLastWriteTimeUtc(store.FilePath);
                var settings = new ViewerSettingsWindow(owner.ViewModel) { Owner = owner };
                PrepareWindow(settings);
                try
                {
                    settings.Show();
                    await WaitAsync(() => settings.IsLoaded, "theme settings did not load");
                    await LayoutAsync(settings);
                    Check(File.ReadAllText(store.FilePath) == before && File.GetLastWriteTimeUtc(store.FilePath) == writeTime,
                        "opening settings does not change or save a theme");
                    CheckRadioSelection(settings, owner.ViewModel.Theme);
                    foreach (var preference in new[] { ThemePreference.Dark, ThemePreference.Light, ThemePreference.System })
                    {
                        var closedColors = retained.Select(window => ResourceColor(window, "ChromeBrush")).ToArray();
                        ThemeRadio(settings, preference).SetCurrentValue(ToggleButton.IsCheckedProperty, true);
                        await WaitAsync(() => owner.ViewModel.Theme == preference, "theme radio did not update the view model");
                        await LayoutAsync(owner);
                        await LayoutAsync(settings);
                        CheckRadioSelection(settings, preference);
                        Check(store.Load().Theme == preference && !store.Load().PlayAnimations,
                            "theme radio saves its preference and preserves animation mode");
                        try { CheckWindowsPalette(owner, settings, preference); }
                        catch
                        {
                            SaveVisual(owner, Path.Combine(fixture.RootDirectory, "failed-viewer.png"));
                            SaveVisual(settings, Path.Combine(fixture.RootDirectory, "failed-settings.png"));
                            throw;
                        }
                        Check(retained.Select(window => ResourceColor(window, "ChromeBrush")).SequenceEqual(closedColors),
                            "closed settings controllers stop following theme changes");
                        if (cycle == 0 && preference != ThemePreference.System)
                        {
                            var suffix = preference.ToString().ToLowerInvariant();
                            SaveVisual(owner, Path.Combine(fixture.PreviewDirectory, $"viewer-{suffix}.png"));
                            SaveVisual(settings, Path.Combine(fixture.PreviewDirectory, $"settings-{suffix}.png"));
                        }
                    }
                }
                finally
                {
                    before = File.ReadAllText(store.FilePath);
                    writeTime = File.GetLastWriteTimeUtc(store.FilePath);
                    settings.Close();
                    retained.Add(settings);
                    await LayoutAsync(owner);
                    Check(File.ReadAllText(store.FilePath) == before && File.GetLastWriteTimeUtc(store.FilePath) == writeTime,
                        "closing settings does not change or save a theme");
                }
            }
            GC.KeepAlive(retained);
        }
        finally { owner.Close(); }
    }

    private static void CheckWindowsPalette(ViewerWindow owner, ViewerSettingsWindow settings, ThemePreference preference)
    {
        var chrome = ResourceColor(owner, "ChromeBrush");
        var primary = ResourceColor(owner, "PrimaryText");
        var canvas = ResourceColor(owner, "CanvasBrush");
        if (preference != ThemePreference.System)
        {
            Check(IsLight(chrome) == (preference == ThemePreference.Light)
                && IsLight(primary) != IsLight(chrome), "explicit themes have contrasting backgrounds and foregrounds");
        }
        Check(ResourceColor(settings, "ChromeBrush") == chrome && ResourceColor(settings, "PrimaryText") == primary,
            "the viewer and open settings share the selected palette");
        Check(BrushColor(owner.Background) == chrome && BrushColor(settings.Background) == chrome,
            "existing window backgrounds update immediately");
        CheckTitleBar(owner, !IsLight(chrome));
        CheckTitleBar(settings, !IsLight(chrome));
        var toolbar = (Border)owner.FindName("ViewerToolbar");
        Check(BrushColor(toolbar.Background) == chrome,
            $"toolbar background updates: expected {chrome}, got {BrushColor(toolbar.Background)}");
        var fileName = (TextBlock)owner.FindName("ToolbarFileName");
        Check(BrushColor(fileName.Foreground) == primary,
            $"existing text foreground updates: expected {primary}, got {BrushColor(fileName.Foreground)}");
        var viewport = (Panel)owner.FindName("ImageViewport");
        Check(BrushColor(viewport.Background) == canvas,
            $"image viewport background updates: expected {canvas}, got {BrushColor(viewport.Background)}");
        Pixel(RenderVisual(toolbar), 2, 2, chrome, "rendered toolbar background uses the active theme");
        var title = Descendants<TextBlock>(settings).Single(text => text.Text == "設定");
        Check(BrushColor(title.Foreground) == primary
            && BrushColor(ThemeRadio(settings, preference).Foreground) == primary,
            "settings text and styled radio foregrounds update immediately");
        var version = (TextBlock)settings.FindName("AppVersionText");
        Check(version.Text == $"{ImageViewer.AppInfo.DisplayName}  バージョン {typeof(ViewerSettingsWindow).Assembly.GetName().Version}"
            && BrushColor(version.Foreground) == ResourceColor(settings, "SecondaryText")
            && version.IsVisible && version.ActualWidth >= version.DesiredSize.Width,
            "the settings footer shows the running app version in the active theme without clipping");
        var viewer = (ViewerImage)owner.FindName("ImageViewer");
        var image = Descendants<Image>(viewer).Single();
        var checkerboard = (Border)VisualTreeHelper.GetParent(image);
        Check(ReferenceEquals(checkerboard.Background, owner.FindResource("TransparencyGrid")),
            "the transparent image uses the active palette checkerboard");
        var content = (FrameworkElement)owner.Content;
        var rendered = RenderVisual(content);
        var position = checkerboard.TranslatePoint(new Point(0, 0), content);
        var first = PixelColor(rendered, (int)Math.Round(position.X) + 2, (int)Math.Round(position.Y) + 2);
        var second = PixelColor(rendered, (int)Math.Round(position.X) + 10, (int)Math.Round(position.Y) + 2);
        Check(first != second && IsLight(first) == IsLight(chrome) && IsLight(second) == IsLight(chrome),
            $"transparent image pixels show two checkerboard colors from the active theme: chrome {chrome}, samples {first}, {second}");
    }

    private static async Task SystemNotificationsAsync(ThemeFixture fixture)
    {
        EnsureApplication();
        var vm = new ViewerViewModel(fixture.CreateStore());
        var systemIsLight = true;
        var window = new Window { Width = 320, Height = 240 };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeUri });
        var surface = new Border();
        surface.SetResourceReference(Border.BackgroundProperty, "ChromeBrush");
        window.Content = surface;
        PrepareWindow(window);
        using var controller = new ViewerThemeController(window, vm, () => systemIsLight);
        try
        {
            window.Show();
            await LayoutAsync(window);
            Check(!controller.IsDark && IsLight(BrushColor(surface.Background)), "system preference initially follows light mode");
            var hwnd = new WindowInteropHelper(window).Handle;
            Check(hwnd != IntPtr.Zero, "system notification check uses a real window handle");
            systemIsLight = false;
            SendMessage(hwnd, 0x001A, IntPtr.Zero, IntPtr.Zero);
            await WaitAsync(() => controller.IsDark, "WM_SETTINGCHANGE did not update system mode");
            await LayoutAsync(window);
            Check(!IsLight(BrushColor(surface.Background)),
                $"system mode redraws the existing window after Windows notification: resource {ResourceColor(window, "ChromeBrush")}, control {BrushColor(surface.Background)}");
            systemIsLight = true;
            SendMessage(hwnd, 0x031A, IntPtr.Zero, IntPtr.Zero);
            await WaitAsync(() => !controller.IsDark, "WM_THEMECHANGED did not update system mode");
            foreach (var explicitPreference in new[] { ThemePreference.Light, ThemePreference.Dark })
            {
                vm.Theme = explicitPreference;
                var expectedDark = explicitPreference == ThemePreference.Dark;
                systemIsLight = expectedDark;
                SendMessage(hwnd, 0x001A, IntPtr.Zero, IntPtr.Zero);
                controller.RefreshSystemTheme();
                await LayoutAsync(window);
                Check(controller.IsDark == expectedDark && IsLight(BrushColor(surface.Background)) != expectedDark,
                    "explicit light and dark themes ignore system changes");
            }
            vm.Theme = ThemePreference.System;
            await LayoutAsync(window);
            Check(controller.IsDark == !systemIsLight, "selecting system immediately reads its current preference");
            window.Close();
            var closedColor = BrushColor(surface.Background);
            vm.Theme = controller.IsDark ? ThemePreference.Light : ThemePreference.Dark;
            controller.RefreshSystemTheme();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Check(BrushColor(surface.Background) == closedColor, "closed windows detach the theme controller");
        }
        finally
        {
            window.Close();
            vm.Close();
        }
    }

    private static RadioButton ThemeRadio(Window settings, ThemePreference preference)
        => (RadioButton)settings.FindName($"{preference}ThemeRadioButton");

    private static void CheckRadioSelection(Window settings, ThemePreference preference)
    {
        var themes = Enum.GetValues<ThemePreference>();
        Check(themes.Count(theme => ThemeRadio(settings, theme).IsChecked == true) == 1
            && ThemeRadio(settings, preference).IsChecked == true, "settings select exactly one theme");
        Check(((RadioButton)settings.FindName("AnimationFirstFrameRadioButton")).IsChecked == true,
            "theme and animation radio groups are independent");
    }

    private static void EnsureApplication()
    {
        var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
    }

    private static void PrepareWindow(Window window)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop - window.Height - 100;
    }

    private static async Task LayoutAsync(Window window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static async Task WaitAsync(Func<bool> condition, string message)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(message);
            await Task.Delay(10);
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }

    private static Color ResourceColor(Window window, string key) => BrushColor((Brush)window.FindResource(key));
    private static Color BrushColor(Brush brush) => ((SolidColorBrush)brush).Color;
    private static bool IsLight(Color color) => color.R + color.G + color.B > 3 * 128;

    private static void CheckTitleBar(Window window, bool expectedDark)
    {
        // Older Windows builds do not expose the immersive dark title-bar attribute.
        if (DwmGetWindowAttribute(new WindowInteropHelper(window).Handle, 20, out var value, sizeof(int)) == 0)
            Check((value != 0) == expectedDark, "native title bar follows the active theme");
    }

    private static RenderTargetBitmap RenderVisual(FrameworkElement visual)
    {
        var image = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        return image;
    }

    private static Color PixelColor(BitmapSource bitmap, int x, int y)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        converted.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    private static void Pixel(BitmapSource bitmap, int x, int y, Color expected, string message)
        => Check(PixelColor(bitmap, x, y) == expected, message);

    private static void SaveVisual(Window window, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(RenderVisual((FrameworkElement)window.Content)));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int valueSize);

    private sealed class ThemeFixture
    {
        private readonly string artifacts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "artifacts"));
        public string RootDirectory { get; }
        public string ImagePath => Path.Combine(RootDirectory, "transparent.png");
        public string PreviewDirectory => Path.Combine(artifacts, "theme-preview");

        public ThemeFixture()
        {
            RootDirectory = Path.Combine(artifacts, $"theme-{Guid.NewGuid():N}");
            Directory.CreateDirectory(RootDirectory);
            var bitmap = BitmapSource.Create(64, 48, 96, 96, PixelFormats.Bgra32, null, new byte[64 * 48 * 4], 64 * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(ImagePath);
            encoder.Save(stream);
        }

        public ViewerSettingsStore CreateStore() => new(Path.Combine(RootDirectory, "settings.json"));

        public void Cleanup()
        {
            var absolute = Path.GetFullPath(RootDirectory);
            Check(absolute.StartsWith(artifacts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "theme fixture cleanup stays inside artifacts");
            Directory.Delete(absolute, recursive: true);
        }
    }
}
