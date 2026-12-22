using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageViewer.Helpers;
using ImageViewer.Models;
using OpenCvSharp;

namespace ViewerChecks;

internal static class DecoderChecks
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return ("8-bit Mat conversion keeps all pixels without retaining native memory", CopyOnceAsync);
        yield return ("non-contiguous Mat regions keep stride and alpha", RegionAsync);
        yield return ("deep pixels keep the existing 8-bit normalization", NormalizeAsync);
        yield return ("unusual channel counts retain channel zero", UnusualChannelsAsync);
        yield return ("8-bit PNG decodes every pixel and releases its source file", PngAsync);
        yield return ("16-bit PNG retains full-size normalized output", DeepPngAsync);
        yield return ("an image that cannot fit in memory is refused before it is expanded", MemoryLimitAsync);
        yield return ("file names outside the system code page open in every format", FileNamesAsync);
    }

    private static Task MemoryLimitAsync()
    {
        string directory = CreateDirectory();
        var available = ViewerImageDecoder.GetAvailableMemory;
        try
        {
            using var mat = Pattern(37, 23, 3);
            foreach (string extension in new[] { ".jpg", ".png", ".bmp", ".tif", ".webp", ".gif" })
            {
                Check(Cv2.ImEncode(extension, mat, out byte[] encoded), $"{extension} fixture encoding succeeds");
                Check(ImageHeader.Read(new MemoryStream(encoded)) is { Width: 37, Height: 23, BytesPerChannel: 1 } header
                    && header.Channels == (extension is ".gif" or ".webp" ? 4 : 3), $"{extension}: the size is read from the header");
                foreach (int length in new[] { 0, 5, 33 }) _ = ImageHeader.Read(new MemoryStream(encoded[..Math.Min(length, encoded.Length)]));
            }
            Check(ImageHeader.Read(new MemoryStream(new byte[64])) is null, "unknown data has no size");

            foreach (var (extension, type, bytes) in new[]
            {
                (".jpg", MatType.CV_8UC1, 2), (".png", MatType.CV_8UC1, 2), (".png", MatType.CV_8UC4, 8), (".png", MatType.CV_16UC1, 4),
                (".png", MatType.CV_16UC3, 12), (".tif", MatType.CV_8UC1, 2), (".tif", MatType.CV_8UC4, 8), (".tif", MatType.CV_16UC3, 12), (".bmp", MatType.CV_8UC4, 8),
            })
            {
                using var typed = new Mat(23, 37, type, Scalar.All(100));
                Check(Cv2.ImEncode(extension, typed, out byte[] encoded), $"{extension} {type} fixture encoding succeeds");
                Check(ImageHeader.Read(new MemoryStream(encoded))?.DecodingBytesPerPixel == bytes, $"{extension} {type}: the depth is read from the header");
            }

            // 2 億画素の写真は、物理メモリが足りなくても、ページファイルを含めて足りれば開きます。
            // 実際には展開しないよう、大きさの項目までで切ります。断られなければ、形式を読み込めないという別の失敗になります。
            foreach (var (type, required) in new[] { (MatType.CV_8UC3, "1.1 GB"), (MatType.CV_8UC1, "") })
            {
                using var photo = new Mat(23, 37, type, Scalar.All(100));
                byte[] data = photo.ToBytes(".jpg");
                int frame = data.AsSpan().IndexOf((ReadOnlySpan<byte>)[0xFF, 0xC0, 0]);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(frame + 5), 12_240);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(frame + 7), 16_320);
                string photoPath = Path.Combine(directory, "2 億画素.jpg");
                File.WriteAllBytes(photoPath, data[..(frame + 2 + System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(frame + 2)))]);
                Check(Refusal(photoPath, 0, 1L << 30).Contains(required, StringComparison.Ordinal) == true
                    && (required.Length > 0) == Refusal(photoPath, 0, 1L << 30).Contains("大きすぎます", StringComparison.Ordinal), $"{type}: refused only when no memory can hold it");
                Check(!Refusal(photoPath, 100L << 20, 1400L << 20).Contains("大きすぎます", StringComparison.Ordinal), $"{type}: a 200-megapixel photo may use the page file");
            }

            // ヘッダーだけが 30,000×30,000 の PNG。展開すると約 5.0 GB になります。
            Check(Cv2.ImEncode(".png", mat, out byte[] png), "PNG fixture encoding succeeds");
            foreach (int offset in new[] { 16, 20 }) System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(offset), 30_000);
            string path = Path.Combine(directory, "巨大.png");
            File.WriteAllBytes(path, png);
            ViewerImageDecoder.GetAvailableMemory = () => (4L << 30, 64L << 30);
            foreach (var decode in new Func<string, DecodedViewerImage>[] { file => ViewerImageDecoder.Decode(file), ViewerImageDecoder.DecodeForPrefetch })
            {
                string message = "";
                try { using var image = decode(path); }
                catch (IOException ex) { message = ex.Message; }
                Check(message.Contains("5.0 GB", StringComparison.Ordinal), $"the required memory is explained: {message}");
            }

            // 1 億画素までの画像は、空きメモリの見積もりに関わらず開きます。
            ViewerImageDecoder.GetAvailableMemory = () => (0, 0);
            string ordinary = Path.Combine(directory, "普通.png");
            WritePng(mat, ordinary);
            using var opened = ViewerImageDecoder.Decode(ordinary);
            Check(opened.Frames[0].PixelWidth == 37, "ordinary images do not depend on the available memory");
        }
        finally
        {
            ViewerImageDecoder.GetAvailableMemory = available;
            DeleteDirectory(directory);
        }
        Check(available() is { Physical: > 0, WithPageFile: > 0 }, "the available memory can be read");
        return Task.CompletedTask;

        static string Refusal(string path, long physical, long withPageFile)
        {
            ViewerImageDecoder.GetAvailableMemory = () => (physical, withPageFile);
            try { using var image = ViewerImageDecoder.Decode(path); return ""; }
            catch (Exception ex) when (ex is IOException or OpenCVException) { return ex.Message; }
        }
    }

    private static Task FileNamesAsync()
    {
        string directory = CreateDirectory();
        try
        {
            using var mat = Pattern(37, 23, 3);
            foreach (string extension in new[] { ".jpg", ".png", ".bmp", ".tif", ".webp", ".ppm", ".gif" })
                foreach (string name in new[] { "日本語", "café", "한국어", "🎨", "Ωmega ß" })
                {
                    string path = Path.Combine(directory, name + extension);
                    Check(Cv2.ImEncode(extension, mat, out byte[] encoded), $"{extension} fixture encoding succeeds");
                    File.WriteAllBytes(path, encoded);
                    using var decoded = ViewerImageDecoder.Decode(path);
                    using var prefetched = ViewerImageDecoder.DecodeForPrefetch(path);
                    Check(decoded.Frames[0].PixelWidth == 37 && prefetched.Frames[0].PixelWidth == 37, $"{name}{extension} opens");
                }
        }
        finally { DeleteDirectory(directory); }
        return Task.CompletedTask;
    }

    private static Task CopyOnceAsync()
    {
        foreach (int channels in new[] { 1, 3, 4 })
        {
            using var mat = Pattern(37, 23, channels);
            byte[] expected = Pixels(mat);
            var image = OpenCvWpfHelper.ToBitmapSource(mat);
            mat.SetTo(Scalar.All(0));
            mat.Dispose();
            CheckImage(image, 37, 23, channels, expected);
            Check(image.DpiX == 96 && image.DpiY == 96, "Mat conversions retain 96 DPI");
        }
        return Task.CompletedTask;
    }

    private static Task RegionAsync()
    {
        using var parent = Pattern(37, 23, 4);
        // The region ends on the parent's last row; only active pixels are readable there.
        using var roi = new Mat(parent, new Rect(9, 11, 17, 12));
        Check(!roi.IsContinuous(), "fixture must have row padding");
        byte[] expected = Pixels(roi);
        var image = OpenCvWpfHelper.ToBitmapSource(roi);
        roi.SetTo(Scalar.All(0));
        CheckImage(image, 17, 12, 4, expected);
        return Task.CompletedTask;
    }

    private static Task NormalizeAsync()
    {
        CheckNormalization(MatType.CV_16UC1, new ushort[] { 0, 257, 32768, 65535 }, [0, 1, 128, 255]);
        CheckNormalization(MatType.CV_16SC1, new short[] { -32768, 0, 16384, 32767 }, [0, 0, 128, 255]);
        CheckNormalization(MatType.CV_32FC1, new float[] { 0, 0.25f, 0.5f, 1 }, [0, 64, 128, 255]);
        CheckNormalization(MatType.CV_64FC1, new double[] { 0, 0.25, 0.5, 1 }, [0, 64, 128, 255]);
        return Task.CompletedTask;
    }

    private static void CheckNormalization<T>(MatType type, T[] values, byte[] expected) where T : unmanaged
    {
        using var mat = new Mat(1, values.Length, type);
        mat.SetArray(values);
        CheckImage(OpenCvWpfHelper.ToBitmapSource(mat), values.Length, 1, 1, expected);
    }

    private static Task UnusualChannelsAsync()
    {
        using var mat = new Mat(1, 3, MatType.CV_8UC2);
        Marshal.Copy(new byte[] { 11, 210, 43, 180, 97, 140 }, 0, mat.Data, 6);
        CheckImage(OpenCvWpfHelper.ToBitmapSource(mat), 3, 1, 3, [11, 11, 11, 43, 43, 43, 97, 97, 97]);
        return Task.CompletedTask;
    }

    private static async Task PngAsync()
    {
        string directory = CreateDirectory();
        try
        {
            foreach (int channels in new[] { 1, 3, 4 })
            {
                using var mat = Pattern(37, 23, channels);
                byte[] expected = Pixels(mat);
                string path = Path.Combine(directory, $"透過画像 {channels}.PNG");
                WritePng(mat, path);
                using var decoded = await Task.Run(() => ViewerImageDecoder.Decode(path));
                using var prefetched = await Task.Run(() => ViewerImageDecoder.DecodeForPrefetch(path));
                Check(!decoded.IsAnimated && decoded.Frames.Count == 1, "static PNG remains one frame");
                var image = decoded.Frames[0];
                // Exclusive open plus deletion prove the frozen full-resolution bitmap is independent.
                using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                File.Delete(path);
                CheckImage(image, 37, 23, channels, expected);
                CheckImage(prefetched.Frames[0], 37, 23, channels, expected);
                await Task.Run(() => CheckImage(image, 37, 23, channels, expected));
                var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
                converted.Freeze();
                Check(converted.IsFrozen, "the worker bitmap supports format conversion on the display thread");
            }
        }
        finally { DeleteDirectory(directory); }
    }

    private static Task DeepPngAsync()
    {
        string directory = CreateDirectory();
        try
        {
            using var mat = new Mat(2, 4, MatType.CV_16UC1);
            mat.SetArray(new ushort[] { 0, 257, 32768, 65535, 65535, 32768, 257, 0 });
            string path = Path.Combine(directory, "16bit.png");
            WritePng(mat, path);
            using var decoded = ViewerImageDecoder.Decode(path);
            CheckImage(decoded.Frames[0], 4, 2, 1, [0, 1, 128, 255, 255, 128, 1, 0]);
        }
        finally { DeleteDirectory(directory); }
        return Task.CompletedTask;
    }

    private static Mat Pattern(int width, int height, int channels)
    {
        var mat = new Mat(height, width, MatType.CV_8UC(channels));
        byte[] pixels = new byte[width * height * channels];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        for (int c = 0; c < channels; c++)
            pixels[(y * width + x) * channels + c] = (byte)((x * 23 + y * 17 + c * 73) % 256);
        Marshal.Copy(pixels, 0, mat.Data, pixels.Length);
        return mat;
    }

    private static byte[] Pixels(Mat mat)
    {
        int rowBytes = mat.Width * mat.Channels();
        byte[] pixels = new byte[rowBytes * mat.Height];
        for (int y = 0; y < mat.Height; y++)
            Marshal.Copy(mat.Ptr(y), pixels, y * rowBytes, rowBytes);
        return pixels;
    }

    private static void CheckImage(BitmapSource image, int width, int height, int channels, byte[] expected)
    {
        Check(image.IsFrozen && image.PixelWidth == width && image.PixelHeight == height, "bitmap retains full frozen dimensions");
        PixelFormat format = channels switch { 1 => PixelFormats.Gray8, 3 => PixelFormats.Bgr24, 4 => PixelFormats.Bgra32, _ => throw new ArgumentOutOfRangeException(nameof(channels)) };
        Check(image.Format == format, $"expected {format}, got {image.Format}");
        byte[] actual = new byte[expected.Length];
        image.CopyPixels(actual, width * channels, 0);
        Check(actual.SequenceEqual(expected), "every decoded pixel must match the expected full-resolution value");
    }

    private static void WritePng(Mat mat, string path)
    {
        Check(Cv2.ImEncode(".png", mat, out byte[] encoded), "PNG fixture encoding succeeds");
        File.WriteAllBytes(path, encoded);
    }

    private static string CreateDirectory()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "artifacts", $"decoder-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectory(string path)
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "artifacts"));
        string target = Path.GetFullPath(path);
        Check(target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "cleanup must remain within test artifacts");
        Directory.Delete(target, recursive: true);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
