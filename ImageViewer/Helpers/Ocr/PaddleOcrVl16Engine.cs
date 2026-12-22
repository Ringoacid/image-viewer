using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;
using ImageViewer.Models;

namespace ImageViewer.Helpers.Ocr;

/// <summary>
/// PaddleOCR-VL-1.6 Q4_K_M を llama.cpp（Vulkan 版）の llama-cli で実行します。
/// Vulkan で使える GPU があれば GPU で推論し、なければ、または GPU での実行に失敗したときは CPU で実行します。
/// </summary>
/// <remarks>
/// 文字列は「OCR:」、行の位置は「Spotting:」で求めます。Spotting は位置と一緒に文字列も返しますが、
/// 文字の抜けや字体の取り違えが OCR より多いため、行を文字列の近さで対応付け、文字列には OCR の結果を使います。
/// </remarks>
public sealed partial class PaddleOcrVl16Engine : IDisposable
{
    /// <summary>実行ファイルが見つからない DLL を要求したときの終了コード（STATUS_DLL_NOT_FOUND）。</summary>
    private const int DllNotFoundExitCode = unchecked((int)0xC0000135);
    private const string OcrPrompt = "OCR:";
    private const string SpottingPrompt = "Spotting:";

    /// <summary>Spotting の座標は、画像の幅と高さをそれぞれ 0〜1000 で表します。</summary>
    private const double LocationScale = 1000;

    /// <summary>OCR と Spotting の行を同じ行とみなす、文字列の近さの下限。</summary>
    private const double MinimumLineSimilarity = 0.5;

    private readonly string directory;
    private readonly string? gpuName;
    private bool useGpu;

    /// <summary>実行に使っているデバイスの表示名。</summary>
    public string Device => useGpu ? $"GPU（Vulkan・{gpuName}）" : "CPU";

    private PaddleOcrVl16Engine(string directory, string? gpuName)
    {
        this.directory = directory;
        this.gpuName = gpuName;
        useGpu = gpuName is not null;
    }

    /// <summary>導入済みのフォルダーを確かめ、Vulkan で使える GPU を調べます。</summary>
    public static PaddleOcrVl16Engine Create(string installDirectory, bool preferGpu = true)
    {
        string llamaCli = Path.Combine(installDirectory, OcrPackage.LlamaCliFileName);
        if (!File.Exists(llamaCli))
            throw new FileNotFoundException("llama.cpp の llama-cli.exe が見つかりません。", llamaCli);
        return new PaddleOcrVl16Engine(installDirectory, preferGpu ? FindGpu(installDirectory) : null);
    }

    /// <summary>llama.cpp が認識した最初の Vulkan デバイスの名前を返します。見つからなければ null。</summary>
    private static string? FindGpu(string directory)
    {
        try
        {
            var result = Run(directory, ["--list-devices"], TimeSpan.FromSeconds(30), CancellationToken.None);
            if (result.ExitCode != 0) return null;
            var match = VulkanDeviceLine().Match(result.Output);
            return match.Success ? match.Groups["name"].Value.Trim() : null;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    // 例: "  Vulkan0: NVIDIA GeForce RTX 3080 (10051 MiB, 9283 MiB free)"
    [GeneratedRegex(@"^\s*Vulkan\d+:\s*(?<name>.+?)\s*(\(\d+ MiB.*\))?\s*$", RegexOptions.Multiline)]
    private static partial Regex VulkanDeviceLine();

    public OcrResult Recognize(BitmapSource bitmap, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        // 書き出した画像は認識後に削除します。終了などで残った場合も、時間がたった後の起動時に削除します。
        string imagePath = Path.Combine(directory, $"{OcrPackage.VlInputFilePrefix}{Guid.NewGuid():N}.png");
        try
        {
            using (var stream = new FileStream(imagePath, FileMode.CreateNew, FileAccess.Write))
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
            }

            var (ocr, spotting) = RunBoth(imagePath, useGpu, cancellationToken);
            if (useGpu && (ocr.ExitCode != 0 || spotting.ExitCode != 0))
            {
                // GPU のドライバーやメモリの不足で失敗した場合は、CPU でやり直し、以降も CPU を使います。
                var cpu = RunBoth(imagePath, gpu: false, cancellationToken);
                if (cpu.Ocr.ExitCode == 0) useGpu = false;
                (ocr, spotting) = cpu;
            }
            ThrowIfFailed(ocr);

            int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
            var ocrLines = SplitLines(ExtractText(ocr.Output, OcrPrompt));
            // 位置を求められなかった場合も、文字列は返します。行の位置は画像全体とします。
            var spotted = spotting.ExitCode == 0
                ? ParseSpotting(ExtractText(spotting.Output, SpottingPrompt), width, height)
                : [];
            var lines = spotted.Count > 0
                ? MergeLines(ocrLines, spotted)
                : WholeImage(ocrLines, width, height);
            return new OcrResult(lines, width, height, Device, stopwatch.Elapsed);
        }
        finally
        {
            try { File.Delete(imagePath); } catch (IOException) { }
        }
    }

    private static void ThrowIfFailed((int ExitCode, string Output, string Error) result)
    {
        if (result.ExitCode == DllNotFoundExitCode)
            throw new InvalidOperationException(
                "llama.cpp を起動できませんでした。Microsoft Visual C++ 再頒布可能パッケージ（x64）をインストールしてください。");
        if (result.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.Error)
                ? $"llama.cpp が終了コード {result.ExitCode} で失敗しました。"
                : result.Error.Trim());
    }

