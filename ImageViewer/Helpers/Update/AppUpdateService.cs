using Microsoft.Win32;
using System.ComponentModel;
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

/// <summary>外部コマンドの実行結果。</summary>
internal readonly record struct ExternalCommandResult(int ExitCode, string StandardOutput, string StandardError);

/// <summary>
/// GitHub Releases から最新バージョンを確認し、ダウンロードして更新を適用します。
/// 公開 API で取得できない場合（非公開リポジトリなど）は、GitHub CLI（gh）へフォールバックします。
/// </summary>
public sealed class AppUpdateService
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
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<ExternalCommandResult>> runGhAsync;
    private readonly Action<ProcessStartInfo> startProcess;
    private readonly Func<string, bool> detectInstallerDirectory;
    private readonly Func<int> getCurrentProcessId;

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
            RunGhProcessAsync, DefaultStartProcess, DefaultDetectInstallerDirectory, () => Environment.ProcessId)
    { }

    internal AppUpdateService(
        string? repository,
        Version? currentVersion,
        string? appDirectory,
        string? downloadDirectory,
        HttpClient? httpClient,
        Func<IReadOnlyList<string>, CancellationToken, Task<ExternalCommandResult>> runGhAsync,
        Action<ProcessStartInfo>? startProcess = null,
        Func<string, bool>? detectInstallerDirectory = null,
        Func<int>? getCurrentProcessId = null)
    {
        Repository = string.IsNullOrWhiteSpace(repository) ? DefaultRepository : repository.Trim();
        CurrentVersion = NormalizeVersion(currentVersion ?? GetAssemblyVersion());
        AppDirectory = NormalizeDirectoryPath(appDirectory ?? AppContext.BaseDirectory);
        DownloadDirectory = Path.GetFullPath(downloadDirectory ?? DefaultDownloadDirectory);
        http = httpClient ?? SharedHttpClient.Value;
        this.runGhAsync = runGhAsync;
        this.startProcess = startProcess ?? DefaultStartProcess;
        this.detectInstallerDirectory = detectInstallerDirectory ?? DefaultDetectInstallerDirectory;
        this.getCurrentProcessId = getCurrentProcessId ?? (() => Environment.ProcessId);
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

    /// <summary>前回の更新で残った一時ファイルや古いダウンロードを削除します。</summary>
    public void CleanupOldDownloads()
    {
        if (!Directory.Exists(DownloadDirectory)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(DownloadDirectory))
        {
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>GitHub Releases の最新版を確認します。公開 API で取得できない場合は gh コマンドへフォールバックします。</summary>
    public async Task<AppUpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken)
    {
        var installKind = InstallKind;
        AppReleaseInfo? release = null;
        HttpStatusCode? apiStatus = null;
        Exception? apiError = null;

        try
        {
            var apiResult = await TryFetchLatestFromGitHubApiAsync(cancellationToken);
            release = apiResult.Release;
            apiStatus = apiResult.StatusCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            apiError = ex;
        }

        if (release is null)
        {
            try
            {
                release = await FetchLatestFromGhCliAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ghEx)
            {
                throw BuildCheckFailureException(apiStatus, apiError, ghEx);
            }
        }

        if (release is null)
            return new AppUpdateCheckResult(CurrentVersion, null, null, installKind, IsUpdateAvailable: false);

        var asset = SelectAsset(release.Assets, installKind);
        bool isNewer = release.Version > CurrentVersion && asset is not null;
        return new AppUpdateCheckResult(CurrentVersion, release, asset, installKind, isNewer);
    }

    /// <summary>指定したリリースのアセットをダウンロードし、SHA-256 ダイジェストがあれば検証して保存先パスを返します。</summary>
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
            bool downloaded = false;
            if (release.Source == AppUpdateSource.GitHubApi && !string.IsNullOrWhiteSpace(asset.DownloadUrl))
            {
                downloaded = await TryDownloadViaHttpAsync(asset, tempPath, progress, cancellationToken);
            }

            if (!downloaded)
            {
                await DownloadViaGhCliAsync(release, asset, tempPath, progress, cancellationToken);
            }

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
            script = BuildInstallerUpdateScript(pid, fullPackagePath, AppDirectory, launchArg, scriptPath);
        }
        else
        {
            if (!fullPackagePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ポータブル版の更新ファイルは .zip である必要があります。");
            string stagingRoot = Path.Combine(DownloadDirectory, $"staging-{Guid.NewGuid():N}");
            string sourceRoot = ExtractPortableArchive(fullPackagePath, stagingRoot);
            script = BuildPortableUpdateScript(pid, sourceRoot, stagingRoot, fullPackagePath, AppDirectory, launchArg, scriptPath);
        }

        // Windows PowerShell 5.1 で日本語パスを文字化けさせないため、UTF-8 (BOM 付き) で書き出します。
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var startInfo = new ProcessStartInfo
        {
            FileName = ResolveWindowsPowerShellPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-WindowStyle");
        startInfo.ArgumentList.Add("Hidden");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);

        startProcess(startInfo);
        return scriptPath;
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

    internal static string BuildInstallerUpdateScript(
        int parentPid,
        string installerPath,
        string installDir,
        string? reopenImagePath,
        string scriptPath)
    {
        string normalizedInstallDir = TrimTrailingSlashUnlessRoot(installDir);
        string appExePath = Path.Combine(normalizedInstallDir, ExecutableName);
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$parentPid = {parentPid}");
        sb.AppendLine($"$installerPath = '{EscapePowerShellSingleQuoted(installerPath)}'");
        sb.AppendLine($"$installDir = '{EscapePowerShellSingleQuoted(normalizedInstallDir)}'");
        sb.AppendLine($"$appExePath = '{EscapePowerShellSingleQuoted(appExePath)}'");
        sb.AppendLine($"$reopenImagePath = {(reopenImagePath is null ? "$null" : $"'{EscapePowerShellSingleQuoted(reopenImagePath)}'")}");
        sb.AppendLine($"$scriptPath = '{EscapePowerShellSingleQuoted(scriptPath)}'");
        sb.AppendLine();
        sb.AppendLine("try {");
        sb.AppendLine("    $deadline = (Get-Date).AddSeconds(30)");
        sb.AppendLine("    while ((Get-Date) -lt $deadline) {");
        sb.AppendLine("        if (-not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("        Start-Sleep -Milliseconds 200");
        sb.AppendLine("    }");
        sb.AppendLine("    $installerArgs = \"/SILENT /CLOSEAPPLICATIONS /NORESTART /DIR=`\"$installDir`\"\"");
        sb.AppendLine("    $proc = Start-Process -FilePath $installerPath -ArgumentList $installerArgs -Wait -PassThru");
        sb.AppendLine("    if ($proc.ExitCode -eq 0 -and (Test-Path -LiteralPath $appExePath)) {");
        sb.AppendLine("        if ($reopenImagePath -and (Test-Path -LiteralPath $reopenImagePath)) {");
        sb.AppendLine("            Start-Process -FilePath $appExePath -ArgumentList @($reopenImagePath)");
        sb.AppendLine("        } else {");
        sb.AppendLine("            Start-Process -FilePath $appExePath");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("} finally {");
        sb.AppendLine("    Remove-Item -LiteralPath $installerPath -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        return sb.ToString();
    }

    internal static string BuildPortableUpdateScript(
        int parentPid,
        string sourceRoot,
        string stagingRoot,
        string zipPath,
        string appDir,
        string? reopenImagePath,
        string scriptPath)
    {
        string normalizedAppDir = TrimTrailingSlashUnlessRoot(appDir);
        string appExePath = Path.Combine(normalizedAppDir, ExecutableName);
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$parentPid = {parentPid}");
        sb.AppendLine($"$sourceRoot = '{EscapePowerShellSingleQuoted(sourceRoot)}'");
        sb.AppendLine($"$stagingRoot = '{EscapePowerShellSingleQuoted(stagingRoot)}'");
        sb.AppendLine($"$zipPath = '{EscapePowerShellSingleQuoted(zipPath)}'");
        sb.AppendLine($"$appDir = '{EscapePowerShellSingleQuoted(normalizedAppDir)}'");
        sb.AppendLine($"$appExePath = '{EscapePowerShellSingleQuoted(appExePath)}'");
        sb.AppendLine($"$reopenImagePath = {(reopenImagePath is null ? "$null" : $"'{EscapePowerShellSingleQuoted(reopenImagePath)}'")}");
        sb.AppendLine($"$scriptPath = '{EscapePowerShellSingleQuoted(scriptPath)}'");
        sb.AppendLine();
        sb.AppendLine("try {");
        sb.AppendLine("    $deadline = (Get-Date).AddSeconds(30)");
        sb.AppendLine("    while ((Get-Date) -lt $deadline) {");
        sb.AppendLine("        if (-not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) { break }");
        sb.AppendLine("        Start-Sleep -Milliseconds 200");
        sb.AppendLine("    }");
        sb.AppendLine("    $copied = $false");
        sb.AppendLine("    for ($attempt = 0; $attempt -lt 10; $attempt++) {");
        sb.AppendLine("        try {");
        sb.AppendLine("            Get-ChildItem -LiteralPath $sourceRoot -Force | ForEach-Object {");
        sb.AppendLine("                Copy-Item -LiteralPath $_.FullName -Destination $appDir -Recurse -Force");
        sb.AppendLine("            }");
        sb.AppendLine("            $copied = $true");
        sb.AppendLine("            break");
        sb.AppendLine("        } catch {");
        sb.AppendLine("            Start-Sleep -Milliseconds 500");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    if ($copied -and (Test-Path -LiteralPath $appExePath)) {");
        sb.AppendLine("        if ($reopenImagePath -and (Test-Path -LiteralPath $reopenImagePath)) {");
        sb.AppendLine("            Start-Process -FilePath $appExePath -ArgumentList @($reopenImagePath)");
        sb.AppendLine("        } else {");
        sb.AppendLine("            Start-Process -FilePath $appExePath");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("} finally {");
        sb.AppendLine("    Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Remove-Item -LiteralPath $zipPath -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("    Remove-Item -LiteralPath $scriptPath -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");
        return sb.ToString();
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
        if (!response.IsSuccessStatusCode)
            return (null, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync(timeoutCts.Token);
        return (ParseGitHubApiRelease(json), response.StatusCode);
    }

    private async Task<AppReleaseInfo?> FetchLatestFromGhCliAsync(CancellationToken cancellationToken)
    {
        string[] args =
        [
            "release", "view",
            "--repo", Repository,
            "--json", "tagName,name,body,url,publishedAt,isDraft,isPrerelease,assets",
        ];
        var result = await runGhAsync(args, cancellationToken);
        if (result.ExitCode != 0)
        {
            string details = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new AppUpdateException(string.IsNullOrWhiteSpace(details)
                ? $"gh コマンドが終了コード {result.ExitCode} で失敗しました。"
                : details);
        }

        return ParseGhCliRelease(result.StandardOutput);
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
            Assets: assets,
            Source: AppUpdateSource.GitHubApi);
    }

    internal static AppReleaseInfo? ParseGhCliRelease(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (GetBool(root, "isDraft") || GetBool(root, "isPrerelease")) return null;

        string tagName = GetString(root, "tagName");
        if (!TryParseReleaseVersion(tagName, out var version)) return null;

        var assets = new List<AppReleaseAsset>();
        if (root.TryGetProperty("assets", out var assetsElement) && assetsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in assetsElement.EnumerateArray())
            {
                string assetName = GetString(item, "name");
                string url = GetString(item, "url");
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
            HtmlUrl: GetString(root, "url"),
            PublishedAt: GetDateTimeOffset(root, "publishedAt"),
            Assets: assets,
            Source: AppUpdateSource.GhCli);
    }

    private async Task<bool> TryDownloadViaHttpAsync(
        AppReleaseAsset asset,
        string destinationPath,
        IProgress<AppUpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, asset.DownloadUrl);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            return false;

        response.EnsureSuccessStatusCode();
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
        return true;
    }

    private async Task DownloadViaGhCliAsync(
        AppReleaseInfo release,
        AppReleaseAsset asset,
        string destinationPath,
        IProgress<AppUpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new AppUpdateDownloadProgress(0, asset.Size));

        string[] args =
        [
            "release", "download", release.TagName,
            "--repo", Repository,
            "--pattern", asset.Name,
            "--output", destinationPath,
            "--clobber",
        ];

        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? monitorTask = null;
        if (progress is not null)
        {
            monitorTask = Task.Run(async () =>
            {
                while (!monitorCts.Token.IsCancellationRequested)
                {
                    try { await Task.Delay(200, monitorCts.Token); }
                    catch (OperationCanceledException) { break; }

                    try
                    {
                        var info = new FileInfo(destinationPath);
                        if (info.Exists)
                            progress.Report(new AppUpdateDownloadProgress(info.Length, asset.Size));
                    }
                    catch (IOException) { }
                }
            }, CancellationToken.None);
        }

        ExternalCommandResult result;
        try
        {
            result = await runGhAsync(args, cancellationToken);
        }
        catch (Win32Exception ex)
        {
            throw new AppUpdateException(
                "GitHub CLI（gh）が見つからないため、更新ファイルをダウンロードできませんでした。", ex);
        }
        finally
        {
            monitorCts.Cancel();
            if (monitorTask is not null)
            {
                try { await monitorTask; }
                catch (OperationCanceledException) { }
            }
        }

        if (result.ExitCode != 0)
        {
            string details = string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardOutput.Trim()
                : result.StandardError.Trim();
            throw new AppUpdateException(string.IsNullOrWhiteSpace(details)
                ? $"gh でのダウンロードに失敗しました（終了コード {result.ExitCode}）。"
                : $"gh でのダウンロードに失敗しました。 {details}");
        }

        if (!File.Exists(destinationPath))
            throw new IOException($"gh でのダウンロード後にファイルが見つかりませんでした: {asset.Name}");
    }

    private static async Task<bool> VerifyDownloadedFileAsync(
        string filePath,
        AppReleaseAsset asset,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists || info.Length == 0) return false;
        if (asset.Size > 0 && info.Length != asset.Size) return false;
        if (string.IsNullOrEmpty(asset.Sha256)) return true;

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

    private static AppUpdateException BuildCheckFailureException(
        HttpStatusCode? apiStatus,
        Exception? apiError,
        Exception ghError)
    {
        bool ghNotFound = ghError is Win32Exception;
        if (apiStatus is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (ghNotFound)
            {
                return new AppUpdateException(
                    "GitHub から更新を確認できませんでした。非公開リポジトリの場合は GitHub CLI（gh）をインストールしてログインしてください。",
                    ghError);
            }
            return new AppUpdateException(
                $"GitHub API と gh コマンドの両方で更新を確認できませんでした。 {ghError.Message}",
                ghError);
        }

        if (apiError is not null)
        {
            return ghNotFound
                ? new AppUpdateException($"GitHub へ接続できませんでした。 {apiError.Message}", apiError)
                : new AppUpdateException($"更新を確認できませんでした。 {apiError.Message} / gh: {ghError.Message}", ghError);
        }

        string statusText = apiStatus is null ? "" : $"（HTTP {(int)apiStatus}）";
        return new AppUpdateException($"更新を確認できませんでした{statusText}。 {ghError.Message}", ghError);
    }

    private static async Task<ExternalCommandResult> RunGhProcessAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "gh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in arguments) startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo)
            ?? throw new Win32Exception("gh プロセスを起動できませんでした。");

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            throw;
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return new ExternalCommandResult(process.ExitCode, stdout, stderr);
    }

    private static void DefaultStartProcess(ProcessStartInfo startInfo)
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

    private static string ResolveWindowsPowerShellPath()
    {
        string systemDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string fullPath = Path.Combine(systemDir, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(fullPath) ? fullPath : "powershell.exe";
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

    private static string EscapePowerShellSingleQuoted(string value) => value.Replace("'", "''");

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
