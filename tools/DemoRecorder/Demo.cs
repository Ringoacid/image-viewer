using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using ImageViewer.Helpers;
using ImageViewer.Models;
using ImageViewer.ViewModels.Windows;
using ImageViewer.Views.UserControls;
using ImageViewer.Views.Windows;

namespace DemoRecorder;

/// <summary>
/// 録画 1 本分の舞台。アプリ本体のウィンドウ（ViewerWindow）を、画面の外の位置に作って動かします。
/// 設定は一時フォルダーのものを使うので、利用者の設定、クリップボード、ごみ箱には触れません。
/// </summary>
internal sealed class Demo : IDisposable
{
    public ViewerWindow Window { get; }
    public ViewerViewModel Vm => Window.ViewModel;
    public ViewerImage Viewer => Window.ImageViewer;
    public Slider Seek => Window.AnimationSeekSlider;
    public FrameworkElement Content => (FrameworkElement)Window.Content;
    public FrameRecorder Recorder { get; }
    public string? CopiedText { get; private set; }

    private Demo(ViewerWindow window, FrameRecorder recorder)
    {
        Window = window;
        Recorder = recorder;
    }

    /// <summary>
    /// ウィンドウを作って表示します。startupArgs の画像は、実アプリを画像の関連付けから起動したときと同じく、
    /// ウィンドウの Loaded で開きます。waitForImage が false なら、読み込みの終わりを待たずに戻ります。
    /// </summary>
    public static async Task<Demo> CreateAsync(string settingsDirectory, string frameDirectory, string[] startupArgs,
        bool waitForImage = true, bool startRecording = false)
    {
        // 設定は毎回つくり直し、明るいテーマに固定します（実行する PC の設定で見た目が変わらないように）。
        Directory.CreateDirectory(settingsDirectory);
        var store = new ViewerSettingsStore(Path.Combine(settingsDirectory, "settings.json"));
        store.Save(new ViewerSettings { Theme = ThemePreference.Light, CheckForUpdatesOnStartup = false });

        var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();

        var vm = new ViewerViewModel(store);
        // フォルダーの切り替えは、エクスプローラーの窓ではなくファイル名の順にします（毎回同じ順になります）。
        vm.ReadExplorerOrder = (_, _) => Task.FromResult<ExplorerViewItems?>(null);
        // コピーは、クリップボードへ送らずに内容だけ覚えます。
        Demo? demo = null;
        vm.SetClipboardTextAction = text => { if (demo is not null) demo.CopiedText = text; };

        var window = new ViewerWindow(startupArgs, vm)
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = FrameRecorder.CanvasWidth + 16,
            Height = FrameRecorder.CanvasHeight + 39,
        };
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 200;
        window.Top = SystemParameters.VirtualScreenTop - window.Height - 200;

