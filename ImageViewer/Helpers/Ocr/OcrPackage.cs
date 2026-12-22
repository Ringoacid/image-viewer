using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using ImageViewer.Models;

namespace ImageViewer.Helpers.Ocr;

/// <summary>
/// ダウンロードする 1 ファイル。ZipEntry を指定した場合は、NuGet パッケージから該当ファイルだけを取り出します。
/// ArchiveEntries を指定した場合は ZIP 全体を取得して SHA-256 を照合し、列挙したファイルだけを取り出します。
/// このとき FileName は取得中の一時的な名前で、ZIP 自体は保存しません。
/// </summary>
internal sealed record OcrPackageFile(string FileName, string Url, string? ZipEntry, string Sha256, long Length, long DownloadLength)
{
    public IReadOnlyList<string>? ArchiveEntries { get; init; }

    /// <summary>ArchiveEntries を取り出した後の合計サイズ。</summary>
    public long ExtractedLength { get; init; }

    public IEnumerable<string> InstalledFileNames => ArchiveEntries ?? [FileName];
    public long InstalledLength => ArchiveEntries is null ? Length : ExtractedLength;
}

/// <summary>
/// 文字認識に使うランタイムと選択されたモデルを、利用者が求めたときだけ取得・削除します。
/// アプリ本体には含めず、ユーザーごとのフォルダーへモデルごとに保存します。
/// </summary>
public sealed class OcrPackage
{
    /// <summary>保存先のフォルダー名。構成を変えたときは名前を変え、古いフォルダーを次回起動時に削除します。</summary>
    public const string SmallVersionName = "ppocrv6-small_ort-1.24.4-dml";
    public const string TinyVersionName = "ppocrv6-tiny_ort-1.24.4-dml";
    public const string MediumVersionName = "ppocrv6-medium_ort-1.24.4-dml";
    public const string PaddleOcrVl16VersionName = "paddleocr-vl-1.6-q4_llama-b12503";
    public const string OnnxRuntimeFileName = "onnxruntime.dll";
    public const string DirectMLFileName = "DirectML.dll";
    public const string VlModelFileName = "PaddleOCR-VL-1.6-Q4_K_M.gguf";
    public const string VlProjectorFileName = "mmproj-Q8_0.gguf";
    public const string LlamaCliFileName = "llama-cli.exe";
    private const string InstalledMarkerName = "installed.json";
    private const string RemovalMarkerName = "remove.pending";

    /// <summary>PaddleOCR-VL へ渡す画像の一時ファイル名の接頭辞。</summary>
    internal const string VlInputFilePrefix = "ocr-input-";

    // ハッシュは取り出した後のファイルに対する値です。取得元が同じ内容を返したことを確認してから保存します。
    private static readonly OcrPackageFile OnnxRuntimeFile = new(OnnxRuntimeFileName,
        "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.24.4/microsoft.ml.onnxruntime.directml.1.24.4.nupkg",
        "runtimes/win-x64/native/onnxruntime.dll",
        "e7eedec6a6f26dc39dc948276a75ef6d2bee3fff944d874ceed0bbd3b97bff40", 17_328_152, 6_039_111);

    private static readonly OcrPackageFile DirectMLFile = new(DirectMLFileName,
        "https://api.nuget.org/v3-flatcontainer/microsoft.ai.directml/1.15.4/microsoft.ai.directml.1.15.4.nupkg",
        "bin/x64-win/DirectML.dll",
        "9c9e6d822561c6c41b90e6994b3e8857cf1d66dbfb1e0c4c799c7c89b4e92da1", 18_527_776, 9_332_741);

    private sealed record ModelDefinition(string VersionName, OcrPackageFile[] Files,
        string? DetectionModelFileName = null, string? RecognitionModelFileName = null)
    {
        public long DownloadBytes => Files.Sum(file => file.DownloadLength);
        public long InstalledBytes => Files.Sum(file => file.InstalledLength);
    }

    /// <summary>
    /// PP-OCRv6 のモデルは取得元と同じ名前で保存します。small は 1.5 以前に導入したフォルダーをそのまま使えます。
    /// </summary>
    private static ModelDefinition PaddleOcr(string versionName, string size, string tag,
        string detectionSha256, long detectionLength, string recognitionSha256, long recognitionLength)
    {
        string detection = $"PP-OCRv6_det_{size}.onnx", recognition = $"PP-OCRv6_rec_{size}.onnx";
        string baseUrl = $"https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/{tag}/onnx/PP-OCRv6";
        return new(versionName,
        [
            OnnxRuntimeFile,
            DirectMLFile,
            new(detection, $"{baseUrl}/det/{detection}", null, detectionSha256, detectionLength, detectionLength),
            new(recognition, $"{baseUrl}/rec/{recognition}", null, recognitionSha256, recognitionLength, recognitionLength),
        ], detection, recognition);
    }

