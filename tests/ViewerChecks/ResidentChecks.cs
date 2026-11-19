using System.Diagnostics;
using System.IO;
using ImageViewer.Helpers;
using ImageViewer.Helpers.Ocr;
using ImageViewer.Helpers.Resident;
using ImageViewer.Models;
using ImageViewer.ViewModels.Windows;
using Microsoft.Win32;

namespace ViewerChecks;

/// <summary>
/// 常駐（ウィンドウを閉じてもプロセスを残す機能）の設定、起動要求の受け渡し、自動起動の登録、PP-OCR のモデルの保持を確認します。
/// 通信の名前とレジストリのキーは検証専用のものへ差し替えるため、実際に常駐しているアプリや、利用者の設定には触れません。
/// </summary>
internal static class ResidentChecks
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return ("resident settings default to off and are saved only when changed", SettingsAsync);
        yield return ("a launch without a resident process starts normally and quickly", NoResidentAsync);
        yield return ("a launch is forwarded to the resident process with a full path", ForwardAsync);
        yield return ("installer and unknown switches are never forwarded", SwitchesAsync);
        yield return ("autostart is registered and removed under a test key", AutostartAsync);
        yield return ("the OCR engine cache stays empty unless enabled and survives a failed preload", OcrCacheAsync);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string NewRoot()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "artifacts", $"resident-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task SettingsAsync()
    {
        string root = NewRoot();
        try
        {
            var store = new ViewerSettingsStore(Path.Combine(root, "settings.json"));
            Check(!new ViewerSettings().ResidentMode && !new ViewerSettings().KeepOcrModelLoaded, "Both resident settings must default to off.");
            var vm = new ViewerViewModel(store);
            await vm.InitializeAsync([]);
            Check(!vm.ResidentMode && !vm.KeepOcrModelLoaded, "A first start must not be resident.");
            Check(!vm.Ocr.KeepEngine, "The OCR engine must not be kept by default.");
            Check(!File.Exists(store.FilePath), "Initialization must not create a settings file.");

            vm.ResidentMode = true;
            vm.KeepOcrModelLoaded = true;
            var saved = store.Load();
            Check(saved.ResidentMode && saved.KeepOcrModelLoaded, "Both settings must be saved when they change.");
            Check(vm.Ocr.KeepEngine, "Turning the setting on must let the OCR view model keep its engine.");
            vm.Close();

            var reopened = new ViewerViewModel(store);
            Check(reopened.ResidentMode && reopened.KeepOcrModelLoaded && reopened.Ocr.KeepEngine,
                "The settings must be restored on the next start.");
            reopened.KeepOcrModelLoaded = false;
            Check(!reopened.Ocr.KeepEngine && !store.Load().KeepOcrModelLoaded, "Turning the setting off must stop keeping the engine.");
            reopened.Close();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static Task NoResidentAsync()
    {
        string previous = ResidentProtocol.NameSuffixOverride ?? "";
        ResidentProtocol.NameSuffixOverride = $"checks-none-{Guid.NewGuid():N}";
        try
        {
            var stopwatch = Stopwatch.StartNew();
            bool forwarded = ResidentProtocol.TryForward([Path.Combine(AppContext.BaseDirectory, "none.png")]);
            Check(!forwarded, "Without a resident process nothing can be forwarded.");
            // 常駐していないときの起動に、待ち時間を加えてはいけません。
            Check(stopwatch.ElapsedMilliseconds < 500, $"Detecting no resident process took {stopwatch.ElapsedMilliseconds} ms.");
            Check(!ResidentProtocol.TryForward([]), "An empty launch without a resident process starts normally.");
        }
        finally { ResidentProtocol.NameSuffixOverride = previous.Length == 0 ? null : previous; }
        return Task.CompletedTask;
    }

    private static async Task ForwardAsync()
    {
        string previous = ResidentProtocol.NameSuffixOverride ?? "";
        ResidentProtocol.NameSuffixOverride = $"checks-{Guid.NewGuid():N}";
        var received = new List<ResidentRequest>();
        var signal = new SemaphoreSlim(0);
        using var owner = new Mutex(true, ResidentProtocol.MutexName, out bool created);
        try
        {
            Check(created, "The test mutex name must be unused.");
            using var server = new ResidentProtocol.Server(request =>
            {
                lock (received) received.Add(request);
                signal.Release();
            });
            server.Start();
            await Task.Delay(100);

            string relative = Path.Combine("sub", "画像 1.png");
            // 起動した側の作業フォルダーを基準に、フルパスへ直して渡します。
            bool forwarded = await Task.Run(() => ResidentProtocol.TryForward([relative]));
            Check(forwarded, "A launch must be forwarded to the resident process.");
            Check(await signal.WaitAsync(3000), "The resident process must receive the request.");
            Check(received[^1].OpenWindow && received[^1].Path == Path.GetFullPath(relative),
                $"The full path must be forwarded, got '{received[^1].Path}'.");

            Check(await Task.Run(() => ResidentProtocol.TryForward([])), "A launch without a path must be forwarded too.");
            Check(await signal.WaitAsync(3000), "The empty launch must be received.");
            Check(received[^1].OpenWindow && received[^1].Path.Length == 0, "An empty launch opens a blank viewer.");

            Check(await Task.Run(() => ResidentProtocol.TryForward([ResidentProtocol.ResidentSwitch])),
                "The resident switch must detect the resident process.");
            Check(await signal.WaitAsync(3000), "The resident switch must reach the server.");
            Check(!received[^1].OpenWindow, "The resident switch must not open a window.");

            // 同時に起動した 3 つも、すべて届きます。
            var launches = Enumerable.Range(0, 3).Select(i => Task.Run(() => ResidentProtocol.TryForward([$"同時 {i}.png"]))).ToArray();
            Check((await Task.WhenAll(launches)).All(result => result), "Simultaneous launches must all be forwarded.");
            for (int i = 0; i < 3; i++) Check(await signal.WaitAsync(3000), "Simultaneous launches must all be received.");
            Check(received.Count == 6, $"Expected 6 requests, got {received.Count}.");
        }
        finally
        {
            ResidentProtocol.NameSuffixOverride = previous.Length == 0 ? null : previous;
        }
    }

    private static Task SwitchesAsync()
    {
        string previous = ResidentProtocol.NameSuffixOverride ?? "";
        ResidentProtocol.NameSuffixOverride = $"checks-switch-{Guid.NewGuid():N}";
        using var owner = new Mutex(true, ResidentProtocol.MutexName, out bool created);
        try
        {
            Check(created, "The test mutex name must be unused.");
            var received = 0;
            using var server = new ResidentProtocol.Server(_ => Interlocked.Increment(ref received));
            server.Start();
            // 関連付けの変更など、"--" で始まる引数は、常駐プロセスがあっても通常の起動処理に任せます。
            Check(!ResidentProtocol.TryForward(["--set-default-associations", ".png", "--association-report", "C:\\x.txt"]),
                "Association switches must be handled by the normal startup.");
            Check(!ResidentProtocol.TryForward(["--unknown"]), "Unknown switches must not be forwarded.");
            Thread.Sleep(200);
            Check(Volatile.Read(ref received) == 0, "No request may reach the resident process for those switches.");
        }
        finally { ResidentProtocol.NameSuffixOverride = previous.Length == 0 ? null : previous; }
        return Task.CompletedTask;
    }

    private static Task AutostartAsync()
    {
        string keyPath = $@"Software\ImageViewerChecks\{Guid.NewGuid():N}";
        string oldKey = ResidentService.AutostartKeyPath;
        ResidentService.AutostartKeyPath = keyPath;
        ResidentService.ExecutablePathOverride = @"C:\Program Files\Image Viewer\ImageViewer.exe";
        try
        {
            Check(!ResidentService.IsAutostartRegistered(), "The test key must start empty.");
            ResidentService.SetAutostart(true);
            using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
            {
                Check(key?.GetValue("ImageViewer") as string == "\"C:\\Program Files\\Image Viewer\\ImageViewer.exe\" --resident",
                    "The autostart command must quote the path and start without a window.");
            }
            ResidentService.SetAutostart(false);
            Check(!ResidentService.IsAutostartRegistered(), "Turning resident off must remove the autostart entry.");

            // ImageViewer.exe 以外（dotnet run など）からは、登録しません。
            ResidentService.ExecutablePathOverride = @"C:\Program Files\dotnet\dotnet.exe";
            ResidentService.SetAutostart(true);
            Check(!ResidentService.IsAutostartRegistered(), "Only ImageViewer.exe may be registered.");
        }
        finally
        {
            ResidentService.AutostartKeyPath = oldKey;
            ResidentService.ExecutablePathOverride = null;
            try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\ImageViewerChecks", throwOnMissingSubKey: false); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
        return Task.CompletedTask;
    }

    private static async Task OcrCacheAsync()
    {
        using var cache = new OcrEngineCache();
        Check(!cache.Enabled && cache.Count == 0, "The cache must start disabled and empty.");
        Check(cache.Take("model") is null, "Nothing can be taken from an empty cache.");
        // 無効のときは先読みしません。
        bool created = false;
        await cache.PreloadAsync("model", () => { created = true; throw new InvalidOperationException(); });
        Check(!created, "A disabled cache must not preload.");

        cache.Enabled = true;
        // 先読みに失敗しても、待っている側は取り出せないだけで、例外を受け取りません。
        var preload = cache.PreloadAsync("model", () => throw new InvalidOperationException("model is missing"));
        Check(await cache.TakeAsync("model") is null, "A failed preload leaves the cache empty.");
        try { await preload; } catch (InvalidOperationException) { }
        Check(cache.Count == 0 && !cache.Contains("model"), "A failed preload must not leave an entry.");
        // 失敗した後も、もう一度先読みできます。
        var second = cache.PreloadAsync("model", () => throw new InvalidOperationException("still missing"));
        try { await second; } catch (InvalidOperationException) { }
        Check(!ReferenceEquals(preload, second), "A new preload must start after a failure.");
        cache.Enabled = false;
        Check(cache.Count == 0, "Disabling the cache clears it.");
    }
}
