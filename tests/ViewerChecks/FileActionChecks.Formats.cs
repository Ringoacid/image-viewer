using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageViewer.Helpers;
using ImageViewer.Models;
using ImageViewer.ViewModels.Windows;
using ImageViewer.Views.Windows;
using OpenCvSharp;
using SkiaSharp;

namespace ViewerChecks;

/// <summary>TIFF・WebP・GIF・APNG・その他の形式の保存の検証。検証用のファイルはアプリとは別の処理で組み立てます。</summary>
internal static partial class FileActionChecks
{
    private static readonly ImageOrientation[] SampleChanges =
    [
        ImageOrientation.Identity.RotateClockwise(),
        ImageOrientation.Identity.RotateCounterclockwise(),
        ImageOrientation.Identity.FlipHorizontal(),
        ImageOrientation.Identity.FlipVertical().RotateClockwise(),
    ];

    private static T[,] Reference<T>(T[,] source, ImageOrientation orientation)
    {
        var result = orientation.Mirrored ? FlipHorizontal(source) : source;
        for (int i = 0; i < orientation.QuarterTurns; i++) result = RotateClockwise(result);
        return result;
    }

    private static uint[,] Pattern(int width, int height, bool translucent = false)
    {
        var pixels = new uint[height, width];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                uint alpha = translucent ? (uint)(60 + (x * 37 + y * 53) % 190) : 255;
                pixels[y, x] = (alpha << 24) | (uint)((x * 41 + 7) % 256 << 16) | (uint)((y * 67 + 3) % 256 << 8) | (uint)((x * y * 13 + 90) % 256);
            }
        return pixels;
    }

    // TIFF

    private static async Task TiffAsync(FileFixture fixture)
    {
        var raw = Pattern(6, 4);
        var metadata = new BitmapMetadata("tiff");
        metadata.SetQuery("/ifd/{ushort=270}", "説明 description");
        metadata.SetQuery("/ifd/{ushort=305}", "Probe Software");
        metadata.SetQuery("/ifd/{ushort=315}", "Artist");
        metadata.SetQuery("/ifd/exif/{ushort=36867}", "2020:01:02 03:04:05");
        metadata.SetQuery("/ifd/exif/{ushort=40962}", (uint)6);
        metadata.SetQuery("/ifd/exif/{ushort=40963}", (uint)4);
        metadata.SetQuery("/ifd/xmp/xmp:Rating", "4");
        string profilePath = Path.Combine(Environment.SystemDirectory, "spool", "drivers", "color", "sRGB Color Space Profile.icm");
        var profiles = File.Exists(profilePath)
            ? new System.Collections.ObjectModel.ReadOnlyCollection<ColorContext>([new ColorContext(new Uri(profilePath))]) : null;
        var image = new FormatConvertedBitmap(ToBitmap(raw), PixelFormats.Bgr24, null, 0);
        byte[] tiff = Encode(new TiffBitmapEncoder { Compression = TiffCompressOption.Lzw }, BitmapFrame.Create(image, null, metadata, profiles));
        string path = fixture.Write("メタデータ.tif", tiff);

        foreach (var change in SampleChanges)
        {
            File.WriteAllBytes(path, tiff);
            Check(ImageFileOrientation.Apply(path, change) == OrientationSaveResult.Saved, $"TIFF {change}: saved with metadata");
            var frame = BitmapDecoder.Create(new MemoryStream(File.ReadAllBytes(path)), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            CheckPixels(Pixels(frame), Reference(raw, change), $"TIFF {change}: pixels");
            var saved = (BitmapMetadata)frame.Metadata;
            Check(saved.GetQuery("/ifd/{ushort=270}") as string == "説明 description" && saved.GetQuery("/ifd/{ushort=305}") as string == "Probe Software"
                && saved.GetQuery("/ifd/{ushort=315}") as string == "Artist" && saved.GetQuery("/ifd/exif/{ushort=36867}") as string == "2020:01:02 03:04:05"
                && saved.GetQuery("/ifd/xmp/xmp:Rating") as string == "4", $"TIFF {change}: description, EXIF, and XMP are kept");
            bool swap = change.SwapsDimensions;
            Check(Convert.ToInt32(saved.GetQuery("/ifd/exif/{ushort=40962}")) == (swap ? 4 : 6)
                && Convert.ToInt32(saved.GetQuery("/ifd/exif/{ushort=40963}")) == (swap ? 6 : 4), $"TIFF {change}: the EXIF pixel size follows the rotation");
            Check(Convert.ToInt32(saved.GetQuery("/ifd/{ushort=259}")) == 5, $"TIFF {change}: LZW compression is kept");
            if (profiles is not null) Check(frame.ColorContexts?.Count == 1, $"TIFF {change}: the color profile is kept");
        }

        // 向きの記録がある TIFF は、表示している見た目のとおりに保存します。画素を並べ替え、向きは 1 にします。
        foreach (var depth in new[] { PixelFormats.Bgr24, PixelFormats.Rgb48, PixelFormats.Gray8 })
            for (ushort recorded = 1; recorded <= 8; recorded++)
            {
                var orientedMetadata = metadata.Clone();
                orientedMetadata.SetQuery("/ifd/{ushort=274}", recorded);
                byte[] oriented = Encode(new TiffBitmapEncoder { Compression = TiffCompressOption.Lzw },
                    BitmapFrame.Create(new FormatConvertedBitmap(ToBitmap(raw), depth, null, 0), null, orientedMetadata, null));
                string orientedPath = fixture.Write("向きつき.tif", oriented);
                using var shown = ViewerImageDecoder.Decode(orientedPath);
                foreach (var change in SampleChanges)
                {
                    string label = $"TIFF {depth} with orientation {recorded}, {change}";
                    File.WriteAllBytes(orientedPath, oriented);
                    Check(ImageFileOrientation.Apply(orientedPath, change) == OrientationSaveResult.Saved, $"{label}: saved with metadata");
                    using var reopened = ViewerImageDecoder.Decode(orientedPath);
                    CheckPixels(Pixels(reopened.Frames[0]), Reference(Pixels(shown.Frames[0]), change), $"{label}: the reopened image matches the display");
                    var frame = BitmapDecoder.Create(new MemoryStream(File.ReadAllBytes(orientedPath)), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                    var saved = (BitmapMetadata)frame.Metadata;
                    Check(Convert.ToInt32(saved.GetQuery("/ifd/{ushort=274}")) == 1, $"{label}: the recorded orientation is reset");
                    Check(Convert.ToInt32(saved.GetQuery("/ifd/exif/{ushort=40962}")) == frame.PixelWidth, $"{label}: the EXIF pixel size matches the stored pixels");
                }
            }

        // 写せたかどうかの判断：説明のない TIFF と比べると、失われる項目として検出します。
        var withoutDescription = (BitmapMetadata)metadata.Clone();
        withoutDescription.RemoveQuery("/ifd/{ushort=270}");
        byte[] stripped = Encode(new TiffBitmapEncoder(), BitmapFrame.Create(image, null, withoutDescription, null));
        var originalMetadata = (BitmapMetadata)BitmapDecoder.Create(new MemoryStream(tiff), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0].Metadata;
        Check(ImageFileOrientation.FindMissingMetadata(originalMetadata, stripped, ImageOrientation.Identity) is { } missing && missing.Contains("270"),
            "a lost description is detected as missing metadata");
        Check(ImageFileOrientation.FindMissingMetadata(originalMetadata, tiff, ImageOrientation.Identity) is null, "identical metadata passes the check");

        // 複数ページの TIFF は、どの設定でも保存しません。
        var pages = new TiffBitmapEncoder();
        pages.Frames.Add(BitmapFrame.Create(image));
        pages.Frames.Add(BitmapFrame.Create(image));
        byte[] multipage = Encode(pages);
        string pagesPath = fixture.Write("複数ページ.tif", multipage);
        foreach (var options in new[] { new OrientationSaveOptions(), new OrientationSaveOptions(true, true, true) })
            await ExpectSkippedAsync(pagesPath, options, "複数ページ", "a multi-page TIFF");
        Check(File.ReadAllBytes(pagesPath).SequenceEqual(multipage), "a multi-page TIFF is left unchanged");

        // OpenCV が書いた、メタデータのない TIFF も保存できます。
        using var mat = new Mat(4, 6, MatType.CV_8UC3, new Scalar(10, 20, 30));
        mat.Set(0, 0, new Vec3b(200, 100, 50));
        Check(Cv2.ImEncode(".tiff", mat, out var cvTiff), "the OpenCV TIFF fixture could be encoded");
        string cvPath = fixture.Write("opencv.tiff", cvTiff);
        Check(ImageFileOrientation.Apply(cvPath, SampleChanges[0]) == OrientationSaveResult.Saved, "an OpenCV TIFF is saved");
        CheckPixels(Pixels(DecodeWic(File.ReadAllBytes(cvPath))), Reference(Pixels(DecodeWic(cvTiff)), SampleChanges[0]), "OpenCV TIFF pixels");
    }

    private static byte[] Encode(BitmapEncoder encoder, BitmapFrame? frame = null)
    {
        if (frame is not null) encoder.Frames.Add(frame);
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static async Task ExpectSkippedAsync(string path, OrientationSaveOptions options, string reason, string message)
    {
        try { await Task.Run(() => ImageFileOrientation.Apply(path, SampleChanges[0], options)); }
        catch (OrientationSaveSkippedException ex)
        {
            Check(ex.Message.Contains(reason, StringComparison.Ordinal), $"{message}: unexpected reason '{ex.Message}'");
            return;
        }
        throw new InvalidOperationException($"{message} must not be saved with these options.");
    }

    // WebP

    private static async Task WebPAsync(FileFixture fixture)
    {
        var raw = Pattern(5, 3, translucent: true);
        byte[] lossless = EncodeSkiaWebP(raw, lossless: true);
        Check(RiffTypes(lossless).SequenceEqual(["VP8L"]), "the lossless fixture is a simple VP8L file");
        string profilePath = Path.Combine(Environment.SystemDirectory, "spool", "drivers", "color", "sRGB Color Space Profile.icm");
        byte[] profile = File.ReadAllBytes(profilePath);
        byte[] exif = [.. "MM\0*"u8, 0, 0, 0, 8, 0, 1, 0x01, 0x0F, 0, 2, 0, 0, 0, 4, (byte)'A', (byte)'B', (byte)'C', 0, 0, 0, 0, 0];
        byte[] extended = BuildRiff(
            ("VP8X", Vp8x(0x20 | 0x10 | 0x08, 5, 3)), ("ICCP", profile), RiffChunkOf(lossless, "VP8L"), ("EXIF", exif));
        string path = fixture.Write("可逆.webp", extended);
        foreach (var change in SampleChanges)
        {
            File.WriteAllBytes(path, extended);
            Check(ImageFileOrientation.Apply(path, change) == OrientationSaveResult.Saved, $"lossless WebP {change}: saved");
            byte[] saved = File.ReadAllBytes(path);
            Check(RiffTypes(saved).SequenceEqual(["VP8X", "ICCP", "VP8L", "EXIF"]), $"lossless WebP {change}: chunk order {string.Join(",", RiffTypes(saved))}");
            Check(RiffData(saved, "ICCP").SequenceEqual(profile) && RiffData(saved, "EXIF").SequenceEqual(exif), $"lossless WebP {change}: ICC and EXIF are kept");
            var size = RiffData(saved, "VP8X");
            bool swap = change.SwapsDimensions;
            Check(Read24(size, 4) + 1 == (swap ? 3 : 5) && Read24(size, 7) + 1 == (swap ? 5 : 3) && size[0] == 0x38, $"lossless WebP {change}: canvas and flags");
            CheckTranslucent(DecodeSkiaWebP(saved)[0], Reference(raw, change), $"lossless WebP {change}: pixels");
        }

        // 非可逆圧縮の WebP は、許可した場合だけ保存し直します。
        byte[] lossy = EncodeSkiaWebP(Pattern(6, 4), lossless: false);
        string lossyPath = fixture.Write("非可逆.webp", lossy);
        await ExpectSkippedAsync(lossyPath, new OrientationSaveOptions(), "非可逆圧縮", "a lossy WebP");
        Check(File.ReadAllBytes(lossyPath).SequenceEqual(lossy), "a skipped lossy WebP is unchanged");
        Check(ImageFileOrientation.Apply(lossyPath, SampleChanges[0], new OrientationSaveOptions(LossyWebP: true)) == OrientationSaveResult.Saved,
            "a lossy WebP is saved when allowed");
        var lossyFrame = DecodeSkiaWebP(File.ReadAllBytes(lossyPath))[0];
        Check(lossyFrame.GetLength(1) == 4 && lossyFrame.GetLength(0) == 6, "the lossy WebP is rotated");

        // アニメーション：半透明のブレンド、ブレンドなし、背景での消去を含むフレーム。
        byte[] animation = BuildAnimatedWebP(lossy: false, loops: 3, exif);
        string animationPath = fixture.Write("アニメーション.webp", animation);
        await ExpectSkippedAsync(animationPath, new OrientationSaveOptions(LossyWebP: true), "アニメーション", "an animated WebP while animations are off");
        foreach (var change in SampleChanges)
        {
            File.WriteAllBytes(animationPath, animation);
            var steps = new List<string>();
            var progress = new SynchronousProgress(steps.Add);
            Check(ImageFileOrientation.Apply(animationPath, change, new OrientationSaveOptions(Animations: true), progress) == OrientationSaveResult.Saved,
                $"animated WebP {change}: saved");
            Check(steps.Count == 4 && steps[^1] == "4 / 4 フレーム", $"animated WebP {change}: progress is reported for every frame");
            byte[] saved = File.ReadAllBytes(animationPath);
            Check(RiffTypes(saved).SequenceEqual(["VP8X", "ANIM", "ANMF", "ANMF", "ANMF", "ANMF", "EXIF"]), $"animated WebP {change}: chunk order");
            Check(RiffData(saved, "ANIM").SequenceEqual(RiffData(animation, "ANIM")) && RiffData(saved, "EXIF").SequenceEqual(exif),
                $"animated WebP {change}: loop count, background, and EXIF are kept");
            CompareAnimations(animation, saved, change, $"animated WebP {change}");
        }

        byte[] lossyAnimation = BuildAnimatedWebP(lossy: true, loops: 0, null);
        string lossyAnimationPath = fixture.Write("非可逆アニメーション.webp", lossyAnimation);
        await ExpectSkippedAsync(lossyAnimationPath, new OrientationSaveOptions(Animations: true), "非可逆圧縮", "a lossy animated WebP while lossy saving is off");
        Check(ImageFileOrientation.Apply(lossyAnimationPath, SampleChanges[0], new OrientationSaveOptions(true, true)) == OrientationSaveResult.Saved,
            "a lossy animated WebP is saved when both options are on");
        using var decoded = ViewerImageDecoder.Decode(lossyAnimationPath);
        Check(decoded.Frames.Count == 4 && decoded.Frames[0].PixelWidth == 2 && decoded.Frames[0].PixelHeight == 4, "the lossy animation is rotated");
    }

    /// <summary>元と保存後のアニメーションを、アプリのデコーダーで合成したフレームごとに比べます。</summary>
    private static void CompareAnimations(byte[] original, byte[] saved, ImageOrientation change, string message)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"viewer-checks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string before = Path.Combine(directory, "before" + Extension(original)), after = Path.Combine(directory, "after" + Extension(original));
            File.WriteAllBytes(before, original);
            File.WriteAllBytes(after, saved);
            using var expected = ViewerImageDecoder.Decode(before);
            using var actual = ViewerImageDecoder.Decode(after);
            Check(expected.Frames.Count == actual.Frames.Count && expected.LoopCount == actual.LoopCount
                && expected.FrameDurations.SequenceEqual(actual.FrameDurations), $"{message}: frame count, loop count, and durations");
            for (int i = 0; i < expected.Frames.Count; i++)
                CheckPixels(Pixels(actual.Frames[i]), Reference(Pixels(expected.Frames[i]), change), $"{message}: frame {i + 1}");
        }
        finally { Directory.Delete(directory, recursive: true); }

        static string Extension(byte[] data) => data[0] == (byte)'G' ? ".gif" : ".webp";
    }

    private sealed class SynchronousProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private static byte[] BuildAnimatedWebP(bool lossy, ushort loops, byte[]? exif)
    {
        var frames = new (int X, int Y, int W, int H, Scalar Color, bool NoBlend, bool Dispose)[]
        {
            (0, 0, 4, 2, new Scalar(200, 100, 50, 255), false, false),
            (2, 0, 2, 1, new Scalar(10, 220, 30, 128), false, false),
            (0, 0, 2, 2, new Scalar(0, 0, 255, 60), true, true),
            (2, 1, 2, 1, new Scalar(255, 0, 0, 200), false, false),
        };
        var chunks = new List<(string, byte[])> { ("VP8X", Vp8x(0x10 | 0x02 | (exif is null ? 0 : 0x08), 4, 2)), ("ANIM", [9, 8, 7, 255, (byte)loops, (byte)(loops >> 8)]) };
        foreach (var frame in frames)
        {
            using var mat = new Mat(frame.H, frame.W, MatType.CV_8UC4, frame.Color);
            Check(Cv2.ImEncode(".webp", mat, out var encoded, [(int)ImwriteFlags.WebPQuality, lossy ? 80 : 101]), "encode a WebP frame");
            var payload = new List<byte>(new byte[16]);
            byte[] header = new byte[16];
            Write24(header, 0, frame.X / 2);
            Write24(header, 3, frame.Y / 2);
            Write24(header, 6, frame.W - 1);
            Write24(header, 9, frame.H - 1);
            Write24(header, 12, 100 + frame.X * 10);
            header[15] = (byte)((frame.NoBlend ? 2 : 0) | (frame.Dispose ? 1 : 0));
            payload.Clear();
            payload.AddRange(header);
            foreach (var type in RiffTypes(encoded).Where(type => type is "ALPH" or "VP8 " or "VP8L"))
            {
                var (name, data) = RiffChunkOf(encoded, type);
                payload.AddRange(RiffChunkBytes(name, data));
            }
            chunks.Add(("ANMF", payload.ToArray()));
        }
        if (exif is not null) chunks.Add(("EXIF", exif));
        return BuildRiff([.. chunks]);
    }

    private static byte[] EncodeSkiaWebP(uint[,] pixels, bool lossless)
    {
        int height = pixels.GetLength(0), width = pixels.GetLength(1);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        var flat = new int[width * height];
        Buffer.BlockCopy(pixels, 0, flat, 0, flat.Length * 4);
        Marshal.Copy(flat, 0, bitmap.GetPixels(), flat.Length);
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(new SKWebpEncoderOptions(lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy, lossless ? 75 : 80));
        return data!.ToArray();
    }

    /// <summary>WebP の全フレームを、透明度を掛けていない色のまま合成して返します。</summary>
    private static List<uint[,]> DecodeSkiaWebP(byte[] webp)
    {
        using var data = SKData.CreateCopy(webp);
        using var codec = SKCodec.Create(data);
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var canvas = new SKBitmap(info);
        var frames = new List<uint[,]>();
        for (int i = 0; i < Math.Max(1, codec.FrameCount); i++)
        {
            if (i == 0) canvas.Erase(SKColors.Transparent);
            Check(codec.GetPixels(info, canvas.GetPixels(), canvas.RowBytes, new SKCodecOptions(i, i - 1)) == SKCodecResult.Success, "decode a WebP frame");
            var flat = new int[info.Width * info.Height];
            Marshal.Copy(canvas.GetPixels(), flat, 0, flat.Length);
            var grid = new uint[info.Height, info.Width];
            Buffer.BlockCopy(flat, 0, grid, 0, flat.Length * 4);
            frames.Add(grid);
        }
        return frames;
    }

    /// <summary>透明な画素の色は保存方法によって変わるため、透明度 0 の画素どうしは同じとみなします。</summary>
    private static void CheckTranslucent(uint[,] actual, uint[,] expected, string message)
    {
        Check(actual.GetLength(0) == expected.GetLength(0) && actual.GetLength(1) == expected.GetLength(1), $"{message}: dimensions");
        for (int y = 0; y < actual.GetLength(0); y++)
            for (int x = 0; x < actual.GetLength(1); x++)
                Check(actual[y, x] == expected[y, x] || (actual[y, x] >> 24 == 0 && expected[y, x] >> 24 == 0),
                    $"{message}: pixel {x},{y} expected #{expected[y, x]:X8}, got #{actual[y, x]:X8}");
    }

    private static byte[] Vp8x(int flags, int width, int height)
    {
        byte[] data = new byte[10];
        data[0] = (byte)flags;
        Write24(data, 4, width - 1);
        Write24(data, 7, height - 1);
        return data;
    }

    private static void Write24(byte[] destination, int offset, int value)
    {
        destination[offset] = (byte)value;
        destination[offset + 1] = (byte)(value >> 8);
        destination[offset + 2] = (byte)(value >> 16);
    }

    private static int Read24(byte[] source, int offset) => source[offset] | source[offset + 1] << 8 | source[offset + 2] << 16;

    private static byte[] RiffChunkBytes(string type, byte[] data)
    {
        var result = new List<byte>(Encoding.ASCII.GetBytes(type));
        result.AddRange(BitConverter.GetBytes((uint)data.Length));
        result.AddRange(data);
        if ((data.Length & 1) != 0) result.Add(0);
        return [.. result];
    }

    private static byte[] BuildRiff(params (string Type, byte[] Data)[] chunks)
    {
        var body = new List<byte>("WEBP"u8.ToArray());
        foreach (var (type, data) in chunks) body.AddRange(RiffChunkBytes(type, data));
        return [.. "RIFF"u8, .. BitConverter.GetBytes((uint)body.Count), .. body];
    }

    private static IEnumerable<(string Type, int Start, int Length)> RiffChunks(byte[] webp)
    {
        for (int position = 12; position + 8 <= webp.Length;)
        {
            int length = BitConverter.ToInt32(webp, position + 4);
            yield return (Encoding.ASCII.GetString(webp, position, 4), position, length);
            position += 8 + length + (length & 1);
        }
    }

    private static string[] RiffTypes(byte[] webp) => RiffChunks(webp).Select(chunk => chunk.Type).ToArray();

    private static byte[] RiffData(byte[] webp, string type)
    {
        var chunk = RiffChunks(webp).First(item => item.Type == type);
        return webp.AsSpan(chunk.Start + 8, chunk.Length).ToArray();
    }

    private static (string Type, byte[] Data) RiffChunkOf(byte[] webp, string type) => (type, RiffData(webp, type));

    // GIF

    private static async Task GifAsync(FileFixture fixture)
    {
        // 符号の辞書が 4096 項目に達して作り直す経路を通るよう、256 色のノイズを使います。
        var random = new Random(7);
        byte[] noise = new byte[300 * 300];
        random.NextBytes(noise);
        Check(ImageFileOrientation.DecodeLzw(ImageFileOrientation.EncodeLzw(noise, 8), 8, noise.Length).SequenceEqual(noise), "LZW round trip with dictionary resets");
        byte[] runs = Enumerable.Range(0, 60000).Select(i => (byte)(i / 977 % 4)).ToArray();
        Check(ImageFileOrientation.DecodeLzw(ImageFileOrientation.EncodeLzw(runs, 2), 2, runs.Length).SequenceEqual(runs), "LZW round trip with long runs");

        byte[] palette = Enumerable.Range(0, 256).SelectMany(i => new[] { (byte)i, (byte)(255 - i), (byte)(i * 7) }).ToArray();
        byte[] local = Enumerable.Range(0, 4).SelectMany(i => new[] { (byte)(i * 80), (byte)40, (byte)(250 - i * 60) }).ToArray();
        byte[] full = new byte[130 * 130];
        random.NextBytes(full);
        byte[] partial = Enumerable.Range(0, 7 * 5).Select(i => (byte)(i % 4)).ToArray();
        byte[] corner = Enumerable.Range(0, 3 * 9).Select(i => (byte)(i * 11)).ToArray();
        var frames = new GifFrame[]
        {
            new(0, 0, 130, 130, full, Interlaced: false, Palette: null, Transparent: null, Delay: 12, Disposal: 1),
            new(10, 20, 7, 5, partial, Interlaced: true, Palette: local, Transparent: 0, Delay: 25, Disposal: 2),
            new(127, 121, 3, 9, corner, Interlaced: true, Palette: null, Transparent: 33, Delay: 7, Disposal: 1),
        };
        byte[] animated = BuildGif(130, 130, palette, frames, loops: 2, comment: "コメント comment");
        string path = fixture.Write("アニメーション.gif", animated);
        await ExpectSkippedAsync(path, new OrientationSaveOptions(LossyWebP: true, WithoutMetadata: true), "アニメーション", "an animated GIF while animations are off");
        Check(File.ReadAllBytes(path).SequenceEqual(animated), "a skipped GIF is unchanged");
        foreach (var change in SampleChanges)
        {
            File.WriteAllBytes(path, animated);
            Check(ImageFileOrientation.Apply(path, change, new OrientationSaveOptions(Animations: true)) == OrientationSaveResult.Saved, $"GIF {change}: saved");
            byte[] saved = File.ReadAllBytes(path);
            Check(IndexOf(saved, Encoding.UTF8.GetBytes("コメント comment")) > 0 && IndexOf(saved, "NETSCAPE2.0"u8.ToArray()) > 0, $"GIF {change}: comment and loop blocks are kept");
            CompareAnimations(animated, saved, change, $"GIF {change}");
        }

        // 1 フレームの GIF は、アニメーションの設定に関係なく保存します。
        byte[] still = BuildGif(7, 5, palette, [new(0, 0, 7, 5, partial, false, null, null, 0, 0)], loops: null, comment: null);
        string stillPath = fixture.Write("静止画.gif", still);
        Check(ImageFileOrientation.Apply(stillPath, SampleChanges[0]) == OrientationSaveResult.Saved, "a single-frame GIF is saved by default");
        CheckPixels(Pixels(DecodeWic(File.ReadAllBytes(stillPath))), Reference(Pixels(DecodeWic(still)), SampleChanges[0]), "single-frame GIF pixels");

        byte[] outside = BuildGif(4, 4, palette, [new(2, 2, 3, 3, new byte[9], false, null, null, 0, 0)], loops: null, comment: null);
        string outsidePath = fixture.Write("はみ出し.gif", outside);
        await ExpectAsync<NotSupportedException>(() => ImageFileOrientation.Apply(outsidePath, SampleChanges[0]), "a frame outside the canvas");
    }

    private sealed record GifFrame(int X, int Y, int Width, int Height, byte[] Indices, bool Interlaced, byte[]? Palette, int? Transparent, int Delay, int Disposal);

    /// <summary>
    /// アプリとは別の方法で GIF を組み立てます。LZW は 1 画素ごとにクリア符号を出すため、辞書を使わずに確実に展開できます。
    /// </summary>
    private static byte[] BuildGif(int width, int height, byte[] palette, GifFrame[] frames, ushort? loops, string? comment)
    {
        var output = new List<byte>("GIF89a"u8.ToArray());
        output.AddRange(BitConverter.GetBytes((ushort)width));
        output.AddRange(BitConverter.GetBytes((ushort)height));
        output.AddRange([0xF7, 0, 0]);
        output.AddRange(palette);
        if (loops.HasValue)
        {
            output.AddRange([0x21, 0xFF, 11, .. "NETSCAPE2.0"u8, 3, 1, (byte)loops.Value, (byte)(loops.Value >> 8), 0]);
        }
        if (comment is not null)
        {
            byte[] text = Encoding.UTF8.GetBytes(comment);
            output.AddRange([0x21, 0xFE, (byte)text.Length, .. text, 0]);
        }
        foreach (var frame in frames)
        {
            output.AddRange([0x21, 0xF9, 4, (byte)((frame.Disposal << 2) | (frame.Transparent.HasValue ? 1 : 0)),
                (byte)frame.Delay, (byte)(frame.Delay >> 8), (byte)(frame.Transparent ?? 0), 0]);
            output.Add(0x2C);
            foreach (int value in new[] { frame.X, frame.Y, frame.Width, frame.Height }) output.AddRange(BitConverter.GetBytes((ushort)value));
            output.Add((byte)((frame.Palette is null ? 0 : 0x80 | 1) | (frame.Interlaced ? 0x40 : 0)));
            if (frame.Palette is not null) output.AddRange(frame.Palette);
            int minimum = frame.Palette is null ? 8 : 2;
            output.Add((byte)minimum);
            IEnumerable<int> rows = frame.Interlaced
                ? new[] { (0, 8), (4, 8), (2, 4), (1, 2) }.SelectMany(pass => Enumerable.Range(0, (frame.Height - pass.Item1 + pass.Item2 - 1) / pass.Item2).Select(i => pass.Item1 + i * pass.Item2))
                : Enumerable.Range(0, frame.Height);
            var compressed = new List<byte>();
            int bits = 0, count = 0, size = minimum + 1;
            void Code(int code)
            {
                bits |= code << count;
                count += size;
                while (count >= 8)
                {
                    compressed.Add((byte)bits);
                    bits >>= 8;
                    count -= 8;
                }
            }
            foreach (int y in rows)
                for (int x = 0; x < frame.Width; x++)
                {
                    Code(1 << minimum);
                    Code(frame.Indices[y * frame.Width + x]);
                }
            Code((1 << minimum) + 1);
            if (count > 0) compressed.Add((byte)bits);
            for (int offset = 0; offset < compressed.Count; offset += 255)
            {
                int length = Math.Min(255, compressed.Count - offset);
                output.Add((byte)length);
                output.AddRange(compressed.Skip(offset).Take(length));
            }
            output.Add(0);
        }
        output.Add(0x3B);
        return [.. output];
    }

    private static int IndexOf(byte[] data, byte[] pattern) => data.AsSpan().IndexOf(pattern);

    // APNG

    private sealed record ApngFrame(int X, int Y, ulong[,] Pixels, byte Dispose, byte Blend, int Split);

    private static async Task ApngAsync(FileFixture fixture)
    {
        // RGBA 8-bit：既定の画像が最初のフレームで、2 つ目のフレームは 2 つの fdAT に分かれています。
        var rgba = new[]
        {
            new ApngFrame(0, 0, Samples(5, 4, 0xFFFFFFFF, 1), 0, 0, 1),
            new ApngFrame(1, 1, Samples(3, 2, 0xFFFFFFFF, 2), 1, 1, 2),
            new ApngFrame(0, 2, Samples(2, 2, 0xFFFFFFFF, 3), 0, 0, 1),
        };
        await CheckApngAsync(fixture, "rgba.png", 5, 4, 8, 6, null, null, rgba, defaultIsFirstFrame: true, separateDefault: null);
        // 2 ビットのパレット：アニメーションに含まれない既定の画像と、半端な幅のフレーム。
        byte[] palette = [0, 0, 0, 200, 30, 30, 30, 200, 30, 30, 30, 200];
        byte[] transparency = [0, 255, 128, 255];
        var indexed = new[]
        {
            new ApngFrame(0, 0, Samples(7, 3, 3, 4), 0, 0, 1),
            new ApngFrame(2, 1, Samples(5, 2, 3, 5), 2, 0, 1),
        };
        await CheckApngAsync(fixture, "palette.png", 7, 3, 2, 3, palette, transparency, indexed, defaultIsFirstFrame: false, separateDefault: Samples(7, 3, 3, 6));
        // 16-bit RGB。
        var deep = new[]
        {
            new ApngFrame(0, 0, Samples(3, 5, 0xFFFF_FFFF_FFFF, 7), 0, 0, 1),
            new ApngFrame(1, 0, Samples(2, 3, 0xFFFF_FFFF_FFFF, 8), 0, 0, 3),
        };
        await CheckApngAsync(fixture, "deep.png", 3, 5, 16, 2, null, null, deep, defaultIsFirstFrame: true, separateDefault: null);

        byte[] interlaced = BuildApng(5, 4, 8, 6, null, null, rgba, true, null);
        interlaced[8 + 8 + 12] = 1;
        interlaced = FixCrc(interlaced, 8);
        string interlacedPath = fixture.Write("interlaced.png", interlaced);
        await ExpectAsync<NotSupportedException>(() => ImageFileOrientation.Apply(interlacedPath, SampleChanges[0], new OrientationSaveOptions(Animations: true)),
            "an interlaced APNG");
    }

    private static ulong[,] Samples(int width, int height, ulong mask, int seed)
    {
        var random = new Random(seed);
        var pixels = new ulong[height, width];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) pixels[y, x] = (ulong)random.NextInt64() & mask;
        return pixels;
    }

    private static async Task CheckApngAsync(FileFixture fixture, string name, int width, int height, int depth, int colorType, byte[]? palette,
        byte[]? transparency, ApngFrame[] frames, bool defaultIsFirstFrame, ulong[,]? separateDefault)
    {
        byte[] apng = BuildApng(width, height, depth, colorType, palette, transparency, frames, defaultIsFirstFrame, separateDefault);
        string path = fixture.Write(name, apng);
        int bits = depth * colorType switch { 2 => 3, 6 => 4, _ => 1 };
        // 検証用の組み立てと展開が、アプリとは別に正しく往復することを先に確かめます。
        var decodedOriginal = DecodeApng(apng, bits);
        for (int i = 0; i < frames.Length; i++) Check(Same(decodedOriginal.Frames[i].Pixels, frames[i].Pixels), $"{name}: the fixture frame {i + 1} round-trips");
        await ExpectSkippedAsync(path, new OrientationSaveOptions(LossyWebP: true, WithoutMetadata: true), "アニメーション", $"{name} while animations are off");

        foreach (var change in SampleChanges)
        {
            File.WriteAllBytes(path, apng);
            Check(ImageFileOrientation.Apply(path, change, new OrientationSaveOptions(Animations: true)) == OrientationSaveResult.Saved, $"{name} {change}: saved");
            byte[] saved = File.ReadAllBytes(path);
            CheckCrcs(saved, $"{name} {change}");
            var result = DecodeApng(saved, bits);
            bool swap = change.SwapsDimensions;
            Check(result.Width == (swap ? height : width) && result.Height == (swap ? width : height), $"{name} {change}: canvas size");
            Check(result.Sequence.SequenceEqual(Enumerable.Range(0, result.Sequence.Count).Select(i => (uint)i)), $"{name} {change}: sequence numbers are consecutive");
            Check(result.Frames.Count == frames.Length, $"{name} {change}: frame count");
            for (int i = 0; i < frames.Length; i++)
            {
                var frame = result.Frames[i];
                Check(Same(frame.Pixels, Reference(frames[i].Pixels, change)), $"{name} {change}: frame {i + 1} pixels");
                var expected = ReferenceRectangle(frames[i].X, frames[i].Y, frames[i].Pixels.GetLength(1), frames[i].Pixels.GetLength(0), width, height, change);
                Check((frame.X, frame.Y) == expected, $"{name} {change}: frame {i + 1} position {frame.X},{frame.Y} expected {expected}");
                Check(frame.Dispose == frames[i].Dispose && frame.Blend == frames[i].Blend && frame.Delay == decodedOriginal.Frames[i].Delay,
                    $"{name} {change}: frame {i + 1} timing and composition");
            }
            if (separateDefault is not null) Check(Same(result.Default!, Reference(separateDefault, change)), $"{name} {change}: the default image");
            // 既定の画像は Windows のデコーダーでも読み、フィルターと圧縮が正しいことを確かめます。
            CheckPixels(Pixels(DecodeWic(saved)), Reference(Pixels(DecodeWic(apng)), change), $"{name} {change}: the default image read by Windows");
        }
    }

    private static bool Same(ulong[,] left, ulong[,] right)
        => left.GetLength(0) == right.GetLength(0) && left.GetLength(1) == right.GetLength(1) && left.Cast<ulong>().SequenceEqual(right.Cast<ulong>());

    /// <summary>キャンバスと同じ大きさのマスクを参照実装で回転し、矩形の新しい左上を求めます。</summary>
    private static (int X, int Y) ReferenceRectangle(int x, int y, int width, int height, int canvasWidth, int canvasHeight, ImageOrientation change)
    {
        var mask = new bool[canvasHeight, canvasWidth];
        for (int row = y; row < y + height; row++)
            for (int column = x; column < x + width; column++) mask[row, column] = true;
        var rotated = Reference(mask, change);
        for (int row = 0; row < rotated.GetLength(0); row++)
            for (int column = 0; column < rotated.GetLength(1); column++)
                if (rotated[row, column]) return (column, row);
        throw new InvalidOperationException("empty mask");
    }

    private static byte[] BuildApng(int width, int height, int depth, int colorType, byte[]? palette, byte[]? transparency,
        ApngFrame[] frames, bool defaultIsFirstFrame, ulong[,]? separateDefault)
    {
        int bits = depth * colorType switch { 2 => 3, 6 => 4, _ => 1 };
        var output = new List<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        output.AddRange(Chunk("IHDR", [.. BigEndian((uint)width), .. BigEndian((uint)height), (byte)depth, (byte)colorType, 0, 0, 0]));
        output.AddRange(Chunk("acTL", [.. BigEndian((uint)frames.Length), 0, 0, 0, 0]));
        if (palette is not null) output.AddRange(Chunk("PLTE", palette));
        if (transparency is not null) output.AddRange(Chunk("tRNS", transparency));
        output.AddRange(Chunk("tEXt", [.. "Comment"u8, 0, .. "apng"u8]));
        uint sequence = 0;
        if (separateDefault is not null) output.AddRange(Chunk("IDAT", CompressRows(separateDefault, bits)));
        for (int i = 0; i < frames.Length; i++)
        {
            var frame = frames[i];
            int frameWidth = frame.Pixels.GetLength(1), frameHeight = frame.Pixels.GetLength(0);
            output.AddRange(Chunk("fcTL", [.. BigEndian(sequence++), .. BigEndian((uint)frameWidth), .. BigEndian((uint)frameHeight),
                .. BigEndian((uint)frame.X), .. BigEndian((uint)frame.Y), 0, (byte)(i + 1), 0, 10, frame.Dispose, frame.Blend]));
            byte[] data = CompressRows(frame.Pixels, bits);
            if (i == 0 && defaultIsFirstFrame)
            {
                output.AddRange(Chunk("IDAT", data));
                continue;
            }
            int part = (data.Length + frame.Split - 1) / frame.Split;
            for (int offset = 0; offset < data.Length; offset += part)
                output.AddRange(Chunk("fdAT", [.. BigEndian(sequence++), .. data.AsSpan(offset, Math.Min(part, data.Length - offset)).ToArray()]));
        }
        output.AddRange(Chunk("IEND", []));
        return [.. output];
    }

    /// <summary>フィルターなし（種類 0）の行を zlib で圧縮します。</summary>
    private static byte[] CompressRows(ulong[,] pixels, int bits)
    {
        int height = pixels.GetLength(0), width = pixels.GetLength(1), rowBytes = (width * bits + 7) / 8;
        var raw = new List<byte>();
        for (int y = 0; y < height; y++)
        {
            raw.Add(0);
            byte[] row = new byte[rowBytes];
            for (int x = 0; x < width; x++)
            {
                if (bits < 8) row[x * bits / 8] |= (byte)(pixels[y, x] << (8 - bits - x * bits % 8));
                else
                    for (int i = 0; i < bits / 8; i++) row[x * bits / 8 + i] = (byte)(pixels[y, x] >> (8 * (bits / 8 - 1 - i)));
            }
            raw.AddRange(row);
        }
        return Compress([.. raw]);
    }

    private sealed record DecodedFrame(int X, int Y, ulong[,] Pixels, byte Dispose, byte Blend, (int, int) Delay);

    private sealed record DecodedApng(int Width, int Height, List<DecodedFrame> Frames, ulong[,]? Default, List<uint> Sequence);

    /// <summary>検証用の展開。5 種類のフィルターを戻して、画素を取り出します。</summary>
    private static DecodedApng DecodeApng(byte[] png, int bits)
    {
        var chunks = PngChunks(png);
        byte[] header = ChunkData(png, chunks[0]);
        int width = (int)BinaryPrimitives.ReadUInt32BigEndian(header), height = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
        var frames = new List<DecodedFrame>();
        var sequence = new List<uint>();
        ulong[,]? defaultImage = null;
        byte[]? control = null;
        bool defaultUsed = false;
        for (int i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            if (chunk.Type == "fcTL")
            {
                control = ChunkData(png, chunk);
                sequence.Add(BinaryPrimitives.ReadUInt32BigEndian(control));
                continue;
            }
            if (chunk.Type is not ("IDAT" or "fdAT")) continue;
            var data = new List<byte>();
            int j = i;
            for (; j < chunks.Count && chunks[j].Type == chunk.Type; j++)
            {
                byte[] payload = ChunkData(png, chunks[j]);
                if (chunk.Type == "fdAT") sequence.Add(BinaryPrimitives.ReadUInt32BigEndian(payload));
                data.AddRange(chunk.Type == "fdAT" ? payload[4..] : payload);
            }
            i = j - 1;
            if (chunk.Type == "IDAT" && (control is null || defaultUsed))
            {
                defaultImage = InflateRows([.. data], width, height, bits);
                continue;
            }
            int frameWidth = (int)BinaryPrimitives.ReadUInt32BigEndian(control.AsSpan(4)), frameHeight = (int)BinaryPrimitives.ReadUInt32BigEndian(control.AsSpan(8));
            frames.Add(new DecodedFrame((int)BinaryPrimitives.ReadUInt32BigEndian(control.AsSpan(12)), (int)BinaryPrimitives.ReadUInt32BigEndian(control.AsSpan(16)),
                InflateRows([.. data], frameWidth, frameHeight, bits), control![24], control[25],
                (BinaryPrimitives.ReadUInt16BigEndian(control.AsSpan(20)), BinaryPrimitives.ReadUInt16BigEndian(control.AsSpan(22)))));
            defaultUsed = true;
        }
        return new DecodedApng(width, height, frames, defaultImage, sequence);
    }

    private static ulong[,] InflateRows(byte[] compressed, int width, int height, int bits)
    {
        int rowBytes = (width * bits + 7) / 8, bpp = Math.Max(1, bits / 8);
        using var zlib = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress);
        byte[] raw = new byte[height * (rowBytes + 1)];
        zlib.ReadExactly(raw);
        var pixels = new ulong[height, width];
        byte[] previous = new byte[rowBytes];
        for (int y = 0; y < height; y++)
        {
            byte filter = raw[y * (rowBytes + 1)];
            byte[] row = raw.AsSpan(y * (rowBytes + 1) + 1, rowBytes).ToArray();
            for (int i = 0; i < rowBytes; i++)
            {
                int a = i >= bpp ? row[i - bpp] : 0, b = previous[i], c = i >= bpp ? previous[i - bpp] : 0;
                int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                int predictor = filter switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) >> 1,
                    4 => pa <= pb && pa <= pc ? a : pb <= pc ? b : c,
                    _ => throw new InvalidOperationException($"unknown filter {filter}"),
                };
                row[i] = (byte)(row[i] + predictor);
            }
            for (int x = 0; x < width; x++)
            {
                ulong value = 0;
                if (bits < 8) value = (ulong)((row[x * bits / 8] >> (8 - bits - x * bits % 8)) & ((1 << bits) - 1));
                else for (int i = 0; i < bits / 8; i++) value = (value << 8) | row[x * bits / 8 + i];
                pixels[y, x] = value;
            }
            previous = row;
        }
        return pixels;
    }

    private static byte[] FixCrc(byte[] png, int chunkStart)
    {
        int length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(chunkStart));
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(chunkStart + 8 + length),
            ImageFileOrientation.Crc32(png.AsSpan(chunkStart + 4, 4), png.AsSpan(chunkStart + 8, length)));
        return png;
    }

    // OpenCV で保存する形式

    private static async Task OpenCvFormatsAsync(FileFixture fixture)
    {
        var cases = new (string Extension, MatType Type)[]
        {
            (".pgm", MatType.CV_16UC1), (".ppm", MatType.CV_8UC3), (".pbm", MatType.CV_8UC1), (".pnm", MatType.CV_8UC3), (".pxm", MatType.CV_8UC1),
            (".ras", MatType.CV_8UC3), (".sr", MatType.CV_8UC3), (".pfm", MatType.CV_32FC3), (".hdr", MatType.CV_32FC3), (".pic", MatType.CV_32FC3),
            (".jp2", MatType.CV_8UC3),
        };
        var report = new List<string>();
        foreach (var (extension, type) in cases)
        {
            using var source = new Mat(3, 5, type);
            if (type == MatType.CV_32FC3) Cv2.Randu(source, new Scalar(0.01, 0.01, 0.01), new Scalar(4, 4, 4));
            else if (extension is ".pbm") Cv2.Randu(source, Scalar.All(0), Scalar.All(2));
            else Cv2.Randu(source, Scalar.All(0), Scalar.All(type == MatType.CV_16UC1 ? 65535 : 255));
            if (extension == ".pbm") source.SetTo(Scalar.All(255), source.GreaterThan(0));
            byte[] encoded;
            try
            {
                // PXM は PNM の別名のため、PGM として作ります。
                if (!Cv2.ImEncode(extension == ".pxm" ? ".pgm" : extension, source, out encoded)) throw new IOException("encode failed");
                using var check = Cv2.ImDecode(encoded, ImreadModes.Unchanged);
                if (check.Empty()) throw new IOException("decode failed");
            }
            catch (Exception ex) when (ex is IOException or OpenCVException)
            {
                // この OpenCV では読み書きできない形式は、保存に失敗してもファイルを変えないことだけを確かめます。
                report.Add($"{extension}: not available ({ex.Message})");
                string unavailable = fixture.Write("unavailable" + extension, [1, 2, 3, 4]);
                await ExpectAsync<IOException>(() => ImageFileOrientation.Apply(unavailable, SampleChanges[0], new OrientationSaveOptions(WithoutMetadata: true)),
                    $"{extension} that OpenCV cannot read");
                continue;
            }
            string path = fixture.Write("形式" + extension, encoded);
            await ExpectSkippedAsync(path, new OrientationSaveOptions(true, true), "メタデータを保てない", extension);
            Check(File.ReadAllBytes(path).SequenceEqual(encoded), $"{extension}: a skipped file is unchanged");
            var change = SampleChanges[3];
            Check(ImageFileOrientation.Apply(path, change, new OrientationSaveOptions(WithoutMetadata: true)) == OrientationSaveResult.SavedWithoutMetadata,
                $"{extension}: saved when allowed");
            using var before = Cv2.ImDecode(encoded, ImreadModes.Unchanged);
            using var after = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Unchanged);
            using var expected = new Mat();
            Cv2.Flip(before, expected, FlipMode.X);
            Cv2.Rotate(expected, expected, RotateFlags.Rotate90Clockwise);
            Check(after.Type() == before.Type() && after.Size() == expected.Size(), $"{extension}: type {after.Type()} and size {after.Size()}");
            using var difference = new Mat();
            Cv2.Absdiff(after, expected, difference);
            Cv2.MinMaxLoc(difference.Reshape(1), out _, out double largest);
            report.Add($"{extension}: largest difference {largest}");
            Check(largest == 0, $"{extension}: pixels are rotated without loss (largest difference {largest})");
        }
        // JPEG 2000 は、書き出しにだけ対応していません。
        Check(!report.Any(line => line.Contains("not available", StringComparison.Ordinal) && !line.StartsWith(".jp2:", StringComparison.Ordinal)), $"every listed format can be read and written: {string.Join("; ", report)}");
        Console.WriteLine("  " + string.Join("; ", report));
    }

    // 設定画面の「？」

    private static async Task SettingsHelpAsync(FileFixture fixture)
    {
        EnsureApplication();
        var store = fixture.CreateStore();
        var owner = new ViewerWindow([], store);
        PrepareWindow(owner);
        try
        {
            owner.Show();
            await WaitAsync(() => owner.IsLoaded, "viewer did not load");
            var vm = owner.ViewModel;
            var settings = new ViewerSettingsWindow(vm) { Owner = owner };
            PrepareWindow(settings);
            try
            {
                settings.Show();
                await WaitAsync(() => settings.IsLoaded, "settings did not load");
                await LayoutAsync(settings);
                var badges = SelfAndDescendants<ContentControl>(settings).Where(item => item.ToolTip is ToolTip).ToArray();
                Check(badges.Length >= 8, $"settings have help badges for each option, found {badges.Length}");
                foreach (var badge in badges)
                {
                    string text = AutomationProperties.GetHelpText(badge);
                    Check(text.Length > 20 && Equals(((ToolTip)badge.ToolTip).Content, text) && badge.Focusable && badge.IsEnabled,
                        "each help badge exposes its explanation to screen readers and keyboard users");
                }
                Check(!SelfAndDescendants<TextBlock>(settings).Any(block => block.Text.StartsWith("初期設定は", StringComparison.Ordinal)),
                    "long default descriptions moved from the page into the help badges");

                string[] children = ["SaveLossyWebPCheckBox", "SaveAnimationsCheckBox", "SaveWithoutMetadataCheckBox"];
                Check(children.All(name => !((CheckBox)settings.FindName(name)).IsEnabled), "detailed save options are disabled while saving is off");
                ((CheckBox)settings.FindName("SaveOrientationCheckBox")).IsChecked = true;
                await LayoutAsync(settings);
                Check(children.All(name => ((CheckBox)settings.FindName(name)).IsEnabled), "detailed save options become available when saving is on");
                foreach (var name in children) ((CheckBox)settings.FindName(name)).IsChecked = true;
                await LayoutAsync(settings);
                var stored = store.Load();
                Check(vm.SaveLossyWebP && vm.SaveAnimations && vm.SaveWithoutMetadata && stored.SaveLossyWebP && stored.SaveAnimations && stored.SaveWithoutMetadata,
                    "detailed save options update and store the settings");
                ((CheckBox)settings.FindName("SaveOrientationCheckBox")).IsChecked = false;
                await LayoutAsync(settings);
                var help = (ContentControl)settings.FindName("SaveOrientationHelp");
                Check(help.IsEnabled, "help stays readable while the options are disabled");

                // キーボードで「？」へ移ると説明を開き、離れると閉じます。
                Keyboard.Focus(help);
                await LayoutAsync(settings);
                var tip = (ToolTip)help.ToolTip;
                Check(tip.IsOpen, "keyboard focus opens the explanation");
                var tipBorder = SelfAndDescendants<Border>(tip).FirstOrDefault();
                Check(tipBorder?.Background is SolidColorBrush tipBrush && tipBrush.Color == ((SolidColorBrush)settings.FindResource("SurfaceBrush")).Color,
                    "the explanation follows the theme");
                SaveVisual(settings, Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview", "viewer-settings-help.png"));
                SaveVisual(tip, Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview", "viewer-settings-tooltip.png"));
                Keyboard.Focus((CheckBox)settings.FindName("ConfirmDeleteCheckBox"));
                await LayoutAsync(settings);
                Check(!tip.IsOpen, "leaving the badge closes the explanation");
            }
            finally { settings.Close(); }
        }
        finally { owner.Close(); }
    }
}
