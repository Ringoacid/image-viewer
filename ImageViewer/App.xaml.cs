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
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
#if !STORE_BUILD
        // 既定のアプリの変更は GitHub 版だけの機能です。Store 版では MSIX のマニフェストで形式を登録します。
        if (AssociationCommandLine.TryRun(e.Args, out int exitCode))
        {
            Shutdown(exitCode);
            return;
        }
#endif
        bool residentLaunch = e.Args.Length == 1 && e.Args[0].Equals(ResidentProtocol.ResidentSwitch, StringComparison.OrdinalIgnoreCase);
        var store = new ViewerSettingsStore();
        ViewerSettings settings;
        try { settings = store.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            settings = new ViewerSettings();
        }

        // 設定が常駐のときは、ウィンドウを閉じてもプロセスを残します。ほかのプロセスがすでに常駐している場合は、通常どおり起動します。
        bool canBeResident = ResidentService.Initialize(settings, Path.Combine(Path.GetDirectoryName(store.FilePath)!, "ocr"));

        // サインイン時の自動起動は、ウィンドウを開かず常駐するだけです。常駐を引き受けられないときは、何もせず終了します。
        if (residentLaunch)
        {
            if (!settings.ResidentMode || !canBeResident) Shutdown();
            return;
        }
        ResidentService.OpenViewer(e.Args.Length > 0 ? e.Args[0] : null);
    }
}
