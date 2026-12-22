using ImageViewer.Helpers;
using ImageViewer.Helpers.Resident;
using ImageViewer.Helpers.Update;
using System.IO;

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
        args = ResolveRelativePath(args);
        LeaveLaunchDirectory();
#if !STORE_BUILD
        // ポータブル版の更新が途中で止まっていたら、ほかの部品を読み込む前に元へ戻します。
        if (InterruptedUpdate.TryRestore(AppContext.BaseDirectory, args, AppUpdateService.DefaultStartProcess)) return 0;
#endif
        if (ResidentProtocol.TryForward(args)) return 0;

        // 画像のデコードを、WPF とウィンドウの準備と並行して始めます。
        StartupImageDecode.Start(args);

        App.LaunchArguments = args;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    /// <summary>
    /// 画像の相対パスを、起動した側の作業フォルダーを基準にしたフルパスへ直します。<see cref="LeaveLaunchDirectory"/> より先に呼びます。
    /// 「--」で始まる引数と、パスとして解釈できない引数は変えません。
    /// </summary>
    internal static string[] ResolveRelativePath(string[] args)
    {
        if (args.Length == 0 || string.IsNullOrWhiteSpace(args[0]) || args[0].StartsWith("--", StringComparison.Ordinal)) return args;
        try { return [Path.GetFullPath(args[0]), .. args[1..]]; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return args; }
    }

    /// <summary>
    /// 作業フォルダーを、起動した側のフォルダー（多くは開いた画像のあるフォルダー）からアプリのフォルダーへ移します。
    /// 表示中や常駐中に、画像のフォルダーを使用中のままにしません（使用中のフォルダーは、名前の変更や削除ができません）。
    /// </summary>
    internal static void LeaveLaunchDirectory()
    {
        try { Environment.CurrentDirectory = AppContext.BaseDirectory; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
