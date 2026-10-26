using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using ImageViewer.Helpers;
using ImageViewer.Views.UserControls;
using ImageViewer.Views.Windows;

public static class ViewerUiChecks
{
    public static async Task RunAsync(string fixtureImagePath, string outputDirectory)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("UI checks must run on the WPF STA dispatcher.");

        Directory.CreateDirectory(outputDirectory);
        var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (!application.Resources.Contains("BooleanToVisibilityConverter"))
            application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();

        var store = new ViewerSettingsStore(Path.Combine(outputDirectory, "ui-settings.json"));
        var window = new ViewerWindow([fixtureImagePath], store);
        PrepareOffScreenWindow(window);

        try
        {
            window.Show();
            await WaitAsync(() => window.IsLoaded && !window.ViewModel.IsBusy && window.ViewModel.HasImage,
                "startup image did not finish loading");
            await LayoutAsync(window);
            var viewer = window.FindName("ImageViewer") as ViewerImage
                ?? throw new InvalidOperationException("The main window has no ImageViewer control.");
            var image = Descendants<Image>(viewer).Single();
            Check(viewer.ImageSource is BitmapSource && image.Source is not null && image.ActualWidth > 0
                && image.ActualHeight > 0, "loaded viewport has a visible decoded bitmap");
            Check(viewer.Zoom is > 0 and <= 1.0, "initial image fits without enlarging small images");
            SaveVisual(window, Path.Combine(outputDirectory, "viewer-loaded.png"));
            CheckEdgeNavigation(window);
            await CheckFirstRenderOnImageSwitchAsync(window, viewer, "normal window");

            viewer.ActualSize();
            await LayoutAsync(window);
            Near(viewer.Zoom, 1.0, "actual size");
            var initialBitmap = (BitmapSource)viewer.ImageSource!;
            Near(image.Width, initialBitmap.PixelWidth, "100% image width uses pixels instead of DPI metadata");
            Near(image.Height, initialBitmap.PixelHeight, "100% image height uses pixels instead of DPI metadata");
            viewer.ZoomIn();
            Near(viewer.Zoom, 1.1, "zoom in factor");
            viewer.ZoomOut();
            Near(viewer.Zoom, 1.0, "zoom out factor");

            // The fixture directory contains multiple valid images. Exercise the actual window key route.
            var firstPath = window.ViewModel.CurrentImagePath;
            viewer.ZoomIn();
            RaiseNavigationKey(window, Key.Right);
            await WaitAsync(() => !window.ViewModel.IsBusy && window.ViewModel.HasImage
                && !string.Equals(window.ViewModel.CurrentImagePath, firstPath, StringComparison.OrdinalIgnoreCase),
                "Right key did not advance to another image");
            await LayoutAsync(window);
            Check(viewer.Zoom is > 0 and <= 1.0, "switching images resets zoom to fit");
            RaiseNavigationKey(window, Key.Left);
            await WaitAsync(() => !window.ViewModel.IsBusy && string.Equals(window.ViewModel.CurrentImagePath,
                firstPath, StringComparison.OrdinalIgnoreCase), "Left key did not return to the first image");
            await LayoutAsync(window);

            // A large bitmap makes resize and sub-10% fit checks deterministic, regardless of fixture size.
            var previousImage = viewer.ImageSource;
            var largeBitmap = CreateLargeBitmap();
            viewer.SetCurrentValue(ViewerImage.ImageSourceProperty, largeBitmap);
            await LayoutAsync(window);
            var largeFit = viewer.Zoom;
            Check(largeFit > 0 && largeFit < 0.1, "large images can fit below 10%");
            viewer.ActualSize();
            Near(viewer.Zoom, 1.0, "large image actual size");
            Near(image.Width, largeBitmap.PixelWidth, "non-96-DPI image pixel width at 100%");
            viewer.FitToWindow();
            await LayoutAsync(window);
            Near(viewer.Zoom, largeFit, "fit restores the initial scale");

            window.Width = window.MinWidth;
            window.Height = Math.Max(window.MinHeight, 500);
            await LayoutAsync(window);
            Check(viewer.Zoom > 0 && viewer.Zoom < largeFit, "fit mode follows the resized window");
            var scroll = Descendants<ScrollViewer>(viewer).Single();
            var availableWidth = scroll.ActualWidth - scroll.BorderThickness.Left - scroll.BorderThickness.Right
                - scroll.Padding.Left - scroll.Padding.Right;
            var availableHeight = scroll.ActualHeight - scroll.BorderThickness.Top - scroll.BorderThickness.Bottom
                - scroll.Padding.Top - scroll.Padding.Bottom;
            Near(viewer.Zoom, Math.Min(1.0, Math.Min(availableWidth / largeBitmap.PixelWidth,
                availableHeight / largeBitmap.PixelHeight)), "resized fit scale");
            CheckToolbarBounds(window);

            viewer.SetCurrentValue(ViewerImage.ImageSourceProperty, previousImage);
            await LayoutAsync(window);
            SaveVisual(window, Path.Combine(outputDirectory, "viewer-minimum-width.png"));
            await CheckFullScreenAsync(window, viewer, outputDirectory);
            await CheckSettingsAsync(window, outputDirectory);
        }
        finally
        {
            window.Close();
        }

