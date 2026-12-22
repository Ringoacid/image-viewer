using ImageViewer.Models;
using SkiaSharp;
using System.Buffers.Binary;
using System.Collections;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageViewer.Helpers;

/// <summary>GIF/WebP の表示時間を読み、使用するフレームをメモリの上限内で合成します。</summary>
public static class ViewerImageDecoder
{
    private const byte GifTrailer = 0x3B;
    private const int MaximumFrames = 10_000;
    private const long MaximumCanvasBytes = 64L * 1024 * 1024;
    private const long EagerDecodeBytes = 32L * 1024 * 1024;
    private const long MaximumEncodedBytes = 128L * 1024 * 1024;

    public static DecodedViewerImage Decode(string path, bool decodeAnimation = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!decodeAnimation) return DecodeStatic(path);

        // 書き換え・削除を防ぎ、メタデータの事前検査とデコードの対象を一致させます。
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> signature = stackalloc byte[12];
        AnimationMetadata? metadata = null;
        bool gifTrailerIsMissing = false;
        if (stream.Length >= signature.Length)
        {
            stream.ReadExactly(signature);
            if (signature[..6].SequenceEqual("GIF87a"u8) || signature[..6].SequenceEqual("GIF89a"u8))
            {
                CheckEncodedSize(stream.Length);
                stream.Position = 0;
                try { metadata = ReadGifMetadata(stream, out gifTrailerIsMissing); }
                catch (EndOfStreamException) { throw InvalidAnimation(); }
            }
            else if (signature[..4].SequenceEqual("RIFF"u8) && signature[8..12].SequenceEqual("WEBP"u8))
            {
                CheckEncodedSize(stream.Length);
                stream.Position = 0;
                try { metadata = ReadWebPMetadata(stream); }
                catch (EndOfStreamException) { throw InvalidAnimation(); }
            }
        }

        if (metadata is null || metadata.Durations.Count <= 1) return DecodeStatic(path);

