using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ImageViewer.Helpers;
using ImageViewer.Models;
using ImageViewer.ViewModels.Windows;
using ImageViewer.Views.UserControls;
using ImageViewer.Views.Windows;
using OpenCvSharp;
using Window = System.Windows.Window;

namespace ViewerChecks;

internal static class AnimationChecks
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return Case("animated GIF and WebP decode actual frames and timing", DecodeAsync);
        yield return Case("GIF and WebP compose partial frames and disposal", CompositeAsync);
        yield return Case("animation timeline respects boundaries and loop completion", TimelineAsync);
        yield return Case("animation decoder rejects malformed and oversized data", DecoderGuardsAsync);
        yield return Case("long high-resolution WebP supports random access and playback", LongAnimationAsync);
        yield return Case("seeking far into an animation of differences matches playing it in order", DistantSeekAsync);
        yield return Case("animation playback pauses, resumes, and stops", PlaybackAsync);
        yield return Case("animation seek and frame stepping preserve exact frames", SeekAsync);
        yield return Case("finite animation loops stop and can replay", FiniteLoopsAsync);
        yield return Case("animation mode persists and changes the current image", SettingsAsync);
        yield return SettingsLifecycleCase();
        yield return Case("animation navigation and failed opens preserve viewer state", NavigationAsync);
        yield return Case("animation controls preserve viewport and settings bindings", UiAsync);
    }

    public static (string Name, Func<Task> Run) SettingsLifecycleCase()
        => Case("settings windows reopen without changing preferences or overflowing the stack", SettingsLifecycleAsync);

    private static (string Name, Func<Task> Run) Case(string name, Func<AnimationFixture, Task> run)
        => (name, async () =>
        {
            var fixture = new AnimationFixture();
            try
            {
                await run(fixture);
                fixture.Cleanup();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{ex.Message} Animation artifacts: {fixture.RootDirectory}", ex);
            }
        });

    private static Task DecodeAsync(AnimationFixture fixture)
    {
        foreach (var path in new[] { fixture.Gif, fixture.WebP })
        {
            using var decoded = ViewerImageDecoder.Decode(path);
            Check(decoded.IsAnimated && decoded.Frames.Count == 3, $"{Path.GetExtension(path)} has three actual frames");
            Check(decoded.LoopCount == 0, "infinite animation loop metadata is retained");
            Check(decoded.FrameDurations.Select(duration => duration.TotalMilliseconds).SequenceEqual(new double[] { 120, 240, 360 }),
                "each frame keeps its encoded duration");
            for (var i = 0; i < decoded.Frames.Count; i++)
            {
                var frame = decoded.Frames[i];
                Check(frame.IsFrozen && frame.PixelWidth == 16 && frame.PixelHeight == 12,
                    "decoded frames are frozen full-size canvases");
                Pixel(frame, 0, 0, FrameColors[i], "actual decoded frame color");
                Pixel(frame, 15, 11, FrameColors[i], "actual decoded frame covers the canvas");
            }

            using var firstOnly = ViewerImageDecoder.Decode(path, decodeAnimation: false);
            Check(!firstOnly.IsAnimated && firstOnly.Frames.Count == 1, "first-frame mode only decodes one bitmap");
            Pixel(firstOnly.Frames[0], 0, 0, FrameColors[0], "first-frame mode displays frame zero");
        }
        using var gifTwice = ViewerImageDecoder.Decode(fixture.GifTwice);
        Check(gifTwice.LoopCount == 2, "GIF's one repeat is two complete passes");
        using var webPTwice = ViewerImageDecoder.Decode(fixture.WebPTwice);
        Check(webPTwice.LoopCount == 2, "WebP's loop count is a total pass count");
        using var gifOnce = ViewerImageDecoder.Decode(fixture.GifOnce);
        Check(gifOnce.LoopCount == 1, "a GIF without a loop extension plays once");
        using var png = ViewerImageDecoder.Decode(fixture.Png);
        Check(!png.IsAnimated && png.Frames.Count == 1, "normal PNG remains a single static bitmap");
        return Task.CompletedTask;
    }

    private static Task CompositeAsync(AnimationFixture fixture)
    {
        foreach (var path in new[] { fixture.CompositeGif, fixture.CompositeWebP })
        {
            using var decoded = ViewerImageDecoder.Decode(path);
            Check(decoded.Frames.Count == 3, "partial frame fixture has three display canvases");
            foreach (var frame in decoded.Frames)
                Check(frame.PixelWidth == 4 && frame.PixelHeight == 2, "partial frames are expanded to the canvas");
            Pixel(decoded.Frames[0], 0, 0, Colors.Red, "first frame fills the canvas");
            Pixel(decoded.Frames[1], 0, 0, Colors.Lime, "second frame paints its patch");
            Pixel(decoded.Frames[1], 3, 1, Colors.Red, "second frame retains pixels outside its patch");
            Pixel(decoded.Frames[2], 0, 0, Colors.Transparent, "background disposal clears the previous patch");
            Pixel(decoded.Frames[2], 2, 0, Colors.Blue, "third frame paints its own patch");
            Pixel(decoded.Frames[2], 3, 1, Colors.Red, "disposal retains pixels outside its patch");
        }
        return Task.CompletedTask;
    }

    private static Task TimelineAsync(AnimationFixture fixture)
    {
        var timeline = new AnimationTimeline(new[] { 120, 240, 360 }.Select(value => TimeSpan.FromMilliseconds(value)).ToArray());
        Check(timeline.FrameCount == 3 && timeline.DurationMilliseconds == 720, "timeline totals variable frame durations");
        foreach (var (position, frame) in new (double, int)[] { (-1, 0), (0, 0), (119.9, 0), (120, 1), (359.9, 1), (360, 2), (720, 2), (1000, 2), (double.NaN, 0) })
            Check(timeline.GetFrameIndex(position) == frame, $"timeline maps {position} ms to frame {frame + 1}");
        var loopStart = timeline.Locate(720, 0);
        Check(loopStart.Milliseconds == 0 && loopStart.FrameIndex == 0 && !loopStart.IsComplete, "infinite playback loops at exact duration");
        var skipped = timeline.Locate(2 * 720 + 360, 0);
        Check(skipped.Milliseconds == 360 && skipped.FrameIndex == 2 && !skipped.IsComplete,
            "delayed timer ticks can skip complete loops and locate the correct frame");
        var secondPass = timeline.Locate(720 + 120, 2);
        Check(secondPass.Milliseconds == 120 && secondPass.FrameIndex == 1 && !secondPass.IsComplete, "finite playback enters its second pass");
        var complete = timeline.Locate(1440, 2);
        Check(complete.Milliseconds == 720 && complete.FrameIndex == 2 && complete.IsComplete, "finite playback completes exactly at its last boundary");
        return Task.CompletedTask;
    }

    private static Task DecoderGuardsAsync(AnimationFixture fixture)
    {
        foreach (var path in new[] { fixture.TruncatedGif, fixture.TruncatedWebP, fixture.HugeGif, fixture.TooManyFramesGif })
        {
            bool rejected = false;
            try { using var image = ViewerImageDecoder.Decode(path); }
            catch (IOException) { rejected = true; }
            Check(rejected, $"decoder rejects {Path.GetFileName(path)} before native canvas allocation");
        }
        // 終わりの印だけがない GIF は、すべてのフレームを表示します。
        string noTrailer = Path.Combine(fixture.RootDirectory, "終わりの印なし.gif");
        File.WriteAllBytes(noTrailer, File.ReadAllBytes(fixture.Gif)[..^1]);
        using (var decoded = ViewerImageDecoder.Decode(noTrailer))
        {
            Check(decoded.Frames.Count == 3, "a GIF without a trailer keeps every frame");
            for (int i = 0; i < 3; i++) Pixel(decoded.Frames[i], 15, 11, FrameColors[i], "a GIF without a trailer shows its frames");
        }
        using (var first = ViewerImageDecoder.Decode(noTrailer, decodeAnimation: false))
            Pixel(first.Frames[0], 0, 0, FrameColors[0], "a GIF without a trailer opens in first-frame mode");

        // 1 フレームだけの GIF は、アニメーションの上限を超える大きさでも静止画として開きます。
        string large = Path.Combine(fixture.RootDirectory, "大きな静止画.gif");
        AnimationFixture.WriteDifferenceGif(large, 4200, 4200, 1, disposal: _ => 0);
        using (var still = ViewerImageDecoder.Decode(large))
        {
            Check(!still.IsAnimated && still.Frames[0].PixelWidth == 4200, "a large single-frame GIF opens as a still image");
            Pixel(still.Frames[0], 4199, 4199, FrameColors[0], "a large single-frame GIF shows its pixels");
        }

        using var timing = ViewerImageDecoder.Decode(fixture.ShortTimingWebP);
        Check(timing.FrameDurations.Select(duration => duration.TotalMilliseconds).SequenceEqual(new double[] { 100, 10, 25 }),
            "zero frame delays use 100 ms and positive short delays clamp to 10 ms");
        return Task.CompletedTask;
    }

    private static async Task LongAnimationAsync(AnimationFixture fixture)
    {
        using (var decoded = ViewerImageDecoder.Decode(fixture.LongWebP))
        {
            Check(decoded.IsAnimated && decoded.Frames.Count > 200, "generated long animation contains hundreds of frames");
            var first = decoded.Frames[0];
            Check(first.PixelWidth > 1000 && first.PixelHeight > 500, "long fixture uses a high-resolution canvas");
            var firstPixels = SamplePixels(first);
            var last = decoded.Frames[^1];
            Check(last.IsFrozen && last.PixelWidth == first.PixelWidth && last.PixelHeight == first.PixelHeight,
                "last frame can be decoded without loading every frame into permanent memory");
            Pixel(last, 0, 0, FrameColors[(decoded.Frames.Count - 1) % FrameColors.Length],
                "random access decodes the known final-frame pixels");
            for (var i = 1; i <= 14; i++) _ = decoded.Frames[i * (decoded.Frames.Count - 1) / 14];
            Check(!decoded.TryGetCachedFrame(0, out _), "bounded frame cache evicts older full-resolution canvases");
            Check(SamplePixels(decoded.Frames[0]).SequenceEqual(firstPixels),
                "seeking backward reconstructs the original first-frame pixels");
        }
        var vm = new ViewerViewModel(fixture.CreateStore());
        try
        {
            await vm.OpenPathAsync(fixture.LongWebP);
            Check(vm.HasAnimation && vm.IsPlaying && vm.AnimationFrameCount > 200,
                "the long animation opens and starts playing");
            await WaitAsync(() => vm.CurrentAnimationFrameIndex > 0, "long animation playback did not advance");
            vm.AnimationPositionMilliseconds = vm.AnimationDurationMilliseconds;
            await WaitAsync(() => !vm.IsAnimationFrameLoading && vm.CurrentAnimationFrameIndex == vm.AnimationFrameCount - 1,
                "long-animation final-frame seek did not finish decoding");
            Check(!vm.IsPlaying && vm.CurrentAnimationFrameIndex == vm.AnimationFrameCount - 1,
                "long animation can seek directly to its final frame");
            vm.StopAnimationCommand.Execute(null);
            Check(vm.CurrentAnimationFrameIndex == 0 && vm.AnimationPositionMilliseconds == 0,
                "long animation can return directly to its beginning");
        }
        finally { vm.Close(); }
    }

    private static Task DistantSeekAsync(AnimationFixture fixture)
    {
        // 前のフレームとの差分だけを持つ、上限と同じ 10,000 フレーム。各フレームは 1 画素だけを塗ります。
        const int width = 64, height = 64, count = 10_000;
        string path = Path.Combine(fixture.RootDirectory, "差分.gif");
        AnimationFixture.WriteDifferenceGif(path, width, height, count, disposal: _ => 1);
        using (var decoded = ViewerImageDecoder.Decode(path))
        {
            Check(decoded.Frames.Count == count, "every frame is available");
            foreach (int index in new[] { count - 1, 0, 9_000, 9_010, 8_990, 1 })
            {
                var frame = decoded.Frames[index];
                foreach (int painted in new[] { 0, 1, index / 2, index }.Where(painted => painted > 0 && painted <= index && index - painted < width * height))
                    Pixel(frame, painted % width, painted / width % height, FrameColors[painted % 3], $"frame {index + 1} keeps the pixel of frame {painted + 1}");
            }
        }

        // 元に戻す・背景に戻す指定が混ざっていても、順に再生した結果と、飛ばして表示した結果は同じです。
        string mixed = Path.Combine(fixture.RootDirectory, "差分 混在.gif");
        AnimationFixture.WriteDifferenceGif(mixed, 1200, 800, 120, disposal: index => (index % 7) switch { 3 => 3, 5 => 2, _ => 1 });
        using var ordered = ViewerImageDecoder.Decode(mixed);
        using var jumping = ViewerImageDecoder.Decode(mixed);
        var expected = Enumerable.Range(0, 120).Select(index => SHA(ordered.Frames[index])).ToArray();
        foreach (int index in new[] { 119, 3, 4, 40, 60, 59, 61, 110, 10, 24, 25, 26, 0, 118 })
            Check(SHA(jumping.Frames[index]) == expected[index], $"jumping to frame {index + 1} matches playing in order");

        // 「残す」と「前に戻す」が交互に並ぶと、偶数のフレームだけが残ります。順に再生するときは、先頭から作り直しません。
        string kept = Path.Combine(fixture.RootDirectory, "差分 残す.gif"), alternating = Path.Combine(fixture.RootDirectory, "差分 交互.gif");
        AnimationFixture.WriteDifferenceGif(kept, width, height, count, disposal: _ => 1);
        AnimationFixture.WriteDifferenceGif(alternating, width, height, count, disposal: index => index % 2 == 0 ? 1 : 3);
        var baseline = Play(kept, null);
        var elapsed = Play(alternating, (frame, index) =>
        {
            if (index is not (1 or 2 or 3 or 2_001 or 3_998 or 3_999)) return;
            foreach (int painted in new[] { 1, 2, index - 1, index }.Where(painted => painted > 0 && painted <= index).Distinct())
                Pixel(frame, painted % width, painted / width, FrameColors[painted % 2 == 0 || painted == index ? painted % 3 : 0], $"alternating frame {index + 1}, pixel of frame {painted + 1}");
        });
        Check(elapsed < baseline * 8 + TimeSpan.FromSeconds(1), $"alternating frames are not rebuilt from the start: {elapsed.TotalMilliseconds:0} ms, {baseline.TotalMilliseconds:0} ms without restoring");
        return Task.CompletedTask;

        static TimeSpan Play(string path, Action<BitmapSource, int>? check)
        {
            using var decoded = ViewerImageDecoder.Decode(path);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < decoded.Frames.Count; i++)
            {
                var frame = decoded.Frames[i];
                check?.Invoke(frame, i);
            }
            return stopwatch.Elapsed;
        }

        static string SHA(BitmapSource frame)
        {
            var pixels = new byte[frame.PixelWidth * frame.PixelHeight * 4];
            new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0).CopyPixels(pixels, frame.PixelWidth * 4, 0);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
        }
    }

    private static async Task PlaybackAsync(AnimationFixture fixture)
    {
        var vm = new ViewerViewModel(fixture.CreateStore());
        try
        {
            await vm.OpenPathAsync(fixture.Gif);
            Check(vm.PlayAnimations && vm.HasAnimation && vm.IsPlaying, "animations play by default");
            Check(vm.AnimationFrameCount == 3 && vm.AnimationDurationMilliseconds == 720, "playback exposes frame count and total duration");
            await WaitAsync(() => vm.CurrentAnimationFrameIndex == 1, "playback did not advance to the second frame");
            vm.TogglePlaybackCommand.Execute(null);
            Check(!vm.IsPlaying, "toggle pauses playback");
            var pausedImage = vm.CurrentImage;
            var pausedPosition = vm.AnimationPositionMilliseconds;
            await Task.Delay(300);
            Check(ReferenceEquals(pausedImage, vm.CurrentImage) && pausedPosition == vm.AnimationPositionMilliseconds,
                "a paused animation retains its bitmap and exact position");
            vm.TogglePlaybackCommand.Execute(null);
            Check(vm.IsPlaying, "toggle resumes playback");
            await WaitAsync(() => !ReferenceEquals(pausedImage, vm.CurrentImage), "resumed playback did not advance");
            vm.StopAnimationCommand.Execute(null);
            Check(!vm.IsPlaying && vm.CurrentAnimationFrameIndex == 0 && vm.AnimationPositionMilliseconds == 0,
                "stop pauses and returns to the first frame");
            Pixel(vm.CurrentImage!, 0, 0, Colors.Red, "stopped animation displays frame zero");
            vm.TogglePlaybackCommand.Execute(null);
            vm.Close();
            var closedImage = vm.CurrentImage;
            var closedPosition = vm.AnimationPositionMilliseconds;
            await Task.Delay(200);
            Check(!vm.IsPlaying && ReferenceEquals(closedImage, vm.CurrentImage) && closedPosition == vm.AnimationPositionMilliseconds,
                "closing the viewer stops its timer");
        }
        finally { vm.Close(); }
    }

    private static async Task SeekAsync(AnimationFixture fixture)
    {
        var vm = new ViewerViewModel(fixture.CreateStore());
        try
        {
            await vm.OpenPathAsync(fixture.WebP);
            foreach (var (position, frame) in new (double, int)[] { (0, 0), (119, 0), (120, 1), (359, 1), (360, 2), (720, 2) })
            {
                vm.AnimationPositionMilliseconds = position;
                Check(!vm.IsPlaying && vm.CurrentAnimationFrameIndex == frame, $"seek at {position} ms pauses on frame {frame + 1}");
                Pixel(vm.CurrentImage!, 0, 0, FrameColors[frame], "seek changes the displayed bitmap");
            }
            vm.StopAnimationCommand.Execute(null);
            vm.NextFrameCommand.Execute(null);
            Check(!vm.IsPlaying && vm.CurrentAnimationFrameIndex == 1 && vm.AnimationPositionMilliseconds == 120,
                "next-frame selects the next frame's start");
            vm.NextFrameCommand.Execute(null);
            Check(vm.CurrentAnimationFrameIndex == 2 && vm.AnimationPositionMilliseconds == 360, "next-frame advances once more");
            vm.NextFrameCommand.Execute(null);
            Check(vm.CurrentAnimationFrameIndex == 2, "next-frame clamps at the last frame");
            vm.PreviousFrameCommand.Execute(null);
            Check(vm.CurrentAnimationFrameIndex == 1 && vm.AnimationPositionMilliseconds == 120, "previous-frame selects the preceding frame");
            vm.PreviousFrameCommand.Execute(null);
            vm.PreviousFrameCommand.Execute(null);
            Check(vm.CurrentAnimationFrameIndex == 0 && vm.AnimationPositionMilliseconds == 0, "previous-frame clamps at frame zero");

            vm.SeekForwardCommand.Execute(null);
            Check(!vm.IsPlaying && vm.CurrentAnimationFrameIndex == 2 && vm.AnimationPositionMilliseconds == vm.AnimationDurationMilliseconds,
                "seek-forward moves by one second and clamps at the duration");
            vm.AnimationPositionMilliseconds = 360;
            vm.SeekBackwardCommand.Execute(null);
            Check(!vm.IsPlaying && vm.CurrentAnimationFrameIndex == 0 && vm.AnimationPositionMilliseconds == 0,
                "seek-backward moves by one second and clamps at zero");
            vm.TogglePlaybackCommand.Execute(null);
            vm.SeekBackwardCommand.Execute(null);
            Check(vm.IsPlaying, "seeking during playback keeps playing");
            vm.TogglePlaybackCommand.Execute(null);
        }
        finally { vm.Close(); }
    }

    private static async Task FiniteLoopsAsync(AnimationFixture fixture)
    {
        foreach (var path in new[] { fixture.GifOnce, fixture.GifTwice, fixture.WebPTwice })
        {
            var vm = new ViewerViewModel(fixture.CreateStore());
            try
            {
                await vm.OpenPathAsync(path);
                Check(vm.IsPlaying, "finite animation begins playing");
                await WaitAsync(() => !vm.IsPlaying, "finite animation did not stop at its declared loop count");
                Check(vm.CurrentAnimationFrameIndex == 2 && vm.AnimationPositionMilliseconds == 300,
                    "a completed animation retains the final frame at its duration");
                Pixel(vm.CurrentImage!, 0, 0, Colors.Blue, "completed animation shows its last bitmap");
                vm.TogglePlaybackCommand.Execute(null);
                Check(vm.IsPlaying && vm.CurrentAnimationFrameIndex == 0, "play after completion restarts from the beginning");
            }
            finally { vm.Close(); }
        }
    }

    private static async Task SettingsAsync(AnimationFixture fixture)
    {
        var store = fixture.CreateStore();
        Check(store.Load().PlayAnimations, "a missing settings file defaults to animation playback");
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, "{\"restoreLastImage\":false}");
        Check(store.Load().PlayAnimations, "an old settings file also defaults to animation playback");
        var vm = new ViewerViewModel(store);
        try
        {
            await vm.OpenPathAsync(fixture.Gif);
            vm.AnimationPositionMilliseconds = 360;
            vm.PlayAnimations = false;
            await WaitAsync(() => !vm.IsBusy, "first-frame setting did not finish applying");
            Check(vm.ShowAnimationFirstFrame && !vm.HasAnimation && !vm.IsPlaying, "first-frame setting disables playback and its controls");
            Pixel(vm.CurrentImage!, 0, 0, Colors.Red, "changing setting returns the current GIF to its first frame");
            var first = vm.CurrentImage;
            await Task.Delay(250);
            Check(ReferenceEquals(first, vm.CurrentImage), "first-frame mode remains static");
            Check(!store.Load().PlayAnimations, "first-frame setting saves immediately");
            using var settingsJson = JsonDocument.Parse(File.ReadAllText(store.FilePath));
            Check(!settingsJson.RootElement.GetProperty("playAnimations").GetBoolean(), "new setting is stored as camelCase JSON");
            await vm.OpenPathAsync(fixture.WebP);
            Check(!vm.HasAnimation && !vm.IsPlaying, "first-frame setting applies when a new WebP is opened");
            Pixel(vm.CurrentImage!, 0, 0, Colors.Red, "new WebP uses its first frame in static mode");
            vm.Close();
            var restarted = new ViewerViewModel(store);
            try
            {
                Check(!restarted.PlayAnimations && restarted.ShowAnimationFirstFrame, "first-frame preference survives a restart");
                await restarted.OpenPathAsync(fixture.WebP);
                Check(!restarted.HasAnimation, "restart retains static animation display");
                restarted.PlayAnimations = true;
                await WaitAsync(() => !restarted.IsBusy && restarted.HasAnimation, "play setting did not reload the current animation");
                Check(restarted.IsPlaying && !restarted.ShowAnimationFirstFrame && store.Load().PlayAnimations,
                    "switching back enables and persists playback immediately");
            }
            finally { restarted.Close(); }
        }
        finally { vm.Close(); }
    }

    private static async Task SettingsLifecycleAsync(AnimationFixture fixture)
    {
        var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
        // Keep closed windows alive so collection cannot hide a group collision with the next window.
        var closedSettings = new List<ViewerSettingsWindow>();
        foreach (var initialPlayback in new[] { true, false })
        {
            var store = new ViewerSettingsStore(Path.Combine(fixture.RootDirectory,
                $"settings-lifecycle-{initialPlayback}.json"));
            store.Save(new ViewerSettings
            {
                PlayAnimations = initialPlayback,
                RestoreLastImage = false,
                LastImagePath = fixture.Png,
            });
            var owner = new ViewerWindow([], store);
            PrepareWindow(owner);
            owner.Opacity = 0;
            var vm = owner.ViewModel;
            var animationPreferenceChanges = 0;
            System.ComponentModel.PropertyChangedEventHandler preferenceChanged = (_, args) =>
            {
                if (args.PropertyName is nameof(ViewerViewModel.PlayAnimations)
                    or nameof(ViewerViewModel.ShowAnimationFirstFrame)) animationPreferenceChanges++;
            };
            vm.PropertyChanged += preferenceChanged;
            try
            {
                owner.Show();
                await WaitAsync(() => owner.IsLoaded && !vm.IsBusy, "settings owner did not finish loading");
                await LayoutAsync(owner);
                var expectedPlayback = initialPlayback;
                for (var cycle = 0; cycle < 10; cycle++)
                {
                    var savedBeforeOpen = File.ReadAllText(store.FilePath);
                    var savedTimeBeforeOpen = File.GetLastWriteTimeUtc(store.FilePath);
                    var changesBeforeOpen = animationPreferenceChanges;
                    Console.WriteLine($"Settings lifecycle: initial playback={initialPlayback}, cycle={cycle + 1}, constructing");
                    Console.Out.Flush();
                    var settings = new ViewerSettingsWindow(vm) { Owner = owner };
                    PrepareWindow(settings);
                    settings.Opacity = 0;
                    try
                    {
                        settings.Show();
                        await WaitAsync(() => settings.IsLoaded, "reopened settings window did not load");
                        await LayoutAsync(settings);
                        var playback = settings.FindName("AnimationPlaybackRadioButton") as RadioButton
                            ?? throw new InvalidOperationException("missing animation playback option");
                        var firstFrame = settings.FindName("AnimationFirstFrameRadioButton") as RadioButton
                            ?? throw new InvalidOperationException("missing first-frame option");
                        CheckMode(expectedPlayback, "reopening settings preserves the saved mode");
                        Check(animationPreferenceChanges == changesBeforeOpen,
                            "constructing and reopening settings must not change animation preferences");
                        Check(File.ReadAllText(store.FilePath) == savedBeforeOpen
                            && File.GetLastWriteTimeUtc(store.FilePath) == savedTimeBeforeOpen,
                            "constructing and reopening settings must not rewrite the settings file");

                        // Leave the first opening unchanged to reproduce a second-open failure exactly.
                        // Later cycles reopen the preference selected on the previous cycle.
                        if (cycle > 0)
                        {
                            expectedPlayback = !expectedPlayback;
                            var selected = expectedPlayback ? playback : firstFrame;
                            selected.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
                            await WaitAsync(() => vm.PlayAnimations == expectedPlayback && !vm.IsBusy,
                                "settings mode selection did not update the view model");
                            await LayoutAsync(settings);
                            CheckMode(expectedPlayback, "selecting a mode updates both exclusive options");
                            var saved = store.Load();
                            Check(saved.PlayAnimations == expectedPlayback && !saved.RestoreLastImage
                                && saved.LastImagePath == fixture.Png,
                                "mode selection saves its value and retains unrelated preferences");
                        }

                        void CheckMode(bool playbackExpected, string message)
                        {
                            Check(vm.PlayAnimations == playbackExpected
                                && vm.ShowAnimationFirstFrame == !playbackExpected
                                && playback.IsChecked == playbackExpected
                                && firstFrame.IsChecked == !playbackExpected
                                && new[] { playback, firstFrame }.Count(mode => mode.IsChecked == true) == 1,
                                message);
                        }
                    }
                    finally
                    {
                        var changesBeforeClose = animationPreferenceChanges;
                        var savedBeforeClose = File.ReadAllText(store.FilePath);
                        var savedTimeBeforeClose = File.GetLastWriteTimeUtc(store.FilePath);
                        settings.Close();
                        closedSettings.Add(settings);
                        await LayoutAsync(owner);
                        Check(animationPreferenceChanges == changesBeforeClose
                            && File.ReadAllText(store.FilePath) == savedBeforeClose
                            && File.GetLastWriteTimeUtc(store.FilePath) == savedTimeBeforeClose,
                            "closing settings must not change or save animation preferences");
                    }
                    Console.WriteLine($"Settings lifecycle: initial playback={initialPlayback}, cycle={cycle + 1}, closed");
                    Console.Out.Flush();
                }
            }
            finally
            {
                vm.PropertyChanged -= preferenceChanged;
                owner.Close();
            }
        }
        Check(closedSettings.Count == 20, "both initial modes completed ten settings-window lifecycles");
        GC.KeepAlive(closedSettings);
    }

    private static async Task NavigationAsync(AnimationFixture fixture)
    {
        var vm = new ViewerViewModel(fixture.CreateStore());
        try
        {
            await vm.OpenPathAsync(fixture.Gif);
            vm.AnimationPositionMilliseconds = 360;
            var lastImage = vm.CurrentImage;
            await vm.OpenPathAsync(Path.Combine(fixture.ImageDirectory, "missing.gif"));
            Check(vm.HasAnimation && !vm.IsPlaying && ReferenceEquals(lastImage, vm.CurrentImage),
                "failed open preserves the current animation and paused frame");
            await vm.NextImageCommand.ExecuteAsync(null);
            Check(vm.CurrentImagePath == fixture.WebP && vm.HasAnimation && vm.IsPlaying,
                "folder navigation loads and plays the next animation");
            await vm.NextImageCommand.ExecuteAsync(null);
            Check(vm.CurrentImagePath == fixture.Png && !vm.HasAnimation && !vm.IsPlaying,
                "moving to a static image stops the previous animation");
            var staticImage = vm.CurrentImage;
            await Task.Delay(200);
            Check(ReferenceEquals(staticImage, vm.CurrentImage), "the old animation timer cannot replace the static image");
            Check(!vm.TogglePlaybackCommand.CanExecute(null) && !vm.NextFrameCommand.CanExecute(null),
                "static images disable animation commands");
            await vm.PreviousImageCommand.ExecuteAsync(null);
            Check(vm.CurrentImagePath == fixture.WebP && vm.HasAnimation && vm.IsPlaying,
                "backward navigation starts the neighboring animation again");
        }
        finally { vm.Close(); }
    }

    private static async Task UiAsync(AnimationFixture fixture)
    {
        var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
        var window = new ViewerWindow([fixture.LargeWebP], fixture.CreateStore());
        PrepareWindow(window);
        try
        {
            window.Show();
            await WaitAsync(() => window.IsLoaded && !window.ViewModel.IsBusy && window.ViewModel.HasAnimation,
                "animation window did not finish loading");
            window.ViewModel.StopAnimationCommand.Execute(null);
            await LayoutAsync(window);
            var viewer = window.FindName("ImageViewer") as ViewerImage ?? throw new InvalidOperationException("missing viewport");
            viewer.ActualSize();
            viewer.ZoomIn();
            await LayoutAsync(window);
            var scroll = Descendants<ScrollViewer>(viewer).Single();
            scroll.ScrollToHorizontalOffset(75);
            scroll.ScrollToVerticalOffset(60);
            await LayoutAsync(window);
            var zoom = viewer.Zoom;
            var horizontal = scroll.HorizontalOffset;
            var vertical = scroll.VerticalOffset;
            Check(horizontal > 0 && vertical > 0, "large animation can be panned for the viewport check");
            window.ViewModel.NextFrameCommand.Execute(null);
            await LayoutAsync(window);
            Near(viewer.Zoom, zoom, "frame stepping keeps manual zoom");
            Near(scroll.HorizontalOffset, horizontal, "frame stepping keeps horizontal position");
            Near(scroll.VerticalOffset, vertical, "frame stepping keeps vertical position");
            var frame = window.ViewModel.CurrentImage;
            window.ViewModel.TogglePlaybackCommand.Execute(null);
            await WaitAsync(() => !ReferenceEquals(frame, window.ViewModel.CurrentImage), "UI playback did not change the current frame");
            window.ViewModel.TogglePlaybackCommand.Execute(null);
            await LayoutAsync(window);
            Near(viewer.Zoom, zoom, "timer playback keeps manual zoom");
            Near(scroll.HorizontalOffset, horizontal, "timer playback keeps horizontal position");
            Near(scroll.VerticalOffset, vertical, "timer playback keeps vertical position");

            await window.ViewModel.OpenPathAsync(fixture.LargeSecondWebP);
            window.ViewModel.StopAnimationCommand.Execute(null);
            await LayoutAsync(window);
            Check(viewer.Zoom <= 1.0 && scroll.HorizontalOffset == 0 && scroll.VerticalOffset == 0,
                "a different animated file with the same canvas size resets zoom and pan to fit");

            var slider = Descendants<Slider>(window).Single();
            Check(slider.IsVisible && slider.Maximum == window.ViewModel.AnimationDurationMilliseconds,
                "visible playback slider exposes the full duration");
            slider.Value = 360;
            await LayoutAsync(window);
            Check(!window.ViewModel.IsPlaying && window.ViewModel.CurrentAnimationFrameIndex == 2,
                "slider binding seeks to a paused frame");
            SaveVisual(window, Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview", "viewer-animation.png"));

            viewer.Focus();
            RaiseKey(window, Key.Space);
            Check(window.ViewModel.IsPlaying, "Space starts playback through the window key route");
            RaiseKey(window, Key.Home);
            Check(!window.ViewModel.IsPlaying && window.ViewModel.CurrentAnimationFrameIndex == 0,
                "Home stops at the first frame through the window key route");

            // マウスで再生バーを操作してフォーカスが移っても、→ は次の画像へ進みます。
            window.RaiseEvent(new MouseButtonEventArgs(InputManager.Current.PrimaryMouseDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent,
            });
            Check(slider.Focus() && slider.IsKeyboardFocusWithin, "a clicked playback slider receives keyboard focus");
            RaiseKey(window, Key.Right);
            await WaitAsync(() => window.ViewModel.CurrentImagePath != fixture.LargeSecondWebP && !window.ViewModel.IsBusy,
                "Right did not move to the next image after the slider was used with the mouse");
            await window.ViewModel.OpenPathAsync(fixture.LargeSecondWebP);
            window.ViewModel.StopAnimationCommand.Execute(null);
            await LayoutAsync(window);
            // Tab で再生バーへ移ったときは、→ をスライダーに渡して再生位置の調整に使います。
            viewer.Focus();
            RaiseKey(window, Key.Tab, requireHandled: false);
            Check(slider.Focus() && slider.IsKeyboardFocusWithin, "keyboard navigation can focus the playback slider");
            Check(!RaiseKey(window, Key.Right, requireHandled: false) && window.ViewModel.CurrentImagePath == fixture.LargeSecondWebP,
                "Right is left to a playback slider reached with the keyboard");
            viewer.Focus();
            var originalOpacity = window.Opacity;
            window.Opacity = 0;
            try
            {
                RaiseKey(window, Key.F11);
                await LayoutAsync(window);
                var bar = (FrameworkElement)window.FindName("AnimationControlsBar");
                Check(window.IsFullScreen && window.IsFullScreenPlaybackControlsVisible && bar.IsVisible,
                    "fullscreen shows an animation control overlay");
                var viewport = (FrameworkElement)window.FindName("ImageViewport");
                var content = (FrameworkElement)window.Content;
                Near(viewport.ActualHeight, content.ActualHeight, "fullscreen playback overlay does not shrink the viewport");
                await WaitAsync(() => !window.IsFullScreenPlaybackControlsVisible, "fullscreen playback overlay did not hide after inactivity");
                Check(!bar.IsVisible, "inactive fullscreen hides the playback bar");
                // カーソルの下の要素が変わると、WPF はマウスを動かさなくても MouseMove を発生させます。
                // これでバーを再表示すると、止まったカーソルの下でバーが表示と非表示を繰り返します。
                window.RaiseEvent(new MouseEventArgs(InputManager.Current.PrimaryMouseDevice, Environment.TickCount)
                {
                    RoutedEvent = Mouse.MouseMoveEvent,
                });
                Check(!window.IsFullScreenPlaybackControlsVisible, "a mouse move event without pointer movement keeps the bar hidden");
                RaiseKey(window, Key.Tab, requireHandled: false);
                Check(window.IsFullScreenPlaybackControlsVisible, "Tab reveals hidden fullscreen controls");

                // マウスでクリックしたボタンにフォーカスが残っても、操作が止まればバーを隠します。
                var playButton = (ButtonBase)window.FindName("AnimationPlayPauseButton");
                window.RaiseEvent(new MouseButtonEventArgs(InputManager.Current.PrimaryMouseDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent,
                });
                Check(playButton.Focus() && bar.IsKeyboardFocusWithin, "a clicked playback button receives keyboard focus");
                await WaitAsync(() => !window.IsFullScreenPlaybackControlsVisible,
                    "a playback button focused by a mouse click kept the bar visible");
                // キーボードでバーへ移った場合は、操作中として表示を続けます。
                RaiseKey(window, Key.Tab, requireHandled: false);
                Check(playButton.Focus() && window.IsFullScreenPlaybackControlsVisible, "keyboard navigation reveals the bar with focus inside it");
                await Task.Delay(TimeSpan.FromSeconds(2.6));
                Check(window.IsFullScreenPlaybackControlsVisible, "keyboard focus inside the bar keeps it visible");
                RaiseKey(window, Key.Escape);
                await LayoutAsync(window);
                Check(!window.IsFullScreen && bar.IsVisible, "fullscreen exit restores the windowed playback bar");
            }
            finally
            {
                if (window.IsFullScreen) window.ToggleFullScreen();
                window.Opacity = originalOpacity;
            }

            var settings = new ViewerSettingsWindow(window.ViewModel) { Owner = window };
            PrepareWindow(settings);
            try
            {
                settings.Show();
                await WaitAsync(() => settings.IsLoaded, "animation settings window did not load");
                await LayoutAsync(settings);
                var modes = new[]
                {
                    (RadioButton)settings.FindName("AnimationPlaybackRadioButton"),
                    (RadioButton)settings.FindName("AnimationFirstFrameRadioButton"),
                };
                Check(modes.Length == 2 && modes.Count(mode => mode.IsChecked == true) == 1,
                    "settings offer two exclusive animation display modes");
                var firstFrameMode = modes.Single(mode => mode.IsChecked != true);
                firstFrameMode.IsChecked = true;
                await WaitAsync(() => !window.ViewModel.IsBusy, "settings first-frame selection did not apply");
                await LayoutAsync(window);
                Check(!window.ViewModel.PlayAnimations && window.ViewModel.ShowAnimationFirstFrame && !slider.IsVisible,
                    "settings radio selects first-frame mode and hides playback controls");
                modes.Single(mode => !ReferenceEquals(mode, firstFrameMode)).IsChecked = true;
                await WaitAsync(() => !window.ViewModel.IsBusy && window.ViewModel.HasAnimation,
                    "settings playback selection did not reload the animation");
                Check(window.ViewModel.PlayAnimations && window.ViewModel.IsPlaying,
                    "settings radio selects playback for the current animation");
                SaveVisual(settings, Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview", "viewer-animation-settings.png"));
            }
            finally { settings.Close(); }

            await window.ViewModel.OpenPathAsync(fixture.Png);
            await LayoutAsync(window);
            Check(!slider.IsVisible && viewer.Zoom <= 1.0, "opening a static file hides animation controls and resets zoom to fit");
        }
        finally { window.Close(); }
    }

    private static readonly Color[] FrameColors = [Colors.Red, Colors.Lime, Colors.Blue];

    private static void Pixel(BitmapSource bitmap, int x, int y, Color expected, string message)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        converted.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        if (expected.A == 0) Check(pixel[3] == 0, $"{message}: expected transparent, got alpha {pixel[3]}");
        else Check(pixel[0] == expected.B && pixel[1] == expected.G && pixel[2] == expected.R && pixel[3] == expected.A,
            $"{message}: expected {expected}, got B={pixel[0]}, G={pixel[1]}, R={pixel[2]}, A={pixel[3]}");
    }

    private static byte[] SamplePixels(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var samples = new byte[12];
        for (var i = 0; i < 3; i++)
        {
            var x = i * (bitmap.PixelWidth - 1) / 2;
            var y = i * (bitmap.PixelHeight - 1) / 2;
            converted.CopyPixels(new Int32Rect(x, y, 1, 1), samples, 4, i * 4);
        }
        return samples;
    }

    private static async Task WaitAsync(Func<bool> condition, string message)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException(message);
            await Task.Delay(10);
        }
    }

    private static async Task LayoutAsync(Window window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void PrepareWindow(Window window)
    {
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop - window.Height - 100;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }

    private static void SaveVisual(Window window, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var content = (FrameworkElement)window.Content;
        var image = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        image.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static bool RaiseKey(Window window, Key key, bool requireHandled = true)
    {
        var source = PresentationSource.FromVisual(window) ?? throw new InvalidOperationException("missing window presentation source");
        var args = new KeyEventArgs(InputManager.Current.PrimaryKeyboardDevice, source, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        window.RaiseEvent(args);
        if (requireHandled) Check(args.Handled, $"{key} is handled by the window");
        return args.Handled;
    }

    private static void Near(double actual, double expected, string message)
        => Check(Math.Abs(actual - expected) < 0.01, $"{message}: expected {expected}, got {actual}");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class AnimationFixture
    {
        private readonly string artifacts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "artifacts"));
        public string RootDirectory { get; }
        public string ImageDirectory { get; }
        public string Gif => Path.Combine(ImageDirectory, "anim1.GIF");
        public string WebP => Path.Combine(ImageDirectory, "anim2.WebP");
        public string Png => Path.Combine(ImageDirectory, "anim3.png");
        public string GifOnce => Path.Combine(RootDirectory, "once.gif");
        public string GifTwice => Path.Combine(RootDirectory, "twice.gif");
        public string WebPTwice => Path.Combine(RootDirectory, "twice.webp");
        public string CompositeGif => Path.Combine(RootDirectory, "disposal.gif");
        public string CompositeWebP => Path.Combine(RootDirectory, "disposal.webp");
        public string LargeWebP => Path.Combine(RootDirectory, "large.webp");
        public string LargeSecondWebP => Path.Combine(RootDirectory, "large-second.webp");
        public string TruncatedGif => Path.Combine(RootDirectory, "truncated.gif");
        public string TruncatedWebP => Path.Combine(RootDirectory, "truncated.webp");
        public string HugeGif => Path.Combine(RootDirectory, "huge.gif");
        public string TooManyFramesGif => Path.Combine(RootDirectory, "too-many-frames.gif");
        public string ShortTimingWebP => Path.Combine(RootDirectory, "short-timing.webp");
        public string LongWebP
        {
            get
            {
                var path = Path.Combine(RootDirectory, "長い WebP.webp");
                if (!File.Exists(path))
                    WriteWebP(path, 1280, 960, Enumerable.Repeat(100, 240).ToArray(), loops: 0);
                return path;
            }
        }

        public AnimationFixture()
        {
            RootDirectory = Path.Combine(artifacts, $"アニメーション 検証-{Guid.NewGuid():N}");
            ImageDirectory = Path.Combine(RootDirectory, "画像 フォルダー");
            Directory.CreateDirectory(ImageDirectory);
            int[] durations = [120, 240, 360];
            WriteGif(Gif, 16, 12, durations, loops: 0);
            WriteWebP(WebP, 16, 12, durations, loops: 0);
            int[] shortDurations = [60, 100, 140];
            WriteGif(GifOnce, 16, 12, shortDurations, loops: null);
            WriteGif(GifTwice, 16, 12, shortDurations, loops: 1);
            WriteWebP(WebPTwice, 16, 12, shortDurations, loops: 2);
            WriteGif(CompositeGif, 4, 2, durations, loops: 0, partial: true);
            WriteWebP(CompositeWebP, 4, 2, durations, loops: 0, partial: true);
            WriteWebP(LargeWebP, 1280, 960, durations, loops: 0);
            File.Copy(LargeWebP, LargeSecondWebP);
            File.WriteAllBytes(TruncatedGif, File.ReadAllBytes(Gif)[..^2]);
            File.WriteAllBytes(TruncatedWebP, File.ReadAllBytes(WebP)[..^1]);
            var huge = File.ReadAllBytes(Gif);
            for (var i = 6; i < 10; i++) huge[i] = 255;
            File.WriteAllBytes(HugeGif, huge);
            WriteGif(TooManyFramesGif, 1, 1, Enumerable.Repeat(100, 10001).ToArray(), loops: 0);
            WriteWebP(ShortTimingWebP, 16, 12, [0, 1, 25], loops: 0);
            using var mat = new Mat(12, 16, MatType.CV_8UC3, new Scalar(30, 60, 90));
            Check(Cv2.ImEncode(".png", mat, out var png), "encode static fixture");
            File.WriteAllBytes(Png, png);
        }

        public ViewerSettingsStore CreateStore() => new(Path.Combine(RootDirectory, "settings", "settings.json"));

        public void Cleanup()
        {
            var absolute = Path.GetFullPath(RootDirectory);
            Check(absolute.StartsWith(artifacts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "animation fixture cleanup stays inside the artifacts directory");
            Directory.Delete(absolute, recursive: true);
        }

        /// <summary>1 フレーム目は全体を赤で塗り、2 フレーム目以降は 1 画素だけを塗る GIF。</summary>
        internal static void WriteDifferenceGif(string path, int width, int height, int count, Func<int, int> disposal)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes, Encoding.ASCII, leaveOpen: true);
            writer.Write("GIF89a"u8);
            writer.Write((ushort)width);
            writer.Write((ushort)height);
            writer.Write(new byte[] { 0xF1, 0, 0, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255 });
            for (int i = 0; i < count; i++)
            {
                writer.Write(new byte[] { 0x21, 0xF9, 4, (byte)((disposal(i) << 2) | 1), 1, 0, 0, 0, 0x2C });
                writer.Write((ushort)(i == 0 ? 0 : i % width));
                writer.Write((ushort)(i == 0 ? 0 : i / width % height));
                int frameWidth = i == 0 ? width : 1, frameHeight = i == 0 ? height : 1;
                writer.Write((ushort)frameWidth);
                writer.Write((ushort)frameHeight);
                writer.Write(new byte[] { 0, 2 });
                byte[] data = ImageFileOrientation.EncodeLzw(Enumerable.Repeat((byte)(i % 3 + 1), frameWidth * frameHeight).ToArray(), 2);
                for (int offset = 0; offset < data.Length; offset += 255)
                {
                    int length = Math.Min(255, data.Length - offset);
                    writer.Write((byte)length);
                    writer.Write(data, offset, length);
                }
                writer.Write((byte)0);
            }
            writer.Write((byte)0x3B);
            File.WriteAllBytes(path, bytes.ToArray());
        }

        // These fixtures encode known pixels independently of the application decoder. GIF's
        // literal LZW codes reset the dictionary per pixel to keep the code width deterministic.
        private static void WriteGif(string path, ushort width, ushort height, int[] durations, ushort? loops, bool partial = false)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes, Encoding.ASCII, leaveOpen: true);
            writer.Write(Encoding.ASCII.GetBytes("GIF89a"));
            writer.Write(width);
            writer.Write(height);
            writer.Write((byte)0xF1);
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write(new byte[] { 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255 });
            if (loops.HasValue)
            {
                writer.Write(new byte[] { 0x21, 0xFF, 11 });
                writer.Write(Encoding.ASCII.GetBytes("NETSCAPE2.0"));
                writer.Write(new byte[] { 3, 1 });
                writer.Write(loops.Value);
                writer.Write((byte)0);
            }
            for (var i = 0; i < durations.Length; i++)
            {
                var disposal = partial && i == 1 ? 2 : 1;
                writer.Write(new byte[] { 0x21, 0xF9, 4, (byte)((disposal << 2) | 1) });
                writer.Write((ushort)(durations[i] / 10));
                writer.Write(new byte[] { 0, 0 });
                ushort frameWidth = partial && i > 0 ? (ushort)2 : width;
                ushort frameHeight = partial && i > 0 ? (ushort)1 : height;
                writer.Write((byte)0x2C);
                writer.Write((ushort)(partial && i == 2 ? 2 : 0));
                writer.Write((ushort)0);
                writer.Write(frameWidth);
                writer.Write(frameHeight);
                writer.Write((byte)0);
                writer.Write((byte)2);
                var compressed = new List<byte>();
                int bits = 0, bitCount = 0;
                void Code(int code)
                {
                    bits |= code << bitCount;
                    bitCount += 3;
                    while (bitCount >= 8)
                    {
                        compressed.Add((byte)bits);
                        bits >>= 8;
                        bitCount -= 8;
                    }
                }
                for (var pixel = 0; pixel < frameWidth * frameHeight; pixel++)
                {
                    Code(4);
                    Code(i % 3 + 1);
                }
                Code(5);
                if (bitCount > 0) compressed.Add((byte)bits);
                for (var offset = 0; offset < compressed.Count; offset += 255)
                {
                    var length = Math.Min(255, compressed.Count - offset);
                    writer.Write((byte)length);
                    writer.Write(compressed.Skip(offset).Take(length).ToArray());
                }
                writer.Write((byte)0);
            }
            writer.Write((byte)0x3B);
            File.WriteAllBytes(path, bytes.ToArray());
        }

        // ANMF wraps lossless, independently encoded WebP frames. A partial-frame fixture
        // explicitly exercises canvas composition and disposal to transparent background.
        private static void WriteWebP(string path, int width, int height, int[] durations, ushort loops, bool partial = false)
        {
            using var body = new MemoryStream();
            using var writer = new BinaryWriter(body, Encoding.ASCII, leaveOpen: true);
            writer.Write(Encoding.ASCII.GetBytes("WEBP"));
            var extended = new byte[10];
            extended[0] = partial ? (byte)0x12 : (byte)0x02;
            Write24(extended, 4, width - 1);
            Write24(extended, 7, height - 1);
            Chunk(writer, "VP8X", extended);
            var animation = new byte[6];
            animation[4] = (byte)loops;
            animation[5] = (byte)(loops >> 8);
            Chunk(writer, "ANIM", animation);
            for (var i = 0; i < durations.Length; i++)
            {
                int frameWidth = partial && i > 0 ? 2 : width;
                int frameHeight = partial && i > 0 ? 1 : height;
                var color = FrameColors[i % FrameColors.Length];
                using var mat = new Mat(frameHeight, frameWidth, MatType.CV_8UC4, new Scalar(color.B, color.G, color.R, color.A));
                Check(Cv2.ImEncode(".webp", mat, out var encoded, [(int)ImwriteFlags.WebPQuality, 101]), "encode lossless WebP frame");
                using var payload = new MemoryStream();
                var header = new byte[16];
                Write24(header, 0, partial && i == 2 ? 1 : 0);
                Write24(header, 6, frameWidth - 1);
                Write24(header, 9, frameHeight - 1);
                Write24(header, 12, durations[i]);
                header[15] = partial && i == 1 ? (byte)1 : (byte)0;
                payload.Write(header);
                for (var offset = 12; offset + 8 <= encoded.Length;)
                {
                    var length = BitConverter.ToInt32(encoded, offset + 4);
                    var name = Encoding.ASCII.GetString(encoded, offset, 4);
                    var total = 8 + length + (length & 1);
                    if (name is "VP8L" or "VP8 " or "ALPH") payload.Write(encoded, offset, total);
                    offset += total;
                }
                Chunk(writer, "ANMF", payload.ToArray());
            }
            using var file = new MemoryStream();
            using var riff = new BinaryWriter(file, Encoding.ASCII, leaveOpen: true);
            riff.Write(Encoding.ASCII.GetBytes("RIFF"));
            riff.Write((uint)body.Length);
            riff.Write(body.ToArray());
            File.WriteAllBytes(path, file.ToArray());
        }

        private static void Chunk(BinaryWriter writer, string name, byte[] payload)
        {
            writer.Write(Encoding.ASCII.GetBytes(name));
            writer.Write((uint)payload.Length);
            writer.Write(payload);
            if ((payload.Length & 1) != 0) writer.Write((byte)0);
        }

        private static void Write24(byte[] destination, int offset, int value)
        {
            destination[offset] = (byte)value;
            destination[offset + 1] = (byte)(value >> 8);
            destination[offset + 2] = (byte)(value >> 16);
        }
    }
}
