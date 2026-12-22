using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ImageViewer.Helpers.Ocr;
using ImageViewer.Models;

namespace DemoRecorder;

/// <summary>
/// 録画する場面。docs/media/README.md の場面の表と、撮影リストの手順に対応します。
/// 手順は毎回同じ順番、同じ待ち時間で動かします。画像は samples のものだけを開きます。
/// </summary>
internal sealed record Scene(int Number, string Name, string Description, Func<SceneContext, Task> Run)
{
    public string FileName => $"{Number:D2}-{Name}";

    public static IReadOnlyList<Scene> All { get; } =
    [
        new(1, "animation", "アニメーションの再生、一時停止、コマ送り・コマ戻し、シーク", Animation),
        new(2, "quick-open", "大きな画像を開いて、元の解像度で拡大する", QuickOpen),
        new(3, "folder-browsing", "← → でフォルダーの画像を切り替える", FolderBrowsing),
        new(4, "ocr-select-copy", "文字を読み取り、選んでコピーする", OcrSelectCopy),
        new(5, "zoom-fullscreen", "拡大・移動、フルスクリーン、再生バーの出入り", ZoomFullScreen),
    ];

    // 1. アニメーションの再生 → 一時停止 → コマ送り・コマ戻し → シーク
    private static async Task Animation(SceneContext c)
    {
        using var demo = await c.CreateAsync([c.Sample("animation.gif")], startRecording: true);
        await Demo.WaitAsync(2200);
        await demo.PressAsync(Key.Space, "Space");
        await Demo.WaitAsync(1100);
        for (int i = 0; i < 3; i++)
        {
            await demo.RunAsync(demo.Vm.NextFrameCommand, "Ctrl + →");
            await Demo.WaitAsync(650);
        }
        for (int i = 0; i < 2; i++)
        {
            await demo.RunAsync(demo.Vm.PreviousFrameCommand, "Ctrl + ←");
            await Demo.WaitAsync(650);
        }
        await demo.Recorder.MoveCursorAsync(demo.SeekThumbCenter(), 700);
        demo.Recorder.Click();
        await Demo.WaitAsync(250);
        await demo.DragSeekAsync(0.82, 1500);
        await Demo.WaitAsync(400);
        await demo.DragSeekAsync(0.28, 1500);
        await Demo.WaitAsync(500);
        demo.Recorder.HideCursor();
        await demo.PressAsync(Key.Space, "Space");
        await Demo.WaitAsync(2200);
        await c.FinishAsync(demo);
    }

    // 2. ダブルクリックしてすぐ開く（エクスプローラーは映せないので、開いた直後から録画する）
    private static async Task QuickOpen(SceneContext c)
    {
        // 初めて開くときの準備（JIT など）は、録画の前に済ませます。常駐しているアプリの状態に近づけます。
        using (var warm = await c.CreateAsync([c.Sample(Path.Combine("large", "large-8000x6000.jpg"))], startRecording: false)) { }
        using var demo = await c.CreateAsync([c.Sample(Path.Combine("large", "large-8000x6000.jpg"))], waitForImage: false, startRecording: true);
        await demo.UntilAsync(() => demo.Window.IsLoaded && !demo.Vm.IsBusy && demo.Vm.HasImage, "画像を開けませんでした。");
        await Demo.WaitAsync(1800);
        demo.Recorder.ShowKey("Ctrl + ホイール");
        for (int i = 0; i < 16; i++)
        {
            demo.Viewer.ZoomIn();
            await demo.SettleAsync();
            await Demo.WaitAsync(110);
        }
        await Demo.WaitAsync(700);
        await demo.PressAsync(Key.D1, "1");   // 画像の 1 ピクセルを 1 DIP で表示する
        await Demo.WaitAsync(1700);
        await demo.PressAsync(Key.F, "F");
        await Demo.WaitAsync(1500);
        await c.FinishAsync(demo);
    }

