using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace ImageViewer.Helpers.Ocr;

/// <summary>ダウンロードする 1 ファイル。ZipEntry を指定した場合は、NuGet パッケージから該当ファイルだけを取り出します。</summary>
internal sealed record OcrPackageFile(string FileName, string Url, string? ZipEntry, string Sha256, long Length, long DownloadLength);

/// <summary>
/// 文字認識に使う ONNX Runtime と PP-OCRv6 small を、利用者が求めたときだけ取得・削除します。
/// アプリ本体には含めず、ユーザーごとのフォルダーへ保存します。
/// </summary>
public sealed class OcrPackage
{
    /// <summary>保存先のフォルダー名。構成を変えたときは名前を変え、古いフォルダーを次回起動時に削除します。</summary>
    public const string VersionName = "ppocrv6-small_ort-1.24.4-dml";
    public const string OnnxRuntimeFileName = "onnxruntime.dll";
    public const string DirectMLFileName = "DirectML.dll";
    public const string DetectionModelFileName = "PP-OCRv6_det_small.onnx";
    public const string RecognitionModelFileName = "PP-OCRv6_rec_small.onnx";
    private const string InstalledMarkerName = "installed.json";
    private const string RemovalMarkerName = "remove.pending";

    // ハッシュは取り出した後のファイルに対する値です。取得元が同じ内容を返したことを確認してから保存します。
    internal static readonly OcrPackageFile[] Files =
    [
        new(OnnxRuntimeFileName,
            "https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime.directml/1.24.4/microsoft.ml.onnxruntime.directml.1.24.4.nupkg",
            "runtimes/win-x64/native/onnxruntime.dll",
            "e7eedec6a6f26dc39dc948276a75ef6d2bee3fff944d874ceed0bbd3b97bff40", 17_328_152, 6_039_111),
        new(DirectMLFileName,
            "https://api.nuget.org/v3-flatcontainer/microsoft.ai.directml/1.15.4/microsoft.ai.directml.1.15.4.nupkg",
            "bin/x64-win/DirectML.dll",
            "9c9e6d822561c6c41b90e6994b3e8857cf1d66dbfb1e0c4c799c7c89b4e92da1", 18_527_776, 9_332_741),
        new(DetectionModelFileName,
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.9.2/onnx/PP-OCRv6/det/PP-OCRv6_det_small.onnx",
            null, "090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f", 9_929_594, 9_929_594),
        new(RecognitionModelFileName,
            "https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.9.2/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx",
            null, "6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884", 21_234_383, 21_234_383),
    ];

    /// <summary>ダウンロードするおおよそのバイト数。</summary>
    public static long DownloadBytes { get; } = Files.Sum(file => file.DownloadLength);

    /// <summary>展開後に使うディスク容量。</summary>
    public static long InstalledBytes { get; } = Files.Sum(file => file.Length);

    public static string DefaultRootDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ImageViewer", "ocr");

    private readonly HttpClient http;
    private readonly IReadOnlyList<OcrPackageFile> files;
    private readonly long downloadBytes;

    public string RootDirectory { get; }
    public string InstallDirectory => Path.Combine(RootDirectory, VersionName);
    public bool IsInstalled => File.Exists(Path.Combine(InstallDirectory, InstalledMarkerName));

    public OcrPackage(string? rootDirectory = null, HttpClient? httpClient = null)
        : this(rootDirectory, httpClient, Files) { }

    /// <summary>検証では、取得するファイルの一覧を差し替えます。</summary>
    internal OcrPackage(string? rootDirectory, HttpClient? httpClient, IReadOnlyList<OcrPackageFile> files)
    {
        RootDirectory = Path.GetFullPath(rootDirectory ?? DefaultRootDirectory);
        http = httpClient ?? SharedHttpClient.Value;
        this.files = files;
        downloadBytes = files.Sum(file => file.DownloadLength);
    }

    private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
    {
        // 大きなファイルの取得を途中で打ち切らないよう、全体の時間制限は設けず、キャンセルで止めます。
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"ImageViewer/{typeof(OcrPackage).Assembly.GetName().Version?.ToString(3) ?? "1"}");
        return client;
    });

    /// <summary>
    /// 古い構成のフォルダーと、前回のプロセスで削除しきれなかったフォルダーを削除します。
    /// ONNX Runtime を読み込む前に呼び出します。
    /// </summary>
    public void RemoveObsoleteFiles()
    {
        if (!Directory.Exists(RootDirectory)) return;
        foreach (var directory in Directory.EnumerateDirectories(RootDirectory))
        {
            bool isCurrent = string.Equals(Path.GetFileName(directory), VersionName, StringComparison.OrdinalIgnoreCase);
            if (!isCurrent || File.Exists(Path.Combine(directory, RemovalMarkerName)))
            {
                TryDeleteDirectory(directory);
                continue;
            }
            // 取得の途中で終了したときの一時ファイルを残しません。
            foreach (var temporaryPath in Directory.EnumerateFiles(directory, "*.tmp"))
                TryDeleteFile(temporaryPath);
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
            if (await Task.Run(() => HasExpectedContent(path, file), cancellationToken))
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
            installedAt = DateTimeOffset.Now,
            files = files.Select(file => new { name = file.FileName, sha256 = file.Sha256, source = file.Url }),
        };
        await File.WriteAllTextAsync(Path.Combine(InstallDirectory, InstalledMarkerName),
            JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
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
        // ModelScope は期限付きの CDN の URL へ転送するため、毎回元の URL から取得します。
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
