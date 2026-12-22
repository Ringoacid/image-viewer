using System.IO;
using System.Windows.Threading;
using ImageViewer.Models;
using ImageViewer.ViewModels;

namespace DemoRecorder;

/// <summary>
/// README のアニメーション WebP の元になる MP4 を、画面を録画せずに作ります。
///
///   DemoRecorder --samples DIR --work DIR [--out DIR] [--scenes 1,3] [--ffmpeg PATH]
///
/// 普段は docs/media/record-demos.ps1 から呼びます（サンプル画像の作成と、WebP への変換も行います）。
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        int exitCode = 1;
        dispatcher.BeginInvoke(new Action(async () =>
        {
            try { exitCode = await RunAsync(args); }
            catch (Exception ex) { Console.Error.WriteLine($"失敗しました: {ex}"); }
            finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        }));
        Dispatcher.Run();
        return exitCode;
    }

    private static async Task<int> RunAsync(string[] args)
    {
        string? samples = null, work = null, output = null, ffmpeg = null;
        var selected = new HashSet<int>();
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} の値がありません。");
            switch (args[i])
            {
                case "--samples": samples = Value(); break;
                case "--work": work = Value(); break;
                case "--out": output = Value(); break;
                case "--ffmpeg": ffmpeg = Value(); break;
                case "--scenes": foreach (var n in Value().Split(',', StringSplitOptions.RemoveEmptyEntries)) selected.Add(int.Parse(n)); break;
                default: throw new ArgumentException($"知らない引数です: {args[i]}");
            }
        }
        if (samples is null || work is null)
            throw new ArgumentException("使い方: DemoRecorder --samples <サンプル画像のフォルダー> --work <作業フォルダー> [--out <MP4 の出力先>] [--scenes 1,2] [--ffmpeg <ffmpeg.exe>]");
        samples = Path.GetFullPath(samples);
        work = Path.GetFullPath(work);
        output = Path.GetFullPath(output ?? Path.Combine(work, "recordings"));
        ffmpeg ??= FindFfmpeg();

        // 設定、文字認識のモデル、コマは、作業フォルダーの中だけに置きます（利用者の設定には触れません）。
        var settingsDirectory = Path.Combine(work, "settings");
        var frameRoot = Path.Combine(work, "frames");
        var scenes = Scene.All.Where(s => selected.Count == 0 || selected.Contains(s.Number)).ToList();
        if (scenes.Count == 0) throw new ArgumentException("該当する場面がありません。");

        if (scenes.Any(s => s.Number == 4)) await EnsureOcrModelAsync(settingsDirectory);

        foreach (var scene in scenes)
        {
            Console.WriteLine($"[{scene.Number}] {scene.Description}");
            await scene.Run(new SceneContext(samples, settingsDirectory, output, scene, frameRoot, ffmpeg));
        }
        Console.WriteLine($"MP4 を書きました: {output}");
        return 0;
    }

    /// <summary>文字認識のモデルを、録画の前に取得しておきます（作業フォルダーの settings\ocr に置き、次回からは取得しません）。</summary>
    private static async Task EnsureOcrModelAsync(string settingsDirectory)
    {
        var ocr = new OcrViewModel(Path.Combine(settingsDirectory, "ocr"), model: OcrModelKind.Small);
        if (ocr.IsInstalled) return;
        Console.WriteLine("文字認識のモデル（PP-OCRv6 small、約 47 MB）を取得します…");
        ocr.DownloadCommand.Execute(null);
        while (ocr.IsDownloading) await Task.Delay(200);
        if (!ocr.IsInstalled) throw new InvalidOperationException($"文字認識のモデルを取得できませんでした。{ocr.StatusMessage}");
    }

    private static string FindFfmpeg()
    {
        const string local = @"C:\ffmpeg-master-latest-win64-gpl-shared\bin\ffmpeg.exe";
        if (File.Exists(local)) return local;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim(), "ffmpeg.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("ffmpeg.exe が見つかりません。--ffmpeg で場所を指定してください。");
    }
}
