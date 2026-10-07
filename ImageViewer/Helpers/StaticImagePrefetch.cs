using ImageViewer.Models;
using System.IO;
using System.Windows.Media.Imaging;

namespace ImageViewer.Helpers;

/// <summary>次の静止画だけを先読みします。表示中の画像とは別に、最大 384 MiB を保持します。</summary>
internal sealed class StaticImagePrefetch : IDisposable
{
    internal const long DefaultMaximumBytes = 384L * 1024 * 1024;
    private readonly object sync = new();
    private readonly SemaphoreSlim decoderGate = new(1, 1);
    private readonly Func<string, bool, DecodedViewerImage> decode;
    private readonly Func<string, DecodedViewerImage> decodePrefetch;
    private readonly Func<string, long?> estimateBytes;
    private readonly long maximumBytes;
    private Entry? next;
    private Task lastPrefetchTask = Task.CompletedTask;
    private bool isDisposed;

    internal StaticImagePrefetch(Func<string, bool, DecodedViewerImage>? decode = null,
        Func<string, long?>? estimateBytes = null, long maximumBytes = DefaultMaximumBytes,
        Func<string, DecodedViewerImage>? decodePrefetch = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        this.decode = decode ?? ViewerImageDecoder.Decode;
        this.decodePrefetch = decodePrefetch ?? (decode is null
            ? ViewerImageDecoder.DecodeForPrefetch : path => decode(path, false));
        this.estimateBytes = estimateBytes ?? EstimateBytes;
        this.maximumBytes = maximumBytes;
    }

    internal Task Completion { get { lock (sync) return lastPrefetchTask; } }

    internal void Schedule(string? path)
    {
        lock (sync)
        {
            if (isDisposed) return;
            if (path is not null && next is not null
                && string.Equals(next.Path, path, StringComparison.OrdinalIgnoreCase)) return;
            ClearCore();
            if (path is null || !IsEligible(path)) return;
            var entry = new Entry(path);
            next = entry;
            // ヘッダーの検査もデコードも UI スレッドでは実行しません。
            lastPrefetchTask = entry.Work = Task.Run(() => PrefetchAsync(entry));
        }
    }

    internal Task<DecodedViewerImage> LoadAsync(string path, bool decodeAnimation)
    {
        Entry? requested;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            requested = next is not null && string.Equals(next.Path, path, StringComparison.OrdinalIgnoreCase)
                ? next : null;
            if (requested is not null) next = null; // 所有権の移動は、検査が終わった後に行います。
            else ClearCore();
        }
        return Task.Run(async () =>
        {
            if (requested is not null)
            {
                await requested.Work.ConfigureAwait(false);
                // 先読み完了後に書き換え・削除された画像を表示しません。
                FileVersion? currentVersion = ReadVersion(path);
                lock (sync)
                {
                    if (!isDisposed && requested.Image is not null && currentVersion == requested.Version)
                    {
                        var image = requested.Image;
                        requested.Image = null;
                        return image;
                    }
                    ReleaseImage(requested);
                }
            }

            // 別の画像を先読み中なら、そのネイティブデコードの終了を非同期で待ちます。
            // フォアグラウンドと先読みが大きな画像を同時に展開しないようにします。
            await decoderGate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (sync) ObjectDisposedException.ThrowIf(isDisposed, this);
                FileVersion? before = ReadVersion(path);
                var image = decode(path, decodeAnimation);
                if (ReadVersion(path) != before)
                {
                    image.Dispose();
                    throw new IOException($"「{Path.GetFileName(path)}」が読み込み中に変更されました。");
                }
                lock (sync)
                {
                    if (!isDisposed) return image;
                    image.Dispose();
                    throw new ObjectDisposedException(nameof(StaticImagePrefetch));
                }
            }
            finally { decoderGate.Release(); }
        });
    }

    internal void Clear()
    {
        lock (sync) ClearCore();
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (isDisposed) return;
            isDisposed = true;
            ClearCore();
        }
        // 実行中のデコードは UI を待たせず終了し、結果を破棄します。
        // SemaphoreSlim は遅れて終了するワーカーも使うため、ここでは Dispose しません。
    }

    private async Task PrefetchAsync(Entry entry)
    {
        bool entered = false;
        try
        {
            await decoderGate.WaitAsync(entry.Cancellation.Token).ConfigureAwait(false);
            entered = true;
            entry.Cancellation.Token.ThrowIfCancellationRequested();
            FileVersion? before = ReadVersion(entry.Path);
            if (before is null) return;
            long? estimated = estimateBytes(entry.Path);
            if (estimated is null || estimated <= 0 || estimated > maximumBytes) return;
            entry.Cancellation.Token.ThrowIfCancellationRequested();
            var image = decodePrefetch(entry.Path);
            try
            {
                // 事前検査と実際の読み込みが異なるファイルになった場合は採用しません。
                FileVersion? after = ReadVersion(entry.Path);
                if (after != before || image.IsAnimated || GetBytes(image.Frames[0]) > maximumBytes) return;
                lock (sync)
                {
                    if (isDisposed || entry.Cancellation.IsCancellationRequested) return;
                    entry.Version = after;
                    entry.Image = image;
                    image = null!;
                }
            }
            finally { image?.Dispose(); }
        }
        catch (Exception)
        {
            // 先読みの失敗は操作を妨げません。移動時に通常のデコーダーで再試行します。
        }
        finally
        {
            if (entered) decoderGate.Release();
            lock (sync)
            {
                entry.IsFinished = true;
                entry.Cancellation.Dispose();
            }
        }
    }

    private void ClearCore()
    {
        if (next is null) return;
        if (!next.IsFinished) next.Cancellation.Cancel();
        ReleaseImage(next);
        next = null;
    }

    private static void ReleaseImage(Entry entry)
    {
        entry.Image?.Dispose();
        entry.Image = null;
    }

    private static bool IsEligible(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".jpg" or ".jpeg" or ".jpe" or ".png" or ".bmp" or ".dib" or ".tif" or ".tiff";

    private static FileVersion? ReadVersion(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileVersion(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static long? EstimateBytes(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> signature = stackalloc byte[12];
            if (stream.Length >= signature.Length)
            {
                stream.ReadExactly(signature);
                if (signature[..6].SequenceEqual("GIF87a"u8) || signature[..6].SequenceEqual("GIF89a"u8)
                    || (signature[..4].SequenceEqual("RIFF"u8) && signature[8..12].SequenceEqual("WEBP"u8))) return null;
                stream.Position = 0;
            }
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            // 24-bit 画像も 32-bit 相当で見積もり、高いビット深度はそのまま考慮します。
            return checked(((long)frame.PixelWidth * Math.Max(32, frame.Format.BitsPerPixel) + 31) / 32 * 4 * frame.PixelHeight);
        }
        catch (Exception) { return null; }
    }

    private static long GetBytes(BitmapSource frame) => checked(
        ((long)frame.PixelWidth * frame.Format.BitsPerPixel + 31) / 32 * 4 * frame.PixelHeight);

    private sealed class Entry(string path)
    {
        internal string Path { get; } = path;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal Task Work { get; set; } = Task.CompletedTask;
        internal FileVersion? Version { get; set; }
        internal DecodedViewerImage? Image { get; set; }
        internal bool IsFinished { get; set; }
    }

    private sealed record FileVersion(long Length, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc);
}
