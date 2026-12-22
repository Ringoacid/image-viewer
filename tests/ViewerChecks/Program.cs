using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using ImageViewer.Helpers;
using ImageViewer.Models;
using ImageViewer.ViewModels.Windows;
using OpenCvSharp;

namespace ViewerChecks;

internal static class Program
{
    private static int failures;
    private static int checks;

    [STAThread]
    private static int Main(string[] args)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        int exitCode = 1;
        dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (args.SequenceEqual(new[] { "--settings-lifecycle" }))
                {
                    var test = AnimationChecks.SettingsLifecycleCase();
                    await CheckAsync(test.Name, _ => test.Run());
                }
                else if (args.SequenceEqual(new[] { "--themes" }))
                {
                    foreach (var test in ThemeChecks.Cases())
                        await CheckAsync(test.Name, _ => test.Run());
                }
                else if (args.SequenceEqual(new[] { "--decoder" }))
                {
                    foreach (var test in DecoderChecks.Cases())
                        await CheckAsync(test.Name, _ => test.Run());
                }
                else if (args.SequenceEqual(new[] { "--prefetch" }))
                {
                    foreach (var test in PrefetchChecks.Cases())
                        await CheckAsync(test.Name, _ => test.Run());
                }
                else if (args.SequenceEqual(new[] { "--ocr" }))
                {
                    foreach (var test in OcrChecks.Cases())
                        await CheckAsync(test.Name, _ => test.Run());
                }
                else if (args.SequenceEqual(new[] { "--resident" }))
                {
                    foreach (var test in ResidentChecks.Cases())
                        await CheckAsync(test.Name, _ => test.Run());
                }
                else if (args.SequenceEqual(new[] { "--file-actions" }))
                {
                    foreach (var test in FileActionChecks.Cases())
                        await CheckAsync(test.Name, _ => test.Run());
                }
                else if (args.SequenceEqual(new[] { "--update" }))
                {
                    foreach (var test in UpdateChecks.Cases())
                        await CheckAsync(test.Name, _ => test.Run());
                }
                else if (args.Length == 0)
                {
                    await RunChecksAsync();
                }
                else
                {
                    throw new ArgumentException("Usage: ViewerChecks [--settings-lifecycle | --themes | --decoder | --prefetch | --ocr | --resident | --file-actions | --update]");
                }
                Console.WriteLine($"{checks - failures}/{checks} checks passed.");
                exitCode = failures == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"FAIL harness: {ex}");
            }
            finally
            {
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }
        }));
        Dispatcher.Run();
        return exitCode;
    }

    private static async Task RunChecksAsync()
    {
        foreach (var test in DecoderChecks.Cases())
        {
            await CheckAsync(test.Name, _ => test.Run());
        }
        foreach (var test in PrefetchChecks.Cases())
        {
            await CheckAsync(test.Name, _ => test.Run());
        }
        foreach (var test in AssociationChecks.Cases())
        {
            await CheckAsync(test.Name, _ =>
            {
                test.Run();
                return Task.CompletedTask;
            });
        }
        foreach (var test in AnimationChecks.Cases())
        {
            await CheckAsync(test.Name, _ => test.Run());
        }
        foreach (var test in ThemeChecks.Cases())
        {
            await CheckAsync(test.Name, _ => test.Run());
        }
        foreach (var test in OcrChecks.Cases())
        {
            await CheckAsync(test.Name, _ => test.Run());
        }
        foreach (var test in FileActionChecks.Cases())
        {
            await CheckAsync(test.Name, _ => test.Run());
        }
        foreach (var test in ResidentChecks.Cases())
        {
            await CheckAsync(test.Name, _ => test.Run());
        }
        foreach (var test in UpdateChecks.Cases())
        {
            await CheckAsync(test.Name, _ => test.Run());
        }
        await CheckAsync("default restoration is off", async fixture =>
        {
            var store = fixture.CreateStore();
            var settings = store.Load();
            Assert(!settings.RestoreLastImage && settings.LastImagePath is null, "Missing settings must use the defaults.");
            var vm = new ViewerViewModel(store);
            await vm.InitializeAsync([]);
            Assert(!vm.RestoreLastImage && vm.CurrentImage is null && vm.CurrentImagePath is null, "First startup must be empty.");
            Assert(!File.Exists(store.FilePath), "Initialization must not create a settings file.");
            vm.Close();
        });

        await CheckAsync("disabled restoration retains the remembered path", async fixture =>
        {
            var store = fixture.CreateStore();
            store.Save(new ViewerSettings { RestoreLastImage = false, LastImagePath = fixture.Image2 });
            var vm = new ViewerViewModel(store);
            await vm.InitializeAsync([]);
            Assert(vm.CurrentImage is null && vm.CurrentImagePath is null, "Disabled startup must not decode the previous image.");
            vm.Close();
            AssertPath(fixture.Image2, store.Load().LastImagePath, "Disabling restoration must retain the remembered path.");
        });

        await CheckAsync("enabled restoration reopens the previous image", async fixture =>
        {
            var store = fixture.CreateStore();
            store.Save(new ViewerSettings { RestoreLastImage = true, LastImagePath = fixture.Image2 });
            var vm = new ViewerViewModel(store);
            await vm.InitializeAsync([]);
            AssertImage(vm, fixture.Image2, "2 / 3");
            Assert(vm.CurrentImage!.PixelWidth == 40 && vm.CurrentImage.PixelHeight == 24, "The restored image must be decoded.");
            vm.Close();
        });

        await CheckAsync("JPEG EXIF orientation is applied", fixture =>
        {
            // 左半分が赤、右半分が青の横長画像に「時計回りに90度回転して表示」を指定します。
            using var source = new Mat(20, 40, MatType.CV_8UC3, new Scalar(255, 0, 0));
            source[new Rect(0, 0, 20, 20)].SetTo(new Scalar(0, 0, 255));
            Assert(Cv2.ImEncode(".jpg", source, out var encoded), "Could not encode the orientation fixture.");
            byte[] exif =
            [
                0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
                (byte)'I', (byte)'I', 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
                0x01, 0x00, 0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00,
            ];
            byte[] bytes = [.. encoded[..2], .. exif, .. encoded[2..]];
            string path = Path.Combine(fixture.ImageDirectory, "回転 6.jpg");
            File.WriteAllBytes(path, bytes);

            using var decoded = ViewerImageDecoder.Decode(path);
            AssertRotatedClockwise(decoded.Frames[0], "file path");
            using var prefetched = ViewerImageDecoder.DecodeForPrefetch(path);
            AssertRotatedClockwise(prefetched.Frames[0], "shared snapshot prefetch");
            // 日本語パスでショートパスを使えない環境では、バイト列からのデコードに切り替わります。
            using var fallback = Cv2.ImDecode(bytes, OpenCvWpfHelper.GetReadMode(bytes));
            AssertRotatedClockwise(OpenCvWpfHelper.ToBitmapSource(fallback), "byte fallback");
            Assert(OpenCvWpfHelper.GetReadMode([0x89, 0x50, 0x4E, 0x47]) == ImreadModes.Unchanged, "PNG must keep its alpha channel.");
            return Task.CompletedTask;

            static void AssertRotatedClockwise(System.Windows.Media.Imaging.BitmapSource image, string route)
            {
                Assert(image.PixelWidth == 20 && image.PixelHeight == 40,
                    $"{route}: expected 20x40, got {image.PixelWidth}x{image.PixelHeight}.");
                var top = new byte[3];
                var bottom = new byte[3];
                image.CopyPixels(new System.Windows.Int32Rect(10, 5, 1, 1), top, 3, 0);
                image.CopyPixels(new System.Windows.Int32Rect(10, 34, 1, 1), bottom, 3, 0);
                Assert(top[2] > 200 && top[0] < 60, $"{route}: the top half must be red.");
                Assert(bottom[0] > 200 && bottom[2] < 60, $"{route}: the bottom half must be blue.");
            }
        });

        await CheckAsync("missing previous image starts empty", async fixture =>
        {
            var store = fixture.CreateStore();
            string missingPath = Path.Combine(fixture.ImageDirectory, "missing.png");
            store.Save(new ViewerSettings { RestoreLastImage = true, LastImagePath = missingPath });
            var vm = new ViewerViewModel(store);
            await vm.InitializeAsync([]);
            Assert(vm.CurrentImage is null && !vm.IsBusy, "Missing restoration must leave an idle empty viewer.");
            Assert(vm.StatusMessage.Contains("見つかりません", StringComparison.Ordinal), "The missing image must be reported.");
            AssertPath(missingPath, store.Load().LastImagePath, "A missing image must not silently erase the remembered path.");
            vm.Close();
        });

        await CheckAsync("command-line image takes priority", async fixture =>
        {
            var store = fixture.CreateStore();
            store.Save(new ViewerSettings { RestoreLastImage = true, LastImagePath = fixture.Image2 });
            var vm = new ViewerViewModel(store);
            await vm.InitializeAsync([fixture.Image10]);
            AssertImage(vm, fixture.Image10, "3 / 3");
            AssertPath(fixture.Image10, store.Load().LastImagePath, "The command-line image must become the remembered image.");
            vm.Close();
        });

        await CheckAsync("direct images use natural order and mixed-case extensions", async fixture =>
        {
            var vm = new ViewerViewModel(fixture.CreateStore());
            await vm.OpenPathAsync(fixture.Image1);
            AssertImage(vm, fixture.Image1, "1 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image2, "2 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "3 / 3");
            await vm.OpenPathAsync(fixture.ImageDirectory);
            AssertImage(vm, fixture.Image1, "1 / 3");
            vm.Close();
        });

        await CheckAsync("Explorer view order merges into the folder catalog", fixture =>
        {
            string[] catalog = DirectoryImageCatalog.Read(fixture.ImageDirectory);
            string text = Path.Combine(fixture.ImageDirectory, "note.txt");
            string folder = Path.Combine(fixture.ImageDirectory, "sub");
            // 画像以外は除き、エクスプローラーに出ていない画像は自然順で末尾に置きます。大文字小文字の違いも同じファイルとして扱います。
            string[] merged = DirectoryImageCatalog.ApplyViewOrder(catalog, [folder, fixture.Image10.ToUpperInvariant(), text]);
            Assert(merged.SequenceEqual([fixture.Image10, fixture.Image1, fixture.Image2], StringComparer.Ordinal),
                $"Unexpected merged order: {string.Join(", ", merged.Select(Path.GetFileName))}");
            Assert(ReferenceEquals(catalog, DirectoryImageCatalog.ApplyViewOrder(catalog, null)), "A missing view must keep the natural order.");
            Assert(DirectoryImageCatalog.ApplyViewOrder(catalog, []).SequenceEqual(catalog), "An empty view must keep the natural order.");
            return Task.CompletedTask;
        });

        await CheckAsync("navigation follows the Explorer view order", async fixture =>
        {
            var vm = new ViewerViewModel(fixture.CreateStore());
            (string Directory, string? Selected)? request = null;
            vm.ReadExplorerOrder = (directory, selected) =>
            {
                request = (directory, selected);
                return Task.FromResult<ExplorerViewItems?>(new([fixture.Image10, fixture.Image1, fixture.Image2], IsFolder: true));
            };
            await vm.OpenPathAsync(fixture.Image1);
            Assert(request is { } r && string.Equals(r.Directory, fixture.ImageDirectory, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.Selected, fixture.Image1, StringComparison.OrdinalIgnoreCase),
                "The Explorer order must be read for the opened file's folder.");
            AssertImage(vm, fixture.Image1, "2 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image2, "3 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "1 / 3");
            await vm.PreviousImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image2, "3 / 3");
            await vm.OpenPathAsync(fixture.ImageDirectory);
            Assert(request is { Selected: null }, "Opening a folder must not prefer a selected file.");
            AssertImage(vm, fixture.Image10, "1 / 3");
            vm.Close();
        });

        await CheckAsync("navigation follows Explorer search results across folders", async fixture =>
        {
            // 検索結果には、別のフォルダーにある同じ名前のファイルや、画像以外のファイルも並びます。
            string otherDirectory = Path.Combine(fixture.RootDirectory, "検索 フォルダー");
            Directory.CreateDirectory(otherDirectory);
            string sameName = Path.Combine(otherDirectory, Path.GetFileName(fixture.Image1));
            File.Copy(fixture.Image1, sameName);
            string[] results = [sameName, Path.Combine(otherDirectory, "note.txt"), fixture.Image1, fixture.Image10];
            var vm = new ViewerViewModel(fixture.CreateStore());
            vm.ReadExplorerOrder = (directory, selected) => Task.FromResult<ExplorerViewItems?>(
                selected is null ? null : new(results, IsFolder: false));
            await vm.OpenPathAsync(fixture.Image1);
            AssertImage(vm, fixture.Image1, "2 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "3 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, sameName, "1 / 3");
            AssertPath(otherDirectory, vm.FolderPath, "The folder must follow the image shown from the search results.");
            await vm.PreviousImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "3 / 3");

            // 検索結果に開いたファイルがなければ、フォルダーの画像で切り替えます。
            await vm.OpenPathAsync(fixture.Image2);
            AssertImage(vm, fixture.Image2, "2 / 3");
            await vm.OpenPathAsync(fixture.ImageDirectory);
            AssertImage(vm, fixture.Image1, "1 / 3");
            vm.Close();
        });

        await CheckAsync("navigation wraps at both ends", async fixture =>
        {
            var vm = new ViewerViewModel(fixture.CreateStore());
            await vm.OpenPathAsync(fixture.Image1);
            await vm.PreviousImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "3 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image1, "1 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "3 / 3");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image1, "1 / 3");
            vm.Close();
        });

        await CheckAsync("corrupt images are skipped in both directions", async fixture =>
        {
            var vm = new ViewerViewModel(fixture.CreateStore());
            await vm.OpenPathAsync(fixture.Image2);
            AssertImage(vm, fixture.Image2, "2 / 4");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "4 / 4");
            Assert(vm.StatusMessage.Contains("スキップ", StringComparison.Ordinal), "Forward navigation must report skipping the corrupt file.");
            await vm.PreviousImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image2, "2 / 4");
            Assert(vm.StatusMessage.Contains("スキップ", StringComparison.Ordinal), "Backward navigation must report skipping the corrupt file.");
            vm.Close();
        }, includeCorrupt: true);

        await CheckAsync("deleted images are skipped in both directions", async fixture =>
        {
            var vm = new ViewerViewModel(fixture.CreateStore());
            await vm.OpenPathAsync(fixture.Image1);
            File.Delete(fixture.Image2);
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "3 / 3");
            await vm.PreviousImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image1, "1 / 3");
            vm.Close();
        });

        await CheckAsync("unavailable neighboring images preserve the current display", async fixture =>
        {
            var vm = new ViewerViewModel(fixture.CreateStore());
            await vm.OpenPathAsync(fixture.Image1);
            var bitmap = vm.CurrentImage;
            File.Delete(fixture.Image2);
            File.Delete(fixture.Image10);
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image1, "1 / 3");
            Assert(ReferenceEquals(bitmap, vm.CurrentImage), "An unsuccessful navigation must retain the decoded image.");
            Assert(vm.StatusMessage.Contains("他に読み込める画像がありません", StringComparison.Ordinal), "Unavailable neighbors must be reported.");
            await vm.PreviousImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image1, "1 / 3");
            vm.Close();
        });

        await CheckAsync("broken settings recover and can be saved again", async fixture =>
        {
            var store = fixture.CreateStore();
            Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
            File.WriteAllText(store.FilePath, "{ broken json");
            var vm = new ViewerViewModel(store);
            Assert(!vm.RestoreLastImage, "Broken settings must fall back to restoration off.");
            Assert(vm.StatusMessage.Contains("設定を読み込めませんでした", StringComparison.Ordinal), "Broken settings must be reported.");
            await vm.InitializeAsync([]);
            Assert(vm.CurrentImage is null, "Broken settings must not restore an image.");
            await vm.OpenPathAsync(fixture.Image1);
            vm.RestoreLastImage = true;
            vm.Close();
            var recovered = store.Load();
            Assert(recovered.RestoreLastImage, "A successful settings change must replace the broken JSON.");
            string kept = Directory.GetFiles(Path.GetDirectoryName(store.FilePath)!, "settings.json.broken-*").Single();
            Assert(new FileInfo(kept).Length > 0, "A copy of the broken settings must be kept.");
            AssertPath(fixture.Image1, recovered.LastImagePath, "Recovered settings must remember the displayed image.");
        });

        await CheckAsync("restoration toggle persists without forgetting the image", async fixture =>
        {
            var store = fixture.CreateStore();
            var vm = new ViewerViewModel(store);
            await vm.OpenPathAsync(fixture.Image2);
            Assert(!store.Load().RestoreLastImage, "Opening an image must not enable restoration.");
            vm.RestoreLastImage = true;
            Assert(store.Load().RestoreLastImage, "Enabling restoration must save immediately.");
            vm.RestoreLastImage = false;
            var disabled = store.Load();
            Assert(!disabled.RestoreLastImage, "Disabling restoration must save immediately.");
            AssertPath(fixture.Image2, disabled.LastImagePath, "The remembered path must survive disabling restoration.");
            vm.Close();

            var restarted = new ViewerViewModel(store);
            await restarted.InitializeAsync([]);
            Assert(restarted.CurrentImage is null, "A restarted disabled viewer must be empty.");
            restarted.RestoreLastImage = true;
            restarted.Close();

            var enabledRestart = new ViewerViewModel(store);
            await enabledRestart.InitializeAsync([]);
            AssertImage(enabledRestart, fixture.Image2, "2 / 3");
            enabledRestart.Close();
        });

        await CheckAsync("invalid and empty opens preserve an existing image", async fixture =>
        {
            var store = fixture.CreateStore();
            var vm = new ViewerViewModel(store);
            await vm.OpenPathAsync(fixture.Image2);
            var bitmap = vm.CurrentImage;
            await vm.OpenPathAsync(Path.Combine(fixture.ImageDirectory, "ignored.txt"));
            AssertImage(vm, fixture.Image2, "2 / 4");
            Assert(ReferenceEquals(bitmap, vm.CurrentImage), "Unsupported file opening must preserve the decoded image.");
            await vm.OpenPathAsync(fixture.EmptyDirectory);
            AssertImage(vm, fixture.Image2, "2 / 4");
            await vm.OpenPathAsync(fixture.CorruptImage);
            AssertImage(vm, fixture.Image2, "2 / 4");
            Assert(ReferenceEquals(bitmap, vm.CurrentImage), "A corrupt image must preserve the previous display.");
            AssertPath(fixture.Image2, store.Load().LastImagePath, "Failed opening must not change the remembered image.");
            await vm.NextImageCommand.ExecuteAsync(null);
            AssertImage(vm, fixture.Image10, "4 / 4");
            vm.Close();
        }, includeCorrupt: true);

        await CheckAsync("failed initialization leaves an idle empty viewer", async fixture =>
        {
            var vm = new ViewerViewModel(fixture.CreateStore());
            await vm.InitializeAsync([fixture.CorruptImage]);
            Assert(vm.CurrentImage is null && vm.CurrentImagePath is null && !vm.IsBusy, "A corrupt startup image must leave an idle empty viewer.");
            Assert(!vm.NextImageCommand.CanExecute(null), "Failed initialization must not enable navigation.");
            await vm.OpenPathAsync(fixture.EmptyDirectory);
            Assert(vm.CurrentImage is null && !vm.IsBusy, "An empty folder must leave an idle empty viewer.");
            await vm.OpenPathAsync(fixture.Image1);
            AssertImage(vm, fixture.Image1, "1 / 4");
            vm.Close();
        }, includeCorrupt: true);

        await CheckAsync("settings that cannot be read at startup are never replaced by defaults", async fixture =>
        {
            var store = fixture.CreateStore();
            Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
            store.Save(new ViewerSettings { Theme = ThemePreference.Dark, SaveOrientationToFile = true, ConfirmBeforeDelete = false });
            string original = File.ReadAllText(store.FilePath);
            ViewerViewModel vm;
            using (new FileStream(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                vm = new ViewerViewModel(store);
                Assert(vm.StatusMessage.Contains("設定を読み込めませんでした", StringComparison.Ordinal), "Unreadable settings must be reported.");
                await vm.OpenPathAsync(fixture.Image1);
                Assert(vm.CurrentImage is not null, "Images must open without the settings.");
            }
            Assert(File.ReadAllText(store.FilePath) == original, "Unreadable settings must not be overwritten.");
            vm.RestoreLastImage = true;
            vm.Close();
            var saved = store.Load();
            Assert(saved.Theme == ThemePreference.Dark && saved.SaveOrientationToFile && !saved.ConfirmBeforeDelete,
                "Settings must keep their values after the file becomes readable again.");
            Assert(saved.RestoreLastImage, "A change made after the failure must be saved.");
            AssertPath(fixture.Image1, saved.LastImagePath, "A change made during the failure must be saved later.");
            // 短い間だけ使用中のときは、待って読み込みます。
            var locked = new FileStream(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            _ = Task.Run(async () => { await Task.Delay(150); locked.Dispose(); });
            Assert(store.Load().Theme == ThemePreference.Dark, "A short lock must not lose the settings.");
        });

        await CheckAsync("windows change only their own settings and respect each other's", async fixture =>
        {
            var store = fixture.CreateStore();
            var first = new ViewerViewModel(store) { SaveOrientationToFile = true };
            var second = new ViewerViewModel(store);
            Assert(second.SaveOrientationToFile, "A new window must read the current settings.");
            await second.OpenPathAsync(fixture.Image1);
            byte[] original = File.ReadAllBytes(fixture.Image1);
            first.SaveOrientationToFile = false;
            first.ConfirmBeforeDelete = false;
            second.Theme = ThemePreference.Dark;
            var saved = store.Load();
            Assert(!saved.SaveOrientationToFile && !saved.ConfirmBeforeDelete && saved.Theme == ThemePreference.Dark,
                "Changing one setting must keep the settings changed in another window.");
            // 別のウィンドウで自動保存をオフにした後は、開いたままのウィンドウも画像を書き換えません。
            second.RotateClockwiseCommand.Execute(null);
            await second.FlushOrientationSaveAsync();
            Assert(File.ReadAllBytes(fixture.Image1).SequenceEqual(original), "A window with old settings must not overwrite the image.");
            bool asked = false;
            second.ConfirmDeletion = _ => { asked = true; return false; };
            second.MoveToRecycleBin = _ => false;
            await second.DeleteImageCommand.ExecuteAsync(null);
            Assert(!asked, "The delete confirmation must follow the latest settings.");
            first.ConfirmBeforeDelete = true;
            await second.DeleteImageCommand.ExecuteAsync(null);
            Assert(asked, "Turning the confirmation on in another window must take effect.");
            second.Close();
            first.Close();
            Assert(!store.Load().SaveOrientationToFile && store.Load().Theme == ThemePreference.Dark, "Closing old windows must not restore old settings.");
        });

        await CheckAsync("settings JSON is case-insensitive and written atomically", fixture =>
        {
            var store = fixture.CreateStore();
            Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
            File.WriteAllText(store.FilePath, JsonSerializer.Serialize(new
            {
                RESTORELASTIMAGE = true,
                LASTIMAGEPATH = fixture.Image10
            }));
            var settings = store.Load();
            Assert(settings.RestoreLastImage, "Uppercase JSON property names must be accepted.");
            AssertPath(fixture.Image10, settings.LastImagePath, "Uppercase JSON path property must be accepted.");
            settings.RestoreLastImage = false;
            store.Save(settings);
            store.Save(settings);
            using var json = JsonDocument.Parse(File.ReadAllText(store.FilePath));
            Assert(!json.RootElement.GetProperty("restoreLastImage").GetBoolean(), "JSON must use camelCase properties.");
            AssertPath(fixture.Image10, json.RootElement.GetProperty("lastImagePath").GetString(), "Repeated saving must retain the image path.");
            Assert(File.ReadAllText(store.FilePath).Contains('\n'), "Settings JSON must be indented.");
            Assert(Directory.GetFiles(Path.GetDirectoryName(store.FilePath)!, "*.tmp").Length == 0, "Successful replacement must leave no temporary file.");

            var blockedPath = Path.Combine(fixture.RootDirectory, "blocked", "settings.json");
            Directory.CreateDirectory(blockedPath);
            bool failed = false;
            try { new ViewerSettingsStore(blockedPath).Save(settings); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
            Assert(failed && Directory.Exists(blockedPath), "A failed replacement must leave its existing target intact.");
            Assert(Directory.GetFiles(Path.GetDirectoryName(blockedPath)!, "*.tmp").Length == 0, "A failed replacement must clean its temporary file.");
            return Task.CompletedTask;
        });

        await CheckAsync("WPF controls and rendered windows", async fixture =>
        {
            await ViewerUiChecks.RunAsync(fixture.Image1,
                Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview"));
        });
    }

    private static async Task CheckAsync(string name, Func<TestFixture, Task> run, bool includeCorrupt = false)
    {
        checks++;
        TestFixture? fixture = null;
        try
        {
            fixture = new TestFixture(includeCorrupt);
            await run(fixture).WaitAsync(TimeSpan.FromSeconds(30));
            await fixture.CleanupAsync();
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            failures++;
            Console.Error.WriteLine($"FAIL {name}: {ex}");
            if (fixture is not null) Console.Error.WriteLine($"  Artifacts: {fixture.RootDirectory}");
        }
    }

    private static void AssertImage(ViewerViewModel vm, string path, string position)
    {
        AssertPath(path, vm.CurrentImagePath, "Unexpected displayed image.");
        Assert(vm.CurrentImage is not null && vm.HasImage && !vm.IsEmpty, "The displayed image must be decoded.");
        Assert(vm.PositionText == position, $"Expected position '{position}', got '{vm.PositionText}'.");
        Assert(!vm.IsBusy, "The viewer must be idle when an operation completes.");
    }

    private static void AssertPath(string expected, string? actual, string message)
    {
        Assert(string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase), $"{message} Expected '{expected}', got '{actual}'.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TestFixture
    {
        private readonly string artifactsDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "artifacts"));

        public string RootDirectory { get; }
        public string ImageDirectory { get; }
        public string EmptyDirectory { get; }
        public string Image1 => Path.Combine(ImageDirectory, "img1.png");
        public string Image2 => Path.Combine(ImageDirectory, "img2.PNG");
        public string Image10 => Path.Combine(ImageDirectory, "img10.jpg");
        public string CorruptImage => Path.Combine(ImageDirectory, "img3-corrupt.png");

        public TestFixture(bool includeCorrupt)
        {
            RootDirectory = Path.Combine(artifactsDirectory, $"日本語 テスト-{Guid.NewGuid():N}");
            ImageDirectory = Path.Combine(RootDirectory, "画像 フォルダー");
            EmptyDirectory = Path.Combine(RootDirectory, "空 フォルダー");
            Directory.CreateDirectory(ImageDirectory);
            Directory.CreateDirectory(EmptyDirectory);
            using var image = new Mat(24, 40, MatType.CV_8UC3, new Scalar(20, 100, 220));
            WriteImage(image, ".png", Image1);
            WriteImage(image, ".png", Image2);
            WriteImage(image, ".jpg", Image10);
            File.WriteAllText(Path.Combine(ImageDirectory, "ignored.txt"), "This is not an image.");
            string nested = Path.Combine(ImageDirectory, "nested");
            Directory.CreateDirectory(nested);
            WriteImage(image, ".png", Path.Combine(nested, "img0.png"));
            if (includeCorrupt) File.WriteAllText(CorruptImage, "This PNG is deliberately corrupt.");
        }

        public ViewerSettingsStore CreateStore() => new(Path.Combine(RootDirectory, "settings", "settings.json"));

        public async Task CleanupAsync()
        {
            string absoluteRoot = Path.GetFullPath(RootDirectory);
            Assert(absoluteRoot.StartsWith(artifactsDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "The fixture must remain inside the artifacts directory.");
            // Close は終了中の先読みデコードを UI 上で待ちません。ネイティブの
            // ファイル読み取りが終わるまで、共有違反だけを期限付きで待ちます。
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                try
                {
                    Directory.Delete(absoluteRoot, recursive: true);
                    return;
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(50);
                }
            }
        }

        private static void WriteImage(Mat image, string extension, string path)
        {
            Assert(Cv2.ImEncode(extension, image, out var bytes), $"Could not encode fixture {extension}.");
            File.WriteAllBytes(path, bytes);
        }
    }
}
