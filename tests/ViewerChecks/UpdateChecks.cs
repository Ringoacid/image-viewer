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
            && installerContent.Contains("アプリ''フォルダー", StringComparison.Ordinal)
            && installerContent.Contains("画像''1.png", StringComparison.Ordinal),
            "installer script escapes quotes, waits for parent PID, runs silent Inno Setup, and reopens the image");

        string portableScript = service.LaunchUpdateInstall(nestedZipPath, AppInstallKind.Portable, sampleImage);
        Check(File.Exists(portableScript) && launched.Count == 2, "portable update extracts and launches a script");
        string portableContent = File.ReadAllText(portableScript, Encoding.UTF8);
        Check(portableContent.Contains("Copy-Item", StringComparison.Ordinal)
            && portableContent.Contains("アプリ''フォルダー", StringComparison.Ordinal),
            "portable script copies extracted files into the app directory");
        return Task.CompletedTask;
    }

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

        var updateVm = new UpdateViewModel(service, url => openedUrl = url);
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