        var recorder = new FrameRecorder(window, frameDirectory);
        demo = new Demo(window, recorder);
        window.Show();
        MakeClickThrough(window);
        // 中身がちょうど 1280×720 になるように、枠の分を直します。
        for (int i = 0; i < 2; i++)
        {
            window.UpdateLayout();
            var content = demo.Content;
            window.Width += FrameRecorder.CanvasWidth - content.ActualWidth;
            window.Height += FrameRecorder.CanvasHeight - content.ActualHeight;
        }
        window.UpdateLayout();
        // 画像の読み込みを待たない場面（読み込みの様子から映す）は、ここから録画します。
        // 読み込みを待つ場面は、画像が出てから録画を始めます（読み込み中の空の画面を映しません）。
        bool waits = waitForImage && startupArgs.Length > 0;
        if (startRecording && !waits) recorder.Start();
        if (waits)
            await demo.UntilAsync(() => window.IsLoaded && !demo.Vm.IsBusy && demo.Vm.HasImage, "画像を開けませんでした。");
        else
            await demo.SettleAsync();
        if (startRecording && waits) recorder.Start();
        return demo;
    }

    // ---- 待つ ----

    public static Task WaitAsync(int milliseconds) => Task.Delay(milliseconds);

    public async Task UntilAsync(Func<bool> condition, string failure, int timeoutMilliseconds = 30000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.ElapsedMilliseconds > timeoutMilliseconds) throw new TimeoutException(failure);
            await Task.Delay(10);
        }
        await SettleAsync();
    }

    /// <summary>画面の更新（バインディングとレイアウト）が終わるまで待ちます。</summary>
    public async Task SettleAsync()
    {
        await Window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Window.UpdateLayout();
        await Window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    // ---- 操作 ----

    /// <summary>キーを押します。ウィンドウのキー処理に直接渡し、押したキーを画面に表示します。</summary>
    public async Task PressAsync(Key key, string label)
    {
        Recorder.ShowKey(label);
        var source = PresentationSource.FromVisual(Window) ?? throw new InvalidOperationException("ウィンドウの入力元がありません。");
        var args = new KeyEventArgs(InputManager.Current.PrimaryKeyboardDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        Window.RaiseEvent(args);
        if (!args.Handled) throw new InvalidOperationException($"{label} をウィンドウが処理しませんでした。");
        await SettleAsync();
    }

    /// <summary>Ctrl の組み合わせなど、キーの割り当てが実行するコマンドを呼びます。押したキーは画面に表示します。</summary>
    public async Task RunAsync(ICommand command, string label)
    {
        Recorder.ShowKey(label);
        if (!command.CanExecute(null)) throw new InvalidOperationException($"{label} の操作は、いまは実行できません。");
        command.Execute(null);
        await SettleAsync();
    }

    /// <summary>画像の切り替えなど、読み込みを伴う操作のあと、表示が変わるまで待ちます。</summary>
    public async Task UntilLoadedAsync(string previousPath)
    {
        await UntilAsync(() => Vm.CurrentImagePath != previousPath && !Vm.IsBusy && Vm.HasImage, "画像の切り替えが終わりませんでした。");
    }

    // ---- 位置 ----

    /// <summary>要素の中心を、録画の画面（1280×720）の座標で返します。</summary>
    public Point CenterOf(FrameworkElement element)
    {
        Window.UpdateLayout();
        var center = new Point(element.ActualWidth / 2, element.ActualHeight / 2);
        var point = element.TranslatePoint(center, Content);
        return Scale(point);
    }

    public Point Scale(Point contentPoint)
    {
        double scale = Math.Min(FrameRecorder.CanvasWidth / Content.ActualWidth, FrameRecorder.CanvasHeight / Content.ActualHeight);
        return new Point(
            (FrameRecorder.CanvasWidth - Content.ActualWidth * scale) / 2 + contentPoint.X * scale,
            (FrameRecorder.CanvasHeight - Content.ActualHeight * scale) / 2 + contentPoint.Y * scale);
    }

    /// <summary>シークバーのつまみの中心。</summary>
    public Point SeekThumbCenter()
    {
        Window.UpdateLayout();
        var thumb = Descendants<Thumb>(Seek).FirstOrDefault();
        return thumb is not null ? CenterOf(thumb) : CenterOf(Seek);
    }

    /// <summary>
    /// つまみをつかんで、割合 to（0〜1）の位置までドラッグします。カーソルがつまみについていくように描きます。
    /// from を省くと、いまの位置からです。
    /// </summary>
    public async Task DragSeekAsync(double to, int milliseconds)
    {
        Recorder.SetPressed(true);
        double from = Seek.Maximum <= 0 ? 0 : Seek.Value / Seek.Maximum;
        var started = Stopwatch.StartNew();
        while (true)
        {
            double t = Math.Min(started.ElapsedMilliseconds / (double)milliseconds, 1);
            double e = t * t * (3 - 2 * t);
            Seek.Value = (from + (to - from) * e) * Seek.Maximum;
            Window.UpdateLayout();
            Recorder.ShowCursor(SeekThumbCenter());
            if (t >= 1) break;
            await Task.Delay(16);
        }
        Recorder.SetPressed(false);
    }

    // ---- 全画面 ----

    /// <summary>
    /// F11 と同じ全画面にします。全画面はモニターいっぱいに広がるので、切り替えた直後に画面の外の元の位置へ戻します。
    /// 全画面の表示（タイトルバーなしで、再生バーが重なる配置）は保たれます。
    /// </summary>
    public async Task EnterFullScreenAsync()
    {
        Window.Opacity = 0;
        await PressAsync(Key.F11, "F11");
        var dpi = VisualTreeHelper.GetDpi(Window);
        FullScreenMonitor.Apply(Window, new FullScreenMonitor.Bounds
        {
            Left = (int)(SystemParameters.VirtualScreenLeft * dpi.DpiScaleX) - 4000,
            Top = (int)(SystemParameters.VirtualScreenTop * dpi.DpiScaleY) - 2500,
            Right = (int)(SystemParameters.VirtualScreenLeft * dpi.DpiScaleX) - 4000 + (int)(FrameRecorder.CanvasWidth * dpi.DpiScaleX),
            Bottom = (int)(SystemParameters.VirtualScreenTop * dpi.DpiScaleY) - 2500 + (int)(FrameRecorder.CanvasHeight * dpi.DpiScaleY),
        });
        await SettleAsync();
    }

    public static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }

    public void Dispose()
    {
        Window.Opacity = 1;
        Window.Close();
    }

    // ---- ウィンドウをクリックの通り抜ける状態にする ----

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLong(IntPtr window, int index, IntPtr value);

    /// <summary>
    /// 録画中のウィンドウは画面の外にありますが、全画面などで万一かかっても、利用者のクリックや操作を受けないようにします。
    /// </summary>
    private static void MakeClickThrough(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var style = GetWindowLong(handle, GwlExStyle).ToInt64();
        SetWindowLong(handle, GwlExStyle, (IntPtr)(style | WsExTransparent | WsExToolWindow | WsExNoActivate));
    }
}