        SKData? data = null;
        SkiaAnimationFrames? frames = null;
        try
        {
            stream.Position = 0;
            // 圧縮データだけをコピーし、再生中に元ファイルをロックし続けないようにします。
            data = (gifTrailerIsMissing ? SKData.CreateCopy(ReadWithGifTrailer(stream)) : SKData.Create(stream)) ?? throw InvalidAnimation();
            frames = new SkiaAnimationFrames(data, metadata);
            data = null; // 所有権をフレームコレクションへ移します。
            _ = frames[0]; // 初回読み込みのエラーは、ファイルを開く段階で報告します。
            if ((long)metadata.Width * metadata.Height * 4 * frames.Count <= EagerDecodeBytes)
            {
                var images = new BitmapSource[frames.Count];
                for (int i = 0; i < images.Length; i++) images[i] = frames[i];
                return new DecodedViewerImage(images, metadata.Durations, metadata.LoopCount);
            }
            var image = new DecodedViewerImage(frames, metadata.Durations, metadata.LoopCount);
            frames = null;
            return image;
        }
        finally
        {
            frames?.Dispose();
            data?.Dispose();
        }
    }

    internal static DecodedViewerImage DecodeForPrefetch(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return DecodeStatic(path, shareFile: true);
    }

    /// <summary>空きメモリを確かめずに読み込む大きさ。ここまでは、これまでどおり必ず読み込みます。</summary>
    private const long AlwaysAllowedBytes = 1L << 30;

    /// <summary>
    /// ページファイルも使ってよい大きさ。2 億画素の写真は、色の深さが 8 bit で約 1.1 GB、16 bit でも約 2.2 GB です。
    /// これより大きい画像は、PC 全体が遅くならないよう、物理メモリに収まるときだけ読み込みます。
    /// </summary>
    private const long PageFileAllowedBytes = 4L << 30;

    /// <summary>使えるメモリ（バイト）を調べる処理。物理メモリと、ページファイルを含む量です。検証では差し替えます。</summary>
    internal static Func<(long Physical, long WithPageFile)> GetAvailableMemory { get; set; } = ReadAvailableMemory;

    /// <summary>
    /// 小さなファイルでも、展開すると数 GB になる画像があります。ヘッダーの大きさと色の数から必要なメモリを見積もり、
    /// 空きメモリに収まらない画像は、展開する前に断ります。大きさを読み取れない形式は、デコーダーの上限に任せます。
    /// </summary>
    private static void CheckRequiredMemory(string path)
    {
        double required;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (ImageHeader.Read(stream) is not { } header) return;
            required = (double)header.Width * header.Height * header.DecodingBytesPerPixel;
        }
        if (required <= AlwaysAllowedBytes) return;
        var (physical, withPageFile) = GetAvailableMemory();
        if (required <= (required <= PageFileAllowedBytes ? Math.Max(physical, withPageFile) : physical)) return;
        throw new IOException($"画像が大きすぎます。表示には約 {required / (1L << 30):0.0} GB の空きメモリが必要です。");
    }

    private static (long Physical, long WithPageFile) ReadAvailableMemory()
    {
        var status = new MemoryStatus { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatus>() };
        // 調べられないときは、これまでどおり読み込みます。
        return GlobalMemoryStatusEx(ref status)
            ? ((long)Math.Min(status.AvailablePhysical, long.MaxValue), (long)Math.Min(status.AvailablePageFile, long.MaxValue))
            : (long.MaxValue, long.MaxValue);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    private static DecodedViewerImage DecodeStatic(string path, bool shareFile = false)
    {
        CheckRequiredMemory(path);
        if (TryDecodeEightBitPng(path, shareFile, out var png))
            return new DecodedViewerImage([png!], [TimeSpan.FromMilliseconds(100)]);

        using var loaded = shareFile ? OpenCvWpfHelper.LoadSharedImage(path) : OpenCvWpfHelper.LoadImage(path);
        using var repaired = loaded.Empty() ? DecodeGifWithoutTrailer(path) : null;
        var mat = repaired ?? loaded;
        if (mat.Empty()) throw new IOException($"「{Path.GetFileName(path)}」の画像形式を読み込めません。");
        return new DecodedViewerImage([OpenCvWpfHelper.ToBitmapSource(mat)], [TimeSpan.FromMilliseconds(100)]);
    }

    /// <summary>
    /// 終わりの印（トレーラー）がない GIF を読みます。フレームのデータがそろっていれば、印を補うだけで表示できます。
    /// GIF でないときや、データが途中で切れているときは null を返します。
    /// </summary>
    private static OpenCvSharp.Mat? DecodeGifWithoutTrailer(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> signature = stackalloc byte[6];
        if (stream.Length is < 13 or > MaximumEncodedBytes) return null;
        stream.ReadExactly(signature);
        if (!signature.SequenceEqual("GIF87a"u8) && !signature.SequenceEqual("GIF89a"u8)) return null;
        stream.Position = 0;
        try
        {
            _ = ReadGifMetadata(stream, out bool trailerIsMissing);
            if (!trailerIsMissing) return null;
        }
        catch (IOException) { return null; }
        return OpenCvSharp.Cv2.ImDecode(ReadWithGifTrailer(stream), OpenCvSharp.ImreadModes.Unchanged);
    }

    private static byte[] ReadWithGifTrailer(Stream stream)
    {
        byte[] data = new byte[checked((int)stream.Length + 1)];
        stream.Position = 0;
        stream.ReadExactly(data, 0, data.Length - 1);
        data[^1] = GifTrailer;
        return data;
    }

    private static bool TryDecodeEightBitPng(string path, bool shareFile, out BitmapSource? image)
    {
        image = null;
        FileShare access = shareFile ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, access);
        Span<byte> header = stackalloc byte[26];
        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (stream.Length < header.Length) return false;
        stream.ReadExactly(header);
        if (!header[..8].SequenceEqual(pngSignature)
            || !header[12..16].SequenceEqual("IHDR"u8)
            || header[24] != 8)
            return false;

        // パレット画像や16-bit PNGは既存の色・正規化処理を使います。
        if (header[25] != 0 && header[25] != 2 && header[25] != 4 && header[25] != 6)
            return false;
        stream.Position = 0;
        try
        {
            // OnLoad で全画素を読み込み、ファイルを閉じてからスレッド間で使います。
            // 埋め込みプロファイルは従来の OpenCV と同じく適用しません。
            // BitmapImage はデコーダー側に画素キャッシュを作らず、OnLoad の
            // 独立した全画素キャッシュを1つだけ保持します。
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            if (bitmap.PixelWidth != BinaryPrimitives.ReadUInt32BigEndian(header[16..20])
                || bitmap.PixelHeight != BinaryPrimitives.ReadUInt32BigEndian(header[20..24])
                || (bitmap.Format != PixelFormats.Gray8 && bitmap.Format != PixelFormats.Bgr24
                    && bitmap.Format != PixelFormats.Bgra32))
                return false;
            // BitmapFrame 自体は凍結後もスレッド所有のデコーダーを参照します。
            // BitmapImage なら表示側の変換・凍結処理にも使えます。
            bitmap.Freeze();
            image = bitmap;
            return true;
        }
        catch (Exception ex) when (ex is FileFormatException or NotSupportedException
            or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // Windows のデコーダーが扱えない PNG は、従来経路で読み込みます。
            return false;
        }
    }

    /// <param name="trailerIsMissing">最後のフレームまで読めて、終わりの印だけがないとき true。</param>
    private static AnimationMetadata ReadGifMetadata(Stream stream, out bool trailerIsMissing)
    {
        trailerIsMissing = false;
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        Skip(stream, 6);
        int width = reader.ReadUInt16(), height = reader.ReadUInt16();
        var metadata = new AnimationMetadata(width, height);
        byte flags = reader.ReadByte();
        Skip(stream, 2);
        if ((flags & 0x80) != 0) Skip(stream, 3L * (1 << ((flags & 7) + 1)));
        int duration = 0;

        while (stream.Position < stream.Length)
        {
            switch (reader.ReadByte())
            {
                case GifTrailer:
                    if (metadata.Durations.Count == 0) throw InvalidAnimation();
                    return metadata;
                case 0x21: // Extension
                    byte label = reader.ReadByte();
                    if (label == 0xF9)
                    {
                        if (reader.ReadByte() != 4) throw InvalidAnimation();
                        reader.ReadByte(); // Packed fields; composition is handled by Skia.
                        duration = reader.ReadUInt16() * 10;
                        reader.ReadByte(); // Transparent color index.
                        if (reader.ReadByte() != 0) throw InvalidAnimation();
                    }
                    else if (label == 0xFF)
                    {
                        int identifierSize = reader.ReadByte();
                        byte[] identifier = ReadBytes(reader, identifierSize);
                        bool hasLoopCount = identifier.AsSpan().SequenceEqual("NETSCAPE2.0"u8)
                            || identifier.AsSpan().SequenceEqual("ANIMEXTS1.0"u8);
                        int size;
                        while ((size = reader.ReadByte()) != 0)
                        {
                            byte[] data = ReadBytes(reader, size);
                            if (hasLoopCount && size == 3 && data[0] == 1)
                            {
                                int repeats = data[1] | (data[2] << 8);
                                metadata.LoopCount = repeats == 0 ? 0 : repeats + 1;
                            }
                        }
                    }
                    else
                    {
                        SkipSubBlocks(reader);
                        // A Graphic Control Extension also applies to a plain text block.
                        if (label == 0x01) duration = 0;
                    }
                    break;
                case 0x2C: // Image descriptor
                    int left = reader.ReadUInt16(), top = reader.ReadUInt16();
                    int frameWidth = reader.ReadUInt16(), frameHeight = reader.ReadUInt16();
                    ValidateFrameBounds(metadata, left, top, frameWidth, frameHeight);
                    byte frameFlags = reader.ReadByte();
                    if ((frameFlags & 0x80) != 0) Skip(stream, 3L * (1 << ((frameFlags & 7) + 1)));
                    reader.ReadByte(); // Minimum LZW code size.
                    SkipSubBlocks(reader);
                    metadata.AddFrame(duration);
                    duration = 0;
                    break;
                default:
                    throw InvalidAnimation();
            }
        }
        // 多くのブラウザーと同じく、フレームがそろっていて終わりの印だけがない GIF も表示します。
        if (metadata.Durations.Count == 0) throw InvalidAnimation();
        trailerIsMissing = true;
        return metadata;
    }

    private static AnimationMetadata? ReadWebPMetadata(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        Skip(stream, 4);
        long end = 8L + reader.ReadUInt32();
        if (end < 12 || end > stream.Length) throw InvalidAnimation();
        Skip(stream, 4);
        AnimationMetadata? metadata = null;
        bool hasAnimationFlag = false, hasAnimationHeader = false;
        int loopCount = 1;

        while (stream.Position < end)
        {
            if (end - stream.Position < 8) throw InvalidAnimation();
            string chunk = Encoding.ASCII.GetString(ReadBytes(reader, 4));
            uint size = reader.ReadUInt32();
            long payloadEnd = stream.Position + size;
            long paddedEnd = payloadEnd + (size & 1);
            if (paddedEnd > end) throw InvalidAnimation();
            switch (chunk)
            {
                case "VP8X":
                    if (size < 10 || metadata is not null) throw InvalidAnimation();
                    hasAnimationFlag = (reader.ReadByte() & 0x02) != 0;
                    Skip(stream, 3);
                    int width = ReadUInt24(reader) + 1, height = ReadUInt24(reader) + 1;
                    metadata = new AnimationMetadata(width, height);
                    break;
                case "ANIM":
                    if (!hasAnimationFlag) break;
                    if (size < 6 || hasAnimationHeader) throw InvalidAnimation();
                    Skip(stream, 4); // Background color is handled by the native decoder.
                    loopCount = reader.ReadUInt16(); // WebP stores total passes directly.
                    hasAnimationHeader = true;
                    break;
                case "ANMF":
                    if (!hasAnimationFlag) break;
                    if (size < 16 || metadata is null || !hasAnimationHeader)
                        throw InvalidAnimation();
                    int left = ReadUInt24(reader) * 2, top = ReadUInt24(reader) * 2;
                    int frameWidth = ReadUInt24(reader) + 1, frameHeight = ReadUInt24(reader) + 1;
                    ValidateFrameBounds(metadata, left, top, frameWidth, frameHeight);
                    metadata.AddFrame(ReadUInt24(reader));
                    break;
            }
            stream.Position = paddedEnd;
        }
        if (!hasAnimationFlag) return null;
        if (metadata is null || metadata.Durations.Count == 0 || !hasAnimationHeader) throw InvalidAnimation();
        metadata.LoopCount = loopCount;
        return metadata;
    }

    private static void ValidateFrameBounds(AnimationMetadata metadata, int left, int top, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)left + width > metadata.Width || (long)top + height > metadata.Height)
            throw InvalidAnimation();
    }

    private static int ReadUInt24(BinaryReader reader) =>
        reader.ReadByte() | (reader.ReadByte() << 8) | (reader.ReadByte() << 16);

    private static byte[] ReadBytes(BinaryReader reader, int size)
    {
        byte[] data = reader.ReadBytes(size);
        if (data.Length != size) throw InvalidAnimation();
        return data;
    }

    private static void SkipSubBlocks(BinaryReader reader)
    {
        int size;
        while ((size = reader.ReadByte()) != 0) Skip(reader.BaseStream, size);
    }

    private static void Skip(Stream stream, long size)
    {
        if (size < 0 || size > stream.Length - stream.Position) throw InvalidAnimation();
        stream.Position += size;
    }

    private static void CheckEncodedSize(long size)
    {
        if (size > MaximumEncodedBytes)
            throw new IOException("アニメーション画像のファイルが大きすぎます（上限 128 MB）。先頭フレームのみの表示で開いてください。");
    }

    private static IOException InvalidAnimation() => new("アニメーション画像のデータが不正、または途中で切れています。");

    private sealed class AnimationMetadata
    {
        public int Width { get; }
        public int Height { get; }
        public int LoopCount { get; set; } = 1;
        public List<TimeSpan> Durations { get; } = [];

        public AnimationMetadata(int width, int height)
        {
            if (width <= 0 || height <= 0) throw InvalidAnimation();
            Width = width;
            Height = height;
        }

        public void AddFrame(int durationMilliseconds)
        {
            int count = Durations.Count + 1;
            long canvasBytes = (long)Width * Height * 4;
            // 1 フレームだけの画像は、アニメーションではなく静止画として読み込むため、この上限を適用しません。
            if (count > MaximumFrames || (count > 1 && canvasBytes > MaximumCanvasBytes))
                throw new IOException("アニメーション画像が大きすぎます（上限 10,000 フレーム、1 フレーム 64 MB）。先頭フレームのみの表示で開いてください。");
            Durations.Add(TimeSpan.FromMilliseconds(durationMilliseconds <= 0 ? 100 : Math.Max(10, durationMilliseconds)));
        }
    }

    private sealed class SkiaAnimationFrames : ICachedViewerFrames
    {
        // キャッシュを調べる UI は、バックグラウンドのデコード完了を待ちません。
        private readonly object cacheGate = new();
        private readonly object decodeGate = new();
        private readonly SKData data;
        private readonly SKCodec codec;
        private SKBitmap canvas;
        // 「前に戻す」フレームを描く前のキャンバスの控え。そのようなフレームがあるときだけ確保します。
        private SKBitmap? savedCanvas;
        private readonly SKImageInfo imageInfo;
        private readonly SKCodecFrameInfo[] frameInfo;
        private readonly long canvasBytes;
        private readonly int cacheCapacity;
        private readonly Dictionary<int, CachedFrame> cache = [];
        private readonly LinkedList<int> recentlyUsed = new();
        private int canvasFrameIndex = -1;
        private int savedFrameIndex = -1;
        private bool disposed;

        public int Count => frameInfo.Length;

        public SkiaAnimationFrames(SKData data, AnimationMetadata metadata)
        {
            this.data = data;
            try
            {
                codec = SKCodec.Create(data) ?? throw InvalidAnimation();
                if (codec.Info.Width != metadata.Width || codec.Info.Height != metadata.Height
                    || codec.FrameCount != metadata.Durations.Count)
                    throw InvalidAnimation();
                frameInfo = codec.FrameInfo;
                if (frameInfo.Length != metadata.Durations.Count) throw InvalidAnimation();
                imageInfo = new SKImageInfo(metadata.Width, metadata.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                canvasBytes = (long)imageInfo.RowBytes * imageInfo.Height;
                cacheCapacity = Math.Max(1, (int)(MaximumCanvasBytes / canvasBytes));
                canvas = new SKBitmap(imageInfo);
                if (canvas.GetPixels() == IntPtr.Zero) throw new IOException("アニメーションの作業用メモリを確保できませんでした。");
            }
            catch
            {
                canvas?.Dispose();
                codec?.Dispose();
                throw;
            }
        }

        public BitmapSource this[int index]
        {
            get
            {
                if (TryGetCachedFrame(index, out var cached)) return cached!;
                lock (decodeGate)
                {
                    if (TryGetCachedFrame(index, out cached)) return cached!;
                    ComposeFrame(index);
                    var image = BitmapSource.Create(imageInfo.Width, imageInfo.Height, 96, 96,
                        PixelFormats.Pbgra32, null, canvas.GetPixels(), checked(canvas.RowBytes * imageInfo.Height), canvas.RowBytes);
                    image.Freeze();
                    lock (cacheGate)
                    {
                        ObjectDisposedException.ThrowIf(disposed, this);
                        while (cache.Count >= cacheCapacity)
                        {
                            int oldest = recentlyUsed.First!.Value;
                            recentlyUsed.RemoveFirst();
                            cache.Remove(oldest);
                        }
                        cache[index] = new CachedFrame(image, recentlyUsed.AddLast(index));
                    }
                    return image;
                }
            }
        }

        /// <summary>
        /// 指定したフレームを作業用のキャンバスに合成します。差分のもとになるフレームを、キャンバスに残っている続きから、
        /// または単独で描けるフレームから、古い順に 1 つずつ描きます。
        /// もとのフレームの再構成を Skia に任せると、差分の数だけ呼び出しが入れ子になるため、ここで順に指定します。
        /// </summary>
        private void ComposeFrame(int index)
        {
            var chain = new Stack<int>();
            int prior = -1;
            for (int frame = index; ; )
            {
                chain.Push(frame);
                int required = frameInfo[frame].RequiredFrame;
                if (required < 0) break;
                bool canUseCanvas = canvasFrameIndex >= required && canvasFrameIndex < frame && !RestoresPrevious(canvasFrameIndex);
                if (savedFrameIndex >= required && savedFrameIndex < frame && (!canUseCanvas || savedFrameIndex > canvasFrameIndex))
                {
                    // 「前に戻す」フレームの次は、そのフレームを描く前の状態から続けます。
                    (canvas, savedCanvas) = (savedCanvas!, canvas);
                    canvasFrameIndex = savedFrameIndex;
                    savedFrameIndex = -1;
                    canUseCanvas = true;
                }
                if (canUseCanvas)
                {
                    prior = canvasFrameIndex;
                    break;
                }
                // もとのフレームは必ず前にあります。壊れたデータで終わらなくならないよう確かめます。
                if (required >= frame) throw InvalidAnimation();
                frame = required;
            }
            canvasFrameIndex = -1; // 失敗したときは、途中のキャンバスを使いません。
            if (prior < 0) canvas.Erase(SKColors.Transparent);
            while (chain.TryPop(out int frame))
            {
                // 画像を閉じた後は、長い合成を続けません。
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
                if (prior >= 0 && RestoresPrevious(frame)) SaveCanvas(prior);
                var result = codec.GetPixels(imageInfo, canvas.GetPixels(), canvas.RowBytes, new SKCodecOptions(frame, prior));
                if (result != SKCodecResult.Success)
                    throw new IOException($"アニメーションの {frame + 1} フレーム目を読み込めませんでした。 {result}");
                prior = frame;
            }
            canvasFrameIndex = index;
        }

        private bool RestoresPrevious(int frame) => frameInfo[frame].DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious;

        private void SaveCanvas(int frame)
        {
            savedFrameIndex = -1;
            savedCanvas ??= new SKBitmap(imageInfo);
            // 控えを確保できないときは、これまでどおり、もとのフレームから合成し直します。
            if (savedCanvas.GetPixels() == IntPtr.Zero) return;
            canvas.GetPixelSpan().CopyTo(savedCanvas.GetPixelSpan());
            savedFrameIndex = frame;
        }

        public bool TryGetCachedFrame(int index, out BitmapSource? frame)
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
            lock (cacheGate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (cache.TryGetValue(index, out var cached))
                {
                    recentlyUsed.Remove(cached.Node);
                    recentlyUsed.AddLast(cached.Node);
                    frame = cached.Image;
                    return true;
                }
                frame = null;
                return false;
            }
        }

        public IEnumerator<BitmapSource> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void Dispose()
        {
            lock (cacheGate)
            {
                if (disposed) return;
                disposed = true;
                cache.Clear();
                recentlyUsed.Clear();
            }
            lock (decodeGate)
            {
                canvas.Dispose();
                savedCanvas?.Dispose();
                codec.Dispose();
                data.Dispose();
            }
        }

        private sealed record CachedFrame(BitmapSource Image, LinkedListNode<int> Node);
    }
}