        var emptyWindow = new ViewerWindow([], new ViewerSettingsStore(Path.Combine(outputDirectory, "ui-empty-settings.json")));
        PrepareOffScreenWindow(emptyWindow);
        try
        {
            emptyWindow.Show();
            await WaitAsync(() => emptyWindow.IsLoaded && !emptyWindow.ViewModel.IsBusy,
                "empty window did not load");
            await LayoutAsync(emptyWindow);
            Check(emptyWindow.ViewModel.IsEmpty && !emptyWindow.ViewModel.HasImage,
                "default startup remains empty when restore is off");
            SaveVisual(emptyWindow, Path.Combine(outputDirectory, "viewer-empty.png"));
            await CheckEmptyFullScreenAsync(emptyWindow);
        }
        finally
        {
            emptyWindow.Close();
        }

        Console.WriteLine("PASS: WPF viewport, first-render image switching, zoom, resize, keyboard navigation, fullscreen, settings, and empty-state checks");
    }

    private static async Task CheckFirstRenderOnImageSwitchAsync(Window window, ViewerImage viewer, string mode)
    {
        var originalSource = viewer.ImageSource;
        var image = Descendants<Image>(viewer).Single();
        var scroll = Descendants<ScrollViewer>(viewer).Single();
        var wide = CreateBitmap(16000, 10000);
        var tall = CreateBitmap(7000, 18000);
        var small = CreateBitmap(64, 48);
        BitmapSource[] sources = [wide, tall, wide, small, tall, small];

        try
        {
            for (var cycle = 0; cycle < 2; cycle++)
            {
                for (var index = 0; index < sources.Length; index++)
                {
                    // 手動拡大した画像の切り替えでも、このフレームから全体表示に戻ることを確認する。
                    if (cycle == 1 && index == 1)
                    {
                        viewer.ActualSize();
                        viewer.ZoomIn();
                        Near(viewer.Zoom, 1.1, "manual zoom before first-render replacement");
                    }

                    var source = sources[index];
                    viewer.SetCurrentValue(ViewerImage.ImageSourceProperty, source);
                    // Render は Loaded より先に実行される。ApplicationIdle を待つと遅延した
                    // 全体表示処理が先に完了し、途中の拡大された画像を検出できなくなる。
                    await window.Dispatcher.InvokeAsync(() =>
                    {
                        window.UpdateLayout();
                        var width = scroll.ActualWidth - scroll.BorderThickness.Left - scroll.BorderThickness.Right
                            - scroll.Padding.Left - scroll.Padding.Right;
                        var height = scroll.ActualHeight - scroll.BorderThickness.Top - scroll.BorderThickness.Bottom
                            - scroll.Padding.Top - scroll.Padding.Bottom;
                        var fit = Math.Min(1.0, Math.Min(width / source.PixelWidth, height / source.PixelHeight));
                        var frame = $"{mode} switch {cycle + 1}:{index + 1} first Render";
                        Check(ReferenceEquals(image.Source, source), $"{frame} displays the replacement source");
                        Near(image.Width, source.PixelWidth * fit, $"{frame} requested fitted image width");
                        Near(image.Height, source.PixelHeight * fit, $"{frame} requested fitted image height");
                        // 実際の配置サイズには WPF のレイアウト丸めによる 1 DIP 未満の差を許容する。
                        NearRendered(image.ActualWidth, source.PixelWidth * fit, $"{frame} fitted image width");
                        NearRendered(image.ActualHeight, source.PixelHeight * fit, $"{frame} fitted image height");
                        Check(image.ActualWidth <= width + 1 && image.ActualHeight <= height + 1,
                            $"{frame} image remains inside the viewport");
                        Check(scroll.ScrollableWidth <= 1 && scroll.ScrollableHeight <= 1,
                            $"{frame} has no oversized image scroll range");
                    }, DispatcherPriority.Render);
                }
            }
        }
        finally
        {
            viewer.SetCurrentValue(ViewerImage.ImageSourceProperty, originalSource);
            await LayoutAsync(window);
        }
    }

    private static async Task CheckFullScreenAsync(ViewerWindow window, ViewerImage viewer, string outputDirectory)
    {
        var initialBounds = new Rect(window.Left, window.Top, window.Width, window.Height);
        var initialStyle = window.WindowStyle;
        var initialResizeMode = window.ResizeMode;
        var initialState = window.WindowState;
        var initialOpacity = window.Opacity;
        string[] hiddenNames = ["ViewerToolbar", "ImageInformationBar", "ViewerStatusBar", "EmptyStatePanel", "LoadingIndicator"];
        var initialVisibility = hiddenNames.ToDictionary(name => name, name => NamedElement(window, name).Visibility);
        var viewport = NamedElement(window, "ImageViewport") as Panel
            ?? throw new InvalidOperationException("ImageViewport must expose its background and layout.");
        var initialBackground = viewport.Background;
        var scroll = Descendants<ScrollViewer>(viewer).Single();

        // The real HWND enters the current monitor bounds without covering or activating the user's desktop.
        // Screenshots render Content directly, so they remain available while the HWND opacity is zero.
        window.Opacity = 0;
        try
        {
            RaiseNavigationKey(window, Key.F11);
            await LayoutAsync(window);
            Check(window.IsFullScreen && viewer.IsFullScreen, "F11 enters fullscreen on the window and viewport");
            Check(window.WindowStyle == WindowStyle.None && window.ResizeMode == ResizeMode.NoResize,
                "fullscreen removes the title bar and resize frame");
            foreach (var name in hiddenNames)
                Check(NamedElement(window, name).Visibility == Visibility.Collapsed, $"{name} is collapsed in fullscreen");
            Check(scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Hidden
                && scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Hidden,
                "fullscreen hides both scrollbars while retaining scrolling");
            Check(viewport.Background is SolidColorBrush brush && brush.Color == Colors.Black,
                "fullscreen image background is black");
            var content = (FrameworkElement)window.Content;
            var viewportOrigin = viewport.TranslatePoint(new Point(), content);
            Near(viewportOrigin.X, 0, "fullscreen image viewport begins at the left edge");
            Near(viewportOrigin.Y, 0, "fullscreen image viewport begins at the top edge");
            Near(viewport.ActualWidth, content.ActualWidth, "fullscreen viewport covers client width");
            Near(viewport.ActualHeight, content.ActualHeight, "fullscreen viewport covers client height");
            CheckMonitorBounds(window);
            SaveVisual(window, Path.Combine(outputDirectory, "viewer-fullscreen.png"));
            await CheckFirstRenderOnImageSwitchAsync(window, viewer, "fullscreen");

            window.ViewModel.IsBusy = true;
            await LayoutAsync(window);
            Check(NamedElement(window, "LoadingIndicator").Visibility == Visibility.Collapsed,
                "busy state cannot reveal a loading overlay during fullscreen");
            window.ViewModel.IsBusy = false;

            viewer.ActualSize();
            viewer.ZoomIn();
            Near(viewer.Zoom, 1.1, "fullscreen keeps zoom operations working");
            var startingPath = window.ViewModel.CurrentImagePath;
            RaiseNavigationKey(window, Key.Right);
            await WaitAsync(() => !window.ViewModel.IsBusy && window.ViewModel.HasImage
                && !string.Equals(window.ViewModel.CurrentImagePath, startingPath, StringComparison.OrdinalIgnoreCase),
                "fullscreen Right key did not navigate");
            await LayoutAsync(window);
            Check(window.IsFullScreen && viewer.Zoom is > 0 and <= 1,
                "fullscreen navigation retains fullscreen and fits the new image");
            RaiseNavigationKey(window, Key.Left);
            await WaitAsync(() => !window.ViewModel.IsBusy && string.Equals(window.ViewModel.CurrentImagePath,
                startingPath, StringComparison.OrdinalIgnoreCase), "fullscreen Left key did not navigate back");
            await LayoutAsync(window);

            var source = viewer.ImageSource;
            viewer.SetCurrentValue(ViewerImage.ImageSourceProperty, CreateLargeBitmap());
            await LayoutAsync(window);
            viewer.ActualSize();
            await LayoutAsync(window);
            scroll.ScrollToHorizontalOffset(100);
            scroll.ScrollToVerticalOffset(100);
            await LayoutAsync(window);
            Check(scroll.HorizontalOffset > 0 && scroll.VerticalOffset > 0,
                "hidden fullscreen scrollbars retain horizontal and vertical scrolling");
            viewer.SetCurrentValue(ViewerImage.ImageSourceProperty, source);
            await LayoutAsync(window);

            RaiseNavigationKey(window, Key.Escape);
            await LayoutAsync(window);
            Check(!window.IsFullScreen && !viewer.IsFullScreen, "Escape exits fullscreen");
            Check(window.WindowStyle == initialStyle && window.ResizeMode == initialResizeMode
                && window.WindowState == initialState, "Escape restores window style, resize mode, and state");
            CheckRect(new Rect(window.Left, window.Top, window.Width, window.Height), initialBounds,
                "Escape restores the original window bounds");
            foreach (var name in hiddenNames)
                Check(NamedElement(window, name).Visibility == initialVisibility[name],
                    $"{name} restores its pre-fullscreen visibility");
            Check(Equals(viewport.Background, initialBackground), "Escape restores the viewport background");
            Check(scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto
                && scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto, "Escape restores automatic scrollbars");

            // F11 exits too; exercise several cycles to catch stale snapshots of style or window bounds.
            for (var cycle = 0; cycle < 2; cycle++)
            {
                window.ToggleFullScreen();
                await LayoutAsync(window);
                Check(window.IsFullScreen, "public toggle enters fullscreen repeatedly");
                RaiseNavigationKey(window, Key.F11);
                await LayoutAsync(window);
                Check(!window.IsFullScreen, "F11 exits fullscreen repeatedly");
                CheckRect(new Rect(window.Left, window.Top, window.Width, window.Height), initialBounds,
                    "repeated toggles restore the original bounds");
            }

            window.WindowState = WindowState.Maximized;
            await LayoutAsync(window);
            var maximizedRestoreBounds = window.RestoreBounds;
            window.ToggleFullScreen();
            await LayoutAsync(window);
            Check(window.IsFullScreen, "maximized windows can enter fullscreen");
            RaiseNavigationKey(window, Key.Escape);
            await LayoutAsync(window);
            Check(window.WindowState == WindowState.Maximized, "fullscreen exit restores maximized state");
            CheckRect(window.RestoreBounds, maximizedRestoreBounds, "fullscreen exit preserves maximized restore bounds");
            window.WindowState = initialState;
            await LayoutAsync(window);

            var closed = false;
            EventHandler onClosed = (_, _) => closed = true;
            window.Closed += onClosed;
            try
            {
                RaiseNavigationKey(window, Key.Escape, requireHandled: false);
                await LayoutAsync(window);
                Check(!closed && window.IsVisible, "Escape outside fullscreen keeps the viewer open");
            }
            finally { window.Closed -= onClosed; }
        }
        finally
        {
            window.ViewModel.IsBusy = false;
            if (window.IsFullScreen) window.ToggleFullScreen();
            window.WindowState = initialState;
            window.Opacity = initialOpacity;
        }
    }

    private static async Task CheckEmptyFullScreenAsync(ViewerWindow window)
    {
        var empty = NamedElement(window, "EmptyStatePanel");
        Check(empty.Visibility == Visibility.Visible, "normal empty startup shows its open-image prompt");
        var initialOpacity = window.Opacity;
        window.Opacity = 0;
        try
        {
            RaiseNavigationKey(window, Key.F11);
            await LayoutAsync(window);
            Check(window.IsFullScreen && empty.Visibility == Visibility.Collapsed,
                "fullscreen hides the empty prompt even before an image is opened");
            RaiseNavigationKey(window, Key.Escape);
            await LayoutAsync(window);
            Check(!window.IsFullScreen && empty.Visibility == Visibility.Visible,
                "fullscreen exit restores the empty prompt and its binding");
        }
        finally
        {
            if (window.IsFullScreen) window.ToggleFullScreen();
            window.Opacity = initialOpacity;
        }
    }

    private static FrameworkElement NamedElement(Window window, string name)
        => window.FindName(name) as FrameworkElement
            ?? throw new InvalidOperationException($"The viewer has no named {name} element.");

    private static void CheckRect(Rect actual, Rect expected, string message)
    {
        Check(Math.Abs(actual.Left - expected.Left) <= 1 && Math.Abs(actual.Top - expected.Top) <= 1
            && Math.Abs(actual.Width - expected.Width) <= 1 && Math.Abs(actual.Height - expected.Height) <= 1,
            $"{message}: expected {expected}, got {actual}");
    }

    private static void CheckMonitorBounds(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        Check(monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info), "fullscreen has an accessible current monitor");
        Check(GetWindowRect(handle, out var actual), "fullscreen has accessible native window bounds");
        var expected = info.Monitor;
        Check(actual.Left == expected.Left && actual.Top == expected.Top
            && actual.Right == expected.Right && actual.Bottom == expected.Bottom,
            "fullscreen fills the current monitor including the taskbar area");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);

    private static async Task CheckSettingsAsync(ViewerWindow owner, string outputDirectory)
    {
        owner.ViewModel.RestoreLastImage = false;
        var window = new ViewerSettingsWindow(owner.ViewModel) { Owner = owner };
        PrepareOffScreenWindow(window);
        try
        {
            window.Show();
            await WaitAsync(() => window.IsLoaded, "settings window did not load");
            await LayoutAsync(window);
            var checkbox = (CheckBox)window.FindName("RestoreLastImageCheckBox");
            Check(checkbox.IsChecked == false, "restore setting starts off");
            SaveVisual(window, Path.Combine(outputDirectory, "viewer-settings.png"));
            checkbox.IsChecked = true;
            await LayoutAsync(window);
            Check(owner.ViewModel.RestoreLastImage, "settings checkbox enables restore through its binding");
            checkbox.IsChecked = false;
            await LayoutAsync(window);
            Check(!owner.ViewModel.RestoreLastImage, "settings checkbox disables restore through its binding");
        }
        finally
        {
            window.Close();
        }
    }

    private static void PrepareOffScreenWindow(Window window)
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
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(8))
                throw new TimeoutException(message);
            await Task.Delay(25);
        }
    }

    private static void RaiseNavigationKey(Window window, Key key, bool requireHandled = true)
    {
        var source = PresentationSource.FromVisual(window)
            ?? throw new InvalidOperationException("The viewer window has no presentation source.");
        var args = new KeyEventArgs(InputManager.Current.PrimaryKeyboardDevice, source, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        window.RaiseEvent(args);
        if (requireHandled) Check(args.Handled, $"{key} key is handled by the viewer key route");
    }

    private static BitmapSource CreateLargeBitmap()
        => CreateBitmap(16000, 10000);

    private static BitmapSource CreateBitmap(int width, int height)
    {
        // Indexed1 uses little memory even at dimensions large enough for a <10% fit.
        var stride = (width + 7) / 8;
        var pixels = new byte[stride * height];
        var bitmap = BitmapSource.Create(width, height, 144, 144, PixelFormats.Indexed1,
            new BitmapPalette([Colors.DarkSlateBlue, Colors.LightSkyBlue]), pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static void CheckToolbarBounds(ViewerWindow window)
    {
        foreach (var name in new[] { "ViewerToolbar", "ViewerFooter" })
        {
            var bar = (NamedElement(window, name) as Border)?.Child as Grid
                ?? throw new InvalidOperationException($"Unexpected {name} layout.");
            // 列ごとのグループ（開く操作・ファイル名・表示操作など）が左から順に重ならず並ぶことを確認する。
            var groups = bar.Children.OfType<FrameworkElement>().Where(child => child.IsVisible)
                .Select(child => (Element: child,
                    Left: child.TranslatePoint(new Point(), bar).X,
                    Right: child.TranslatePoint(new Point(child.ActualWidth, 0), bar).X))
                .OrderBy(group => group.Left).ToArray();
            Check(groups.Length >= 2, $"{name} has multiple visible groups");
            for (var i = 1; i < groups.Length; i++)
                Check(groups[i - 1].Right <= groups[i].Left + 1,
                    $"{name} groups do not overlap at minimum width ({groups[i - 1].Right:F1} <= {groups[i].Left:F1})");
            foreach (var button in Descendants<ButtonBase>(bar).Where(button => button.IsVisible))
            {
                var left = button.TranslatePoint(new Point(), bar).X;
                var right = button.TranslatePoint(new Point(button.ActualWidth, 0), bar).X;
                Check(left >= -1 && right <= bar.ActualWidth + 1,
                    $"{name} button '{AutomationProperties.GetName(button)}' remains in bounds at minimum width");
            }
        }
    }

    private static void CheckEdgeNavigation(ViewerWindow window)
    {
        // 画像の左右に重ねる移動ボタンは、マウスが画像の外にあるときは隠れ、全体表示の領域を狭めない。
        foreach (var name in new[] { "PreviousImageOverlayButton", "NextImageOverlayButton" })
        {
            var button = NamedElement(window, name);
            Check(!button.IsVisible, $"{name} stays hidden while the pointer is outside the viewport");
            Check(!button.Focusable, $"{name} does not add a redundant Tab stop");
        }
        Check(window.ViewModel.HasMultipleImages, "fixture folder exposes multiple images for navigation controls");
        Check(NamedElement(window, "DropOverlay").Visibility == Visibility.Collapsed, "drop overlay is hidden outside drag and drop");
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void SaveVisual(Window window, string path)
    {
        var content = (FrameworkElement)window.Content;
        Check(content.ActualWidth > 0 && content.ActualHeight > 0, "screenshot visual has a completed layout");
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
            (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        Check(stream.Length > 0, "rendered PNG contains data");
    }

    private static void Near(double actual, double expected, string message)
        => Check(Math.Abs(actual - expected) <= Math.Max(0.00001, Math.Abs(expected) * 0.0001),
            $"{message}: expected {expected}, got {actual}");

    private static void NearRendered(double actual, double expected, string message)
        => Check(Math.Abs(actual - expected) <= 1, $"{message}: expected {expected}, got {actual}");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"UI check failed: {message}");
    }
}
