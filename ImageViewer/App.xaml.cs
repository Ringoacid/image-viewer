using System.IO;
using System.Windows;

using ImageViewer.Helpers;
#if !STORE_BUILD
using ImageViewer.Helpers.Associations;
#endif
using ImageViewer.Helpers.Resident;
using ImageViewer.Models;

namespace ImageViewer;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    /// <summary>Program.Main が受け取った引数。Store 版のサインイン時の起動では、常駐の引数に置き換えています。</summary>
    internal static string[]? LaunchArguments { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string[] args = LaunchArguments ?? e.Args;
#if !STORE_BUILD
        // 既定のアプリの変更は GitHub 版だけの機能です。Store 版では MSIX のマニフェストで形式を登録します。
        if (AssociationCommandLine.TryRun(args, out int exitCode))
        {
            Shutdown(exitCode);
            return;
        }
#endif
        bool residentLaunch = args.Length == 1 && args[0].Equals(ResidentProtocol.ResidentSwitch, StringComparison.OrdinalIgnoreCase);
        var store = new ViewerSettingsStore();
        ViewerSettings settings;
        try { settings = store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            settings = new ViewerSettings();
        }

        // 閉じたウィンドウの回転の保存は背景で続け、プロセスを終了する前に待ちます。
        PendingOrientationSaves.ContinueInBackground = true;

        // 設定が常駐のときは、ウィンドウを閉じてもプロセスを残します。ほかのプロセスがすでに常駐している場合は、通常どおり起動します。
        bool canBeResident = ResidentService.Initialize(settings, Path.Combine(Path.GetDirectoryName(store.FilePath)!, "ocr"));

        // ResidentService の終了処理の後に待ちます。待っている間に届いた起動要求を、終了するプロセスが受け取らないようにするためです。
        Exit += (_, _) => PendingOrientationSaves.WaitForExit(TimeSpan.FromMinutes(10));

        // サインイン時の自動起動は、ウィンドウを開かず常駐するだけです。常駐を引き受けられないときは、何もせず終了します。
        if (residentLaunch)
        {
            if (!settings.ResidentMode || !canBeResident) Shutdown();
            return;
        }
        ResidentService.OpenViewer(args.Length > 0 ? args[0] : null);
    }
}
