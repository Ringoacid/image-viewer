using ImageViewer.ViewModels.Windows;
using ImageViewer.Helpers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.ComponentModel;

namespace ImageViewer.Views.Windows;

public partial class ViewerWindow : Window
{
    private readonly string[] startupArgs;
    private readonly bool enableStartupUpdateCheck;
    private readonly DispatcherTimer cursorTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private Rect windowedBounds;
    private WindowStyle windowedStyle;
    private ResizeMode windowedResizeMode;
    private WindowState windowedState;
    private bool windowedTopmost;
    private double windowedMinWidth, windowedMinHeight;
    private Cursor? windowedCursor;
    private bool isSyncingTextSelection;
    // 最後に操作として扱ったポインターの画面上の位置と、再生バーを隠さない理由になる直近の操作。
    private Point? lastPointerPosition;
    private bool pointerMovedOverControls;
    private bool keyboardIsLastInput;
    // 再生バーのつまみへキーボードで移ったか。マウスで操作してフォーカスが移った場合は、←/→ を画像の切り替えに使います。
    private bool seekSliderFocusedByKeyboard;

    private static readonly DependencyPropertyKey IsFullScreenPropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsFullScreen), typeof(bool), typeof(ViewerWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty IsFullScreenProperty = IsFullScreenPropertyKey.DependencyProperty;
    public bool IsFullScreen => (bool)GetValue(IsFullScreenProperty);
    private static readonly DependencyPropertyKey IsFullScreenPlaybackControlsVisiblePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(IsFullScreenPlaybackControlsVisible), typeof(bool), typeof(ViewerWindow), new PropertyMetadata(false));
    public static readonly DependencyProperty IsFullScreenPlaybackControlsVisibleProperty = IsFullScreenPlaybackControlsVisiblePropertyKey.DependencyProperty;
    public bool IsFullScreenPlaybackControlsVisible => (bool)GetValue(IsFullScreenPlaybackControlsVisibleProperty);
    public ViewerViewModel ViewModel { get; }
    public ViewerWindow(string[] args, ViewerSettingsStore? settingsStore = null, bool enableStartupUpdateCheck = false)
        : this(args, new ViewerViewModel(settingsStore), enableStartupUpdateCheck)
    { }

    internal ViewerWindow(string[] args, ViewerViewModel viewModel, bool enableStartupUpdateCheck = false)
    {
        startupArgs = args;
        this.enableStartupUpdateCheck = enableStartupUpdateCheck;
        ViewModel = viewModel;
        // 確認、ごみ箱、「プログラムから開く」のダイアログを、このウィンドウの前面に表示します。
        ViewModel.GetOwnerHandle = () => new WindowInteropHelper(this).Handle;
        ViewModel.ConfirmDeletion = name => MessageBox.Show(this, ViewerViewModel.DeletionQuestion(name), AppInfo.DisplayName,
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes) == MessageBoxResult.Yes;
        ViewModel.Update.RequestShutdown = ShutdownForUpdate;
        DataContext = ViewModel;
        InitializeComponent();
        _ = new ViewerThemeController(this, ViewModel);
        ImageViewer.TextSelectionChanged += ImageViewer_TextSelectionChanged;
        // パン操作で処理済みになったマウスイベントも受け取ります。
        AddHandler(Mouse.MouseMoveEvent, new MouseEventHandler(Window_MouseMove), handledEventsToo: true);
        AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler((_, _) => RestartCursorTimer()), handledEventsToo: true);
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, _) => RestartCursorTimer()), handledEventsToo: true);
        AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => keyboardIsLastInput = false), handledEventsToo: true);
        AnimationSeekSlider.GotKeyboardFocus += (_, _) => seekSliderFocusedByKeyboard = keyboardIsLastInput;
        cursorTimer.Tick += (_, _) =>
        {
            if (!IsFullScreen) cursorTimer.Stop();
            else if (Mouse.RightButton == MouseButtonState.Released && Mouse.LeftButton == MouseButtonState.Released)
            {
                // 利用者がポインターを再生バーまで動かしたときと、キーボードでバーへ移ったときは表示を続けます。
                // バーが止まったカーソルの下に現れた場合や、ボタンをクリックしてフォーカスが残った場合は隠します。
                if (ViewModel.HasAnimation
                    && ((pointerMovedOverControls && AnimationControlsBar.IsMouseOver)
                        || (keyboardIsLastInput && AnimationControlsBar.IsKeyboardFocusWithin))) return;
                cursorTimer.Stop();
                pointerMovedOverControls = false;
                SetValue(IsFullScreenPlaybackControlsVisiblePropertyKey, false);
                SetCurrentValue(CursorProperty, Cursors.None);
            }
        };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.InitializeAsync(startupArgs);
        ImageViewer.Focus();
        if (enableStartupUpdateCheck)
            _ = ViewModel.Update.CheckForUpdatesOnStartupAsync();
    }

    private void ShutdownForUpdate()
    {
        foreach (Window owned in OwnedWindows.Cast<Window>().ToArray())
            owned.Close();
        Close();
        // 常駐モードでは ShutdownMode が OnExplicitShutdown になるため、実アプリ起動時は明示的に終了して常駐を解除します。
        if (Application.Current is App app)
            app.Shutdown();
    }
    private void Window_Closed(object sender, EventArgs e)
    {
        cursorTimer.Stop();
        ViewModel.Close();
    }
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        keyboardIsLastInput = true;
        // 全画面でバーが隠れていても、Tab で再生コントロールへ移れます。
        if (IsFullScreen && ViewModel.HasAnimation) RestartCursorTimer();
        // 画像の上で選択した文字は、Ctrl＋C でコピーし、Ctrl＋A ですべて選択します。
        // 文字を選択していないときの Ctrl＋C は、表示中の画像をコピーします。
        if (Keyboard.Modifiers == ModifierKeys.Control && Keyboard.FocusedElement is not TextBoxBase)
        {
            if (e.Key == Key.C && ImageViewer.HasTextSelection)
            {
                ViewModel.CopyTextCommand.Execute(ImageViewer.SelectedText);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.C && ViewModel.HasImage)
            {
                if (!e.IsRepeat && ViewModel.CopyImageCommand.CanExecute(null)) ViewModel.CopyImageCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.A && ImageViewer.HasTextRegions)
            {
                ImageViewer.SelectAllText();
                e.Handled = true;
                return;
            }
        }
        if (e.Key == Key.OemPlus && Keyboard.Modifiers == ModifierKeys.Shift && ViewModel.HasImage)
        {
            ImageViewer.ZoomIn();
            e.Handled = true;
            return;
        }
        // Shift＋←/→ は、再生バーのつまみにフォーカスがあるかどうかにかかわらず、再生位置を 1 秒動かします。
        if ((e.Key is Key.Left or Key.Right) && Keyboard.Modifiers == ModifierKeys.Shift && ViewModel.HasAnimation
            && Keyboard.FocusedElement is not TextBoxBase)
        {
            var seek = e.Key == Key.Left ? ViewModel.SeekBackwardCommand : ViewModel.SeekForwardCommand;
            if (seek.CanExecute(null)) seek.Execute(null);
            RestartCursorTimer();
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
        if (e.Key == Key.Escape && ImageViewer.HasTextSelection && Keyboard.FocusedElement is not TextBoxBase)
        {
            ImageViewer.ClearTextSelection();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && ViewModel.IsOcrPanelOpen)
        {
            ViewModel.CloseOcrPanelCommand.Execute(null);
            ImageViewer.Focus();
            e.Handled = true;
            return;
        }
        // 認識した文字の欄では、矢印キーや Home などを文字の選択に使います。
        if (Keyboard.FocusedElement is TextBoxBase) return;
        if (ViewModel.HasAnimation)
        {
            bool sliderUsesKeys = AnimationSeekSlider.IsKeyboardFocusWithin && seekSliderFocusedByKeyboard;
            // ボタン上の Space は、フォーカス中のボタンを実行する標準操作を優先します。
            if (e.Key == Key.Space && Keyboard.FocusedElement is not ButtonBase)
            {
                if (!e.IsRepeat && ViewModel.TogglePlaybackCommand.CanExecute(null)) ViewModel.TogglePlaybackCommand.Execute(null);
                RestartCursorTimer();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Home && !sliderUsesKeys)
            {
                if (ViewModel.StopAnimationCommand.CanExecute(null)) ViewModel.StopAnimationCommand.Execute(null);
                RestartCursorTimer();
                e.Handled = true;
                return;
            }
            // Tab で移ったスライダーでは、矢印・Home・End キーを再生位置の調整に使います。
            if (sliderUsesKeys && e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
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
            case Key.T:
                if (e.IsRepeat) break;
                if (ViewModel.IsOcrPanelOpen) ViewModel.CloseOcrPanelCommand.Execute(null);
                else if (ViewModel.RecognizeTextCommand.CanExecute(null)) ViewModel.RecognizeTextCommand.Execute(null);
                break;
            // 押し続けたときの繰り返しでは、回転や削除を重ねて実行しません。
            case Key.R: ExecuteOnce(ViewModel.RotateClockwiseCommand, e); break;
            case Key.L: ExecuteOnce(ViewModel.RotateCounterclockwiseCommand, e); break;
            case Key.H: ExecuteOnce(ViewModel.FlipHorizontalCommand, e); break;
            case Key.V: ExecuteOnce(ViewModel.FlipVerticalCommand, e); break;
            case Key.Delete: ExecuteOnce(ViewModel.DeleteImageCommand, e); break;
            default: return;
        }
        e.Handled = true;
    }

    private static void ExecuteOnce(ICommand command, KeyEventArgs e)
    {
        if (!e.IsRepeat && command.CanExecute(null)) command.Execute(null);
    }

    private void ImageViewer_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // 画像がないときは、すべて使えない項目のメニューを開きません。
        if (!ViewModel.HasImage) e.Handled = true;
    }

    private void MoreActions_Click(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)FindResource("ImageContextMenu");
        menu.PlacementTarget = MoreActionsButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ImageViewer.ZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ImageViewer.ZoomOut();
    private void Fit_Click(object sender, RoutedEventArgs e) => ImageViewer.FitToWindow();
    private void ActualSize_Click(object sender, RoutedEventArgs e) => ImageViewer.ActualSize();
    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullScreen();
    private void AnimationSeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // キーボードで移った後にマウスで操作した場合も、←/→ を画像の切り替えに戻します。
        seekSliderFocusedByKeyboard = false;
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
            // 全画面へ切り替えたときのカーソルの位置を基準にし、切り替えによる見かけの移動では表示を延ばしません。
            lastPointerPosition = PointToScreen(Mouse.GetPosition(this));
            pointerMovedOverControls = false;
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
        // 画像の上に重ねた移動ボタンと、選択できる文字の上での連続クリックでは、全画面を切り替えません。
        if (e.ClickCount == 2 && ViewModel.HasImage && !IsInsideButton(e.OriginalSource)
            && !ImageViewer.HitTestText(e.GetPosition(ImageViewer)))
        {
            ToggleFullScreen();
            e.Handled = true;
        }
    }

    private void ImageViewer_TextSelectionChanged(object? sender, EventArgs e)
    {
        // ドラッグ中は欄を更新せず、選択が決まってから一度だけ反映します。
        if (isSyncingTextSelection || ImageViewer.IsSelectingText) return;
        isSyncingTextSelection = true;
        try
        {
            var range = ImageViewer.SelectedTextRange;
            bool valid = range is { } selected && selected.Start + selected.Length <= RecognizedTextBox.Text.Length;
            ShowSelectionInRecognizedTextBox(valid ? range!.Value.Start : RecognizedTextBox.SelectionStart,
                valid ? range!.Value.Length : 0);
        }
        finally { isSyncingTextSelection = false; }
    }

    /// <summary>
    /// 欄の選択範囲を変えます。WPF はフォーカスのない欄で変えた選択範囲を描かないため、
    /// 欄にフォーカスを移して選択し、描画が終わってから元の要素へフォーカスを戻します。
    /// </summary>
    private void ShowSelectionInRecognizedTextBox(int start, int length)
    {
        var previous = Keyboard.FocusedElement;
        bool moved = RecognizedTextBox.IsVisible && !RecognizedTextBox.IsKeyboardFocusWithin && RecognizedTextBox.Focus();
        RecognizedTextBox.Select(start, length);
        // 長い結果でも、選択した位置が欄に見えるようにします。
        int lineIndex = RecognizedTextBox.GetLineIndexFromCharacterIndex(start);
        if (length > 0 && lineIndex >= 0) RecognizedTextBox.ScrollToLine(lineIndex);
        if (!moved) return;
        Dispatcher.InvokeAsync(() =>
        {
            // その間に利用者がフォーカスを移した場合は、そのままにします。
            if (!RecognizedTextBox.IsKeyboardFocused) return;
            if (previous is not null && !ReferenceEquals(previous, RecognizedTextBox)) previous.Focus();
            else ImageViewer.Focus();
        }, DispatcherPriority.Background);
    }

    private void RecognizedTextBox_SelectionChanged(object sender, RoutedEventArgs e)
    {
        // 利用者が欄の中で選択したときだけ、画像の上にも反映します。
        if (isSyncingTextSelection || !RecognizedTextBox.IsKeyboardFocusWithin) return;
        isSyncingTextSelection = true;
        try { ImageViewer.SelectTextRange(RecognizedTextBox.SelectionStart, RecognizedTextBox.SelectionLength); }
        finally { isSyncingTextSelection = false; }
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        // 再生バーの表示・非表示などでカーソルの下の要素が変わると、WPF はマウスを動かしていなくても
        // MouseMove を発生させます。これを操作と扱うと、止まったカーソルの下でバーが表示と非表示を繰り返すため、
        // 画面上の位置が変わったときだけ操作として扱います。
        var position = PointToScreen(e.GetPosition(this));
        if (position == lastPointerPosition) return;
        lastPointerPosition = position;
        pointerMovedOverControls = AnimationControlsBar.IsMouseOver;
        RestartCursorTimer();
    }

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
        ViewModel.RefreshSettings();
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
