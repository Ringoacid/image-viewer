using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security;
using System.Windows;
using System.Windows.Threading;
using ImageViewer.Helpers.Ocr;
using ImageViewer.Models;
using ImageViewer.Views.Windows;
using Microsoft.Win32;

namespace ImageViewer.Helpers.Resident;

/// <summary>
/// アプリを常駐させます。ウィンドウをすべて閉じてもプロセスを残し、通知領域のアイコンと名前付きパイプで次の起動要求を待ちます。
/// 画像を開く要求が来たら、新しいウィンドウを作って表示します。ウィンドウを閉じるたびに画像やデコーダーなどはすべて解放し、
/// ガベージコレクションとワーキングセットの縮小で、待機中のメモリを減らします。
/// 常駐は設定でオン・オフを切り替えます。オフのときは、これまでと同じく最後のウィンドウを閉じるとプロセスが終了します。
/// </summary>
public static class ResidentService
{
    private const string AutostartValueName = "ImageViewer";
    private static readonly TimeSpan TrimDelay = TimeSpan.FromSeconds(1.5);

    private static bool isInitialized;
    private static bool startupUpdateCheckScheduled;
    private static Mutex? ownerMutex;
    private static ResidentProtocol.Server? server;
    private static TrayIcon? tray;
    private static DispatcherTimer? trimTimer;
    private static string ocrRootDirectory = "";
    private static OcrModelKind ocrModel;

    /// <summary>自動起動の登録先。検証では、実際のレジストリを変更しないよう一時のキーへ差し替えます。</summary>
    internal static string AutostartKeyPath { get; set; } = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>検証用。自動起動に登録する実行ファイルのパスを差し替えます。</summary>
    internal static string? ExecutablePathOverride { get; set; }

    /// <summary>このプロセスが常駐しているかどうか。</summary>
    public static bool IsResident => ownerMutex is not null;

    /// <summary>
    /// アプリの起動時に一度だけ呼びます。設定が常駐ならこのプロセスが常駐を引き受けます。
    /// すでに別のプロセスが常駐している場合は false を返します。
    /// </summary>
    internal static bool Initialize(ViewerSettings settings, string ocrRoot)
    {
        isInitialized = true;
        ocrRootDirectory = ocrRoot;
        Application.Current.Exit += (_, _) => Shutdown();
        ApplySettings(settings, changedByUser: false);
        return !settings.ResidentMode || IsResident;
    }

    /// <summary>設定の変更を、実行中のプロセスへ反映します。</summary>
    /// <param name="changedByUser">利用者が設定画面で切り替えたとき true。このときだけ自動起動の登録を変更します。</param>
    public static void ApplySettings(ViewerSettings settings, bool changedByUser)
    {
        if (!isInitialized) return;
        ocrModel = Enum.IsDefined(settings.OcrModel) ? settings.OcrModel : OcrModelKind.Small;
        SetResident(settings.ResidentMode);
        if (changedByUser) SetAutostart(settings.ResidentMode);

        // PP-OCR のモデルを保持する設定は、常駐とは別に効きます。ただし先読みは、常駐中だけ行います。
        OcrEngineCache.Shared.Enabled = settings.KeepOcrModelLoaded;
        if (settings.KeepOcrModelLoaded && IsResident) PreloadOcrModel();
    }

    private static void SetResident(bool resident)
    {
        var app = Application.Current;
        if (resident && ownerMutex is null)
        {
            var mutex = new Mutex(true, ResidentProtocol.MutexName, out bool created);
            if (!created)
            {
                // すでに別のプロセスが常駐しています。
                mutex.Dispose();
                return;
            }
            ownerMutex = mutex;
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            server = new ResidentProtocol.Server(request =>
            {
                // 画像のデコードは、UI スレッドでウィンドウを作るのと並行して始めます。
                if (request.OpenWindow && !string.IsNullOrEmpty(request.Path)) StartupImageDecode.Start([request.Path]);
                app.Dispatcher.BeginInvoke(() => HandleRequest(request));
            });
            server.Start();
            tray = new TrayIcon($"{AppInfo.DisplayName}（常駐中）");
            tray.OpenRequested += () => OpenViewer(null);
            tray.ExitRequested += () => app.Shutdown();
            ScheduleTrim();
        }
        else if (!resident && ownerMutex is not null)
        {
            StopResident();
            app.ShutdownMode = ShutdownMode.OnLastWindowClose;
            // ウィンドウが 1 つもなければ、常駐を止めた時点でプロセスを終了します。
            if (!app.Windows.OfType<ViewerWindow>().Any()) app.Shutdown();
        }
    }

    private static void StopResident()
    {
        trimTimer?.Stop();
        tray?.Dispose();
        tray = null;
        server?.Dispose();
        server = null;
        ownerMutex?.Dispose();
        ownerMutex = null;
    }

    private static void HandleRequest(ResidentRequest request)
    {
        if (request.OpenWindow) OpenViewer(request.Path);
    }

