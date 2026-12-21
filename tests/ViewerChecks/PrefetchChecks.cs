using ImageViewer.Helpers;
using ImageViewer.Models;
using ImageViewer.ViewModels.Windows;
using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ViewerChecks;

internal static class PrefetchChecks
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return Case("static prefetch transfers a full-resolution frozen image once", ReadyAsync);
        yield return Case("real PNG metadata and decoding run on the worker with frozen output", NativePngAsync);
        yield return Case("navigation reuses an in-flight prefetch instead of decoding twice", InFlightAsync);
        yield return Case("changed and deleted prefetched files are never displayed stale", ChangedAndDeletedAsync);
        yield return Case("a file changed during prefetch is discarded and decoded again", ChangedDuringDecodeAsync);
        yield return Case("prefetch enforces both estimated and decoded memory limits", BudgetAsync);
        yield return Case("replacement cancels queued work and retains only one neighbor", ReplacementAsync);
        yield return Case("close returns while decoding and disposes its late result", CloseAsync);
        yield return Case("GIF and WebP cannot enter the static cache even under another extension", AnimationExclusionAsync);
        yield return Case("view-model navigation wraps and skips a deleted prefetched image", NavigationAsync);
        yield return Case("closing during a foreground read prevents a late image update", ForegroundCloseAsync);
        yield return Case("the startup decode serves only the first open of the same unchanged file", StartupDecodeAsync);
    }

    private static (string Name, Func<Task> Run) Case(string name, Func<Fixture, Task> test) => (name, async () =>
    {
        using var fixture = new Fixture();
        await test(fixture);
    });

    private static async Task ReadyAsync(Fixture fixture)
    {
        int calls = 0;
        using var prefetch = new StaticImagePrefetch((path, animation) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                Check(!animation, "Background decode never requests animation.");
            return Image(File.ReadAllBytes(path)[0], 23, 17);
        }, _ => 23 * 17 * 4);
        prefetch.Schedule(fixture.A);
        await Done(prefetch);
        using var image = await prefetch.LoadAsync(fixture.A, true);
        Check(calls == 1 && image.Frames[0].PixelWidth == 23 && image.Frames[0].PixelHeight == 17,
            "Navigation transfers the original full-resolution frame without redecoding.");
        Check(image.Frames[0].IsFrozen && Color(image) == 11, "The worker frame is frozen and preserves its pixels.");
        using var second = await prefetch.LoadAsync(fixture.A, true);
        Check(calls == 2, "The cache transfers ownership once; it does not retain the displayed frame.");
    }

    private static async Task InFlightAsync(Fixture fixture)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        using var prefetch = new StaticImagePrefetch((path, _) =>
        {
            Interlocked.Increment(ref calls);
            started.Set();
            Check(release.Wait(TimeSpan.FromSeconds(5)), "Decode was released.");
            return Image(11);
        }, _ => 4);
        prefetch.Schedule(fixture.A);
        await Started(started);
        var foreground = prefetch.LoadAsync(fixture.A, true);
        release.Set();
        using var image = await foreground.WaitAsync(TimeSpan.FromSeconds(5));
        Check(calls == 1 && Color(image) == 11, "The pending neighbor serves the foreground request.");
    }

    private static async Task NativePngAsync(Fixture fixture)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(ImageFrame(44, 23, 17)));
        using (var stream = File.Create(fixture.A)) encoder.Save(stream);
        int calls = 0;
        using var prefetch = new StaticImagePrefetch((path, animation) =>
        {
            Interlocked.Increment(ref calls);
            return ViewerImageDecoder.Decode(path, animation);
        }, decodePrefetch: path =>
        {
            Interlocked.Increment(ref calls);
            return ViewerImageDecoder.DecodeForPrefetch(path);
        });
        prefetch.Schedule(fixture.A);
        await Done(prefetch);
        using var image = await prefetch.LoadAsync(fixture.A, true);
        Check(calls == 1 && image.Frames[0].PixelWidth == 23 && image.Frames[0].PixelHeight == 17
            && image.Frames[0].IsFrozen, "Real metadata admits a full-resolution PNG and the completed frame is reused.");
        var pixels = new FormatConvertedBitmap(image.Frames[0], PixelFormats.Bgra32, null, 0);
        pixels.Freeze();
        Check(Color(pixels) == 44, "The actual decoder preserves source pixels through prefetch.");
    }

    private static async Task StartupDecodeAsync(Fixture fixture)
    {
        WritePng(fixture.A, 44, 23, 17);
        WritePng(fixture.B, 55, 5, 3);
        bool animation = new ViewerSettings().PlayAnimations;

        StartupImageDecode.Start([fixture.A], fixture.Store);
        using (var image = await StartupImageDecode.TakeAsync(fixture.A, animation).WaitAsync(TimeSpan.FromSeconds(5)))
            Check(image is not null && image.Frames[0].PixelWidth == 23 && image.Frames[0].IsFrozen,
                "The image passed at startup is decoded in the background and handed to the first open.");
        Check(await StartupImageDecode.TakeAsync(fixture.A, animation) is null, "The startup result is handed over only once.");

        StartupImageDecode.Start([fixture.A], fixture.Store);
        Check(await StartupImageDecode.TakeAsync(fixture.B, animation) is null, "A different first image does not use the startup result.");
        Check(await StartupImageDecode.TakeAsync(fixture.A, animation) is null, "The unused startup result is released after the first open.");

        StartupImageDecode.Start([fixture.A], fixture.Store);
        await Task.Delay(500);
        WritePng(fixture.A, 66, 7, 7);
        File.SetLastWriteTimeUtc(fixture.A, DateTime.UtcNow.AddSeconds(2));
        Check(await StartupImageDecode.TakeAsync(fixture.A, animation) is null, "A file changed after the startup decode is read again.");

        StartupImageDecode.Start([fixture.B], fixture.Store);
        StartupImageDecode.Start([fixture.A], fixture.Store);
        using (var image = await StartupImageDecode.TakeAsync(fixture.A, animation).WaitAsync(TimeSpan.FromSeconds(5)))
            Check(image is not null && image.Frames[0].PixelWidth == 7, "A later request replaces the pending decode of another image.");

        StartupImageDecode.Start(["--resident"], fixture.Store);
        StartupImageDecode.Start([], fixture.Store);
        Check(await StartupImageDecode.TakeAsync(fixture.A, animation) is null, "Switches and empty arguments do not start a decode.");
    }

    private static void WritePng(string path, byte color, int width, int height)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(ImageFrame(color, width, height)));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static async Task ChangedAndDeletedAsync(Fixture fixture)
    {
        int calls = 0;
        var frames = new ConcurrentBag<TrackedFrames>();
        using var prefetch = fixture.TrackedPrefetch(frames, () => Interlocked.Increment(ref calls));
        prefetch.Schedule(fixture.A);
        await Done(prefetch);
        fixture.Replace(fixture.A, 77);
        using var changed = await prefetch.LoadAsync(fixture.A, true);
        Check(Color(changed) == 77 && calls == 2, "A same-length rewrite invalidates the cached file version.");
        Check(frames.Count(frame => frame.Disposed) == 1, "The stale cache releases ownership.");
        prefetch.Schedule(fixture.B);
        await Done(prefetch);
        File.Delete(fixture.B);
        await ThrowsAsync<FileNotFoundException>(() => prefetch.LoadAsync(fixture.B, true));
        Check(frames.Count(frame => frame.Disposed) == 2, "Deleting a neighbor releases the cached frame.");
    }

    private static async Task ChangedDuringDecodeAsync(Fixture fixture)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int calls = 0;
        using var prefetch = new StaticImagePrefetch((path, _) =>
        {
            byte color = File.ReadAllBytes(path)[0];
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.Set();
                Check(release.Wait(TimeSpan.FromSeconds(5)), "Decode was released.");
            }
            return Image(color);
        }, _ => 4);
        prefetch.Schedule(fixture.A);
        await Started(started);
        fixture.Replace(fixture.A, 99);
        release.Set();
        await Done(prefetch);
        using var fresh = await prefetch.LoadAsync(fixture.A, true);
        Check(calls == 2 && Color(fresh) == 99, "Metadata is checked after decode, and invalid output is retried fresh.");
    }

    private static async Task BudgetAsync(Fixture fixture)
    {
        int calls = 0;
        using (var tooLarge = new StaticImagePrefetch((_, _) => { calls++; return Image(11); }, _ => 5, 4))
        {
            tooLarge.Schedule(fixture.A);
            await Done(tooLarge);
            Check(calls == 0, "Oversized metadata prevents any speculative decode.");
            using var foreground = await tooLarge.LoadAsync(fixture.A, true);
            Check(calls == 1, "The cache budget does not restrict an explicitly opened image.");
        }
        var frames = new ConcurrentBag<TrackedFrames>();
        using var wrongEstimate = new StaticImagePrefetch((_, _) =>
        {
            var owner = new TrackedFrames(ImageFrame(11, 2, 2));
            frames.Add(owner);
            return new DecodedViewerImage(owner, [TimeSpan.FromMilliseconds(100)], 1);
        }, _ => 4, 4);
        wrongEstimate.Schedule(fixture.A);
        await Done(wrongEstimate);
        Check(frames.Single().Disposed, "Actual stride and dimensions recheck the memory budget.");
        using var largeForeground = await wrongEstimate.LoadAsync(fixture.A, true);
        Check(frames.Count == 2, "An oversized speculative result is not retained for navigation.");
    }

    private static async Task ReplacementAsync(Fixture fixture)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var decoded = new ConcurrentQueue<string>();
        var frames = new ConcurrentBag<TrackedFrames>();
        int active = 0, maximumActive = 0;
        using var prefetch = new StaticImagePrefetch((path, _) =>
        {
            int now = Interlocked.Increment(ref active);
            maximumActive = Math.Max(maximumActive, now);
            try
            {
                decoded.Enqueue(path);
                if (path == fixture.A)
                {
                    started.Set();
                    Check(release.Wait(TimeSpan.FromSeconds(5)), "Decode was released.");
                }
                var owner = new TrackedFrames(ImageFrame(File.ReadAllBytes(path)[0]));
                frames.Add(owner);
                return new DecodedViewerImage(owner, [TimeSpan.FromMilliseconds(100)], 1);
            }
            finally { Interlocked.Decrement(ref active); }
        }, _ => 4);
        prefetch.Schedule(fixture.A);
        await Started(started);
        prefetch.Schedule(fixture.B);
        prefetch.Schedule(fixture.C);
        release.Set();
        await Done(prefetch);
        Check(maximumActive == 1 && decoded.SequenceEqual(new[] { fixture.A, fixture.C }),
            "Only one decode runs, and canceled queued neighbors never decode.");
        Check(frames.Count(frame => !frame.Disposed) == 1, "Only the newest neighbor is retained.");
        prefetch.Clear();
        Check(frames.All(frame => frame.Disposed), "Clearing the cache releases both replaced and ready frames.");
    }

    private static async Task CloseAsync(Fixture fixture)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        TrackedFrames? frames = null;
        using var prefetch = new StaticImagePrefetch((_, _) =>
        {
            started.Set();
            Check(release.Wait(TimeSpan.FromSeconds(5)), "Decode was released.");
            frames = new TrackedFrames(ImageFrame(11));
            return new DecodedViewerImage(frames, [TimeSpan.FromMilliseconds(100)], 1);
        }, _ => 4);
        prefetch.Schedule(fixture.A);
        await Started(started);
        prefetch.Dispose();
        Check(!prefetch.Completion.IsCompleted, "Closing does not synchronously wait for native decoding.");
        release.Set();
        await Done(prefetch);
        Check(frames?.Disposed == true, "A result completing after close is disposed.");
        await ThrowsAsync<ObjectDisposedException>(() => prefetch.LoadAsync(fixture.A, true));
    }

    private static async Task AnimationExclusionAsync(Fixture fixture)
    {
        int calls = 0;
        using var prefetch = new StaticImagePrefetch((_, _) => { calls++; return Image(11); });
        foreach (string extension in new[] { ".gif", ".webp" })
        {
            prefetch.Schedule(Path.ChangeExtension(fixture.A, extension));
            await Done(prefetch);
        }
        File.WriteAllBytes(fixture.A, "GIF89a1234567"u8.ToArray());
        prefetch.Schedule(fixture.A);
        await Done(prefetch);
        Check(calls == 0, "Animated signatures are excluded even when renamed to PNG.");
        using var foreground = await prefetch.LoadAsync(fixture.A, true);
        Check(calls == 1, "Animation exclusions still permit normal foreground loading.");
    }

    private static async Task NavigationAsync(Fixture fixture)
    {
        using var prefetch = new StaticImagePrefetch((path, _) => Image(File.ReadAllBytes(path)[0]), _ => 4);
        var vm = new ViewerViewModel(fixture.Store, prefetch);
        try
        {
            await vm.OpenPathAsync(fixture.A);
            await Done(prefetch);
            vm.PlayAnimations = false;
            fixture.Replace(fixture.B, 66);
            await vm.NextImageCommand.ExecuteAsync(null);
            Check(vm.CurrentImagePath == fixture.B && Color(vm.CurrentImage!) == 66,
                "A preference change retains static semantics and a rewritten next image loads fresh.");
            await Done(prefetch);
            File.Delete(fixture.C);
            await vm.NextImageCommand.ExecuteAsync(null);
            Check(vm.CurrentImagePath == fixture.A && vm.PositionText == "1 / 3" && !vm.IsBusy,
                "Deleted speculative targets are skipped and navigation wraps correctly.");
            await Done(prefetch);
        }
        finally { vm.Close(); }
    }

    private static async Task ForegroundCloseAsync(Fixture fixture)
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var prefetch = new StaticImagePrefetch((_, _) =>
        {
            started.Set();
            Check(release.Wait(TimeSpan.FromSeconds(5)), "Decode was released.");
            return Image(11);
        }, _ => 4);
        var vm = new ViewerViewModel(fixture.Store, prefetch);
        var opening = vm.OpenPathAsync(fixture.A);
        await Started(started);
        vm.Close();
        release.Set();
        await opening.WaitAsync(TimeSpan.FromSeconds(5));
        Check(vm.CurrentImage is null && vm.CurrentImagePath is null && !vm.IsBusy,
            "A closed view model ignores late foreground completion.");
    }

    private static Task Done(StaticImagePrefetch prefetch) => prefetch.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    private static async Task Started(ManualResetEventSlim signal)
        => Check(await Task.Run(() => signal.Wait(TimeSpan.FromSeconds(5))), "The worker reached the verified checkpoint.");
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
    private static async Task ThrowsAsync<T>(Func<Task<DecodedViewerImage>> action) where T : Exception
    {
        try { using var image = await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private static DecodedViewerImage Image(byte color, int width = 1, int height = 1)
        => new([ImageFrame(color, width, height)], [TimeSpan.FromMilliseconds(100)]);
    private static BitmapSource ImageFrame(byte color, int width = 1, int height = 1)
    {
        var data = new byte[width * height * 4];
        for (int i = 0; i < data.Length; i += 4) { data[i] = color; data[i + 3] = 255; }
        var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, data, width * 4);
        frame.Freeze();
        return frame;
    }
    private static byte Color(DecodedViewerImage image) => Color(image.Frames[0]);
    private static byte Color(BitmapSource frame)
    {
        var data = new byte[frame.PixelWidth * frame.PixelHeight * 4];
        frame.CopyPixels(data, frame.PixelWidth * 4, 0);
        return data[0];
    }

    private sealed class TrackedFrames(BitmapSource frame) : ICachedViewerFrames
    {
        public bool Disposed { get; private set; }
        public int Count => 1;
        public BitmapSource this[int index] => index == 0 ? frame : throw new ArgumentOutOfRangeException(nameof(index));
        public bool TryGetCachedFrame(int index, out BitmapSource? cached) { cached = this[index]; return true; }
        public void Dispose() => Disposed = true;
        public IEnumerator<BitmapSource> GetEnumerator() { yield return frame; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "ImageViewer-PrefetchChecks", Guid.NewGuid().ToString("N"));
        internal string A => Path.Combine(root, "001.png");
        internal string B => Path.Combine(root, "002.png");
        internal string C => Path.Combine(root, "003.png");
        internal ViewerSettingsStore Store => new(Path.Combine(root, "settings.json"));
        internal Fixture()
        {
            Directory.CreateDirectory(root);
            File.WriteAllBytes(A, [11]);
            File.WriteAllBytes(B, [22]);
            File.WriteAllBytes(C, [33]);
        }
        internal void Replace(string path, byte color)
        {
            File.WriteAllBytes(path, [color]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
        }
        internal StaticImagePrefetch TrackedPrefetch(ConcurrentBag<TrackedFrames> frames, Action onDecode)
            => new((path, _) =>
            {
                onDecode();
                var owner = new TrackedFrames(ImageFrame(File.ReadAllBytes(path)[0]));
                frames.Add(owner);
                return new DecodedViewerImage(owner, [TimeSpan.FromMilliseconds(100)], 1);
            }, _ => 4);
        public void Dispose()
        {
            string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ImageViewer-PrefetchChecks"));
            Check(Path.GetDirectoryName(Path.GetFullPath(root)) == parent, "Only the owned temporary fixture may be removed.");
            Directory.Delete(root, recursive: true);
        }
    }
}
