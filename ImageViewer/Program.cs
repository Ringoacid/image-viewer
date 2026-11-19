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
        if (ResidentProtocol.TryForward(args)) return 0;

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
