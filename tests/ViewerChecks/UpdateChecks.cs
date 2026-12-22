using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageViewer.Helpers;
using ImageViewer.Helpers.Update;
using ImageViewer.ViewModels;
using ImageViewer.ViewModels.Windows;
using ImageViewer.Views.Windows;

namespace ViewerChecks;

/// <summary>
/// GitHub Releases からの更新確認・ダウンロード検証・更新スクリプト生成・画面表示を確認します。
/// すべての検証はモックを使い、ネットワークへ接続しません。
/// </summary>
internal static class UpdateChecks
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return Case("update version parsing and asset selection match install kind", VersionAndAssetAsync);
        yield return Case("public GitHub API check, HTTP download, SHA-256 verification, and reuse", PublicApiFlowAsync);
        yield return Case("GitHub failures are reported without running another program", ApiFailureAsync);
        yield return Case("the launch folder is released after resolving a relative image path", LaunchDirectoryAsync);
        yield return Case("portable ZIP extraction and update scripts handle both install kinds", InstallPreparationAsync);
        yield return Case("a download without a SHA-256 digest is refused before it starts", MissingDigestAsync);
        yield return Case("cleanup keeps files that another window is still using", CleanupAsync);
        yield return Case("portable update replaces every file or none, and reopens the image", PortableScriptAsync);
        yield return Case("update scripts keep every value separate from the commands", ScriptValuesAsync);
        yield return Case("updates work when folder and file names contain symbols", SymbolNamesAsync);
        yield return Case("an interrupted portable update is restored at the next start or by the user", InterruptedUpdateAsync);
        yield return Case("a failed restore keeps the original files and can be tried again", BrokenRestoreAsync);
        yield return Case("an interrupted update leaves a reinstalled app alone and explains a folder it cannot restore", ReinstalledAfterStopAsync);
        yield return Case("installer update reopens the app and reports a failed setup", InstallerScriptAsync);
        yield return Case("update view model, settings persistence, and WPF banner/settings UI", ViewModelAndUiAsync);
    }

    private static (string Name, Func<Task> Run) Case(string name, Func<UpdateFixture, Task> run)
        => (name, async () =>
        {
            var fixture = new UpdateFixture();
            try
            {
                await run(fixture);
                fixture.Cleanup();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{ex.Message} Update artifacts: {fixture.RootDirectory}", ex);
            }
        });

    private static Task VersionAndAssetAsync(UpdateFixture fixture)
    {
        Check(AppUpdateService.TryParseReleaseVersion("v1.6.0.0", out var v1600) && v1600 == new Version(1, 6, 0, 0),
            "v1.6.0.0 parses to 1.6.0.0");
        Check(AppUpdateService.TryParseReleaseVersion("V1.6.0", out var v160) && v160 == new Version(1, 6, 0, 0),
            "3-part tag normalizes to 4-part version");
        Check(AppUpdateService.TryParseReleaseVersion("1.7", out var v17) && v17 == new Version(1, 7, 0, 0),
            "2-part tag normalizes to 4-part version");
        Check(!AppUpdateService.TryParseReleaseVersion("v1.7.0-beta.1", out _),
            "prerelease tags are excluded");
        Check(!AppUpdateService.TryParseReleaseVersion("not-a-version", out _),
            "invalid tags are rejected");

        AppReleaseAsset[] assets =
        [
            new("ImageViewer-win-x64.zip", "https://example.invalid/portable.zip", 100, null),
            new("ImageViewerSetup_1.7.0.0.exe", "https://example.invalid/setup.exe", 200, null),
        ];
        Check(AppUpdateService.SelectAsset(assets, AppInstallKind.Installer)?.Name == "ImageViewerSetup_1.7.0.0.exe",
            "installer mode picks ImageViewerSetup_*.exe");
        Check(AppUpdateService.SelectAsset(assets, AppInstallKind.Portable)?.Name == "ImageViewer-win-x64.zip",
            "portable mode picks ImageViewer-win-x64.zip");

        string installerDir = Path.Combine(fixture.RootDirectory, "installed");
        Directory.CreateDirectory(installerDir);
        File.WriteAllText(Path.Combine(installerDir, "unins000.exe"), "stub");
        var installerService = new AppUpdateService(appDirectory: installerDir, downloadDirectory: fixture.DownloadDirectory);
        Check(installerService.InstallKind == AppInstallKind.Installer, "unins000.exe identifies an installer build");

        string portableDir = Path.Combine(fixture.RootDirectory, "portable");
        Directory.CreateDirectory(portableDir);
        var portableService = new AppUpdateService(appDirectory: portableDir, downloadDirectory: fixture.DownloadDirectory);
        Check(portableService.InstallKind == AppInstallKind.Portable, "directory without unins*.exe is portable");

        // ドラフト・プレリリース JSON は無視されます。
        string draftJson = JsonSerializer.Serialize(new { tag_name = "v2.0.0.0", draft = true, prerelease = false, assets = Array.Empty<object>() });
        string preJson = JsonSerializer.Serialize(new { tag_name = "v2.0.0.0", draft = false, prerelease = true, assets = Array.Empty<object>() });
        Check(AppUpdateService.ParseGitHubApiRelease(draftJson) is null, "draft API release is ignored");
        Check(AppUpdateService.ParseGitHubApiRelease(preJson) is null, "prerelease API release is ignored");
        return Task.CompletedTask;
    }

    private static async Task PublicApiFlowAsync(UpdateFixture fixture)
    {
        byte[] installerPayload = Encoding.UTF8.GetBytes("fake-inno-setup-payload-" + new string('A', 20_000));
        string sha256 = Sha256Hex(installerPayload);

        string apiJson = JsonSerializer.Serialize(new
        {
            tag_name = "v1.7.0.0",
            name = "Image Viewer 1.7.0.0",
            body = "更新内容",
            html_url = "https://github.com/Ringoacid/image-viewer/releases/tag/v1.7.0.0",
            published_at = "2026-11-27T00:00:00Z",
            draft = false,
            prerelease = false,
            assets = new[]
            {
                new
                {
                    name = "ImageViewerSetup_1.7.0.0.exe",
                    size = installerPayload.Length,
                    browser_download_url = "https://downloads.example.invalid/ImageViewerSetup_1.7.0.0.exe",
                    digest = $"sha256:{sha256}",
                },
            },
        });

        var handler = new MockHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://api.github.com/repos/Ringoacid/image-viewer/releases/latest")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(apiJson, Encoding.UTF8, "application/json") };
            if (req.RequestUri.AbsoluteUri == "https://downloads.example.invalid/ImageViewerSetup_1.7.0.0.exe")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installerPayload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new AppUpdateService(
            repository: "Ringoacid/image-viewer",
            currentVersion: new Version(1, 6, 0, 0),
            appDirectory: fixture.AppDirectory,
            downloadDirectory: fixture.DownloadDirectory,
            httpClient: new HttpClient(handler),
            startProcess: _ => throw new InvalidOperationException("checking must not start a process"),
            detectInstallerDirectory: _ => true);

        var check = await service.CheckForUpdateAsync(CancellationToken.None);
        Check(check.IsUpdateAvailable && check.LatestRelease!.Version == new Version(1, 7, 0, 0)
            && check.TargetAsset?.Name == "ImageViewerSetup_1.7.0.0.exe",
            "public API identifies the newer installer release");

        var reports = new List<AppUpdateDownloadProgress>();
        string downloaded = await service.DownloadAssetAsync(check.LatestRelease!, check.TargetAsset!,
            new SyncProgress<AppUpdateDownloadProgress>(reports.Add), CancellationToken.None);
        Check(File.Exists(downloaded) && File.ReadAllBytes(downloaded).SequenceEqual(installerPayload),
            "downloaded installer bytes match payload");
        Check(reports.Count >= 2 && reports[^1].DownloadedBytes == installerPayload.Length
            && reports.Zip(reports.Skip(1)).All(p => p.First.DownloadedBytes <= p.Second.DownloadedBytes),
            "HTTP download progress increases monotonically");

        // 検証済みファイルは再ダウンロードせず再利用します。
        int requestsBefore = handler.RequestCount;
        string reused = await service.DownloadAssetAsync(check.LatestRelease!, check.TargetAsset!, null, CancellationToken.None);
        Check(reused == downloaded && handler.RequestCount == requestsBefore, "verified download is reused");

        // SHA-256 が一致しない場合は拒否し、壊れたファイルを残しません。
        var badAsset = check.TargetAsset! with { Name = "ImageViewerSetup_bad.exe", Sha256 = new string('0', 64) };
        var badHandler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installerPayload) });
        var badService = new AppUpdateService("Ringoacid/image-viewer", new Version(1, 6, 0, 0),
            fixture.AppDirectory, Path.Combine(fixture.RootDirectory, "bad-dl"), new HttpClient(badHandler),
            startProcess: null, detectInstallerDirectory: _ => true);
        await ExpectAsync<InvalidDataException>(
            () => badService.DownloadAssetAsync(check.LatestRelease!, badAsset, null, CancellationToken.None),
            "mismatched SHA-256 is rejected");
        Check(!Directory.EnumerateFiles(badService.DownloadDirectory, "*", SearchOption.AllDirectories).Any(),
            "rejected download leaves no file on disk");
    }

    private static async Task ApiFailureAsync(UpdateFixture fixture)
    {
        AppUpdateService Create(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(
            repository: "Ringoacid/image-viewer",
            currentVersion: new Version(1, 6, 0, 0),
            appDirectory: fixture.AppDirectory,
            downloadDirectory: fixture.DownloadDirectory,
            httpClient: new HttpClient(new MockHttpHandler(respond)),
            startProcess: _ => throw new InvalidOperationException("a failed check must not start a process"),
            detectInstallerDirectory: _ => false);

        foreach (var (status, expected) in new[]
        {
            (HttpStatusCode.NotFound, "404"), (HttpStatusCode.Forbidden, "上限"), (HttpStatusCode.Unauthorized, "401"),
            (HttpStatusCode.TooManyRequests, "上限"), (HttpStatusCode.InternalServerError, "500"),
        })
        {
            var error = await ExpectAsync<AppUpdateException>(
                () => Create(_ => new HttpResponseMessage(status)).CheckForUpdateAsync(CancellationToken.None), $"HTTP {(int)status} fails the check");
            Check(error.Message.Contains(expected, StringComparison.Ordinal), $"HTTP {(int)status} explains the reason: {error.Message}");
        }
        await ExpectAsync<AppUpdateException>(() => Create(_ => throw new HttpRequestException("offline"))
            .CheckForUpdateAsync(CancellationToken.None), "a connection failure fails the check");
        await ExpectAsync<AppUpdateException>(() => Create(_ => throw new TaskCanceledException("timeout"))
            .CheckForUpdateAsync(CancellationToken.None), "a timeout fails the check");
        await ExpectAsync<AppUpdateException>(() => Create(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") })
            .CheckForUpdateAsync(CancellationToken.None), "an unreadable response fails the check");

        // ダウンロードの失敗でも、ほかの経路へ切り替えず、途中のファイルを残しません。
        var asset = new AppReleaseAsset("ImageViewer-win-x64.zip", "https://downloads.example.invalid/ImageViewer-win-x64.zip", 100, new string('0', 64));
        var release = new AppReleaseInfo("v1.7.0.0", new Version(1, 7, 0, 0), "1.7.0.0", "", "", null, [asset]);
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.BadGateway })
            await ExpectAsync<AppUpdateException>(() => Create(_ => new HttpResponseMessage(status))
                .DownloadAssetAsync(release, asset, null, CancellationToken.None), $"HTTP {(int)status} fails the download");
        await ExpectAsync<InvalidDataException>(() => Create(_ => new HttpResponseMessage(HttpStatusCode.OK))
            .DownloadAssetAsync(release, asset with { DownloadUrl = "http://downloads.example.invalid/a.zip" }, null, CancellationToken.None),
            "a download URL without HTTPS is rejected");
        Check(!Directory.EnumerateFiles(fixture.DownloadDirectory, "*", SearchOption.AllDirectories).Any(), "failed downloads leave no file");
    }

    private static Task LaunchDirectoryAsync(UpdateFixture fixture)
    {
        string original = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = fixture.RootDirectory;
            Check(ImageViewer.Program.ResolveRelativePath([Path.Combine("画像", "a b.png"), "extra"]) is [var path, "extra"]
                && path == Path.Combine(fixture.RootDirectory, "画像", "a b.png"), "a relative path is resolved against the launch folder");
            Check(ImageViewer.Program.ResolveRelativePath(["--resident"]) is ["--resident"], "switches are unchanged");
            Check(ImageViewer.Program.ResolveRelativePath([]).Length == 0 && ImageViewer.Program.ResolveRelativePath([" "]) is [" "],
                "empty arguments are unchanged");
            ImageViewer.Program.LeaveLaunchDirectory();
            Check(Path.TrimEndingDirectorySeparator(Environment.CurrentDirectory).Equals(
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase),
                "the working folder moves to the app folder");
        }
        finally { Environment.CurrentDirectory = original; }
        return Task.CompletedTask;
    }

    private static Task InstallPreparationAsync(UpdateFixture fixture)
    {
        // 1. 単一トップレベルフォルダー入りのポータブル ZIP（release.ps1 形式）
        byte[] nestedZip = CreatePortableZipBytes(fixture.RootDirectory, wrapInFolder: true);
        string nestedZipPath = Path.Combine(fixture.RootDirectory, "nested.zip");
        File.WriteAllBytes(nestedZipPath, nestedZip);
        string extractedNested = AppUpdateService.ExtractPortableArchive(nestedZipPath, Path.Combine(fixture.RootDirectory, "stage-nested"));
        Check(Path.GetFileName(extractedNested) == "ImageViewer-win-x64"
            && File.Exists(Path.Combine(extractedNested, "ImageViewer.exe")),
            "nested portable ZIP resolves its inner app root");

        // 2. 直下構造のポータブル ZIP
        byte[] flatZip = CreatePortableZipBytes(fixture.RootDirectory, wrapInFolder: false);
        string flatZipPath = Path.Combine(fixture.RootDirectory, "flat.zip");
        File.WriteAllBytes(flatZipPath, flatZip);
        string extractedFlat = AppUpdateService.ExtractPortableArchive(flatZipPath, Path.Combine(fixture.RootDirectory, "stage-flat"));
        Check(File.Exists(Path.Combine(extractedFlat, "ImageViewer.exe")), "flat portable ZIP resolves its root");

        // 3. Zip Slip を含む危険な ZIP を拒否します。
        string slipZipPath = Path.Combine(fixture.RootDirectory, "slip.zip");
        using (var archive = ZipFile.Open(slipZipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../escape.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }
        bool rejectedSlip = false;
        try { AppUpdateService.ExtractPortableArchive(slipZipPath, Path.Combine(fixture.RootDirectory, "stage-slip")); }
        catch (InvalidDataException) { rejectedSlip = true; }
        Check(rejectedSlip, "Zip Slip entries outside staging directory are rejected");

        // 4. インストーラー版・ポータブル版の更新スクリプト起動確認（実際のプロセスは起動しません）。
        var launched = new List<ProcessStartInfo>();
        string japaneseAppDir = Path.Combine(fixture.RootDirectory, "アプリ'フォルダー");
        Directory.CreateDirectory(japaneseAppDir);
        string sampleImage = Path.Combine(fixture.RootDirectory, "画像'1.png");
        File.WriteAllBytes(sampleImage, [1, 2, 3]);

        var service = new AppUpdateService("Ringoacid/image-viewer", new Version(1, 6, 0, 0),
            japaneseAppDir, fixture.DownloadDirectory, new HttpClient(new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))),
            startProcess: info => launched.Add(info),
            detectInstallerDirectory: _ => true,
            getCurrentProcessId: () => 4242);

        string fakeSetup = Path.Combine(fixture.DownloadDirectory, "ImageViewerSetup_1.7.0.0.exe");
        Directory.CreateDirectory(fixture.DownloadDirectory);
        File.WriteAllText(fakeSetup, "stub");
        string installerScript = service.LaunchUpdateInstall(fakeSetup, AppInstallKind.Installer, sampleImage);
        Check(File.Exists(installerScript) && launched.Count == 1, "installer update writes and launches a script");
        byte[] rawBytes = File.ReadAllBytes(installerScript);
        Check(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF,
            "PowerShell update script uses UTF-8 BOM for Japanese paths");
        string installerContent = File.ReadAllText(installerScript, Encoding.UTF8);
        Check(installerContent.Contains("$parentPid = 4242", StringComparison.Ordinal)
            && installerContent.Contains("/SILENT /CLOSEAPPLICATIONS /NORESTART", StringComparison.Ordinal)
            && installerContent.Contains(EncodeForScript(japaneseAppDir), StringComparison.Ordinal)
            && installerContent.Contains(EncodeForScript(sampleImage), StringComparison.Ordinal),
            "installer script waits for parent PID, runs silent Inno Setup, and reopens the image");

        string portableScript = service.LaunchUpdateInstall(nestedZipPath, AppInstallKind.Portable, sampleImage);
        Check(File.Exists(portableScript) && launched.Count == 2, "portable update extracts and launches a script");
        string portableContent = File.ReadAllText(portableScript, Encoding.UTF8);
        Check(portableContent.Contains(EncodeForScript(japaneseAppDir), StringComparison.Ordinal), "portable script targets the app directory");
        Check(launched.All(info => info.WorkingDirectory == fixture.DownloadDirectory), "update scripts do not run in the app directory");

        // ポータブル版は、同じフォルダーのアプリがほかに動いているときは始めません。
        var busy = new AppUpdateService("Ringoacid/image-viewer", new Version(1, 6, 0, 0),
            japaneseAppDir, fixture.DownloadDirectory, new HttpClient(new MockHttpHandler(_ => throw new HttpRequestException("must not download"))),
            startProcess: _ => throw new InvalidOperationException("must not start"), detectInstallerDirectory: _ => false,
            countOtherInstances: path => path == Path.Combine(japaneseAppDir, "ImageViewer.exe") ? 2 : 0);
        bool refused = false;
        try { busy.LaunchUpdateInstall(nestedZipPath, AppInstallKind.Portable); }
        catch (AppUpdateException ex) { refused = ex.Message.Contains("2 個", StringComparison.Ordinal); }
        Check(refused, "a portable update asks to close the other windows first");

        // 作業用フォルダーへ写すとパスが長くなりすぎる場所では、始める前に理由を知らせ、展開したファイルを残しません。
        string deep = Path.Combine(fixture.RootDirectory, new string('d', Math.Max(1, 250 - fixture.RootDirectory.Length)));
        var tooDeep = new AppUpdateService("Ringoacid/image-viewer", new Version(1, 6, 0, 0),
            deep, Path.Combine(fixture.RootDirectory, "deep-dl"), new HttpClient(new MockHttpHandler(_ => throw new HttpRequestException("must not download"))),
            startProcess: _ => throw new InvalidOperationException("must not start"), detectInstallerDirectory: _ => false);
        string reason = "";
        try { tooDeep.LaunchUpdateInstall(nestedZipPath, AppInstallKind.Portable); }
        catch (AppUpdateException ex) { reason = ex.Message; }
        Check(reason.Contains("浅い場所", StringComparison.Ordinal) && Directory.GetDirectories(tooDeep.DownloadDirectory).Length == 0,
            "a folder that is too deep is explained before the update starts");
        return Task.CompletedTask;
    }

    private static string EncodeForScript(string value) => Convert.ToBase64String(Encoding.Unicode.GetBytes(value));

    /// <summary>スクリプトの中で意味を持つ文字。ファイル名に使えないものも、値としては試します。</summary>
    private static readonly string[] ScriptSymbols =
    [
        "'", "''", "\u2018", "\u2019", "\u201A", "\u201B", "\u201C", "\u201D", "\u201E", "\"", "`", "`n", "$", "$()", "${}", "@", "@'", "#", "%", "%TEMP%", "^", "!",
        ";", "&", "&&", "|", ",", "(", ")", "{", "}", "[", "]", "[a-z]", "~", "=", "--", "-x", " ", "\u3000", "\u00A0", "\u2028", "\u0085", "\r", "\n", "\r\n", "\t", "é", "日本語", "😀",
    ];

    private static async Task ScriptValuesAsync(UpdateFixture fixture)
    {
        // 値を変えても、値を入れる場所の Base64 以外は 1 文字も変わりません。
        string marker = Path.Combine(fixture.RootDirectory, "marker.txt");
        var values = ScriptSymbols.SelectMany(symbol => new[] { symbol, $"a{symbol}b", $"{symbol}; [IO.File]::WriteAllText('{marker}', 'x') #{symbol}" }).ToArray();
        string Fixed(string script)
        {
            string text = System.Text.RegularExpressions.Regex.Replace(script, "FromBase64String\\('[A-Za-z0-9+/=]*'\\)", "FromBase64String()");
            return text;
        }
        string[] Build(string value) =>
        [
            AppUpdateService.BuildInstallerUpdateScript(1, value, @"C:\" + value, value, value, value),
            AppUpdateService.BuildPortableUpdateScript(1, @"C:\" + value, value, value, @"C:\" + value, value, value, value),
            AppUpdateService.BuildRestoreScript(value),
        ];
        string[] expected = [.. Build("plain").Select(Fixed)];
        foreach (string value in values)
            Check(Build(value).Select(Fixed).SequenceEqual(expected), $"the script does not depend on the value: {value}");

        // Windows PowerShell が、すべての値を元のとおりに読み戻します。
        var script = new StringBuilder("$ErrorActionPreference = 'Stop'\r\n$values = New-Object 'System.Collections.Generic.List[string]'\r\n");
        foreach (string value in values)
        {
            AppUpdateService.AppendScriptVariable(script, "value", value);
            script.AppendLine("$values.Add([System.Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($value)))");
        }
        string output = Path.Combine(fixture.RootDirectory, "values.txt");
        AppUpdateService.AppendScriptVariable(script, "output", output);
        script.AppendLine("[System.IO.File]::WriteAllLines($output, $values)");
        string path = Path.Combine(fixture.RootDirectory, "values.ps1");
        File.WriteAllText(path, script.ToString(), new UTF8Encoding(true));
        await RunScriptAsync(path);
        Check(File.ReadAllLines(output).SequenceEqual(values.Select(EncodeForScript)), "every value survives the script unchanged");
        Check(!File.Exists(marker), "no value runs as a command");
    }

    private static async Task SymbolNamesAsync(UpdateFixture fixture)
    {
        // ファイル名に使える記号をすべて含む名前を、アプリのフォルダー、ダウンロード先（ユーザー名を含む場所）、画像に使い、
        // アプリと同じ手順でスクリプトを作って実行します。
        string recorder = BuildRecorder(fixture.RootDirectory);
        string hostile = "a'\u2018\u2019\u201A\u201B\u201C`$(ni $HOME);&^%TEMP%!#[1]{}@,=~ b";
        string[] names = ["Bob\u2019s", "\u2018; ni x #", hostile];
        await Task.WhenAll(names.Select(async (name, index) =>
        {
            string root = Path.Combine(fixture.RootDirectory, $"{index}");
            string appDirectory = Path.Combine(root, "app" + name);
            Directory.CreateDirectory(appDirectory);
            File.Copy(recorder, Path.Combine(appDirectory, "ImageViewer.exe"));
            File.WriteAllText(Path.Combine(appDirectory, "a.dll"), "old");
            string image = Path.Combine(root, name + ".png");
            File.WriteAllBytes(image, [1]);
            string launched = Path.Combine(appDirectory, "launched.txt");
            foreach (var kind in new[] { AppInstallKind.Portable, AppInstallKind.Installer })
            {
                File.Delete(launched);
                ProcessStartInfo? started = null;
                int exited = ExitedProcessId();
                var service = new AppUpdateService("Ringoacid/image-viewer", new Version(1, 6, 0, 0), appDirectory, Path.Combine(root, "up" + name),
                    new HttpClient(new MockHttpHandler(_ => throw new HttpRequestException("must not connect"))),
                    startProcess: info => started = info, detectInstallerDirectory: _ => kind == AppInstallKind.Installer,
                    getCurrentProcessId: () => exited, countOtherInstances: _ => 0);
                Directory.CreateDirectory(service.DownloadDirectory);
                string package = Path.Combine(service.DownloadDirectory, kind == AppInstallKind.Installer ? "setup.exe" : "package.zip");
                if (kind == AppInstallKind.Installer) File.Copy(recorder, package);
                else
                {
                    using var archive = ZipFile.Open(package, ZipArchiveMode.Create);
                    archive.CreateEntryFromFile(recorder, "ImageViewer.exe");
                    using var writer = new StreamWriter(archive.CreateEntry("a.dll").Open());
                    writer.Write("new");
                }
                service.LaunchUpdateInstall(package, kind, image);
                await RunAsync(started!);
                string failure = Path.Combine(service.DownloadDirectory, "last-update-failure.txt");
                Check(!File.Exists(failure), $"{kind}, {name}: {(File.Exists(failure) ? File.ReadAllText(failure) : "")}");
                await WaitAsync(() => File.Exists(launched) && !AnyRecorderRunning(appDirectory), $"{kind}, {name}: the app was not reopened");
                Check(File.ReadAllText(launched) == $"1|{image}", $"{kind}, {name}: the image is reopened");
                Check(File.ReadAllText(Path.Combine(appDirectory, "a.dll")) == "new", $"{kind}, {name}: the files are replaced");
                if (kind == AppInstallKind.Installer)
                    Check(File.ReadAllText(Path.Combine(service.DownloadDirectory, "launched.txt")).EndsWith($"|/DIR={appDirectory}", StringComparison.Ordinal),
                        $"{name}: setup receives the app folder");
            }
            Check(Directory.GetFileSystemEntries(appDirectory).Length == 3, $"{name}: nothing else is created in the app folder");
        }));
    }

    private static async Task InterruptedUpdateAsync(UpdateFixture fixture)
    {
        // 入れ替えの途中でスクリプトを強制終了し、次の起動と、利用者のダブルクリックの両方で元に戻します。
        string recorder = BuildRecorder(fixture.RootDirectory);
        string image = Path.Combine(fixture.RootDirectory, "画像 3.png");
        File.WriteAllBytes(image, [1]);
        string[] files = [.. Enumerable.Range(0, 60).Select(index => $"file{index:00}.dll")];
        await Task.WhenAll(new[] { 0, 1, 30, 59, 60 }.SelectMany(stop => new[] { (stop, true), (stop, false) }).Select(async test =>
        {
            var (stop, byApp) = test;
            string root = Path.Combine(fixture.RootDirectory, $"stop {stop} {byApp}");
            string appDirectory = Path.Combine(root, "app\u2019s & 100%");
            string source = Path.Combine(root, "staging", "new");
            string failure = Path.Combine(root, "failure.txt"), script = Path.Combine(root, "apply.ps1"), launched = Path.Combine(appDirectory, "launched.txt");
            foreach (string directory in new[] { appDirectory, source })
            {
                Directory.CreateDirectory(directory);
                File.Copy(recorder, Path.Combine(directory, "ImageViewer.exe"));
                foreach (string file in files) File.WriteAllText(Path.Combine(directory, file), directory == source ? "new" : "old");
            }
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            File.WriteAllText(Path.Combine(source, "sub", "added.dll"), "new");
            // stop 個目のファイルを動かした直後（元のファイルを退避し、新しいファイルを置く前）に、プロセスを止めます。
            string content = AppUpdateService.BuildPortableUpdateScript(ExitedProcessId(), source, Path.Combine(root, "staging"), Path.Combine(root, "p.zip"),
                appDirectory, image, script, failure, showMessages: false);
            const string swap = "            Move-File ([System.IO.Path]::Combine($newRoot, $relative)) $target";
            Check(content.Split(swap).Length == 2, "the script has one place that puts new files");
            content = content.Replace(swap, $"            if ($relative -eq '{(stop < 60 ? files[stop] : @"sub\added.dll")}') {{ [System.Diagnostics.Process]::GetCurrentProcess().Kill() }}\r\n" + swap);
            File.WriteAllText(script, content, new UTF8Encoding(true));
            using (var process = Process.Start(AppUpdateService.CreateScriptStartInfo(script, root))!) await process.WaitForExitAsync();

            string command = Path.Combine(appDirectory, AppUpdateService.RestoreCommandName), work = Path.Combine(appDirectory, AppUpdateService.WorkDirectoryName);
            Check(File.Exists(command) && File.Exists(Path.Combine(work, AppUpdateService.JournalName)) && !File.Exists(launched), "the interrupted update is recorded");
            Check(stop == 60 || !File.Exists(Path.Combine(appDirectory, files[stop])), "the update really stopped halfway");
            InterruptedUpdate.Cleanup(appDirectory);
            Check(File.Exists(command) && Directory.Exists(Path.Combine(work, "old")), "cleanup keeps the original files");

            if (byApp)
            {
                // 復元の途中でもう一度止まっても、続きから戻せます。
                string restore = Path.Combine(work, AppUpdateService.RestoreScriptName), full = File.ReadAllText(restore);
                string line = "if ($saved) { Move-File $old $target }";
                Check(full.Contains(line, StringComparison.Ordinal), "the restore script puts the original files back");
                string interrupted = Path.Combine(work, "restore-interrupted.ps1");
                File.WriteAllText(interrupted, full.Replace(line, "if ($saved) { [System.Diagnostics.Process]::GetCurrentProcess().Kill() }"), new UTF8Encoding(true));
                using (var process = Process.Start(AppUpdateService.CreateScriptStartInfo(interrupted, root))!) await process.WaitForExitAsync();

                using (new FileStream(Path.Combine(work, AppUpdateService.LockName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    Check(InterruptedUpdate.TryRestore(appDirectory, [image], _ => throw new InvalidOperationException("must not start")),
                        "a start during an update leaves the files to the update");
                ProcessStartInfo? started = null;
                Check(InterruptedUpdate.TryRestore(appDirectory, [image], info => started = info), "the next start restores the files");
                await RunAsync(started!);
            }
            else
            {
                var info = new ProcessStartInfo(command) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = root };
                using var process = Process.Start(info)!;
                await process.WaitForExitAsync();
            }
            await WaitAsync(() => File.Exists(launched) && !AnyRecorderRunning(appDirectory), "the original app was not reopened");
            Check(File.ReadAllText(launched) == (byApp ? $"1|{image}" : "0|"), "the image given at startup is opened after the restore");
            Check(files.All(file => File.ReadAllText(Path.Combine(appDirectory, file)) == "old") && !File.Exists(Path.Combine(appDirectory, "sub", "added.dll")),
                "every file returns to the original version");
            Check(!File.Exists(command) && !Directory.Exists(work), "the restore leaves no work files");
            Check(File.ReadAllText(failure).Contains("元のバージョンに戻しました", StringComparison.Ordinal), "the restore is explained at the next start");
            Check(!InterruptedUpdate.TryRestore(appDirectory, [image], _ => throw new InvalidOperationException("must not start")), "an ordinary start is not affected");
        }));

        // 入れ替えが終わった後に残ったフォルダーは、次に開いたウィンドウが片付けます。使用中なら残します。
        string leftover = Path.Combine(fixture.AppDirectory, AppUpdateService.WorkDirectoryName);
        Directory.CreateDirectory(Path.Combine(leftover, "old"));
        string leftoverLock = Path.Combine(leftover, AppUpdateService.LockName);
        using (new FileStream(leftoverLock, FileMode.Create, FileAccess.ReadWrite, FileShare.None)) InterruptedUpdate.Cleanup(fixture.AppDirectory);
        Check(Directory.Exists(leftover), "a running update is not cleaned up");
        InterruptedUpdate.Cleanup(fixture.AppDirectory);
        Check(!Directory.Exists(leftover), "a finished update is cleaned up");
    }

    private static async Task BrokenRestoreAsync(UpdateFixture fixture)
    {
        // 元に戻す処理も失敗したときは、記録と元のファイルを残し、混ざったアプリを開きません。原因がなくなれば戻せます。
        string appDirectory = Path.Combine(fixture.RootDirectory, "app"), source = Path.Combine(fixture.RootDirectory, "staging", "new");
        string failure = Path.Combine(fixture.RootDirectory, "failure.txt"), script = Path.Combine(fixture.RootDirectory, "apply.ps1");
        string recorder = BuildRecorder(fixture.RootDirectory);
        foreach (string directory in new[] { appDirectory, source })
        {
            Directory.CreateDirectory(directory);
            File.Copy(recorder, Path.Combine(directory, "ImageViewer.exe"));
            foreach (string file in new[] { "a.dll", "b.dll" }) File.WriteAllText(Path.Combine(directory, file), directory == source ? "new" : "old");
        }
        string content = AppUpdateService.BuildPortableUpdateScript(ExitedProcessId(), source, Path.Combine(fixture.RootDirectory, "staging"),
            Path.Combine(fixture.RootDirectory, "p.zip"), appDirectory, null, script, failure, showMessages: false);
        const string swap = "            Move-File ([System.IO.Path]::Combine($newRoot, $relative)) $target";
        // a.dll を入れ替えた後、退避した元の a.dll を開いたままにして、b.dll の入れ替えを失敗させます。
        content = content.Replace(swap, "            if ($relative -eq 'b.dll') { $held = [System.IO.File]::Open([System.IO.Path]::Combine($oldRoot, 'a.dll'), 'Open', 'Read', 'None'); throw 'stopped' }\r\n" + swap);
        File.WriteAllText(script, content, new UTF8Encoding(true));
        await RunScriptAsync(script);
        Check(!File.Exists(Path.Combine(appDirectory, "launched.txt")), "a mixed app is not opened");
        Check(File.Exists(Path.Combine(appDirectory, AppUpdateService.RestoreCommandName)), "the user can still restore the app");
        ProcessStartInfo? started = null;
        Check(InterruptedUpdate.TryRestore(appDirectory, [], info => started = info), "the next start tries again");
        await RunAsync(started!);
        await WaitAsync(() => File.Exists(Path.Combine(appDirectory, "launched.txt")) && !AnyRecorderRunning(appDirectory), "the restored app was not opened");
        Check(new[] { "a.dll", "b.dll" }.All(file => File.ReadAllText(Path.Combine(appDirectory, file)) == "old"), "the second try restores every file");
    }

    private static async Task ReinstalledAfterStopAsync(UpdateFixture fixture)
    {
        // 入れ替えの途中で止まった後に、利用者が ZIP を展開した場合。すべて入れ直していれば触れず、そうでなければ元に戻すか、戻せないことを伝えます。
        string recorder = BuildRecorder(fixture.RootDirectory);
        string[] files = [.. Enumerable.Range(0, 12).Select(index => $"file{index:00}.dll")];
        DateTime oldTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), newTime = oldTime.AddDays(30), thirdTime = oldTime.AddDays(60);
        string[] overlays = ["none", "same", "third", "old", "partial", "unwritable"];
        await Task.WhenAll(new[] { 0, 5, 11 }.SelectMany(stop => overlays.Select(overlay => (stop, overlay))).Select(async test =>
        {
            var (stop, overlay) = test;
            string name = $"{overlay} at {stop}", root = Path.Combine(fixture.RootDirectory, name);
            string appDirectory = Path.Combine(root, "app"), source = Path.Combine(root, "staging", "new");
            string failure = Path.Combine(root, "failure.txt"), script = Path.Combine(root, "apply.ps1");
            Fill(appDirectory, files, "old", oldTime);
            Fill(source, files, "new", newTime);
            // どの版でも同じファイルは、どちらのものでも構いません。
            foreach (string directory in new[] { appDirectory, source }) Fill(directory, ["common.dll"], "same", oldTime);
            foreach (string directory in new[] { appDirectory, source }) File.Copy(recorder, Path.Combine(directory, "ImageViewer.exe"));
            string content = AppUpdateService.BuildPortableUpdateScript(ExitedProcessId(), source, Path.Combine(root, "staging"), Path.Combine(root, "p.zip"),
                appDirectory, null, script, failure, showMessages: false);
            const string swap = "            Move-File ([System.IO.Path]::Combine($newRoot, $relative)) $target";
            content = content.Replace(swap, $"            if ($relative -eq '{files[stop]}') {{ [System.Diagnostics.Process]::GetCurrentProcess().Kill() }}\r\n" + swap);
            File.WriteAllText(script, content, new UTF8Encoding(true));
            using (var process = Process.Start(AppUpdateService.CreateScriptStartInfo(script, root))!) await process.WaitForExitAsync();
            string work = Path.Combine(appDirectory, AppUpdateService.WorkDirectoryName), launched = Path.Combine(appDirectory, "launched.txt");
            Check(!File.Exists(Path.Combine(appDirectory, files[stop])), $"{name}: the update stopped halfway");

            if (overlay == "same") Fill(appDirectory, files, "new", newTime.AddSeconds(1));
            else if (overlay == "third") Fill(appDirectory, files, "third", thirdTime);
            else if (overlay == "old") Fill(appDirectory, files, "old", oldTime);
            else if (overlay == "partial") Fill(appDirectory, files[8..10], "new", newTime);
            string lockPath = Path.Combine(work, AppUpdateService.LockName);
            if (overlay == "unwritable") File.SetAttributes(lockPath, FileAttributes.ReadOnly);

            ProcessStartInfo? started = null;
            Check(InterruptedUpdate.TryRestore(appDirectory, [], info => started = info) && started is not null, $"{name}: the next start checks the files");
            await RunAsync(started!);
            // 8 番と 9 番を入れ替える前に止まり、その 2 つだけが上書きされたときは、元のファイルがどこにもありません。
            bool fails = overlay == "unwritable" || (overlay == "partial" && stop < 8);
            if (fails)
            {
                Check(!File.Exists(launched) && File.Exists(Path.Combine(work, AppUpdateService.JournalName)), $"{name}: a mixed app is not opened");
                Check(File.Exists(failure) && !File.ReadAllText(failure).Contains("戻しました", StringComparison.Ordinal), $"{name}: the reason is kept");
                if (overlay == "unwritable") File.SetAttributes(lockPath, FileAttributes.Normal);
                else Fill(appDirectory, files, "new", newTime);
                Check(InterruptedUpdate.TryRestore(appDirectory, [], info => started = info), $"{name}: the next start tries again");
                await RunAsync(started!);
            }
            await WaitAsync(() => File.Exists(launched) && !AnyRecorderRunning(appDirectory), $"{name}: the app was not opened");
            string expected = overlay switch { "same" => "new", "third" => "third", "partial" when fails => "new", _ => "old" };
            Check(files.All(file => File.ReadAllText(Path.Combine(appDirectory, file)) == expected), $"{name}: every file is of the same version ({expected})");
            Check(File.ReadAllText(failure).Contains(expected == "old" ? "元のバージョンに戻しました" : "そのまま使います", StringComparison.Ordinal), $"{name}: the result is explained");
            Check(!Directory.Exists(work) && !File.Exists(Path.Combine(appDirectory, AppUpdateService.RestoreCommandName)), $"{name}: no work files are left");
        }));

        static void Fill(string directory, string[] names, string text, DateTime time)
        {
            Directory.CreateDirectory(directory);
            foreach (string name in names)
            {
                File.WriteAllText(Path.Combine(directory, name), text);
                File.SetLastWriteTimeUtc(Path.Combine(directory, name), time);
            }
        }
    }

    private static async Task RunAsync(ProcessStartInfo startInfo)
    {
        startInfo.RedirectStandardError = true;
        using var process = Process.Start(startInfo)!;
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Check(process.ExitCode == 0 && error.Length == 0, $"the script ran without errors: {error}");
    }

    private static async Task MissingDigestAsync(UpdateFixture fixture)
    {
        byte[] payload = [1, 2, 3, 4];
        var handler = new MockHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        var service = new AppUpdateService("Ringoacid/image-viewer", new Version(1, 6, 0, 0), fixture.AppDirectory, fixture.DownloadDirectory,
            new HttpClient(handler), startProcess: null, detectInstallerDirectory: _ => true);
        var asset = new AppReleaseAsset("ImageViewerSetup_1.7.0.0.exe", "https://downloads.example.invalid/setup.exe", payload.Length, null);
        var release = new AppReleaseInfo("v1.7.0.0", new Version(1, 7, 0, 0), "1.7.0.0", "", "", null, [asset]);
        // 同じ大きさのファイルがすでにあっても、照合できないので使いません。
        string existing = Path.Combine(fixture.DownloadDirectory, "v1.7.0.0", asset.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        File.WriteAllBytes(existing, [9, 9, 9, 9]);
        var error = await ExpectAsync<AppUpdateException>(() => service.DownloadAssetAsync(release, asset, null, CancellationToken.None),
            "an asset without a digest is refused");
        Check(error.Message.Contains("SHA-256", StringComparison.Ordinal) && handler.RequestCount == 0, "nothing is downloaded without a digest");
    }

    private static Task CleanupAsync(UpdateFixture fixture)
    {
        string running = Path.Combine(fixture.DownloadDirectory, "v1.7.0.0");
        string old = Path.Combine(fixture.DownloadDirectory, "staging-old");
        string script = Path.Combine(fixture.DownloadDirectory, "apply-update-old.ps1");
        string extracted = Path.Combine(fixture.DownloadDirectory, "staging-new");
        foreach (string directory in new[] { running, old, extracted }) Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(running, "setup.exe.tmp"), "downloading");
        File.WriteAllText(Path.Combine(old, "a.dll"), "old");
        File.WriteAllText(script, "old");
        // ZIP から展開したファイルの更新日時は、ビルドした日時（過去）になります。
        File.WriteAllText(Path.Combine(extracted, "b.dll"), "new");
        File.SetLastWriteTimeUtc(Path.Combine(extracted, "b.dll"), DateTime.UtcNow.AddDays(-30));
        var past = DateTime.UtcNow.AddDays(-2);
        foreach (string file in new[] { Path.Combine(old, "a.dll"), script })
        {
            File.SetCreationTimeUtc(file, past);
            File.SetLastWriteTimeUtc(file, past);
        }
        Directory.SetCreationTimeUtc(old, past);
        Directory.SetLastWriteTimeUtc(old, past);

        // ウィンドウを開くたびに、更新の ViewModel が片付けを行います。
        var service = new AppUpdateService(appDirectory: fixture.AppDirectory, downloadDirectory: fixture.DownloadDirectory);
        using (new UpdateViewModel(service, _ => { })) { }
        Check(File.Exists(Path.Combine(running, "setup.exe.tmp")) && File.Exists(Path.Combine(extracted, "b.dll")),
            "opening a window keeps the update in progress");
        Check(!Directory.Exists(old) && !File.Exists(script), "leftovers from an earlier update are removed");
        return Task.CompletedTask;
    }

    private static async Task PortableScriptAsync(UpdateFixture fixture)
    {
        // 角かっこ、空白、引用符を含むフォルダーで、生成したスクリプトを実際に動かします。
        string appDirectory = Path.Combine(fixture.RootDirectory, "app [1] it's");
        string image = Path.Combine(fixture.RootDirectory, "画像 1 [a].png");
        string failure = Path.Combine(fixture.RootDirectory, "failure.txt");
        string launched = Path.Combine(appDirectory, "launched.txt");
        File.WriteAllBytes(image, [1]);
        string recorder = BuildRecorder(fixture.RootDirectory);
        string[] files = ["a.dll", "m.dll", Path.Combine("Assets", "z.ico")];

        string Prepare()
        {
            if (Directory.Exists(appDirectory)) Directory.Delete(appDirectory, recursive: true);
            File.Delete(failure);
            string staging = Path.Combine(fixture.RootDirectory, $"staging-{Guid.NewGuid():N}");
            string source = Path.Combine(staging, "ImageViewer-win-x64");
            foreach (string root in new[] { appDirectory, source })
            {
                Directory.CreateDirectory(Path.Combine(root, "Assets"));
                File.Copy(recorder, Path.Combine(root, "ImageViewer.exe"));
                foreach (string file in files) File.WriteAllText(Path.Combine(root, file), root == source ? "new" : "old");
            }
            File.WriteAllText(Path.Combine(source, "added.dll"), "new");
            File.WriteAllText(Path.Combine(appDirectory, "user.txt"), "keep");
            File.WriteAllText(Path.Combine(staging, "package.zip"), "zip");
            return source;
        }
        async Task<string> RunAsync(string source, int waitSeconds)
        {
            string staging = Path.GetDirectoryName(source)!;
            string zip = Path.Combine(fixture.RootDirectory, "package.zip");
            File.WriteAllText(zip, "zip");
            string script = Path.Combine(fixture.RootDirectory, "apply.ps1");
            File.WriteAllText(script, AppUpdateService.BuildPortableUpdateScript(ExitedProcessId(), source, staging, zip, appDirectory, image,
                script, failure, waitSeconds, showMessages: false), new UTF8Encoding(true));
            await RunScriptAsync(script);
            Check(!File.Exists(script) && !Directory.Exists(staging), "the script removes its temporary files");
            return zip;
        }
        void CheckFiles(string expected, string message)
        {
            foreach (string file in files)
                Check(File.ReadAllText(Path.Combine(appDirectory, file)) == expected, $"{message}: {file}");
            Check(File.Exists(Path.Combine(appDirectory, "added.dll")) == (expected == "new"), $"{message}: added file");
            Check(File.ReadAllText(Path.Combine(appDirectory, "user.txt")) == "keep", $"{message}: other files are kept");
            Check(Directory.GetDirectories(appDirectory).Length == 1, $"{message}: no work folder remains");
        }

        string usedZip = await RunAsync(Prepare(), 30);
        Check(!File.Exists(failure), $"a normal update succeeds: {(File.Exists(failure) ? File.ReadAllText(failure) : "")}");
        CheckFiles("new", "a normal update replaces every file");
        await WaitAsync(() => File.Exists(launched), "the updated app was not started");
        await WaitAsync(() => !AnyRecorderRunning(appDirectory), "the updated app did not exit");
        Check(File.ReadAllText(launched) == $"1|{image}", "a path with spaces is reopened as one argument");
        Check(!File.Exists(usedZip), "the used package is removed");

        // 使用中のファイルが 1 つでもあれば、入れ替えたファイルをすべて戻します。
        string lockedSource = Prepare();
        using (new FileStream(Path.Combine(appDirectory, "m.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await RunAsync(lockedSource, 30);
        CheckFiles("old", "a failed update restores every file");
        Check(File.Exists(failure) && File.ReadAllText(failure).Length > 0, "a failed update records the reason");
        await WaitAsync(() => File.Exists(launched), "the previous version was not reopened after a failure");
        await WaitAsync(() => !AnyRecorderRunning(appDirectory), "the reopened previous version did not exit");

        // 同じフォルダーのアプリが動いたままなら、どのファイルにも触れません。
        string runningSource = Prepare();
        using (var running = Process.Start(new ProcessStartInfo(Path.Combine(appDirectory, "ImageViewer.exe"), "--hold") { UseShellExecute = false })!)
        {
            try { await RunAsync(runningSource, 1); }
            finally
            {
                running.Kill();
                await running.WaitForExitAsync();
            }
        }
        CheckFiles("old", "an update waits for the other windows");
        Check(File.ReadAllText(failure).Contains("ほかのウィンドウ", StringComparison.Ordinal), "the running app is reported");
        await WaitAsync(() => !AnyRecorderRunning(appDirectory), "the reopened app did not exit");
    }

    private static async Task InstallerScriptAsync(UpdateFixture fixture)
    {
        string appDirectory = Path.Combine(fixture.RootDirectory, "installed app");
        string image = Path.Combine(fixture.RootDirectory, "画像 2.png");
        string failure = Path.Combine(fixture.RootDirectory, "failure.txt");
        string launched = Path.Combine(appDirectory, "launched.txt");
        File.WriteAllBytes(image, [1]);
        Directory.CreateDirectory(appDirectory);
        string recorder = BuildRecorder(fixture.RootDirectory);
        File.Copy(recorder, Path.Combine(appDirectory, "ImageViewer.exe"));
        foreach (int exitCode in new[] { 0, 5 })
        {
            File.Delete(launched);
            string setupDirectory = Path.Combine(fixture.RootDirectory, $"setup {exitCode}");
            Directory.CreateDirectory(setupDirectory);
            string setup = Path.Combine(setupDirectory, "setup.exe");
            File.Copy(recorder, setup);
            File.WriteAllText(Path.Combine(setupDirectory, "exit.txt"), exitCode.ToString());
            string script = Path.Combine(fixture.RootDirectory, "install.ps1");
            File.WriteAllText(script, AppUpdateService.BuildInstallerUpdateScript(ExitedProcessId(), setup, appDirectory, image, script, failure),
                new UTF8Encoding(true));
            await RunScriptAsync(script);
            string arguments = File.ReadAllText(Path.Combine(setupDirectory, "launched.txt"));
            Check(arguments == $"4|/SILENT|/CLOSEAPPLICATIONS|/NORESTART|/DIR={appDirectory}", $"setup receives its arguments: {arguments}");
            await WaitAsync(() => File.Exists(launched), "the app was not reopened after setup");
            Check(File.ReadAllText(launched) == $"1|{image}", "the image is reopened after setup");
            Check(File.Exists(failure) == (exitCode != 0) && File.Exists(setup) == (exitCode != 0),
                "a failed setup is reported and keeps the verified file");
        }
        Check(File.ReadAllText(failure).Contains('5'), "the setup exit code is reported");
        await WaitAsync(() => !AnyRecorderRunning(appDirectory), "the reopened app did not exit");
    }

    /// <summary>受け取った引数を隣の launched.txt に書く小さな実行ファイルを、Windows に付属するコンパイラーで作ります。</summary>
    private static string BuildRecorder(string directory)
    {
        string source = Path.Combine(directory, "Recorder.cs");
        string output = Path.Combine(directory, "Recorder.exe");
        File.WriteAllText(source, """
            using System; using System.IO; using System.Threading;
            static class Recorder {
                static int Main(string[] args) {
                    if (args.Length == 1 && args[0] == "--hold") { Thread.Sleep(30000); return 0; }
                    string directory = AppDomain.CurrentDomain.BaseDirectory;
                    string file = Path.Combine(directory, "launched.txt");
                    File.WriteAllText(file + ".tmp", args.Length + "|" + string.Join("|", args));
                    File.Move(file + ".tmp", file);
                    string exit = Path.Combine(directory, "exit.txt");
                    return File.Exists(exit) ? int.Parse(File.ReadAllText(exit)) : 0;
                }
            }
            """);
        string compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
        using var process = Process.Start(new ProcessStartInfo(compiler, $"/nologo /target:winexe /out:\"{output}\" \"{source}\"")
        {
            UseShellExecute = false, CreateNoWindow = true,
        })!;
        process.WaitForExit();
        Check(process.ExitCode == 0 && File.Exists(output), "the argument recorder could be built");
        return output;
    }

    private static async Task RunScriptAsync(string script)
    {
        string powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        using var process = Process.Start(new ProcessStartInfo(powerShell, $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        })!;
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Check(process.ExitCode == 0 && error.Length == 0, $"the update script ran without errors: {error}");
    }

    private static int ExitedProcessId()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "whoami.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.Id;
    }

    private static bool AnyRecorderRunning(string directory) => Process.GetProcessesByName("ImageViewer").Any(process =>
    {
        using (process)
        {
            try { return process.MainModule?.FileName.StartsWith(directory, StringComparison.OrdinalIgnoreCase) == true; }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
        }
    });

    private static async Task ViewModelAndUiAsync(UpdateFixture fixture)
    {
        EnsureApplication();
        byte[] setupPayload = Encoding.UTF8.GetBytes("installer-bytes-1.7.0.0");
        string sha256 = Sha256Hex(setupPayload);
        const string setupUrl = "https://github.com/Ringoacid/image-viewer/releases/download/v1.7.0.0/ImageViewerSetup_1.7.0.0.exe";
        string apiJson = JsonSerializer.Serialize(new
        {
            tag_name = "v1.7.0.0",
            name = "Image Viewer 1.7.0.0",
            body = "新機能",
            html_url = "https://github.com/Ringoacid/image-viewer/releases/tag/v1.7.0.0",
            published_at = "2026-11-27T00:00:00Z",
            draft = false,
            prerelease = false,
            assets = new[]
            {
                new
                {
                    name = "ImageViewerSetup_1.7.0.0.exe",
                    size = setupPayload.Length,
                    browser_download_url = setupUrl,
                    digest = $"sha256:{sha256}",
                },
            },
        });

        var launched = new List<ProcessStartInfo>();
        string? openedUrl = null;
        var service = new AppUpdateService(
            repository: "Ringoacid/image-viewer",
            currentVersion: new Version(1, 6, 0, 0),
            appDirectory: fixture.AppDirectory,
            downloadDirectory: fixture.DownloadDirectory,
            httpClient: new HttpClient(new MockHttpHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsoluteUri == setupUrl ? new ByteArrayContent(setupPayload)
                    : new StringContent(apiJson, Encoding.UTF8, "application/json"),
            })),
            startProcess: info => launched.Add(info),
            detectInstallerDirectory: _ => true);

        // 前回の更新に失敗した理由は、次に起動したときに一度だけ表示します。
        Directory.CreateDirectory(fixture.DownloadDirectory);
        File.WriteAllText(Path.Combine(fixture.DownloadDirectory, "last-update-failure.txt"), "使用中のファイルがあります。");
        using (var failed = new UpdateViewModel(service, _ => { }))
        {
            Check(failed.IsBannerVisible && failed.SummaryText.Contains("使用中のファイルがあります。", StringComparison.Ordinal),
                "a failed update is explained at the next start");
            failed.DismissBannerCommand.Execute(null);
            Check(!failed.IsBannerVisible, "the failure notice can be dismissed");
        }

        var updateVm = new UpdateViewModel(service, url => openedUrl = url);
        Check(!updateVm.IsBannerVisible, "the failure notice appears only once");
        var store = new ViewerSettingsStore(Path.Combine(fixture.RootDirectory, "settings", "settings.json"));
        var vm = new ViewerViewModel(store, new StaticImagePrefetch(), updateVm);
        var window = new ViewerWindow([], vm, enableStartupUpdateCheck: true);
        PrepareWindow(window);
        try
        {
            window.Show();
            await WaitAsync(() => window.IsLoaded && vm.Update.HasUpdate, "startup update check did not find the mock release");
            await LayoutAsync(window);

            var banner = (FrameworkElement)window.FindName("UpdateNotificationBanner");
            var dot = (FrameworkElement)window.FindName("UpdateBadgeDot");
            Check(banner.IsVisible && dot.IsVisible, "update banner and settings badge dot appear when an update is available");
            Check(vm.Update.StatusMessage.Contains("1.7.0.0", StringComparison.Ordinal), "status message names the release");
            SaveVisual(window, Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview", "viewer-update-banner.png"));

            // 全画面では通知バナーを隠します。
            window.Opacity = 0;
            window.ToggleFullScreen();
            await LayoutAsync(window);
            Check(!banner.IsVisible, "fullscreen hides the update banner");
            window.ToggleFullScreen();
            await LayoutAsync(window);
            Check(banner.IsVisible, "exiting fullscreen restores the update banner");

            // バナーを閉じても、設定ボタンのドットは残ります。
            vm.Update.DismissBannerCommand.Execute(null);
            await LayoutAsync(window);
            Check(!banner.IsVisible && dot.IsVisible, "dismissing banner keeps the settings badge dot");

            // 設定画面での表示・設定永続化・リリースページ起動を確認します。
            var settings = new ViewerSettingsWindow(vm) { Owner = window };
            PrepareWindow(settings);
            try
            {
                settings.Show();
                await WaitAsync(() => settings.IsLoaded, "settings window did not load");
                await LayoutAsync(settings);
                var startupCheckBox = (CheckBox)settings.FindName("CheckUpdatesOnStartupCheckBox");
                Check(startupCheckBox.IsChecked == true, "startup update check defaults to on");
                Check(((TextBlock)settings.FindName("UpdateSummaryText")).Text.Contains("1.7.0.0", StringComparison.Ordinal),
                    "settings summary displays the available version");
                Check(((FrameworkElement)settings.FindName("InstallUpdateButton")).IsVisible,
                    "settings show the install button when an update is available");
                Check(((FrameworkElement)settings.FindName("OpenReleasePageButton")).IsVisible,
                    "settings show the release page button");
                ((FrameworkElement)settings.FindName("UpdateSettingsCard")).BringIntoView();
                await LayoutAsync(settings);
                SaveVisual(settings, Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview", "viewer-update-settings.png"));

                startupCheckBox.IsChecked = false;
                await LayoutAsync(settings);
                Check(!store.Load().CheckForUpdatesOnStartup, "toggling startup update check persists to settings.json");

                vm.Update.OpenReleasePageCommand.Execute(null);
                Check(openedUrl == "https://github.com/Ringoacid/image-viewer/releases/tag/v1.7.0.0",
                    "open release page command opens the GitHub release URL");
            }
            finally { settings.Close(); }

            // 更新のインストールでダウンロード → スクリプト起動 → 終了要求が行われます。
            bool shutdownRequested = false;
            vm.Update.RequestShutdown = () => shutdownRequested = true;
            await vm.Update.InstallUpdateCommand.ExecuteAsync(null);
            Check(launched.Count == 1 && shutdownRequested,
                "install command downloads the asset, launches the update script, and requests shutdown");
        }
        finally { window.Close(); }
    }

    private static byte[] CreatePortableZipBytes(string rootDirectory, bool wrapInFolder)
    {
        string path = Path.Combine(rootDirectory, $"build-{Guid.NewGuid():N}.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            string prefix = wrapInFolder ? "ImageViewer-win-x64/" : "";
            var exe = archive.CreateEntry($"{prefix}ImageViewer.exe");
            using (var writer = new StreamWriter(exe.Open())) writer.Write("fake-exe");
            var dll = archive.CreateEntry($"{prefix}Assets/app.ico");
            using (var writer = new StreamWriter(dll.Open())) writer.Write("fake-ico");
        }
        byte[] bytes = File.ReadAllBytes(path);
        File.Delete(path);
        return bytes;
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static async Task<TException> ExpectAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException ex)
        {
            return ex;
        }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}: {message}");
    }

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

    private static async Task WaitAsync(Func<bool> condition, string message)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(message);
            await Task.Delay(15);
        }
    }

    private static async Task LayoutAsync(Window window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void SaveVisual(Window window, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var visual = (FrameworkElement)window.Content;
        var image = new RenderTargetBitmap((int)Math.Ceiling(visual.ActualWidth), (int)Math.Ceiling(visual.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }

    private sealed class UpdateFixture
    {
        private readonly string artifacts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "artifacts"));
        public string RootDirectory { get; }
        public string AppDirectory { get; }
        public string DownloadDirectory { get; }

        public UpdateFixture()
        {
            RootDirectory = Path.Combine(artifacts, $"更新テスト-{Guid.NewGuid():N}");
            AppDirectory = Path.Combine(RootDirectory, "app");
            DownloadDirectory = Path.Combine(RootDirectory, "updates");
            Directory.CreateDirectory(AppDirectory);
        }

        public void Cleanup()
        {
            string absolute = Path.GetFullPath(RootDirectory);
            Check(absolute.StartsWith(artifacts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "update fixture cleanup stays inside artifacts");
            if (Directory.Exists(absolute))
                Directory.Delete(absolute, recursive: true);
        }
    }
}