    /// <summary>ビューアーのウィンドウを新しく開きます。画像を指定しないときは、通常の起動と同じ画面を開きます。</summary>
    internal static ViewerWindow OpenViewer(string? path)
    {
        // 常駐中に何度も画像を開くたびに外部へ問い合わせないよう、起動時の自動更新確認はプロセス内で最初の 1 回だけにします。
        bool checkForUpdates = !startupUpdateCheckScheduled;
        startupUpdateCheckScheduled = true;
        var window = new ViewerWindow(string.IsNullOrEmpty(path) ? [] : [path], enableStartupUpdateCheck: checkForUpdates);
        window.Closed += (_, _) => { if (IsResident) ScheduleTrim(); };
        window.Show();
        BringToFront(window);
        return window;
    }

    private static void BringToFront(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        // 常駐しているプロセスが前面に出られない場合に備え、一瞬だけ最前面にして前面へ持ってきます。
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    private static void ScheduleTrim()
    {
        trimTimer ??= CreateTrimTimer();
        trimTimer.Stop();
        trimTimer.Start();
    }

    private static DispatcherTimer CreateTrimTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TrimDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            // 開いているウィンドウがあるときは縮めません。すべて閉じた後の待機中だけ、メモリを返します。
            if (IsResident && !Application.Current.Windows.OfType<ViewerWindow>().Any()) TrimMemory();
        };
        return timer;
    }

    /// <summary>マネージドヒープを回収・圧縮し、使われていないページを OS へ返します。</summary>
    public static void TrimMemory()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        using var process = Process.GetCurrentProcess();
        K32EmptyWorkingSet(process.Handle);
    }

    private static void PreloadOcrModel()
    {
        // VRAM へ読み込めるのは PP-OCR だけです。PaddleOCR-VL は別プロセスで実行するため対象外です。
        if (ocrModel == OcrModelKind.PaddleOcrVl16Q4 || string.IsNullOrEmpty(ocrRootDirectory)) return;
        var package = new OcrPackage(ocrRootDirectory, model: ocrModel);
        if (!package.IsInstalled) return;
        _ = OcrEngineCache.Shared.PreloadAsync(package.InstallDirectory, () => PaddleOcrEngine.Create(package));
    }

    /// <summary>サインイン時に、ウィンドウを開かず常駐だけで起動するよう登録します。</summary>
    internal static void SetAutostart(bool enable)
    {
#if STORE_BUILD
        // Store 版（MSIX）では HKCU への書き込みが仮想化され、Run に登録しても効かないため、スタートアップ タスクを使います。
        _ = SetStoreStartupTaskAsync(enable);
        return;
#else
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(AutostartKeyPath);
            if (enable)
            {
                // dotnet run など、ImageViewer.exe 以外から起動したときは登録しません。
                string? path = ExecutablePathOverride ?? Environment.ProcessPath;
                if (path is null || !Path.GetFileName(path).Equals("ImageViewer.exe", StringComparison.OrdinalIgnoreCase)) return;
                key.SetValue(AutostartValueName, $"\"{path}\" {ResidentProtocol.ResidentSwitch}");
            }
            else
            {
                key.DeleteValue(AutostartValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException)
        {
            // 自動起動を登録できなくても、常駐そのものは使えます。
        }
#endif
    }

#if STORE_BUILD
    /// <summary>
    /// スタートアップ タスクを切り替えます。利用者が Windows の設定で無効にしていて、アプリから有効にできないときは、
    /// Windows の設定の「スタートアップ」を開くかどうかを尋ねます。
    /// </summary>
    private static async Task SetStoreStartupTaskAsync(bool enable)
    {
        Windows.ApplicationModel.StartupTaskState state;
        try { state = await StoreStartupTask.SetEnabledAsync(enable); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            // 自動起動を有効にできなくても、常駐そのものは使えます。
            return;
        }
        if (!enable || state is Windows.ApplicationModel.StartupTaskState.Enabled or Windows.ApplicationModel.StartupTaskState.EnabledByPolicy) return;

        string message = state == Windows.ApplicationModel.StartupTaskState.DisabledByPolicy
            ? "サインイン時の起動は、組織のポリシーで止められています。常駐は、アプリを起動したときから使えます。"
            : "サインイン時に常駐させるには、Windows の設定の「スタートアップ」で、" + AppInfo.DisplayName + "をオンにしてください。\n\n今、Windows の設定を開きますか？";
        var buttons = state == Windows.ApplicationModel.StartupTaskState.DisabledByPolicy ? MessageBoxButton.OK : MessageBoxButton.YesNo;
        if (MessageBox.Show(message, AppInfo.DisplayName, buttons, MessageBoxImage.Information) == MessageBoxResult.Yes)
        {
            try { Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true }); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }
    }
#endif

    /// <summary>自動起動が登録されているかどうか。</summary>
    internal static bool IsAutostartRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(AutostartKeyPath);
        return key?.GetValue(AutostartValueName) is string;
    }

    private static void Shutdown()
    {
        StopResident();
        OcrEngineCache.Shared.Clear();
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(IntPtr process);
}
