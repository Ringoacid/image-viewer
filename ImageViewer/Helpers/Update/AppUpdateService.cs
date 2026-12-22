using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImageViewer.Helpers.Update;

/// <summary>
/// GitHub Releases から最新バージョンを確認し、ダウンロードして更新を適用します。
/// 問い合わせとダウンロードはアプリ自身が HTTPS で行い、ほかのプログラムは呼び出しません。
/// </summary>
public sealed partial class AppUpdateService
{
    public const string DefaultRepository = "Ringoacid/image-viewer";
    public const string InnoSetupAppId = "{13885F59-B99D-4C94-8F0F-358B90783059}";
    private const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + InnoSetupAppId + "_is1";
    private const string ExecutableName = "ImageViewer.exe";

    public static string DefaultDownloadDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ImageViewer",
        "updates");

    private static readonly Lazy<HttpClient> SharedHttpClient = new(() =>
    {
        // インストーラーやポータブル ZIP の取得を途中で打ち切らないよう、タイムアウトは無制限にしてキャンセルで止めます。
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"ImageViewer/{GetAssemblyVersion().ToString(3)}");
        return client;
    });

    private readonly HttpClient http;
    private readonly Action<ProcessStartInfo> startProcess;
    private readonly Func<string, bool> detectInstallerDirectory;
    private readonly Func<int> getCurrentProcessId;
    private readonly Func<string, int> countOtherInstances;

    public string Repository { get; }
    public Version CurrentVersion { get; }
    public string AppDirectory { get; }
    public string DownloadDirectory { get; }

    public AppUpdateService(
        string? repository = null,
        Version? currentVersion = null,
        string? appDirectory = null,
        string? downloadDirectory = null,
        HttpClient? httpClient = null)
        : this(repository, currentVersion, appDirectory, downloadDirectory, httpClient,
            DefaultStartProcess)
    { }

    internal AppUpdateService(
        string? repository,
        Version? currentVersion,
        string? appDirectory,
        string? downloadDirectory,
        HttpClient? httpClient,
        Action<ProcessStartInfo>? startProcess,
        Func<string, bool>? detectInstallerDirectory = null,
        Func<int>? getCurrentProcessId = null,
        Func<string, int>? countOtherInstances = null)
    {
        Repository = string.IsNullOrWhiteSpace(repository) ? DefaultRepository : repository.Trim();
        CurrentVersion = NormalizeVersion(currentVersion ?? GetAssemblyVersion());
        AppDirectory = NormalizeDirectoryPath(appDirectory ?? AppContext.BaseDirectory);
        DownloadDirectory = Path.GetFullPath(downloadDirectory ?? DefaultDownloadDirectory);
        http = httpClient ?? SharedHttpClient.Value;
        this.startProcess = startProcess ?? DefaultStartProcess;
        this.detectInstallerDirectory = detectInstallerDirectory ?? DefaultDetectInstallerDirectory;
        this.getCurrentProcessId = getCurrentProcessId ?? (() => Environment.ProcessId);
        this.countOtherInstances = countOtherInstances ?? CountOtherInstances;
    }

    public AppInstallKind InstallKind => detectInstallerDirectory(AppDirectory)
        ? AppInstallKind.Installer
        : AppInstallKind.Portable;

    public static Version GetAssemblyVersion() =>
        NormalizeVersion(typeof(AppUpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0, 0));

    /// <summary>Version の Build/Revision が未設定（-1）でも 4 要素へ揃えて比較できるようにします。</summary>
    public static Version NormalizeVersion(Version version) => new(
        Math.Max(0, version.Major),
        Math.Max(0, version.Minor),
        Math.Max(0, version.Build),
        Math.Max(0, version.Revision));

    /// <summary>GitHub Release のタグ名（例: v1.6.0.0, 1.7.0）からバージョンを解析します。プレリリース表記は false を返します。</summary>
    public static bool TryParseReleaseVersion(string? tagName, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(tagName)) return false;

        string trimmed = tagName.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        // プレリリースやビルドメタデータ（-beta.1, +meta）が付いたタグは安定版として扱いません。
        if (trimmed.Contains('-') || trimmed.Contains('+')) return false;
        if (!Version.TryParse(trimmed, out var parsed)) return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    /// <summary>配布形式に対応するアセットを選びます。</summary>
    public static AppReleaseAsset? SelectAsset(IReadOnlyList<AppReleaseAsset> assets, AppInstallKind installKind)
    {
        if (assets.Count == 0) return null;

        if (installKind == AppInstallKind.Installer)
        {
            return assets.FirstOrDefault(a =>
                    a.Name.StartsWith("ImageViewerSetup", StringComparison.OrdinalIgnoreCase)
                    && a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        }

        return assets.FirstOrDefault(a =>
                a.Name.Equals("ImageViewer-win-x64.zip", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a =>
                a.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)
                && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>更新を適用できなかった理由の記録。適用するスクリプトが書き、次に起動したアプリが読んで表示します。</summary>
    private string FailurePath => Path.Combine(DownloadDirectory, "last-update-failure.txt");

    /// <summary>前回の更新を適用できなかった理由があれば返し、記録を消します。</summary>
    public string? TakeLastFailure()
    {
        try
        {
            if (!File.Exists(FailurePath)) return null;
            string reason = File.ReadAllText(FailurePath, Encoding.UTF8).Trim();
            File.Delete(FailurePath);
            return reason.Length == 0 ? null : reason;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>更新のファイルを、使い終わったとみなすまでの時間。</summary>
    internal static readonly TimeSpan DownloadRetention = TimeSpan.FromDays(1);

    /// <summary>
    /// 前回の更新で残った一時ファイルや古いダウンロードを削除します。
    /// ほかのウィンドウやプロセスがダウンロード・適用しているファイルを消さないよう、1 日以上変わっていないものだけを対象にします。
    /// </summary>
    public void CleanupOldDownloads()
    {
        try { InterruptedUpdate.Cleanup(AppDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (!Directory.Exists(DownloadDirectory)) return;
        var threshold = DateTime.UtcNow - DownloadRetention;
        foreach (var entry in new DirectoryInfo(DownloadDirectory).EnumerateFileSystemInfos())
        {
            try
            {
                if (entry is DirectoryInfo directory)
                {
                    // フォルダーは、中のファイルも含めて最後に変わった時刻で判断します。ZIP から展開したファイルの更新日時は
                    // ビルドした日時なので、この PC に作られた日時も見ます。
                    if (directory.EnumerateFileSystemInfos("*", SearchOption.AllDirectories).Prepend(directory)
                        .Any(item => LastChange(item) > threshold)) continue;
                    directory.Delete(recursive: true);
                }
                else if (LastChange(entry) <= threshold) entry.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        static DateTime LastChange(FileSystemInfo item) =>
            item.CreationTimeUtc > item.LastWriteTimeUtc ? item.CreationTimeUtc : item.LastWriteTimeUtc;
    }

    /// <summary>GitHub Releases の最新版を、公開 API で確認します。</summary>
    public async Task<AppUpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        var installKind = InstallKind;
        AppReleaseInfo? release;
        HttpStatusCode status;
        try
        {
            (release, status) = await TryFetchLatestFromGitHubApiAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new AppUpdateException("GitHub から応答がありませんでした。時間をおいてもう一度お試しください。", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new AppUpdateException($"GitHub へ接続できませんでした。 {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            throw new AppUpdateException("GitHub から受け取ったリリース情報を読み取れませんでした。", ex);
        }

        if (status != HttpStatusCode.OK) throw BuildStatusException(status);
        if (release is null)
            return new AppUpdateCheckResult(CurrentVersion, null, null, installKind, IsUpdateAvailable: false);

        var asset = SelectAsset(release.Assets, installKind);
        bool isNewer = release.Version > CurrentVersion && asset is not null;
        return new AppUpdateCheckResult(CurrentVersion, release, asset, installKind, isNewer);
    }

    /// <summary>指定したリリースのアセットをダウンロードし、SHA-256 ダイジェストを検証して保存先パスを返します。</summary>
    public async Task<string> DownloadAssetAsync(
        AppReleaseInfo release,
        AppReleaseAsset asset,
        IProgress<AppUpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(asset);

        string safeFileName = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(safeFileName) || !string.Equals(safeFileName, asset.Name, StringComparison.Ordinal))
            throw new InvalidDataException($"配布ファイル名が不正です: {asset.Name}");
        // 照合できないファイルは実行しません。ダウンロードする前に確かめます。
        if (string.IsNullOrEmpty(asset.Sha256))
            throw new AppUpdateException("リリース情報に SHA-256 がなく、更新ファイルを確かめられません。リリースページから入手してください。");
        EnsureNoOtherInstances(InstallKind);

        string versionDir = Path.Combine(DownloadDirectory, $"v{release.Version}");
        Directory.CreateDirectory(versionDir);
        string targetPath = Path.Combine(versionDir, safeFileName);

        // すでにダウンロード・検証済みのファイルがあれば再利用します。
        if (File.Exists(targetPath) && await VerifyDownloadedFileAsync(targetPath, asset, cancellationToken))
        {
            long existingSize = new FileInfo(targetPath).Length;
            long total = asset.Size > 0 ? asset.Size : existingSize;
            progress?.Report(new AppUpdateDownloadProgress(total, total));
            return targetPath;
        }

        string tempPath = Path.Combine(versionDir, $"{safeFileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await DownloadViaHttpAsync(asset, tempPath, progress, cancellationToken);

            if (!await VerifyDownloadedFileAsync(tempPath, asset, cancellationToken))
            {
                throw new InvalidDataException($"{safeFileName} の内容がリリース情報と一致しません（SHA-256 不一致）。");
            }

            File.Move(tempPath, targetPath, overwrite: true);
            long finalSize = asset.Size > 0 ? asset.Size : new FileInfo(targetPath).Length;
            progress?.Report(new AppUpdateDownloadProgress(finalSize, finalSize));
            return targetPath;
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>
    /// ダウンロード済みの更新ファイルを適用するヘルパースクリプトを生成して起動します。
    /// 呼び出し元はこのメソッドが戻ったら速やかにアプリを終了してください。
    /// </summary>
    public string LaunchUpdateInstall(
        string downloadedFilePath,
        AppInstallKind installKind,
        string? reopenImagePath = null)
    {
        string fullPackagePath = Path.GetFullPath(downloadedFilePath);
        if (!File.Exists(fullPackagePath))
            throw new FileNotFoundException("ダウンロードした更新ファイルが見つかりません。", fullPackagePath);
        EnsureNoOtherInstances(installKind);

        Directory.CreateDirectory(DownloadDirectory);
        string scriptPath = Path.Combine(DownloadDirectory, $"apply-update-{Guid.NewGuid():N}.ps1");
        int pid = getCurrentProcessId();
        string? launchArg = !string.IsNullOrWhiteSpace(reopenImagePath) && File.Exists(reopenImagePath)
            ? reopenImagePath
            : null;

        string script;
        if (installKind == AppInstallKind.Installer)
        {
            if (!fullPackagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("インストーラー版の更新ファイルは .exe である必要があります。");
            script = BuildInstallerUpdateScript(pid, fullPackagePath, AppDirectory, launchArg, scriptPath, FailurePath);
        }
        else
        {
            if (!fullPackagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ポータブル版の更新ファイルは .zip である必要があります。");
            string stagingRoot = Path.Combine(DownloadDirectory, $"staging-{Guid.NewGuid():N}");
            string sourceRoot = ExtractPortableArchive(fullPackagePath, stagingRoot);
            try { CheckPathLengths(sourceRoot, AppDirectory); }
            catch (AppUpdateException)
            {
                try { Directory.Delete(stagingRoot, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            script = BuildPortableUpdateScript(pid, sourceRoot, stagingRoot, fullPackagePath, AppDirectory, launchArg, scriptPath, FailurePath);
        }

        // Windows PowerShell 5.1 で日本語パスを文字化けさせないため、UTF-8 (BOM 付き) で書き出します。
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        // アプリのフォルダーを作業フォルダーにしたまま、そのフォルダーを書き換えないようにします。
        var startInfo = CreateScriptStartInfo(scriptPath, DownloadDirectory);
        startProcess(startInfo);
        return scriptPath;
    }

    /// <summary>スクリプトを、画面を出さずに実行する設定。</summary>
    internal static ProcessStartInfo CreateScriptStartInfo(string scriptPath, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (string argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", scriptPath })
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    /// <summary>ポータブル版 ZIP を一時ディレクトリへ安全に展開し、ImageViewer.exe を含むルートを返します。</summary>
    internal static string ExtractPortableArchive(string zipPath, string stagingRoot)
    {
        string fullStagingRoot = Path.GetFullPath(stagingRoot);
        Directory.CreateDirectory(fullStagingRoot);
        string expectedPrefix = fullStagingRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullStagingRoot
            : fullStagingRoot + Path.DirectorySeparatorChar;

        try
        {
            using (var archive = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.FullName)) continue;
                    string destinationPath = Path.GetFullPath(Path.Combine(fullStagingRoot, entry.FullName));
                    if (!destinationPath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"ZIP に展開先外のパスが含まれています: {entry.FullName}");

                    if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                    {
                        Directory.CreateDirectory(destinationPath);
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                        entry.ExtractToFile(destinationPath, overwrite: true);
                    }
                }
            }

            if (File.Exists(Path.Combine(fullStagingRoot, ExecutableName)))
                return fullStagingRoot;

            string[] topFiles = Directory.GetFiles(fullStagingRoot);
            string[] topDirs = Directory.GetDirectories(fullStagingRoot);
            if (topFiles.Length == 0 && topDirs.Length == 1
                && File.Exists(Path.Combine(topDirs[0], ExecutableName)))
            {
                return topDirs[0];
            }

            throw new InvalidDataException($"更新用 ZIP に {ExecutableName} が含まれていません。");
        }
        catch
        {
            try { Directory.Delete(fullStagingRoot, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Windows PowerShell は、260 文字以上のパスを扱えません。作業用フォルダーへ写すときのパスが収まらない場所では、始める前に知らせます。
    /// </summary>
    private static void CheckPathLengths(string sourceRoot, string appDirectory)
    {
        const int maximumFilePath = 259, maximumDirectoryPath = 247;
        string workRoot = Path.Combine(appDirectory, WorkDirectoryName, "new");
        foreach (string file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            string copy = Path.Combine(workRoot, Path.GetRelativePath(sourceRoot, file));
            if (copy.Length > maximumFilePath || Path.GetDirectoryName(copy)!.Length > maximumDirectoryPath)
                throw new AppUpdateException("アプリを置いているフォルダーのパスが長すぎるため、更新できません。アプリのフォルダーを、もっと浅い場所へ移してから更新してください。");
        }
    }

    /// <summary>
    /// ポータブル版は、同じフォルダーのアプリがほかに動いていると、使用中のファイルを置き換えられません。
    /// インストーラー版は、Inno Setup がほかのプロセスを閉じます。
    /// </summary>
    private void EnsureNoOtherInstances(AppInstallKind installKind)
    {
        if (installKind != AppInstallKind.Portable) return;
        int count = countOtherInstances(Path.Combine(AppDirectory, ExecutableName));
        if (count > 0)
            throw new AppUpdateException($"{AppInfo.DisplayName}がほかに {count} 個動いています。ほかのウィンドウを閉じてから、もう一度更新してください。");
    }

    private static int CountOtherInstances(string executablePath)
    {
        int count = 0;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExecutableName)))
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                try
                {
                    if (string.Equals(process.MainModule?.FileName, executablePath, StringComparison.OrdinalIgnoreCase)) count++;
                }
                // ほかのユーザーのプロセスや、調べている間に終了したプロセスは数えません。
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        return count;
    }

    private async Task<(AppReleaseInfo? Release, HttpStatusCode StatusCode)> TryFetchLatestFromGitHubApiAsync(
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        if (response.StatusCode != HttpStatusCode.OK)
            return (null, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
        return (ParseGitHubApiRelease(json), response.StatusCode);
    }

    internal static AppReleaseInfo? ParseGitHubApiRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (GetBool(root, "draft") || GetBool(root, "prerelease")) return null;

        string tagName = GetString(root, "tag_name");
        if (!TryParseReleaseVersion(tagName, out var version)) return null;

        var assets = new List<AppReleaseAsset>();
        if (root.TryGetProperty("assets", out var assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsElement.EnumerateArray())
            {
                string assetName = GetString(item, "name");
                string url = GetString(item, "browser_download_url");
                long size = GetInt64(item, "size");
                string? sha256 = ParseSha256Digest(GetOptionalString(item, "digest"));
                if (!string.IsNullOrWhiteSpace(assetName))
                    assets.Add(new AppReleaseAsset(assetName, url, size, sha256));
            }
        }

        return new AppReleaseInfo(
            TagName: tagName,
            Version: version,
            Name: GetString(root, "name", fallback: tagName),
            Body: GetString(root, "body"),
            HtmlUrl: GetString(root, "html_url"),
            PublishedAt: GetDateTimeOffset(root, "published_at"),
            Assets: assets);
    }

    private async Task DownloadViaHttpAsync(
        AppReleaseAsset asset,
        string destinationPath,
        IProgress<AppUpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException($"{asset.Name} のダウンロード先が正しくありません。");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new AppUpdateException($"更新ファイルをダウンロードできませんでした（HTTP {(int)response.StatusCode}）。");

        long totalBytes = response.Content.Headers.ContentLength ?? asset.Size;
        progress?.Report(new AppUpdateDownloadProgress(0, totalBytes));

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 81920, useAsync: true);

        var buffer = new byte[81920];
        long downloaded = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            downloaded += read;
            progress?.Report(new AppUpdateDownloadProgress(downloaded, totalBytes));
        }

        await target.FlushAsync(cancellationToken);
    }

    private static async Task<bool> VerifyDownloadedFileAsync(
        string filePath,
        AppReleaseAsset asset,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length == 0) return false;
        if (asset.Size > 0 && info.Length != asset.Size) return false;
        if (string.IsNullOrEmpty(asset.Sha256)) return false;

        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken);
        string actual = Convert.ToHexString(hash);
        return string.Equals(actual, asset.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        const string prefix = "sha256:";
        if (!digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string hex = digest[prefix.Length..].Trim();
        return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex.ToLowerInvariant() : null;
    }

    private static AppUpdateException BuildStatusException(HttpStatusCode status) => status switch
    {
        HttpStatusCode.NotFound => new AppUpdateException("公開されているリリースが見つかりませんでした（HTTP 404）。"),
        HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => new AppUpdateException(
            $"GitHub への問い合わせの回数が上限に達している可能性があります（HTTP {(int)status}）。時間をおいてもう一度お試しください。"),
        _ => new AppUpdateException($"更新を確認できませんでした（HTTP {(int)status}）。"),
    };

    internal static void DefaultStartProcess(ProcessStartInfo startInfo)
    {
        using var process = Process.Start(startInfo);
        if (process is null)
            throw new InvalidOperationException("更新適用プロセスを起動できませんでした。");
    }

    private static bool DefaultDetectInstallerDirectory(string appDirectory)
    {
        try
        {
            if (Directory.Exists(appDirectory)
                && Directory.EnumerateFiles(appDirectory, "unins*.exe").Any())
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegistrySubKey);
            if (key?.GetValue("InstallLocation") is string installLocation
                && !string.IsNullOrWhiteSpace(installLocation))
            {
                return string.Equals(
                    NormalizeDirectoryPath(installLocation),
                    NormalizeDirectoryPath(appDirectory),
                    StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }

        return false;
    }

    private static string NormalizeDirectoryPath(string path) =>
        TrimTrailingSlashUnlessRoot(Path.GetFullPath(path));

    private static string TrimTrailingSlashUnlessRoot(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool GetBool(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    private static long GetInt64(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out long number) ? number : 0;

    private static string GetString(JsonElement element, string property, string fallback = "") =>
        GetOptionalString(element, property) ?? fallback;

    private static string? GetOptionalString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? GetDateTimeOffset(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), out var parsed)
            ? parsed
            : null;
}
