using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageViewer.Helpers;
using ImageViewer.Helpers.Ocr;
using ImageViewer.Models;
using ImageViewer.ViewModels;
using ImageViewer.Views.UserControls;
using ImageViewer.Views.Windows;

namespace ViewerChecks;

/// <summary>
/// 文字認識の追加ファイルの取得・削除と、未インストール時の画面を確認します。
/// 取得元は差し替えたハンドラーで再現し、ネットワークには接続しません。
/// </summary>
internal static class OcrChecks
{
    private const string EntryName = "bin/x64-win/runtime.dll";

    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return Case("OCR files are fetched by range, verified, and reused", RangeInstallAsync);
        yield return Case("OCR rejects changed files and servers without range support", RejectionAsync);
        yield return Case("OCR uninstall defers files in use and removes stale folders", UninstallAsync);
        yield return Case("OCR input composites transparent pixels over white", ConversionAsync);
        yield return Case("OCR panel offers the download without contacting the network", PanelAsync);
        yield return Case("OCR text layout maps glyphs, ranges, and text offsets", LayoutAsync);
        yield return Case("OCR text on the image is selected by click, drag, and the panel", SelectionAsync);
        yield return Case("OCR models keep small files and PaddleOCR-VL output is parsed", ModelsAsync);
    }

    private static (string Name, Func<Task> Run) Case(string name, Func<OcrFixture, Task> run)
        => (name, async () =>
        {
            var fixture = new OcrFixture();
            try
            {
                await run(fixture);
                fixture.Cleanup();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{ex.Message} OCR artifacts: {fixture.RootDirectory}", ex);
            }
        });

    private static async Task RangeInstallAsync(OcrFixture fixture)
    {
        var server = fixture.CreateServer();
        var package = fixture.CreatePackage(server);
        Check(!package.IsInstalled && !Directory.Exists(package.RootDirectory), "a new package has no files and no folder");

        var reports = new List<OcrDownloadProgress>();
        await package.InstallAsync(new SynchronousProgress(reports.Add), CancellationToken.None);
        Check(package.IsInstalled, "a complete download marks the package as installed");
        Check(File.ReadAllBytes(Path.Combine(package.InstallDirectory, "runtime.dll")).SequenceEqual(fixture.Runtime),
            "the requested ZIP entry is extracted unchanged");
        Check(File.ReadAllBytes(Path.Combine(package.InstallDirectory, "model.onnx")).SequenceEqual(fixture.Model),
            "the plain model file is saved unchanged");
        Check(server.ArchiveBytesServed < fixture.Archive.Length / 2,
            $"only the ZIP directory and entry are downloaded ({server.ArchiveBytesServed:N0} of {fixture.Archive.Length:N0} bytes)");
        Check(reports.Count > 2 && reports[^1].DownloadedBytes == reports[^1].TotalBytes
            && reports.Zip(reports.Skip(1)).All(pair => pair.First.DownloadedBytes <= pair.Second.DownloadedBytes),
            "progress increases monotonically to the total");
        Check(!Directory.EnumerateFiles(package.InstallDirectory, "*.tmp").Any(), "no temporary files remain");

        int requests = server.Requests;
        await package.InstallAsync(null, CancellationToken.None);
        Check(server.Requests == requests, "verified files are reused without another download");
    }

    private static async Task RejectionAsync(OcrFixture fixture)
    {
        var changed = fixture.CreateServer();
        var package = fixture.CreatePackage(changed, modelHash: new string('0', 64));
        await ExpectAsync<InvalidDataException>(() => package.InstallAsync(null, CancellationToken.None), "a changed file is rejected");
        Check(!package.IsInstalled, "a rejected file does not mark the package as installed");
        Check(!File.Exists(Path.Combine(package.InstallDirectory, "model.onnx"))
            && !Directory.EnumerateFiles(package.InstallDirectory, "*.tmp").Any(), "a rejected file is not left on disk");

        var noRange = fixture.CreateServer(supportsRange: false);
        var second = fixture.CreatePackage(noRange, root: Path.Combine(fixture.RootDirectory, "no-range"));
        await ExpectAsync<NotSupportedException>(() => second.InstallAsync(null, CancellationToken.None),
            "a server that ignores Range is not used to download the whole package");
        Check(!second.IsInstalled, "a failed range request does not mark the package as installed");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var third = fixture.CreatePackage(fixture.CreateServer(), root: Path.Combine(fixture.RootDirectory, "cancelled"));
        await ExpectAsync<OperationCanceledException>(() => third.InstallAsync(null, cancellation.Token), "cancellation stops the download");
        Check(!third.IsInstalled, "a cancelled download is not installed");
    }

    private static async Task UninstallAsync(OcrFixture fixture)
    {
        var server = fixture.CreateServer();
        var package = fixture.CreatePackage(server);
        await package.InstallAsync(null, CancellationToken.None);
        var obsolete = Path.Combine(package.RootDirectory, "ppocrv5-old");
        Directory.CreateDirectory(obsolete);
        File.WriteAllText(Path.Combine(obsolete, "old.onnx"), "old");
        string oldDownload = Path.Combine(package.InstallDirectory, "partial.tmp"), oldInput = Path.Combine(package.InstallDirectory, "ocr-input-old.png");
        string newDownload = Path.Combine(package.InstallDirectory, "running.tmp"), newInput = Path.Combine(package.InstallDirectory, "ocr-input-new.png");
        foreach (string file in new[] { oldDownload, oldInput, newDownload, newInput }) File.WriteAllText(file, "partial");
        foreach (string file in new[] { oldDownload, oldInput }) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        package.RemoveObsoleteFiles();
        Check(!Directory.Exists(obsolete) && package.IsInstalled, "startup cleanup removes only other versions");
        Check(!File.Exists(oldDownload) && !File.Exists(oldInput), "startup cleanup removes interrupted downloads and leftover images");
        Check(File.Exists(newDownload) && File.Exists(newInput), "startup cleanup keeps the files another window is using");

        // 読み込み済みの DLL を再現するため、削除を許可せずにファイルを開いたままにします。
        using (new FileStream(Path.Combine(package.InstallDirectory, "runtime.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Check(!package.Uninstall(), "uninstall reports files that are still in use");
            Check(!package.IsInstalled, "uninstall marks the package as removed even when a file is in use");
            await package.InstallAsync(null, CancellationToken.None);
            Check(package.IsInstalled, "a locked but verified file can be reused by a new download");
            Check(!package.Uninstall(), "the second uninstall also waits for the file in use");
        }
        Check(Directory.Exists(package.InstallDirectory), "files in use remain until the next startup");
        fixture.CreatePackage(server).RemoveObsoleteFiles();
        Check(!Directory.Exists(package.InstallDirectory), "the next startup removes the deferred folder");

        await package.InstallAsync(null, CancellationToken.None);
        Check(package.Uninstall() && !Directory.Exists(package.InstallDirectory), "uninstall removes unused files immediately");
    }

    private static Task ConversionAsync(OcrFixture fixture)
    {
        // 透明な黒、半透明の黒、不透明な赤。
        byte[] pixels = [0, 0, 0, 0, 0, 0, 0, 128, 0, 0, 255, 255];
        var bitmap = BitmapSource.Create(3, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 12);
        bitmap.Freeze();
        using var bgr = OcrViewModel.ToBgrMat(bitmap);
        Check(bgr.Width == 3 && bgr.Height == 1 && bgr.Type() == OpenCvSharp.MatType.CV_8UC3, "the OCR input is an 8-bit BGR image");
        var transparent = bgr.At<OpenCvSharp.Vec3b>(0, 0);
        var half = bgr.At<OpenCvSharp.Vec3b>(0, 1);
        var red = bgr.At<OpenCvSharp.Vec3b>(0, 2);
        Check(transparent is { Item0: 255, Item1: 255, Item2: 255 }, "transparent pixels become white");
        Check(half.Item0 is >= 126 and <= 128 && half.Item0 == half.Item1 && half.Item1 == half.Item2, "half-transparent black becomes gray");
        Check(red is { Item0: 0, Item1: 0, Item2: 255 }, "opaque pixels keep their color in BGR order");
        return Task.CompletedTask;
    }

    private static async Task PanelAsync(OcrFixture fixture)
    {
        EnsureApplication();
        var store = new ViewerSettingsStore(Path.Combine(fixture.RootDirectory, "settings.json"));
        var ocrRoot = Path.Combine(fixture.RootDirectory, "ocr");
        var window = new ViewerWindow([fixture.ImagePath], store);
        PrepareWindow(window);
        try
        {
            window.Show();
            await WaitAsync(() => window.IsLoaded && window.ViewModel.HasImage && !window.ViewModel.IsBusy, "OCR viewer did not load");
            var vm = window.ViewModel;
            Check(!vm.Ocr.IsInstalled && vm.Ocr.InstallDirectory.StartsWith(ocrRoot, StringComparison.OrdinalIgnoreCase),
                "OCR files are stored next to the settings file and start uninstalled");
            var panel = (FrameworkElement)window.FindName("OcrPanel");
            Check(!panel.IsVisible, "the OCR panel is closed at startup");

            RaiseKey(window, Key.T);
            await LayoutAsync(window);
            Check(vm.IsOcrPanelOpen && panel.IsVisible, "T opens the OCR panel");
            Check(((FrameworkElement)window.FindName("OcrDownloadPrompt")).IsVisible
                && ((FrameworkElement)window.FindName("OcrDownloadButton")).IsVisible, "an uninstalled panel offers the download");
            Check(!((FrameworkElement)window.FindName("RecognizedTextBox")).IsVisible, "no recognition result is shown before installation");
            Check(!Directory.Exists(ocrRoot), "opening the panel does not download or create OCR files");
            var viewport = (FrameworkElement)window.FindName("ImageViewport");
            Check(viewport.ActualWidth + panel.ActualWidth <= ((FrameworkElement)window.FindName("ViewerBody")).ActualWidth + 1,
                "the panel sits beside the image instead of covering it");

            RaiseKey(window, Key.Escape);
            await LayoutAsync(window);
            Check(!vm.IsOcrPanelOpen && !panel.IsVisible, "Escape closes the OCR panel");

            var settings = new ViewerSettingsWindow(vm) { Owner = window };
            PrepareWindow(settings);
            try
            {
                settings.Show();
                await WaitAsync(() => settings.IsLoaded, "settings did not load");
                await LayoutAsync(settings);
                Check(((TextBlock)settings.FindName("OcrSummaryText")).Text == "インストールされていません",
                    "settings show that OCR is not installed");
                Check(((FrameworkElement)settings.FindName("OcrInstallButton")).IsVisible
                    && !((FrameworkElement)settings.FindName("OcrUninstallButton")).IsVisible,
                    "settings offer download but not removal before installation");
            }
            finally { settings.Close(); }
            Check(!Directory.Exists(ocrRoot), "showing settings does not download OCR files");
        }
        finally { window.Close(); }
    }

    private static Task LayoutAsync(OcrFixture fixture)
    {
        var horizontal = Line("abcd", (10, 10), (110, 10), (110, 30), (10, 30));
        // 縦書きの行は上から下へ読みます。2 文字目はサロゲートペアです。
        var vertical = new OcrTextLine("x\U00020BB7y", 1, [new(200, 0), new(220, 0), new(220, 100), new(200, 100)], true,
            [1 / 6.0, 0.5, 5 / 6.0], [0, 1, 3, 4]);
        OcrTextLine[] lines = [horizontal, vertical];

        Check(OcrTextLayout.GlyphAt(horizontal, new Point(35, 20)) == 1 && OcrTextLayout.GlyphAt(horizontal, new Point(5, 20)) == 0
            && OcrTextLayout.GlyphAt(horizontal, new Point(500, 25)) == 4, "a point maps to the boundary before the nearest glyph center");
        Check(OcrTextLayout.GlyphAt(vertical, new Point(210, 60)) == 2, "vertical lines are read from top to bottom");
        CheckQuad(OcrTextLayout.RangeQuad(horizontal, 1, 3), [new(35, 10), new(85, 10), new(85, 30), new(35, 30)],
            "a horizontal range spans the midpoints between glyph centers");
        CheckQuad(OcrTextLayout.RangeQuad(vertical, 0, 1), [new(200, 0), new(220, 0), new(220, 100 / 3.0), new(200, 100 / 3.0)],
            "a vertical range spans from the top edge downward");
        Check(OcrTextLayout.DistanceTo(horizontal, new Point(50, 20)) == 0
            && Math.Abs(OcrTextLayout.DistanceTo(horizontal, new Point(50, 35)) - 5) < 1e-9,
            "the distance is zero inside a line and measured to the nearest edge outside");
        Check(OcrTextLayout.LineAt(lines, new Point(50, 33), 4) == 0 && OcrTextLayout.LineAt(lines, new Point(170, 50), 4) is null
            && OcrTextLayout.NearestLine(lines, new Point(170, 50)) == 1, "hit testing uses a margin and falls back to the nearest line");

        var separator = Environment.NewLine;
        string joined = new OcrResult(lines, 300, 120, "CPU", TimeSpan.Zero).Text;
        Check(OcrTextLayout.GetText(lines, new(0, 2), new(1, 2)) == "cd" + separator + "x\U00020BB7"
            && OcrTextLayout.GetText(lines, new(1, 2), new(0, 2)) == "cd" + separator + "x\U00020BB7",
            "a selection across lines joins the parts with the same line break as the panel");
        for (int line = 0; line < lines.Length; line++)
        {
            for (int glyph = 0; glyph <= lines[line].GlyphCount; glyph++)
            {
                var position = new OcrTextPosition(line, glyph);
                int offset = OcrTextLayout.TextOffset(lines, position);
                Check(OcrTextLayout.PositionAt(lines, offset) == position, $"text offset {offset} maps back to {position}");
                Check(OcrTextLayout.GetText(lines, new(0, 0), position) == joined[..offset], $"text before {position} matches the panel text");
            }
        }
        Check(OcrTextLayout.PositionAt(lines, 4 + separator.Length + 2) == new OcrTextPosition(1, 1),
            "an offset inside a surrogate pair stays before that glyph");
        OcrTextLine Column(string text, double right, double top)
            => new(text, 1, [new(right - 20, top), new(right, top), new(right, top + 80), new(right - 20, top + 80)], true,
                Enumerable.Range(0, text.Length).Select(i => (i + 0.5) / text.Length).ToArray(), Enumerable.Range(0, text.Length + 1).ToArray());
        var ordered = PaddleOcrEngine.OrderVerticalLines([Column("左列", 100, 0), Column("右下", 304, 100), Column("右上", 300, 0), Column("中央", 200, 0)]);
        Check(string.Join(",", ordered.Select(line => line.Text)) == "右上,右下,中央,左列",
            "vertical text is ordered from the right column, top to bottom within a column");
        Check(PaddleOcrEngine.OrderVerticalLines([horizontal, vertical, Line("zz", (0, 50), (9, 50), (9, 60), (0, 60))])[0] == horizontal,
            "pages that are mostly horizontal keep the detection order");
        Check(PaddleOcrEngine.OrderVerticalLines([horizontal, Column("1", 300, 0), Column("2", 250, 0), Column("3", 200, 0)])[0] == horizontal,
            "tall single-glyph lines such as digits do not turn a horizontal page into vertical order");

        Check(OcrTextLayout.SelectionQuads(lines, new(0, 3), new(1, 1)).Count() == 2
            && !OcrTextLayout.SelectionQuads(lines, new(0, 4), new(1, 0)).Any(), "only lines with selected glyphs are highlighted");
        return Task.CompletedTask;
    }

    private static Task ModelsAsync(OcrFixture fixture)
    {
        // small は 1.5 以前と同じフォルダーとファイル名を使い、導入済みの利用者が取得し直さずに済むようにします。
        var small = new OcrPackage(fixture.RootDirectory, model: OcrModelKind.Small);
        Check(small.VersionName == "ppocrv6-small_ort-1.24.4-dml"
            && Path.GetFileName(small.DetectionModelPath) == "PP-OCRv6_det_small.onnx"
            && Path.GetFileName(small.RecognitionModelPath) == "PP-OCRv6_rec_small.onnx",
            "PP-OCRv6 small keeps the folder and file names of earlier versions");
        var folders = Enum.GetValues<OcrModelKind>().Select(model => new OcrPackage(fixture.RootDirectory, model: model).VersionName);
        Check(folders.Distinct(StringComparer.OrdinalIgnoreCase).Count() == Enum.GetValues<OcrModelKind>().Length,
            "every model is stored in its own folder");
        Check(OcrModelOption.All.Select(option => option.Kind).Order().SequenceEqual(Enum.GetValues<OcrModelKind>().Order()),
            "every model has an option");
        Check(OcrModelOption.All.Where(option => option.Badge is not null).Select(option => option.Kind).SequenceEqual([OcrModelKind.Tiny])
            && OcrModelOption.All.All(option => !option.Name.Contains('（')),
            "only tiny carries a label, and option names stay short");
        Check(OcrPackage.GetInstalledBytes(OcrModelKind.PaddleOcrVl16Q4) > OcrPackage.GetDownloadBytes(OcrModelKind.PaddleOcrVl16Q4)
            && OcrPackage.GetDownloadBytes(OcrModelKind.Tiny) < OcrPackage.GetDownloadBytes(OcrModelKind.Small),
            "sizes count the extracted llama.cpp files instead of the archive");
        Check(OcrViewModel.FormatSize(47_000_000) == "約 47 MB" && OcrViewModel.FormatSize(1_250_000_000) == "約 1.3 GB",
            "sizes switch to GB above 1000 MB");

        const string output = "build      : b12503\r\nLoaded media from 'C:\\image.png'\r\n\r\n> OCR:\r\n画像の文字\r\nOCR: 画像の中の見出し\r\n\r\n\r\nExiting...\r\n";
        Check(PaddleOcrVl16Engine.ExtractText(output) == "画像の文字\nOCR: 画像の中の見出し",
            "PaddleOCR-VL output keeps text that itself contains the prompt and drops the exit message");
        Check(PaddleOcrVl16Engine.ExtractText("> OCR:\n途中まで") == "途中まで" && PaddleOcrVl16Engine.ExtractText("error") == "",
            "PaddleOCR-VL output without the exit message or prompt is handled");

        // Spotting の座標は 0〜1000 で、四隅か矩形の対角が文字列の後ろに続きます。
        const string spotting = "> Spotting:\n画像の文字読取。<|LOC_50|><|LOC_100|><|LOC_550|><|LOC_100|><|LOC_550|><|LOC_300|><|LOC_50|><|LOC_300|>\n"
            + "注記のない行\nHello<|LOC_50|><|LOC_500|><|LOC_250|><|LOC_700|></s>\n\nExiting...";
        var spotted = PaddleOcrVl16Engine.ParseSpotting(PaddleOcrVl16Engine.ExtractText(spotting, "Spotting:"), 800, 200);
        Check(spotted.Count == 2 && spotted[0].Text == "画像の文字読取。"
            && Near(spotted[0].Quad, [new(40, 20), new(440, 20), new(440, 60), new(40, 60)])
            && spotted[1].Text == "Hello" && Near(spotted[1].Quad, [new(40, 100), new(200, 100), new(200, 140), new(40, 140)]),
            "Spotting locations are converted to image pixels and lines without them are skipped");

        // 文字列には OCR の結果を使い、Spotting で文字が抜けた行も位置を対応付けます。
        var merged = PaddleOcrVl16Engine.MergeLines(["画像の文字を読み取ります。", "見落とされた行", "Hello"], spotted);
        Check(merged.Select(line => line.Text).SequenceEqual(["画像の文字を読み取ります。", "見落とされた行", "Hello"])
            && merged[0].Quad.SequenceEqual(spotted[0].Quad) && merged[2].Quad.SequenceEqual(spotted[1].Quad),
            "OCR text replaces the Spotting text of the matching line");
        Check(merged[1].Quad[0].Y > merged[0].Quad[3].Y && merged[1].Quad[0].X == merged[0].Quad[0].X,
            "a line found only by OCR is placed below the previous line");
        var onlySpotted = PaddleOcrVl16Engine.MergeLines(["まったく別の文"], spotted);
        Check(onlySpotted.Select(line => line.Text).Order().SequenceEqual(new[] { "画像の文字読取。", "Hello", "まったく別の文" }.Order())
            && onlySpotted.Select(line => line.Text).Where(text => text != "まったく別の文").SequenceEqual(["画像の文字読取。", "Hello"]),
            "unmatched lines from both passes are all kept, and Spotting lines keep their order");
        Check(PaddleOcrVl16Engine.Similarity("場所：本社3階 第2会議室", "場所:本社3階第2会議室") == 1,
            "line similarity ignores spaces and full-width forms");

        var mixed = PaddleOcrVl16Engine.CreateLine("AB漢", [new(0, 0), new(200, 0), new(200, 20), new(0, 20)]);
        Check(!mixed.IsVertical && Math.Abs(mixed.GlyphCenters[0] - 0.125) < 1e-9 && Math.Abs(mixed.GlyphCenters[2] - 0.75) < 1e-9,
            "half-width glyphs take half the width of full-width glyphs");
        var tall = PaddleOcrVl16Engine.CreateLine("縦書き\U00020BB7", [new(0, 0), new(20, 0), new(20, 200), new(0, 200)]);
        Check(tall.IsVertical && tall.GlyphCount == 4 && tall.GlyphOffsets[^1] == 5,
            "tall lines read downward and surrogate pairs stay one glyph");
        return Task.CompletedTask;

        static bool Near(IReadOnlyList<Point> actual, Point[] expected)
            => actual.Count == expected.Length && actual.Zip(expected).All(pair => (pair.First - pair.Second).Length < 1e-6);
    }

    private static async Task SelectionAsync(OcrFixture fixture)
    {
        EnsureApplication();
        var store = new ViewerSettingsStore(Path.Combine(fixture.RootDirectory, "settings.json"));
        var window = new ViewerWindow([fixture.ImagePath], store);
        PrepareWindow(window);
        try
        {
            window.Show();
            await WaitAsync(() => window.IsLoaded && window.ViewModel.HasImage && !window.ViewModel.IsBusy, "OCR viewer did not load");
            var vm = window.ViewModel;
            var viewer = (ViewerImage)window.FindName("ImageViewer");
            var panelText = (TextBox)window.FindName("RecognizedTextBox");
            OcrTextLine[] lines =
            [
                Line("abcd", (4, 4), (44, 4), (44, 16), (4, 16)),
                Line("efgh", (4, 24), (44, 24), (44, 36), (4, 36)),
            ];
            vm.IsOcrPanelOpen = true;
            vm.OcrResult = new OcrResult(lines, 64, 48, "CPU", TimeSpan.Zero);
            await LayoutAsync(window);
            Check(viewer.HasTextRegions && !viewer.HasTextSelection, "a recognition result makes the image text selectable");
            Check(viewer.HitTestText(viewer.textLayer.TranslatePoint(new Point(24, 10), viewer))
                && !viewer.HitTestText(viewer.textLayer.TranslatePoint(new Point(56, 44), viewer)),
                "hit testing converts control coordinates to image pixels");

            Check(viewer.BeginTextSelection(new Point(12, 10), 1, captureMouse: false), "pressing on text starts a selection");
            viewer.ExtendTextSelection(new Point(36, 40));
            Check(viewer.IsSelectingText && panelText.SelectionLength == 0 && !viewer.copySelectionButton.IsVisible,
                "the panel and the copy button wait until the drag ends");
            viewer.EndTextSelection();
            await LayoutAsync(window);
            Check(viewer.SelectedText == "bcd" + Environment.NewLine + "efg", $"dragging selects across lines: '{viewer.SelectedText}'");
            Check(viewer.selectionOverlay.Children.Count == 2, "each selected line is highlighted");
            Check(viewer.copySelectionButton.IsVisible, "a copy button appears next to the finished selection");
            Check(panelText.SelectedText == viewer.SelectedText, "the panel selects the same text");
            Check(!panelText.IsKeyboardFocusWithin, "showing the selection in the panel returns keyboard focus to the viewer");

            Check(viewer.BeginTextSelection(new Point(20, 30), 2, captureMouse: false) && viewer.SelectedText == "efgh",
                "double-clicking text selects the whole line");
            Check(!viewer.BeginTextSelection(new Point(56, 44), 1, captureMouse: false) && !viewer.HasTextSelection,
                "clicking outside the text clears the selection and leaves the click to other handlers");
            viewer.SelectAllText();
            Check(viewer.SelectedText == vm.RecognizedText, "select all matches the panel text");
            viewer.SelectTextRange(2, 2 + Environment.NewLine.Length);
            Check(viewer.SelectedText == vm.RecognizedText.Substring(2, 2 + Environment.NewLine.Length),
                "a panel range is reflected on the image");

            RaiseKey(window, Key.Escape);
            Check(!viewer.HasTextSelection && vm.IsOcrPanelOpen, "Escape clears the selection before closing the panel");

            vm.OcrResult = null;
            await LayoutAsync(window);
            Check(!viewer.HasTextRegions && !viewer.HasTextSelection && !viewer.copySelectionButton.IsVisible,
                "clearing the result removes the selectable text");
        }
        finally { window.Close(); }
    }

    private static OcrTextLine Line(string text, (double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d)
        => new(text, 1, [new(a.X, a.Y), new(b.X, b.Y), new(c.X, c.Y), new(d.X, d.Y)]);

    private static void CheckQuad(Point[] actual, Point[] expected, string message)
        => Check(actual.Length == expected.Length && actual.Zip(expected).All(pair => (pair.First - pair.Second).Length < 1e-9),
            $"{message}: {string.Join(" ", actual)}");

    private static void EnsureApplication()
    {
        var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (!application.Resources.Contains("BooleanToVisibilityConverter"))
            application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
    }

    private static void PrepareWindow(Window window)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop - window.Height - 100;
    }

    private static void RaiseKey(Window window, Key key)
    {
        var source = PresentationSource.FromVisual(window) ?? throw new InvalidOperationException("missing window presentation source");
        var args = new KeyEventArgs(InputManager.Current.PrimaryKeyboardDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        window.RaiseEvent(args);
        Check(args.Handled, $"{key} is handled by the window");
    }

    private static async Task LayoutAsync(Window window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static async Task WaitAsync(Func<bool> condition, string message)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(message);
            await Task.Delay(10);
        }
    }

    private static async Task ExpectAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}: {message}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>Progress&lt;T&gt; は通知を後で配送するため、検証では同期的に記録します。</summary>
    private sealed class SynchronousProgress(Action<OcrDownloadProgress> report) : IProgress<OcrDownloadProgress>
    {
        public void Report(OcrDownloadProgress value) => report(value);
    }

    private sealed class OcrFixture
    {
        private readonly string artifacts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "artifacts"));
        public string RootDirectory { get; }
        public string ImagePath => Path.Combine(RootDirectory, "画像.png");
        public byte[] Runtime { get; }
        public byte[] Model { get; }
        public byte[] Archive { get; }
        public long RuntimeCompressedLength { get; }

        public OcrFixture()
        {
            RootDirectory = Path.Combine(artifacts, $"ocr-{Guid.NewGuid():N}");
            Directory.CreateDirectory(RootDirectory);
            var random = new Random(1234);
            Runtime = new byte[300_000];
            random.NextBytes(Runtime);
            Model = new byte[200_000];
            random.NextBytes(Model);

            // 実際の NuGet パッケージと同じく、不要な大きいエントリーの間に対象のファイルを置きます。
            using var archive = new MemoryStream();
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            {
                var padding = new byte[3_000_000];
                random.NextBytes(padding);
                Write(zip, "bin/x64-xbox/runtime.dll", padding);
                Write(zip, EntryName, Runtime);
                random.NextBytes(padding);
                Write(zip, "bin/x64-linux/libruntime.so", padding);
            }
            Archive = archive.ToArray();
            using (var zip = new ZipArchive(new MemoryStream(Archive), ZipArchiveMode.Read))
                RuntimeCompressedLength = zip.GetEntry(EntryName)!.CompressedLength;

            var bitmap = BitmapSource.Create(64, 48, 96, 96, PixelFormats.Bgra32, null, Enumerable.Repeat((byte)255, 64 * 48 * 4).ToArray(), 64 * 4);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(ImagePath);
            encoder.Save(stream);
        }

        private static void Write(ZipArchive zip, string name, byte[] data)
        {
            using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
            stream.Write(data);
        }

        public FakeServer CreateServer(bool supportsRange = true) => new(Archive, Model, supportsRange);

        public OcrPackage CreatePackage(FakeServer server, string? modelHash = null, string? root = null)
        {
            OcrPackageFile[] files =
            [
                new("runtime.dll", FakeServer.ArchiveUrl, EntryName, Hash(Runtime), Runtime.Length, RuntimeCompressedLength),
                new("model.onnx", FakeServer.ModelUrl, null, modelHash ?? Hash(Model), Model.Length, Model.Length),
            ];
            return new OcrPackage(root ?? Path.Combine(RootDirectory, "ocr-package"), new HttpClient(server), files);
        }

        private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

        public void Cleanup()
        {
            var absolute = Path.GetFullPath(RootDirectory);
            Check(absolute.StartsWith(artifacts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "OCR fixture cleanup stays inside artifacts");
            Directory.Delete(absolute, recursive: true);
        }
    }

    /// <summary>NuGet.org と ModelScope の代わりに、メモリー上のファイルを返します。</summary>
    private sealed class FakeServer(byte[] archive, byte[] model, bool supportsRange) : HttpMessageHandler
    {
        public const string ArchiveUrl = "https://packages.invalid/runtime.nupkg";
        public const string ModelUrl = "https://models.invalid/model.onnx";
        public int Requests { get; private set; }
        public long ArchiveBytesServed { get; private set; }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            var url = request.RequestUri!.ToString();
            if (url == ModelUrl)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(model) };
            if (url != ArchiveUrl) return new HttpResponseMessage(HttpStatusCode.NotFound);

            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            if (!supportsRange || range is null)
            {
                ArchiveBytesServed += archive.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) };
            }
            long from = range.From!.Value;
            long to = Math.Min(range.To ?? archive.Length - 1, archive.Length - 1);
            var slice = archive.AsSpan((int)from, (int)(to - from + 1)).ToArray();
            ArchiveBytesServed += slice.Length;
            var content = new ByteArrayContent(slice);
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, archive.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Send(request, cancellationToken));
    }
}
