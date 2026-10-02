using ImageViewer.ViewModels.Windows;
using ImageViewer.Helpers;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.ComponentModel;

namespace ImageViewer.Views.Windows;

public partial class ViewerWindow : Window
{
    private readonly string[] startupArgs;
    private readonly DispatcherTimer cursorTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Rect windowedBounds;
    private WindowStyle windowedStyle;
    private ResizeMode windowedResizeMode;
    private WindowState windowedState;
    private bool windowedTopmost;
    private double windowedMinWidth, windowedMinHeight;
    private Cursor? windowedCursor;

    private static readonly DependencyPropertyKey IsFullScreenPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsFullScreen), typeof(bool), typeof(ViewerWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty IsFullScreenProperty = IsFullScreenPropertyKey.DependencyProperty;
    public bool IsFullScreen => (bool)GetValue(IsFullScreenProperty);
    private static readonly DependencyPropertyKey IsFullScreenPlaybackControlsVisiblePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsFullScreenPlaybackControlsVisible), typeof(bool), typeof(ViewerWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty IsFullScreenPlaybackControlsVisibleProperty = IsFullScreenPlaybackControlsVisiblePropertyKey.DependencyProperty;
    public bool IsFullScreenPlaybackControlsVisible => (bool)GetValue(IsFullScreenPlaybackControlsVisibleProperty);
    public ViewerViewModel ViewModel { get; }
    public ViewerWindow(string[] args, ViewerSettingsStore? settingsStore = null)
    {
        startupArgs = args;
        ViewModel = new ViewerViewModel(settingsStore);
        DataContext = ViewModel;
        InitializeComponent();
        _ = new ViewerThemeController(this, ViewModel);
        // パン操作で処理済みになったマウスイベントも受け取ります。
        AddHandler(Mouse.MouseMoveEvent, new MouseEventHandler(Window_MouseMove), handledEventsToo: true);
        AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler((_, _) => RestartCursorTimer()), handledEventsToo: true);
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, _) => RestartCursorTimer()), handledEventsToo: true);
        cursorTimer.Tick += (_, _) =>
        {
            if (!IsFullScreen) cursorTimer.Stop();
            else if (Mouse.RightButton == MouseButtonState.Released && Mouse.LeftButton == MouseButtonState.Released)
            {
                if (ViewModel.HasAnimation && (AnimationControlsBar.IsMouseOver || AnimationControlsBar.IsKeyboardFocusWithin)) return;
                cursorTimer.Stop();
                SetValue(IsFullScreenPlaybackControlsVisiblePropertyKey, false);
                SetCurrentValue(CursorProperty, Cursors.None);
            }
        };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.InitializeAsync(startupArgs);
        ImageViewer.Focus();
    }
    private void Window_Closed(object sender, EventArgs e)
    {
        cursorTimer.Stop();
        ViewModel.Close();
    }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 全画面でバーが隠れていても、Tab で再生コントロールへ移れます。
        if (IsFullScreen && ViewModel.HasAnimation) RestartCursorTimer();
        if (e.Key == Key.OemPlus && Keyboard.Modifiers == ModifierKeys.Shift && ViewModel.HasImage)
        {
            ImageViewer.ZoomIn();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.F11)
        {
            if (!e.IsRepeat) ToggleFullScreen();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && IsFullScreen)
        {
            ExitFullScreen();
            e.Handled = true;
            return;
        }
        if (ViewModel.HasAnimation)
        {
            // ボタン上の Space は、フォーカス中のボタンを実行する標準操作を優先します。
            if (e.Key == Key.Space && Keyboard.FocusedElement is not ButtonBase)
            {
                if (!e.IsRepeat && ViewModel.TogglePlaybackCommand.CanExecute(null)) ViewModel.TogglePlaybackCommand.Execute(null);
                RestartCursorTimer();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Home && !AnimationSeekSlider.IsKeyboardFocusWithin)
            {
                if (ViewModel.StopAnimationCommand.CanExecute(null)) ViewModel.StopAnimationCommand.Execute(null);
                RestartCursorTimer();
                e.Handled = true;
                return;
            }
            // スライダーの矢印・Home・End キーは再生位置の調整に使います。
            if (AnimationSeekSlider.IsKeyboardFocusWithin && e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            {
                RestartCursorTimer();
                return;
            }
        }
        var command = e.Key switch
        {
            Key.Left => ViewModel.PreviousImageCommand,
            Key.Right => ViewModel.NextImageCommand,
            _ => null
        };
        if (command is not null)
        {
            if (command.CanExecute(null)) command.Execute(null);
            // ScrollViewerやボタンの既定の左右キー操作に渡しません。
            e.Handled = true;
            return;
        }
        if (!ViewModel.HasImage) return;
        switch (e.Key)
        {
            case Key.Add:
            case Key.OemPlus: ImageViewer.ZoomIn(); break;
            case Key.Subtract:
            case Key.OemMinus: ImageViewer.ZoomOut(); break;
            case Key.F: ImageViewer.FitToWindow(); break;
            case Key.D1:
            case Key.NumPad1: ImageViewer.ActualSize(); break;
            default: return;
        }
        e.Handled = true;
    }
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ImageViewer.ZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ImageViewer.ZoomOut();
    private void Fit_Click(object sender, RoutedEventArgs e) => ImageViewer.FitToWindow();
    private void ActualSize_Click(object sender, RoutedEventArgs e) => ImageViewer.ActualSize();
    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();
    private void AnimationSeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 同じ位置からドラッグを始めても、その時点で再生を止めます。
        if (ViewModel.IsPlaying && ViewModel.TogglePlaybackCommand.CanExecute(null)) ViewModel.TogglePlaybackCommand.Execute(null);
        RestartCursorTimer();
    }

    public void ToggleFullScreen()
    {
        if (IsFullScreen) { ExitFullScreen(); return; }
        try
        {
            var monitorBounds = FullScreenMonitor.GetBounds(this);
            windowedBounds = RestoreBounds;
            windowedStyle = WindowStyle;
            windowedResizeMode = ResizeMode;
            windowedState = WindowState;
            windowedTopmost = Topmost;
            windowedMinWidth = MinWidth;
            windowedMinHeight = MinHeight;
            windowedCursor = Cursor;
            SetValue(IsFullScreenPropertyKey, true);
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            MinWidth = MinHeight = 0;
            Topmost = IsActive || windowedTopmost;
            FullScreenMonitor.Apply(this, monitorBounds);
            ImageViewer.Focus();
            RestartCursorTimer();
        }
        catch (Win32Exception ex)
        {
            if (IsFullScreen) ExitFullScreen();
            ViewModel.StatusMessage = $"全画面表示に切り替えられませんでした。 {ex.Message}";
        }
    }

    private void ExitFullScreen()
    {
        if (!IsFullScreen) return;
        cursorTimer.Stop();
        SetValue(IsFullScreenPlaybackControlsVisiblePropertyKey, false);
        SetCurrentValue(CursorProperty, windowedCursor);
        SetValue(IsFullScreenPropertyKey, false);
        WindowState = WindowState.Normal;
        Topmost = windowedTopmost;
        WindowStyle = windowedStyle;
        ResizeMode = windowedResizeMode;
        MinWidth = windowedMinWidth;
        MinHeight = windowedMinHeight;
        Left = windowedBounds.Left;
        Top = windowedBounds.Top;
        Width = windowedBounds.Width;
        Height = windowedBounds.Height;
        WindowState = windowedState;
        ImageViewer.Focus();
    }

    private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // 画像の上に重ねた移動ボタンの連続クリックでは、全画面を切り替えません。
        if (e.ClickCount == 2 && ViewModel.HasImage && !IsInsideButton(e.OriginalSource))
        {
            ToggleFullScreen();
            e.Handled = true;
        }
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
        => RestartCursorTimer();

    private void RestartCursorTimer()
    {
        if (!IsFullScreen) return;
        SetValue(IsFullScreenPlaybackControlsVisiblePropertyKey, true);
        SetCurrentValue(CursorProperty, windowedCursor);
        cursorTimer.Stop();
        cursorTimer.Start();
    }
    private void Window_Activated(object sender, EventArgs e)
    {
        if (IsFullScreen) Topmost = true;
    }
    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (IsFullScreen) Topmost = windowedTopmost;
    }
    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        new ViewerSettingsWindow(ViewModel) { Owner = this }.ShowDialog();
        ImageViewer.Focus();
    }
    private static bool IsInsideButton(object source)
    {
        for (var node = source as DependencyObject; node is not null;
             node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is ButtonBase) return true;
        }
        return false;
    }
    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !ViewModel.IsBusy && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = e.Effects == DragDropEffects.Copy ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }
    // 子要素の間を移動したときも DragLeave が発生しますが、直後の DragOver で再表示されます。
    private void Window_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;
    private async void Window_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        DropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            await ViewModel.OpenPathAsync(paths[0]);
        ImageViewer.Focus();
    }
}
