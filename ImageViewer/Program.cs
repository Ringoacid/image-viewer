using ImageViewer.Helpers;
using ImageViewer.Helpers.Resident;

namespace ImageViewer;

/// <summary>
/// アプリの入口です。WPF（App）を読み込む前に、常駐しているプロセスがあれば画像のパスを渡して終了します。
/// 起動に時間がかかるのは主に .NET と WPF の読み込みなので、常駐側へ渡すだけなら、それらを待たずに済みます。
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
#if STORE_BUILD
        // Store 版のサインイン時の起動（スタートアップ タスク）には引数がないため、起動の種類を見て常駐の起動として扱います。
        // 画像を開く起動には必ず引数があるので、引数がないときだけ調べます。
        if (args.Length == 0 && StoreStartupTask.WasLaunchedAtSignIn()) args = [ResidentProtocol.ResidentSwitch];
#endif
        if (ResidentProtocol.TryForward(args)) return 0;

        // 画像のデコードを、WPF とウィンドウの準備と並行して始めます。
        StartupImageDecode.Start(args);

        App.LaunchArguments = args;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