    private static readonly ModelDefinition SmallModel = PaddleOcr(SmallVersionName, "small", "v3.9.2",
        "090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f", 9_929_594,
        "6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884", 21_234_383);

    private static readonly ModelDefinition TinyModel = PaddleOcr(TinyVersionName, "tiny", "v3.10.0",
        "f42c0fbd294d95eac1a550e131b277dac97462c8025fa4b6c3cec1b7894bd3d5", 1_829_618,
        "e16e242de5937ad92609223f19bc2aff3727ee40b095f996907c24749bad251b", 4_489_813);

    private static readonly ModelDefinition MediumModel = PaddleOcr(MediumVersionName, "medium", "v3.10.0",
        "92078b7355007ccfffcd4c8cd441a3afd4538904d06881b29a155e1e679907c2", 62_119_454,
        "eef444829dbbe18d7fea59a3f6eb75647518d2b3a9568d27c92e42940204894b", 76_629_984);

    /// <summary>
    /// llama.cpp は Vulkan 版を使い、NVIDIA・AMD・Intel の GPU で推論します。GPU がなければ CPU で実行します。
    /// llama-cli の実行に必要なファイルだけを取り出します。
    /// </summary>
    private static readonly string[] LlamaCppEntries =
    [
        LlamaCliFileName, "llama-cli-impl.dll", "llama-server-impl.dll", "llama-common.dll", "llama.dll", "mtmd.dll",
        "ggml.dll", "ggml-base.dll", "ggml-vulkan.dll",
        "ggml-cpu-alderlake.dll", "ggml-cpu-cannonlake.dll", "ggml-cpu-cascadelake.dll", "ggml-cpu-cooperlake.dll",
        "ggml-cpu-haswell.dll", "ggml-cpu-icelake.dll", "ggml-cpu-ivybridge.dll", "ggml-cpu-piledriver.dll",
        "ggml-cpu-sandybridge.dll", "ggml-cpu-sapphirerapids.dll", "ggml-cpu-skylakex.dll", "ggml-cpu-sse42.dll",
        "ggml-cpu-x64.dll", "ggml-cpu-zen4.dll", "libomp.dll", "LICENSE-LLVM-OpenMP",
    ];

    private static readonly ModelDefinition PaddleOcrVl16Model = new(PaddleOcrVl16VersionName,
    [
        new(VlModelFileName,
            "https://huggingface.co/LunarOilRig/PaddleOCR-VL-1.6-GGUF-Q4/resolve/main/PaddleOCR-VL-1.6-Q4_K_M.gguf",
            null, "d79bfabcb904eaf078f1f8a9a4bfd865f0ad6cda17b6441df7ce4bdf641a2651", 300_219_360, 300_219_360),
        new(VlProjectorFileName,
            "https://huggingface.co/LunarOilRig/PaddleOCR-VL-1.6-GGUF-Q4/resolve/main/mmproj-Q8_0.gguf",
            null, "cc4e8e42afe3b45e40168eb4769aad8b491c5fb7aaca937d8e9746f5f0e6f425", 597_565_600, 597_565_600),
        new("llama-b12503-bin-win-vulkan-x64.zip",
            "https://github.com/ggml-org/llama.cpp/releases/download/b12503/llama-b12503-bin-win-vulkan-x64.zip",
            null, "6c83027548f989a4d5c9502b31b580dc5e1254998bd49c1d78e85f316900d118", 38_603_975, 38_603_975)
        {
            ArchiveEntries = LlamaCppEntries,
            ExtractedLength = 94_259_485,
        },
    ]);

    private static ModelDefinition GetDefinition(OcrModelKind model) => model switch
    {
        OcrModelKind.Tiny => TinyModel,
        OcrModelKind.Medium => MediumModel,
        OcrModelKind.PaddleOcrVl16Q4 => PaddleOcrVl16Model,
        _ => SmallModel,
    };

    private static readonly string[] VersionNames =
        [SmallVersionName, TinyVersionName, MediumVersionName, PaddleOcrVl16VersionName];

    /// <summary>ダウンロードするおおよそのバイト数。</summary>
    public static long GetDownloadBytes(OcrModelKind model) => GetDefinition(model).DownloadBytes;

    /// <summary>展開後に使うディスク容量。</summary>
    public static long GetInstalledBytes(OcrModelKind model) => GetDefinition(model).InstalledBytes;

    public static string DefaultRootDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImageViewer", "ocr");

    private readonly HttpClient http;
    private readonly IReadOnlyList<OcrPackageFile> files;
    private readonly long downloadBytes;
    private readonly string? detectionModelFileName;
    private readonly string? recognitionModelFileName;