    // 3. ← → でフォルダーの画像を切り替える
    private static async Task FolderBrowsing(SceneContext c)
    {
        using var demo = await c.CreateAsync([c.Sample(Path.Combine("folder", "01-あか.png"))], startRecording: true);
        await Demo.WaitAsync(1200);
        for (int i = 0; i < 5; i++) await Step(demo, Key.Right, "→");
        await Demo.WaitAsync(300);
        await Step(demo, Key.Right, "→");   // 最後の次は、最初へ戻る
        await Demo.WaitAsync(300);
        for (int i = 0; i < 2; i++) await Step(demo, Key.Left, "←");
        await Demo.WaitAsync(700);
        await c.FinishAsync(demo);

        static async Task Step(Demo demo, Key key, string label)
        {
            var previous = demo.Vm.CurrentImagePath ?? "";
            await demo.PressAsync(key, label);
            await demo.UntilLoadedAsync(previous);
            await Demo.WaitAsync(950);
        }
    }

    // 4. 文字を読み取り、選んでコピーする
    private static async Task OcrSelectCopy(SceneContext c)
    {
        using var demo = await c.CreateAsync([c.Sample(Path.Combine("ocr", "ocr-notice.png"))], startRecording: false);
        // 録画の前に一度認識して、モデルの読み込みを済ませておきます（録画では、認識の待ち時間を映しません）。
        await demo.PressAsync(Key.T, "T");
        await demo.UntilAsync(() => demo.Vm.HasOcrResult, "文字を認識できませんでした。");
        await demo.PressAsync(Key.T, "T");
        await demo.UntilAsync(() => !demo.Vm.IsOcrPanelOpen, "文字認識のパネルを閉じられませんでした。");
        await Demo.WaitAsync(300);

        demo.Recorder.Start();
        demo.Recorder.ShowCursor(new Point(700, 650));
        await Demo.WaitAsync(1300);
        await demo.PressAsync(Key.T, "T");
        await demo.Recorder.SkipAsync(() => demo.UntilAsync(() => demo.Vm.HasOcrResult, "文字を認識できませんでした。"));
        await Demo.WaitAsync(1500);

        var lines = demo.Vm.OcrResult!.Lines;
        var hours = lines.First(l => l.Text.Contains("12月29日") || l.Text.Contains("29日"));
        var closed = lines.First(l => l.Text.Contains("定休"));

        // 1 行をドラッグして選ぶ
        var (from, to) = LineEnds(hours);
        await demo.Recorder.MoveCursorAsync(ToCanvas(demo, from), 800);
        demo.Recorder.SetPressed(true);
        demo.Viewer.BeginTextSelection(from, 1, captureMouse: false);
        const int steps = 36;
        for (int i = 1; i <= steps; i++)
        {
            var point = new Point(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps);
            demo.Viewer.ExtendTextSelection(point);
            demo.Recorder.ShowCursor(ToCanvas(demo, point));
            await Task.Delay(32);
        }
        demo.Viewer.EndTextSelection();
        demo.Recorder.SetPressed(false);
        await demo.SettleAsync();
        await Demo.WaitAsync(1100);

        // 別の行をダブルクリックして、行全体を選ぶ
        var (closedFrom, closedTo) = LineEnds(closed);
        var middle = new Point((closedFrom.X + closedTo.X) / 2, (closedFrom.Y + closedTo.Y) / 2);
        await demo.Recorder.MoveCursorAsync(ToCanvas(demo, middle), 800);
        demo.Recorder.Click();
        await Demo.WaitAsync(180);
        demo.Recorder.Click();
        demo.Viewer.BeginTextSelection(middle, 2, captureMouse: false);
        await demo.SettleAsync();
        await Demo.WaitAsync(1100);

        // 選択範囲の横に出る「コピー」を押す
        await demo.Recorder.MoveCursorAsync(demo.CenterOf(demo.Viewer.copySelectionButton), 800);
        demo.Recorder.Click();
        await Demo.WaitAsync(200);
        demo.Viewer.copySelectionButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await demo.SettleAsync();
        if (string.IsNullOrEmpty(demo.CopiedText)) throw new InvalidOperationException("選択した文字をコピーできませんでした。");
        await Demo.WaitAsync(2000);
        await c.FinishAsync(demo);

        // 画像のピクセル座標で、行の左端と右端の中央を返します。
        static (Point From, Point To) LineEnds(OcrTextLine line)
        {
            var quad = OcrTextLayout.RangeQuad(line, 0, line.GlyphCount);
            Point Mid(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
            var left = Mid(quad[0], quad[3]);
            var right = Mid(quad[1], quad[2]);
            // 先頭の文字の前（行の内側）から始めます。
            return (new Point(left.X + 2, left.Y), new Point(right.X - 2, right.Y));
        }

        // 画像のピクセル座標を、録画の画面の座標にします。
        static Point ToCanvas(Demo demo, Point imagePoint)
            => demo.Scale(demo.Viewer.textLayer.TranslatePoint(imagePoint, demo.Content));
    }

    // 5. 拡大・移動、フルスクリーン、再生バーの出入り
    private static async Task ZoomFullScreen(SceneContext c)
    {
        using var demo = await c.CreateAsync([c.Sample(Path.Combine("large", "large-8000x6000.jpg"))], startRecording: true);
        await Demo.WaitAsync(1100);
        await demo.PressAsync(Key.D1, "1");
        await Demo.WaitAsync(900);

        // 右ボタンを押したままドラッグして、画像を動かします。
        var scroll = Demo.Descendants<ScrollViewer>(demo.Viewer).First();
        double startX = scroll.HorizontalOffset, startY = scroll.VerticalOffset;
        double endX = startX + 2600, endY = startY + 1500;
        demo.Recorder.ShowKey("右ドラッグ");
        await demo.Recorder.MoveCursorAsync(new Point(820, 470), 500);
        demo.Recorder.SetPressed(true);
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            double t = Math.Min(started.ElapsedMilliseconds / 1800.0, 1);
            double e = t * t * (3 - 2 * t);
            scroll.ScrollToHorizontalOffset(startX + (endX - startX) * e);
            scroll.ScrollToVerticalOffset(startY + (endY - startY) * e);
            demo.Recorder.ShowCursor(new Point(820 - 420 * e, 470 - 230 * e));
            if (t >= 1) break;
            await Task.Delay(16);
        }
        demo.Recorder.SetPressed(false);
        await Demo.WaitAsync(900);
        demo.Recorder.HideCursor();
        await demo.PressAsync(Key.F, "F");
        await Demo.WaitAsync(1100);

        // アニメーションを開いて、全画面にします（ファイルを開く間は録画から外します）。
        await demo.Recorder.SkipAsync(async () =>
        {
            await demo.Vm.OpenPathAsync(c.Sample("animation.gif"));
            await demo.UntilAsync(() => demo.Vm.HasAnimation && demo.Vm.IsPlaying, "アニメーションを開けませんでした。");
        });
        await Demo.WaitAsync(1200);
        await demo.EnterFullScreenAsync();
        await Demo.WaitAsync(3000);     // 再生バーが出て、操作を止めて 2 秒後に隠れる
        await demo.PressAsync(Key.Space, "Space");   // 操作すると、また出る
        await Demo.WaitAsync(3000);
        await demo.PressAsync(Key.Escape, "Esc");
        await Demo.WaitAsync(900);
        await c.FinishAsync(demo);
    }
}

/// <summary>場面から使う、入出力の場所と後片づけ。</summary>
internal sealed class SceneContext(string samples, string settingsDirectory, string outputDirectory, Scene scene, string frameRoot, string ffmpeg)
{
    public string Sample(string relative) => Path.Combine(samples, relative);

    public Task<Demo> CreateAsync(string[] args, bool waitForImage = true, bool startRecording = false)
        => Demo.CreateAsync(settingsDirectory, Path.Combine(frameRoot, scene.FileName), args, waitForImage, startRecording);

    /// <summary>録画を止めて、コマを MP4 にまとめます（WebP への変換は convert-to-webp.ps1）。</summary>
    public async Task FinishAsync(Demo demo)
    {
        var list = await demo.Recorder.StopAsync();
        var output = Path.Combine(outputDirectory, scene.FileName + ".mp4");
        Directory.CreateDirectory(outputDirectory);
        await Encoder.ToMp4Async(ffmpeg, list, output);
        Console.WriteLine($"  {scene.FileName}.mp4: {demo.Recorder.FrameCount} コマ、{demo.Recorder.Elapsed.TotalSeconds:0.0} 秒");
    }
}