    /// <summary>OCR と Spotting を実行します。GPU では並行して、CPU では処理を奪い合わないよう順に実行します。</summary>
    private ((int ExitCode, string Output, string Error) Ocr, (int ExitCode, string Output, string Error) Spotting) RunBoth(
        string imagePath, bool gpu, CancellationToken cancellationToken)
    {
        if (!gpu)
            return (RunModel(imagePath, OcrPrompt, gpu, cancellationToken), RunModel(imagePath, SpottingPrompt, gpu, cancellationToken));
        var ocr = Task.Run(() => RunModel(imagePath, OcrPrompt, gpu, cancellationToken), CancellationToken.None);
        var spotting = Task.Run(() => RunModel(imagePath, SpottingPrompt, gpu, cancellationToken), CancellationToken.None);
        Task.WaitAll([ocr, spotting], CancellationToken.None);
        return (ocr.GetAwaiter().GetResult(), spotting.GetAwaiter().GetResult());
    }

    private (int ExitCode, string Output, string Error) RunModel(string imagePath, string prompt, bool gpu, CancellationToken cancellationToken)
    {
        List<string> arguments =
        [
            "-m", Path.Combine(directory, OcrPackage.VlModelFileName),
            "--mmproj", Path.Combine(directory, OcrPackage.VlProjectorFileName),
            "--image", imagePath,
            "-p", prompt,
            // 既定ではモデルの最大長（131072）の文脈を確保するため、画像と結果が収まる長さに抑えます。
            "-c", "8192",
            "-n", "4096",
            "--temp", "0",
            // 1 回だけ応答して終了し、色や速度の表示を出力に含めません。
            "-st", "--simple-io", "--color", "off", "--log-colors", "off", "--no-show-timings",
        ];
        // Spotting の座標は特殊トークン（<|LOC_123|>）で出力されるため、表示を有効にします。
        if (prompt == SpottingPrompt) arguments.Add("--special");
        arguments.AddRange(gpu ? ["-ngl", "99"] : ["--device", "none", "-ngl", "0", "--no-mmproj-offload"]);
        return Run(directory, arguments, Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private static (int ExitCode, string Output, string Error) Run(string directory, IEnumerable<string> arguments,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(directory, OcrPackage.LlamaCliFileName),
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("llama.cpp を起動できませんでした。");
        // 対話の入力を待たないよう、標準入力はすぐに閉じます。
        process.StandardInput.Close();
        // 標準出力と標準エラーを並行して読み、どちらかのバッファーが埋まって止まるのを防ぎます。
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using (cancellationToken.Register(() => Kill(process)))
        {
            if (!process.WaitForExit(timeout))
            {
                Kill(process);
                throw new TimeoutException("llama.cpp が応答しませんでした。");
            }
            process.WaitForExit();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>
    /// llama-cli の出力から、応答だけを取り出します。
    /// 出力は「&gt; OCR:」のように指示を表示した後に応答を書き、最後に「Exiting...」を表示します。
    /// </summary>
    internal static string ExtractText(string output, string prompt = OcrPrompt)
    {
        var lines = output.ReplaceLineEndings("\n").Split('\n');
        int start = Array.FindIndex(lines, line => line.TrimEnd() == $"> {prompt}");
        if (start < 0) return "";
        int end = Array.FindLastIndex(lines, line => line.Trim() == "Exiting...");
        if (end <= start) end = lines.Length;
        // 特殊トークンを表示した場合は、応答の終わりを示す </s> が付きます。
        return string.Join("\n", lines[(start + 1)..end]).Replace("</s>", "").Trim();
    }

    private static string[] SplitLines(string text)
        => text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();

    /// <summary>Spotting で見つけた行。Quad は画像のピクセル座標で、左上・右上・右下・左下の順です。</summary>
    internal sealed record SpottedLine(string Text, Point[] Quad);

    // 例: "画像の文字<|LOC_47|><|LOC_190|>…<|LOC_376|>"。四隅の 8 個か、矩形の対角の 4 個が続きます。
    [GeneratedRegex(@"^(?<text>.*?)\s*(?:<\|LOC_(?<value>\d+)\|>\s*){4,8}$")]
    private static partial Regex SpottingLine();

    [GeneratedRegex(@"<\|[^|>]*\|>")]
    private static partial Regex SpecialToken();

    /// <summary>Spotting の応答を、行ごとの文字列とピクセル座標の四角形にします。座標のない行は除きます。</summary>
    internal static List<SpottedLine> ParseSpotting(string text, int width, int height)
    {
        var lines = new List<SpottedLine>();
        foreach (var line in SplitLines(text))
        {
            var match = SpottingLine().Match(line);
            if (!match.Success) continue;
            var values = match.Groups["value"].Captures.Select(capture => int.Parse(capture.Value, CultureInfo.InvariantCulture)).ToArray();
            Point At(int x, int y) => new(
                Math.Clamp(values[x] / LocationScale, 0, 1) * width,
                Math.Clamp(values[y] / LocationScale, 0, 1) * height);
            Point[] quad = values.Length switch
            {
                8 => [At(0, 1), At(2, 3), At(4, 5), At(6, 7)],
                4 => [At(0, 1), At(2, 1), At(2, 3), At(0, 3)],
                _ => [],
            };
            if (quad.Length == 0) continue;
            lines.Add(new SpottedLine(SpecialToken().Replace(match.Groups["text"].Value, "").Trim(), quad));
        }
        return lines;
    }

    /// <summary>
    /// OCR の行と Spotting の行を、順序を保って文字列の近さで対応付けます。
    /// 対応した行は OCR の文字列と Spotting の位置を使い、OCR にしかない行は前後の行から位置を推定します。
    /// Spotting にしかない行は、Spotting の文字列をそのまま使います。
    /// </summary>
    internal static List<OcrTextLine> MergeLines(IReadOnlyList<string> ocrLines, IReadOnlyList<SpottedLine> spotted)
    {
        int n = ocrLines.Count, m = spotted.Count;
        var similarity = new double[n, m];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < m; j++)
                similarity[i, j] = Similarity(ocrLines[i], spotted[j].Text);

        // 対応した行の近さの合計が最大になる組み合わせを、順序を入れ替えずに求めます。
        var score = new double[n + 1, m + 1];
        for (int i = 1; i <= n; i++)
        {
            for (int j = 1; j <= m; j++)
            {
                double best = Math.Max(score[i - 1, j], score[i, j - 1]);
                if (similarity[i - 1, j - 1] >= MinimumLineSimilarity)
                    best = Math.Max(best, score[i - 1, j - 1] + similarity[i - 1, j - 1]);
                score[i, j] = best;
            }
        }
        var aligned = new List<(int Ocr, int Spotted)>();
        for (int i = n, j = m; i > 0 || j > 0;)
        {
            if (i > 0 && j > 0 && similarity[i - 1, j - 1] >= MinimumLineSimilarity
                && score[i, j] == score[i - 1, j - 1] + similarity[i - 1, j - 1])
            {
                aligned.Add((--i, --j));
            }
            else if (j > 0 && (i == 0 || score[i, j] == score[i, j - 1]))
            {
                aligned.Add((-1, --j));
            }
            else
            {
                aligned.Add((--i, -1));
            }
        }
        aligned.Reverse();

        var result = new OcrTextLine?[aligned.Count];
        for (int k = 0; k < aligned.Count; k++)
        {
            var (o, s) = aligned[k];
            if (s >= 0) result[k] = CreateLine(o >= 0 ? ocrLines[o] : spotted[s].Text, spotted[s].Quad);
        }
        // OCR にしかない行は、直前の行の 1 行先（なければ直後の行の 1 行手前）に置きます。
        for (int k = 0; k < aligned.Count; k++)
        {
            if (result[k] is not null) continue;
            var previous = result.Take(k).LastOrDefault(line => line is not null);
            var next = result.Skip(k + 1).FirstOrDefault(line => line is not null);
            var quad = previous is not null ? Shift(previous, 1) : Shift(next!, -1);
            result[k] = CreateLine(ocrLines[aligned[k].Ocr], quad);
        }
        return result.Where(line => line is not null && line.Text.Length > 0).Select(line => line!).ToList();
    }

    /// <summary>行の四角形を、行の幅だけ次の行の方向へずらします。横書きは下へ、縦書きは左へ進みます。</summary>
    private static Point[] Shift(OcrTextLine line, int lines)
    {
        var q = line.Quad;
        Vector step = line.IsVertical
            ? -(q[1] - q[0]) * 1.2
            : (q[3] - q[0]) * 1.2;
        return q.Select(point => point + step * lines).ToArray();
    }

    /// <summary>Spotting の四角形に文字列を割り当てます。行の中の文字の位置は、全角を 1、半角を 0.5 の幅として割り振ります。</summary>
    internal static OcrTextLine CreateLine(string text, Point[] quad)
    {
        var offsets = new List<int>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext()) offsets.Add(enumerator.ElementIndex);
        offsets.Add(text.Length);
        int count = offsets.Count - 1;

        double width = (quad[1] - quad[0]).Length, height = (quad[3] - quad[0]).Length;
        bool isVertical = count >= 2 && height > width * 1.5;
        // 縦書きでは半角の文字も 1 文字分の高さで並ぶことが多いため、等分します。
        var weights = Enumerable.Range(0, count)
            .Select(i => isVertical ? 1.0 : GlyphWidth(text, offsets[i])).ToArray();
        double total = weights.Sum(), position = 0;
        var centers = new double[count];
        for (int i = 0; i < count; i++)
        {
            centers[i] = total == 0 ? 0.5 : (position + weights[i] / 2) / total;
            position += weights[i];
        }
        return new OcrTextLine(text, 1, quad, isVertical, centers, offsets);
    }

    private static double GlyphWidth(string text, int index)
    {
        int c = Rune.GetRuneAt(text, index).Value;
        bool narrow = c < 0x1100 || c is >= 0xFF61 and <= 0xFFDC or >= 0xFFE8 and <= 0xFFEE;
        return narrow ? 0.5 : 1;
    }

    /// <summary>位置が分からない場合は、すべての行を画像全体の四角形に置きます。</summary>
    private static List<OcrTextLine> WholeImage(IReadOnlyList<string> lines, int width, int height)
    {
        Point[] quad = [new(0, 0), new(width, 0), new(width, height), new(0, height)];
        return lines.Count == 0 ? [] : [new OcrTextLine(string.Join("\n", lines), 1, quad)];
    }

    /// <summary>空白を除き、全角と半角の違いをそろえてから、編集距離で文字列の近さ（0〜1）を求めます。</summary>
    internal static double Similarity(string a, string b)
    {
        static string Normalize(string s) => new(s.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)).ToArray());
        a = Normalize(a);
        b = Normalize(b);
        if (a.Length == 0 || b.Length == 0) return a.Length == b.Length ? 1 : 0;
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var current = new int[b.Length + 1];
        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return 1 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }

    public void Dispose() { }
}