    public string RootDirectory { get; }
    public OcrModelKind Model { get; }
    public string VersionName { get; }
    public string InstallDirectory => Path.Combine(RootDirectory, VersionName);
    public string DetectionModelPath => Path.Combine(InstallDirectory, detectionModelFileName
        ?? throw new InvalidOperationException("このモデルは PP-OCRv6 ではありません。"));
    public string RecognitionModelPath => Path.Combine(InstallDirectory, recognitionModelFileName
        ?? throw new InvalidOperationException("このモデルは PP-OCRv6 ではありません。"));

    /// <summary>導入の印があり、使うファイルがすべてそろっている場合は true。</summary>
    public bool IsInstalled => File.Exists(Path.Combine(InstallDirectory, InstalledMarkerName))
        && files.SelectMany(file => file.InstalledFileNames).All(name => File.Exists(Path.Combine(InstallDirectory, name)));

    public OcrPackage(string? rootDirectory = null, HttpClient? httpClient = null, OcrModelKind model = OcrModelKind.Small)
        : this(rootDirectory, httpClient, GetDefinition(model), model) { }

    /// <summary>検証では、取得するファイルの一覧を差し替えます。</summary>
    internal OcrPackage(string? rootDirectory, HttpClient? httpClient, IReadOnlyList<OcrPackageFile> files)
        : this(rootDirectory, httpClient, SmallModel with { Files = [.. files] }, OcrModelKind.Small) { }

    private OcrPackage(string? rootDirectory, HttpClient? httpClient, ModelDefinition definition, OcrModelKind model)
    {
        RootDirectory = Path.GetFullPath(rootDirectory ?? DefaultRootDirectory);
        http = httpClient ?? SharedHttpClient.Value;
        files = definition.Files;
        downloadBytes = definition.DownloadBytes;
        detectionModelFileName = definition.DetectionModelFileName;
        recognitionModelFileName = definition.RecognitionModelFileName;
        Model = model;
        VersionName = definition.VersionName;
    }

    private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
    {
        // 大きなファイルの取得を途中で打ち切らないよう、全体の時間制限は設けず、キャンセルで止めます。
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"ImageViewer/{typeof(OcrPackage).Assembly.GetName().Version?.ToString(3) ?? "1"}");
        return client;
    });

    /// <summary>一時ファイルを、使い終わったとみなすまでの時間。取得中のファイルは書き込むたびに新しくなります。</summary>
    internal static readonly TimeSpan TemporaryFileRetention = TimeSpan.FromHours(6);

    /// <summary>
    /// 古い構成のフォルダーと、前回のプロセスで削除しきれなかったフォルダーを削除します。
    /// ONNX Runtime を読み込む前に呼び出します。
    /// </summary>
    public void RemoveObsoleteFiles()
    {
        if (!Directory.Exists(RootDirectory)) return;
        foreach (var directory in Directory.EnumerateDirectories(RootDirectory))
        {
            string name = Path.GetFileName(directory);
            bool isCurrent = VersionNames.Contains(name, StringComparer.OrdinalIgnoreCase);
            if (!isCurrent || File.Exists(Path.Combine(directory, RemovalMarkerName)))
            {
                TryDeleteDirectory(directory);
                continue;
            }
            // 取得の途中で終了したときの一時ファイルと、認識のために書き出した画像を残しません。
            // ほかのウィンドウが取得・認識に使っている間は消さないよう、しばらく変わっていないものだけを削除します。
            var threshold = DateTime.UtcNow - TemporaryFileRetention;
            foreach (var path in Directory.EnumerateFiles(directory, "*.tmp")
                .Concat(Directory.EnumerateFiles(directory, $"{VlInputFilePrefix}*")))
            {
                if (File.GetLastWriteTimeUtc(path) <= threshold) TryDeleteFile(path);
            }
        }
    }

    /// <summary>不足しているファイルを取得して検証し、すべてそろったら導入済みにします。</summary>
    public async Task InstallAsync(IProgress<OcrDownloadProgress>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(InstallDirectory);
        File.Delete(Path.Combine(InstallDirectory, RemovalMarkerName));
        long completed = 0;
        void Report(long bytes) => progress?.Report(new OcrDownloadProgress(Math.Min(bytes, downloadBytes), downloadBytes));
        Report(0);

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(InstallDirectory, file.FileName);
            // 取得済みのファイルは再利用します。読み込み中で置き換えられない DLL もここで通ります。
            if (file.ArchiveEntries is null && await Task.Run(() => HasExpectedContent(path, file), cancellationToken))
            {
                completed += file.DownloadLength;
                Report(completed);
                continue;
            }

            string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                long baseline = completed;
                // Range 要求はブロック単位のため、ファイルの圧縮サイズを少し超えて数えることがあります。
                var onBytes = new Action<long>(bytes => Report(baseline + Math.Min(bytes, file.DownloadLength)));
                if (file.ZipEntry is null)
                    await DownloadFileAsync(file.Url, temporaryPath, onBytes, cancellationToken);
                else
                    await Task.Run(() => ExtractZipEntry(file, temporaryPath, onBytes, cancellationToken), cancellationToken);

                if (!HasExpectedContent(temporaryPath, file))
                    throw new InvalidDataException($"{file.FileName}の内容が想定と一致しません。取得元が変更された可能性があります。");
                if (file.ArchiveEntries is { } entries)
                    await Task.Run(() => ExtractArchiveEntries(temporaryPath, entries, cancellationToken), cancellationToken);
                else
                    File.Move(temporaryPath, path, overwrite: true);
            }
            finally
            {
                TryDeleteFile(temporaryPath);
            }
            completed += file.DownloadLength;
            Report(completed);
        }

        // すべての検証が終わってから印を書き、途中で止まった状態を導入済みと扱いません。
        var marker = new
        {
            version = VersionName,
            model = Model.ToString(),
            installedAt = DateTimeOffset.Now,
            files = files.Select(file => new { name = file.FileName, sha256 = file.Sha256, source = file.Url }),
        };
        await File.WriteAllTextAsync(Path.Combine(InstallDirectory, InstalledMarkerName),
            JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
        RemoveUnexpectedFiles();
    }

    /// <summary>以前の構成で取り出したファイルなど、この構成で使わないファイルを削除します。</summary>
    private void RemoveUnexpectedFiles()
    {
        var expected = files.SelectMany(file => file.InstalledFileNames)
            .Append(InstalledMarkerName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(InstallDirectory))
        {
            if (!expected.Contains(Path.GetFileName(path)))
                TryDeleteFile(path);
        }
    }

    /// <summary>
    /// 導入したファイルを削除します。このプロセスで読み込んだ DLL は削除できないため、
    /// その場合は未導入の状態にしてから、次回起動時に削除します。
    /// </summary>
    /// <returns>すべて削除できた場合は true。</returns>
    public bool Uninstall()
    {
        if (!Directory.Exists(InstallDirectory)) return true;
        File.Delete(Path.Combine(InstallDirectory, InstalledMarkerName));
        if (TryDeleteDirectory(InstallDirectory)) return true;
        File.WriteAllText(Path.Combine(InstallDirectory, RemovalMarkerName), "");
        return false;
    }

    private async Task DownloadFileAsync(string url, string destination, Action<long> onBytes, CancellationToken cancellationToken)
    {
        // ModelScope と Hugging Face は期限付きの CDN の URL へ転送するため、毎回元の URL から取得します。
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            total += read;
            onBytes(total);
        }
    }

    private void ExtractZipEntry(OcrPackageFile file, string destination, Action<long> onBytes, CancellationToken cancellationToken)
    {
        // NuGet パッケージは全体で数百 MB になるため、Range 要求で ZIP の目次と対象ファイルだけを読みます。
        using var remote = new HttpRangeStream(http, new Uri(file.Url), onBytes, cancellationToken);
        using var archive = new ZipArchive(remote, ZipArchiveMode.Read);
        var entry = archive.GetEntry(file.ZipEntry!)
            ?? throw new InvalidDataException($"{file.FileName}がパッケージに見つかりません。");
        using var source = entry.Open();
        using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(target);
    }

    /// <summary>照合済みの ZIP から、指定した名前のファイルだけをインストール先の直下へ取り出します。</summary>
    private void ExtractArchiveEntries(string archivePath, IReadOnlyList<string> entries, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var name in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = archive.GetEntry(name)
                ?? throw new InvalidDataException($"{name}がパッケージに見つかりません。");
            string target = Path.Combine(InstallDirectory, name);
            string temporaryPath = $"{target}.{Guid.NewGuid():N}.tmp";
            try
            {
                entry.ExtractToFile(temporaryPath);
                File.Move(temporaryPath, target, overwrite: true);
            }
            finally
            {
                TryDeleteFile(temporaryPath);
            }
        }
    }

    private static bool HasExpectedContent(string path, OcrPackageFile file)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length != file.Length) return false;
            return Convert.ToHexStringLower(SHA256.HashData(stream)) == file.Sha256;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static bool TryDeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 一時ファイルの削除に失敗しても、元のエラーを優先します。次回の取得で別名を使います。
        }
    }
}

public readonly record struct OcrDownloadProgress(long DownloadedBytes, long TotalBytes)
{
    public double Fraction => TotalBytes <= 0 ? 0 : (double)DownloadedBytes / TotalBytes;
}
