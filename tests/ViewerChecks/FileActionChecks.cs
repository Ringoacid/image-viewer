using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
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

/// <summary>回転・反転とその保存、ごみ箱への移動、右クリックメニューの検証。</summary>
internal static partial class FileActionChecks
{
    private static readonly Color Red = Color.FromRgb(230, 30, 30);
    private static readonly Color Green = Color.FromRgb(30, 200, 40);
    private static readonly Color Blue = Color.FromRgb(30, 40, 220);
    private static readonly Color White = Color.FromRgb(250, 250, 250);

    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return Case("orientation operations match rotated and mirrored pixels", OrientationAsync);
        yield return Case("JPEG orientation is saved losslessly in every EXIF layout", JpegAsync);
        yield return Case("PNG and BMP rotation keep pixels, depth, palettes, and metadata chunks", ReencodeAsync);
        yield return Case("TIFF rotation keeps metadata or saves nothing", TiffAsync);
        yield return Case("WebP rotation keeps metadata and lossless pixels, including animations", WebPAsync);
        yield return Case("GIF rotation keeps palette indices, frames, and extensions", GifAsync);
        yield return Case("APNG rotation keeps every frame, depth, and palette", ApngAsync);
        yield return Case("formats without metadata support are saved only when allowed", OpenCvFormatsAsync);
        yield return Case("a replacement that fails halfway never loses the image", InterruptedReplaceAsync);
        yield return Case("automatic saving coalesces rotations and finishes on close", SaveLoopAsync);
        yield return Case("deleting moves to the next image and handles every outcome", DeleteAsync);
        yield return Case("keys, context menu, toolbar, and settings expose file actions", UiAsync);
        yield return Case("settings explain each option with help badges", SettingsHelpAsync);
    }

    private static (string Name, Func<Task> Run) Case(string name, Func<FileFixture, Task> run)
        => (name, async () =>
        {
            var fixture = new FileFixture();
            try
            {
                await run(fixture);
                fixture.Cleanup();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{ex.Message} File action artifacts: {fixture.RootDirectory}", ex);
            }
        });

    private static Task OrientationAsync(FileFixture fixture)
    {
        // 6 色の 3×2 画像を、参照実装で回転・反転した画素と比べます。全 8 状態から 4 種類の操作を確認します。
        uint[,] raw = { { 0xFF000001, 0xFF000002, 0xFF000003 }, { 0xFF000004, 0xFF000005, 0xFF000006 } };
        var source = ToBitmap(raw);
        var operations = new (string Name, Func<ImageOrientation, ImageOrientation> Apply, Func<uint[,], uint[,]> Reference)[]
        {
            ("rotate clockwise", o => o.RotateClockwise(), RotateClockwise),
            ("rotate counterclockwise", o => o.RotateCounterclockwise(), RotateCounterclockwise),
            ("flip horizontal", o => o.FlipHorizontal(), FlipHorizontal),
            ("flip vertical", o => o.FlipVertical(), FlipVertical),
        };
        var known = new Dictionary<ImageOrientation, uint[,]> { [ImageOrientation.Identity] = raw };
        var queue = new Queue<ImageOrientation>([ImageOrientation.Identity]);
        while (queue.Count > 0)
        {
            var state = queue.Dequeue();
            foreach (var (name, apply, reference) in operations)
            {
                var next = apply(state);
                var expected = reference(known[state]);
                CheckPixels(Pixels(new TransformedBitmap(source, next.ToTransform())), expected, $"{name} from {state}");
                if (known.TryGetValue(next, out var previous)) CheckPixels(previous, expected, $"{name} from {state} reaches the same pixels");
                else
                {
                    known[next] = expected;
                    queue.Enqueue(next);
                }
            }
        }
        Check(known.Count == 8, $"the operations reach exactly 8 orientations, got {known.Count}");
        foreach (var (state, pixels) in known)
        {
            Check(state.Then(state.Inverse()).IsIdentity && state.Inverse().Then(state).IsIdentity, $"{state} has an inverse");
            Check(ImageOrientation.FromExif(state.ToExif()) == state, $"{state} survives the EXIF value round trip");
            Check(state.SwapsDimensions == (pixels.GetLength(0) != raw.GetLength(0)), $"{state} reports swapped dimensions");
        }
        // EXIF の定義（転置・逆転置を含む）と、参照実装の操作の組み合わせを対応させます。
        var exif = new Dictionary<int, ImageOrientation>
        {
            [1] = ImageOrientation.Identity,
            [2] = ImageOrientation.Identity.FlipHorizontal(),
            [3] = ImageOrientation.Identity.RotateClockwise().RotateClockwise(),
            [4] = ImageOrientation.Identity.FlipVertical(),
            [5] = ImageOrientation.Identity.FlipHorizontal().RotateCounterclockwise(),
            [6] = ImageOrientation.Identity.RotateClockwise(),
            [7] = ImageOrientation.Identity.FlipHorizontal().RotateClockwise(),
            [8] = ImageOrientation.Identity.RotateCounterclockwise(),
        };
        foreach (var (value, state) in exif) Check(ImageOrientation.FromExif(value) == state && state.ToExif() == value, $"EXIF {value} matches its definition");
        CheckPixels(known[exif[5]], Transpose(raw), "EXIF 5 is a transpose");
        Check(ImageOrientation.FromExif(0).IsIdentity && ImageOrientation.FromExif(9).IsIdentity, "invalid EXIF values are treated as normal");
        return Task.CompletedTask;
    }

    private static async Task JpegAsync(FileFixture fixture)
    {
        byte[] jfif = EncodeQuadrantJpeg();
        Check(FindSegment(jfif, 0xE0) >= 0 && FindSegment(jfif, 0xE1) < 0, "the OpenCV fixture has JFIF but no EXIF");
        var variants = new (string Name, byte[] Data, int Orientation, string? Make)[]
        {
            ("JFIF without EXIF", jfif, 1, null),
            ("no metadata", RemoveSegment(jfif, 0xE0), 1, null),
            ("little-endian EXIF with orientation", InsertAfterSoi(RemoveSegment(jfif, 0xE0),
                Exif(little: true, (0x010F, Ascii("ABC")), (0x0112, Short(6)))), 6, "ABC"),
            ("little-endian EXIF without orientation", InsertAfterSoi(jfif,
                Exif(little: true, (0x010F, Ascii("ABC")), (0x0131, Ascii("XYZ")))), 1, "ABC"),
            ("big-endian EXIF with orientation", InsertAfterSoi(RemoveSegment(jfif, 0xE0),
                Exif(little: false, (0x010F, Ascii("DEF")), (0x0112, Short(8)))), 8, "DEF"),
            ("big-endian EXIF without orientation", InsertAfterSoi(RemoveSegment(jfif, 0xE0),
                Exif(little: false, (0x010F, Ascii("DEF")))), 1, "DEF"),
        };
        var changes = new (string Name, ImageOrientation Change)[]
        {
            ("rotate clockwise", ImageOrientation.Identity.RotateClockwise()),
            ("rotate counterclockwise", ImageOrientation.Identity.RotateCounterclockwise()),
            ("flip horizontal", ImageOrientation.Identity.FlipHorizontal()),
            ("flip vertical then rotate", ImageOrientation.Identity.FlipVertical().RotateClockwise()),
        };
        Color[,] quadrants = { { Red, Green }, { Blue, White } };
        foreach (var variant in variants)
        {
            Check(ImageFileOrientation.ReadJpegOrientation(variant.Data) == variant.Orientation, $"{variant.Name}: fixture orientation");
            foreach (var (changeName, change) in changes)
            {
                string label = $"{variant.Name}, {changeName}";
                byte[] rotated = ImageFileOrientation.RotateJpeg(variant.Data, change);
                var expected = ImageOrientation.FromExif(variant.Orientation).Then(change);
                Check(ImageFileOrientation.ReadJpegOrientation(rotated) == expected.ToExif(), $"{label}: the saved orientation");
                Check(rotated.AsSpan(ScanStart(rotated)).SequenceEqual(variant.Data.AsSpan(ScanStart(variant.Data))),
                    $"{label}: the compressed image data is unchanged");
                var metadata = ReadWicMetadata(rotated);
                Check(Convert.ToInt32(metadata.GetQuery("/app1/ifd/{ushort=274}")) == expected.ToExif(),
                    $"{label}: Windows reads the same orientation");
                if (variant.Make is not null)
                    Check(metadata.GetQuery("/app1/ifd/{ushort=271}") as string == variant.Make, $"{label}: other EXIF values are kept");

                string path = Path.Combine(fixture.ImageDirectory, "向き 保存.jpg");
                File.WriteAllBytes(path, variant.Data);
                ImageFileOrientation.Apply(path, change);
                Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(rotated), $"{label}: the file receives the rotated bytes");
                Check(Directory.GetFiles(fixture.ImageDirectory, "*.tmp").Length == 0, $"{label}: no temporary file remains");
                var reference = ApplyReference(quadrants, expected);
                using (var decoded = ViewerImageDecoder.Decode(path))
                    CheckQuadrants(decoded.Frames[0], reference, expected.SwapsDimensions, $"{label}: displayed image");
                using (var prefetched = ViewerImageDecoder.DecodeForPrefetch(path))
                    CheckQuadrants(prefetched.Frames[0], reference, expected.SwapsDimensions, $"{label}: prefetched image");
            }
        }

        // 拡張子が違う JPEG も、保存した向きで表示します。
        foreach (string name in new[] { "中身は JPEG.png", "中身は JPEG.bmp" })
        {
            string disguised = fixture.Write(name, jfif);
            ImageFileOrientation.Apply(disguised, ImageOrientation.Identity.RotateClockwise());
            using var decoded = ViewerImageDecoder.Decode(disguised);
            using var prefetched = ViewerImageDecoder.DecodeForPrefetch(disguised);
            foreach (var image in new[] { decoded, prefetched })
                CheckQuadrants(image.Frames[0], ApplyReference(quadrants, ImageOrientation.Identity.RotateClockwise()), true, $"{name}: the saved orientation is displayed");
        }

        string broken = Path.Combine(fixture.ImageDirectory, "broken.jpg");
        byte[] brokenBytes = [0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x40, 0x01];
        File.WriteAllBytes(broken, brokenBytes);
        await ExpectAsync<InvalidDataException>(() => ImageFileOrientation.Apply(broken, ImageOrientation.Identity.RotateClockwise()), "a truncated JPEG");
        Check(File.ReadAllBytes(broken).SequenceEqual(brokenBytes), "a failed save leaves the original file unchanged");
        // 形式は拡張子ではなく中身で判断します。どの形式でもない中身は、メタデータを保てない形式として扱います。
        string unknown = Path.Combine(fixture.ImageDirectory, "unknown.ppm");
        File.WriteAllBytes(unknown, [1, 2, 3]);
        Check(DirectoryImageCatalog.Extensions.All(extension => ImageFileOrientation.IsSupported("a" + extension))
            && !ImageFileOrientation.IsSupported("a.txt"), "every viewable format can be considered for saving");
        await ExpectAsync<OrientationSaveSkippedException>(() => ImageFileOrientation.Apply(unknown, ImageOrientation.Identity.RotateClockwise()),
            "a format without metadata support while that option is off");
        await ExpectAsync<IOException>(() => ImageFileOrientation.Apply(unknown, ImageOrientation.Identity.RotateClockwise(),
            new OrientationSaveOptions(WithoutMetadata: true)), "unreadable data");
        Check(File.ReadAllBytes(unknown).SequenceEqual(new byte[] { 1, 2, 3 }), "a skipped or failed save leaves the file unchanged");
    }

    private static async Task ReencodeAsync(FileFixture fixture)
    {
        // 透明度の異なる 8-bit RGBA と、元のファイルの補助チャンク。
        var rgba = BitmapSource.Create(5, 3, 96, 96, PixelFormats.Bgra32, null,
            Enumerable.Range(0, 15).SelectMany(i => new[] { (byte)(i * 15), (byte)(255 - i * 10), (byte)(i * 7), (byte)(40 + i * 14) }).ToArray(), 20);
        // WPF のエンコーダーが書く sRGB・gAMA・pHYs を除き、検証で加えるチャンクだけにします。
        byte[] png = RemoveAncillaryChunks(EncodePng(rgba));
        byte[] profile =Compress(Enumerable.Range(0, 200).Select(i => (byte)i).ToArray());
        png = InsertChunk(png, "IHDR", Chunk("iCCP", [.. "test"u8, 0, 0, .. profile]));
        png = InsertChunk(png, "IHDR", Chunk("pHYs", [.. BigEndian(3780), .. BigEndian(7560), 1]));
        png = InsertBeforeData(png, Chunk("tEXt", [.. "parameters"u8, 0, .. "a cat, 50 steps"u8]));
        png = InsertBeforeData(png, Chunk("iTXt", [.. "Comment"u8, 0, 0, 0, .. "ja"u8, 0, .. Encoding.UTF8.GetBytes("コメント"), 0, .. Encoding.UTF8.GetBytes("日本語の説明")]));
        png = InsertBeforeData(png, Chunk("prVt", "keep"u8.ToArray()));
        png = InsertBeforeData(png, Chunk("prVT", "drop"u8.ToArray()));
        png = InsertBeforeEnd(png, Chunk("tIME", [0x07, 0xEA, 10, 13, 12, 0, 0]));
        png = InsertBeforeEnd(png, Chunk("tEXt", [.. "Late"u8, 0, .. "after data"u8]));
        var before = Pixels(DecodeWic(png));

        byte[] quarter = ImageFileOrientation.RotatePng(png, ImageOrientation.Identity.RotateClockwise());
        var chunks = PngChunks(quarter);
        CheckCrcs(quarter, "rotated RGBA PNG");
        CheckPixels(Pixels(DecodeWic(quarter)), RotateClockwise(before), "RGBA pixels and alpha are rotated exactly");
        string[] types = chunks.Select(chunk => chunk.Type).ToArray();
        int firstData = Array.IndexOf(types, "IDAT"), lastData = Array.LastIndexOf(types, "IDAT");
        Check(types[0] == "IHDR" && types[^1] == "IEND", "IHDR and IEND stay at the ends");
        Check(Array.IndexOf(types, "iCCP") is > 0 and var icc && icc < firstData, "the color profile stays before the image data");
        Check(ChunkData(quarter, chunks, "iCCP").AsSpan(6).SequenceEqual(profile), "the color profile is unchanged");
        Check(chunks.Any(chunk => chunk.Type == "tEXt" && Encoding.Latin1.GetString(ChunkData(quarter, chunk)) == "parameters\0a cat, 50 steps")
            && Array.IndexOf(types, "tEXt") < firstData, "generation parameters in tEXt are kept before the data");
        Check(Encoding.UTF8.GetString(ChunkData(quarter, chunks, "iTXt")).EndsWith("日本語の説明", StringComparison.Ordinal), "international text is kept");
        Check(types.Contains("prVt") && !types.Contains("prVT"), "unknown chunks follow the safe-to-copy rule");
        Check(Array.LastIndexOf(types, "tEXt") > lastData && Array.IndexOf(types, "tIME") > lastData, "chunks after the data stay after it");
        var physical = ChunkData(quarter, chunks, "pHYs");
        Check(BinaryPrimitives.ReadUInt32BigEndian(physical) == 7560 && BinaryPrimitives.ReadUInt32BigEndian(physical.AsSpan(4)) == 3780,
            "a quarter turn swaps the horizontal and vertical resolution");
        Check(types.Count(type => type == "pHYs") == 1, "the encoder does not add a second resolution chunk");
        byte[] half = ImageFileOrientation.RotatePng(png, ImageOrientation.Identity.RotateClockwise().RotateClockwise());
        CheckCrcs(half, "half-turn PNG");
        Check(ChunkData(half, PngChunks(half), "pHYs").AsSpan().SequenceEqual(ChunkData(png, PngChunks(png), "pHYs")),
            "a half turn keeps the resolution");

        // 16-bit の RGB は、ビット深度を落とさずに回転します。
        using var deep = new Mat(3, 5, MatType.CV_16UC3);
        for (int y = 0; y < 3; y++)
            for (int x = 0; x < 5; x++) deep.Set(y, x, new Vec3w((ushort)(x * 13001 + y), (ushort)(65535 - x * 999), (ushort)(y * 20000 + 7)));
        Check(Cv2.ImEncode(".png", deep, out var deepPng), "the 16-bit PNG fixture could be encoded");
        byte[] deepRotated = ImageFileOrientation.RotatePng(deepPng, ImageOrientation.Identity.FlipHorizontal().RotateCounterclockwise());
        Check(deepRotated[24] == 16, "16-bit PNG stays 16-bit");
        using (var actual = Cv2.ImDecode(deepRotated, ImreadModes.Unchanged))
        using (var expected = new Mat())
        using (var difference = new Mat())
        {
            Cv2.Transpose(deep, expected);
            Check(actual.Type() == MatType.CV_16UC3 && actual.Size() == expected.Size(), "16-bit PNG keeps its sample type and size");
            Cv2.Absdiff(actual, expected, difference);
            Check(Cv2.CountNonZero(difference.Reshape(1)) == 0, "16-bit samples are transposed exactly");
        }

        // パレットと tRNS は、エンコーダーが書いたものを使います。
        var palette = new BitmapPalette([Colors.Transparent, Color.FromRgb(200, 10, 10), Color.FromRgb(10, 200, 10), Color.FromArgb(128, 10, 10, 200)]);
        var indexed = BitmapSource.Create(4, 3, 96, 96, PixelFormats.Indexed8, palette, new byte[] { 0, 1, 2, 3, 1, 2, 3, 0, 2, 3, 0, 1 }, 4);
        byte[] indexedPng = EncodePng(indexed);
        Check(indexedPng[25] == 3 && PngChunks(indexedPng).Any(chunk => chunk.Type == "tRNS"), "the palette fixture has a palette with transparency");
        byte[] indexedRotated = ImageFileOrientation.RotatePng(indexedPng, ImageOrientation.Identity.FlipVertical());
        CheckCrcs(indexedRotated, "palette PNG");
        Check(indexedRotated[25] == 3 && PngChunks(indexedRotated).Count(chunk => chunk.Type == "tRNS") == 1, "a palette PNG stays a palette PNG");
        CheckPixels(Pixels(DecodeWic(indexedRotated)), FlipVertical(Pixels(DecodeWic(indexedPng))), "palette colors and transparency are flipped exactly");

        byte[] animated = InsertChunk(png, "IHDR", Chunk("acTL", [0, 0, 0, 1, 0, 0, 0, 0]));
        await ExpectAsync<NotSupportedException>(() => ImageFileOrientation.RotatePng(animated, ImageOrientation.Identity.RotateClockwise()), "an animated PNG");

        // BMP は、元のファイルにあった透明度を失わずに回転します。
        string bmpPath = Path.Combine(fixture.ImageDirectory, "透明.bmp");
        var bmpEncoder = new BmpBitmapEncoder();
        bmpEncoder.Frames.Add(BitmapFrame.Create(rgba));
        using (var stream = File.Create(bmpPath)) bmpEncoder.Save(stream);
        var bmpBefore = Pixels(DecodeWic(File.ReadAllBytes(bmpPath)));
        ImageFileOrientation.Apply(bmpPath, ImageOrientation.Identity.RotateCounterclockwise());
        CheckPixels(Pixels(DecodeWic(File.ReadAllBytes(bmpPath))), RotateCounterclockwise(bmpBefore), "BMP pixels and alpha are rotated exactly");

        // Windows のデコーダーが透明度を読まない 32 ビットの BMP でも、4 バイト目を含む画素の値と、ヘッダーの残りをそのまま保ちます。
        foreach (int headerSize in new[] { 40, 108, 124 })
            foreach (bool bottomUp in new[] { true, false })
                foreach (var change in new[] { ImageOrientation.Identity.RotateClockwise(), ImageOrientation.Identity.FlipHorizontal().RotateCounterclockwise(),
                    ImageOrientation.Identity.FlipVertical() })
                {
                    string label = $"BMP header {headerSize}, bottom-up {bottomUp}, {change}";
                    var raw = Pixels(rgba);
                    byte[] bmp = AlphaBmp(raw, headerSize, bottomUp);
                    File.WriteAllBytes(bmpPath, bmp);
                    ImageFileOrientation.Apply(bmpPath, change);
                    byte[] actual = File.ReadAllBytes(bmpPath), expected = AlphaBmp(Reference(raw, change), headerSize, bottomUp, change.SwapsDimensions);
                    Check(actual.AsSpan().SequenceEqual(expected), $"{label}: every byte including alpha is kept");
                }
        byte[] shortAlpha = AlphaBmp(Pixels(rgba), 108, bottomUp: true);
        shortAlpha[14 + 14] = 16;
        File.WriteAllBytes(bmpPath, shortAlpha);
        await ExpectAsync<OrientationSaveSkippedException>(() => ImageFileOrientation.Apply(bmpPath, ImageOrientation.Identity.RotateClockwise()),
            "a 16-bit BMP with alpha");
        Check(File.ReadAllBytes(bmpPath).SequenceEqual(shortAlpha), "a skipped BMP is unchanged");

        // 保存中の置換で、ファイルの作成日時を引き継ぎます。
        string pngPath = Path.Combine(fixture.ImageDirectory, "作成日時.png");
        File.WriteAllBytes(pngPath, png);
        var created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetCreationTimeUtc(pngPath, created);
        ImageFileOrientation.Apply(pngPath, ImageOrientation.Identity.RotateClockwise());
        Check(File.GetCreationTimeUtc(pngPath) == created, "replacing the file keeps its creation time");
        CheckPixels(Pixels(DecodeWic(File.ReadAllBytes(pngPath))), RotateClockwise(before), "the saved PNG file is rotated");
    }

    /// <summary>透明度のビットを記録した 32 ビットの BMP を組み立てます。</summary>
    private static byte[] AlphaBmp(uint[,] pixels, int headerSize, bool bottomUp, bool swapResolution = false)
    {
        int height = pixels.GetLength(0), width = pixels.GetLength(1), offset = 14 + headerSize + 6;
        byte[] bmp = new byte[offset + 4 * width * height + 3];
        "BM"u8.CopyTo(bmp);
        void Write32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(at), value);
        Write32(2, (uint)bmp.Length);
        Write32(10, (uint)offset);
        Write32(14, (uint)headerSize);
        Write32(18, (uint)width);
        Write32(22, (uint)(bottomUp ? height : -height));
        bmp[26] = 1;
        bmp[28] = 32;
        Write32(30, headerSize == 40 ? 0u : 3u);
        Write32(34, (uint)(4 * width * height));
        Write32(38, swapResolution ? 7000u : 3000u);
        Write32(42, swapResolution ? 3000u : 7000u);
        if (headerSize > 40)
        {
            Write32(54, 0x00FF0000);
            Write32(58, 0x0000FF00);
            Write32(62, 0x000000FF);
            Write32(66, 0xFF000000);
        }
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                Write32(offset + 4 * ((bottomUp ? height - 1 - y : y) * width + x), pixels[y, x]);
        bmp[^1] = 0x5A; // 画素の後ろのデータも残します。
        return bmp;
    }

    private static async Task InterruptedReplaceAsync(FileFixture fixture)
    {
        byte[] original = EncodeQuadrantJpeg();
        string path = fixture.Write("途中で失敗.jpg", original);
        string[] Leftovers() => Directory.GetFiles(fixture.ImageDirectory).Where(file => file != path).ToArray();
        void Rotate() => ImageFileOrientation.Apply(path, ImageOrientation.Identity.RotateClockwise());
        var replace = ImageFileOrientation.ReplaceFile;
        try
        {
            // Windows の置換は、元のファイルを退避した後に失敗すると、元の場所に何も残しません（ERROR_UNABLE_TO_MOVE_REPLACEMENT_2）。
            ImageFileOrientation.ReplaceFile = (source, destination, backup) =>
            {
                File.Move(destination, backup);
                throw new IOException("moved the original away");
            };
            await ExpectAsync<IOException>(Rotate, "a replacement that moved the original away");
            Check(File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(original), "the original image is restored");
            Check(Leftovers().Length == 0, "nothing else remains after restoring");

            // 元のファイルが消え、退避もされなかったときは、新しい内容を残します。
            ImageFileOrientation.ReplaceFile = (_, destination, _) =>
            {
                File.Delete(destination);
                throw new IOException("removed the original");
            };
            await ExpectAsync<IOException>(Rotate, "a replacement that removed the original");
            Check(File.Exists(path) && ImageFileOrientation.ReadJpegOrientation(File.ReadAllBytes(path)) == 6, "the new image is kept");
            Check(Leftovers().Length == 0, "nothing else remains after keeping the new image");

            // 元の名前を別のものが使っていて戻せないときも、内容を消さず、場所を知らせます。
            File.WriteAllBytes(path, original);
            ImageFileOrientation.ReplaceFile = (_, destination, backup) =>
            {
                File.Move(destination, backup);
                Directory.CreateDirectory(destination);
                throw new IOException("the name is taken");
            };
            string message = "";
            try { Rotate(); }
            catch (IOException ex) { message = ex.Message; }
            string kept = Leftovers().Single(file => file.EndsWith(".bak", StringComparison.Ordinal));
            Check(message.Contains(kept, StringComparison.Ordinal) && File.ReadAllBytes(kept).SequenceEqual(original), $"the remaining copy is reported: {message}");
        }
        finally { ImageFileOrientation.ReplaceFile = replace; }
    }

    private static async Task SaveLoopAsync(FileFixture fixture)
    {
        string jpeg = fixture.Write("a.jpg", EncodeQuadrantJpeg());
        string png = fixture.Write("b.png", EncodePng(ToBitmap(new uint[,] { { 0xFFFF0000, 0xFF00FF00, 0xFF0000FF } })));
        string webp = Path.Combine(fixture.ImageDirectory, "c.webp");
        using (var image = new Mat(4, 6, MatType.CV_8UC3, new Scalar(10, 20, 30)))
        {
            Check(Cv2.ImEncode(".webp", image, out var bytes, [(int)ImwriteFlags.WebPQuality, 80]), "the lossy WebP fixture could be encoded");
            File.WriteAllBytes(webp, bytes);
        }
        var store = fixture.CreateStore();
        var vm = new ViewerViewModel(store);
        try
        {
            await vm.OpenPathAsync(jpeg);
            Check(!vm.SaveOrientationToFile && !store.Load().SaveOrientationToFile, "saving starts off");
            byte[] original = File.ReadAllBytes(jpeg);
            vm.RotateClockwiseCommand.Execute(null);
            await vm.FlushOrientationSaveAsync();
            Check(vm.CurrentImage!.PixelWidth == 32 && vm.CurrentImage.PixelHeight == 48, "rotation changes the display");
            Check(File.ReadAllBytes(jpeg).SequenceEqual(original), "with saving off, rotation only changes the display");
            Check(vm.StatusMessage.Contains("右に 90°", StringComparison.Ordinal), "the rotation is reported");

            vm.SaveOrientationToFile = true;
            Check(store.Load().SaveOrientationToFile, "the saving setting is stored immediately");
            Check(File.ReadAllBytes(jpeg).SequenceEqual(original), "turning saving on does not write the earlier rotation by itself");
            // 保存中の連続操作は、最新の向きだけにまとめます。合計で 1 回転して元に戻ります。
            for (int i = 0; i < 3; i++) vm.RotateClockwiseCommand.Execute(null);
            await vm.FlushOrientationSaveAsync();
            Check(ImageFileOrientation.ReadJpegOrientation(File.ReadAllBytes(jpeg)) == 1, "four quarter turns save the original orientation");
            Check(vm.CurrentImage!.PixelWidth == 48, "four quarter turns restore the display");
            vm.RotateCounterclockwiseCommand.Execute(null);
            await vm.FlushOrientationSaveAsync();
            Check(ImageFileOrientation.ReadJpegOrientation(File.ReadAllBytes(jpeg)) == 8, "a counterclockwise turn is saved as EXIF 8");
            Check(vm.StatusMessage.Contains("保存しました", StringComparison.Ordinal), "a completed save is reported");

            // 次の画像へ移って戻ると、保存したファイルの向きで表示し、表示の回転は残しません。
            await vm.NextImageCommand.ExecuteAsync(null);
            await vm.PreviousImageCommand.ExecuteAsync(null);
            Check(vm.CurrentImagePath == jpeg && vm.CurrentImage!.PixelWidth == 32, "the reopened JPEG uses its saved orientation");
            CheckQuadrants(vm.CurrentImage, ApplyReference(new[,] { { Red, Green }, { Blue, White } }, ImageOrientation.FromExif(8)), true, "reopened JPEG");

            await vm.OpenPathAsync(png);
            vm.FlipHorizontalCommand.Execute(null);
            await vm.FlushOrientationSaveAsync();
            CheckPixels(Pixels(DecodeWic(File.ReadAllBytes(png))), new uint[,] { { 0xFF0000FF, 0xFF00FF00, 0xFFFF0000 } }, "a mirrored PNG is saved");

            await vm.OpenPathAsync(webp);
            byte[] webpBytes = File.ReadAllBytes(webp);
            vm.RotateClockwiseCommand.Execute(null);
            await vm.FlushOrientationSaveAsync();
            Check(File.ReadAllBytes(webp).SequenceEqual(webpBytes) && vm.CurrentImage!.PixelWidth == 4
                && vm.StatusMessage.Contains("非可逆圧縮の WebP", StringComparison.Ordinal) && vm.StatusMessage.Contains("表示だけ", StringComparison.Ordinal),
                "a lossy WebP is rotated for display only and the reason is reported");
            vm.SaveLossyWebP = true;
            Check(store.Load().SaveLossyWebP, "the lossy WebP setting is stored immediately");
            vm.RotateClockwiseCommand.Execute(null);
            await vm.FlushOrientationSaveAsync();
            using (var saved = Cv2.ImDecode(File.ReadAllBytes(webp), ImreadModes.Unchanged))
                Check(saved.Width == 6 && saved.Height == 4 && vm.StatusMessage.Contains("保存しました", StringComparison.Ordinal),
                    "with the option on, the lossy WebP receives both quarter turns");
            vm.SaveLossyWebP = false;

            // 読み取り専用のファイルでは保存に失敗しても、表示の回転は使えます。
            await vm.OpenPathAsync(png);
            File.SetAttributes(png, FileAttributes.ReadOnly);
            byte[] readOnlyBytes = File.ReadAllBytes(png);
            vm.RotateClockwiseCommand.Execute(null);
            await vm.FlushOrientationSaveAsync();
            Check(vm.StatusMessage.Contains("保存できませんでした", StringComparison.Ordinal) && vm.CurrentImage!.PixelWidth == 1,
                "a read-only file keeps the rotated display and reports the failure");
            Check(File.ReadAllBytes(png).SequenceEqual(readOnlyBytes), "a failed save leaves the read-only file unchanged");
            File.SetAttributes(png, FileAttributes.Normal);
        }
        finally { vm.Close(); }

        // 保存中に閉じても、最後に操作した向きまで保存します。
        var closing = new ViewerViewModel(store);
        await closing.OpenPathAsync(jpeg);
        Check(closing.SaveOrientationToFile, "the saving setting is restored");
        closing.RotateClockwiseCommand.Execute(null);
        closing.RotateClockwiseCommand.Execute(null);
        closing.FlipVerticalCommand.Execute(null);
        closing.Close();
        var expected = ImageOrientation.FromExif(8).RotateClockwise().RotateClockwise().FlipVertical();
        Check(ImageFileOrientation.ReadJpegOrientation(File.ReadAllBytes(jpeg)) == expected.ToExif(), "closing finishes the latest pending orientation");

        // アプリの実行中は、閉じたウィンドウの保存を背景で続け、ほかのウィンドウを止めません。
        File.WriteAllBytes(jpeg, EncodeQuadrantJpeg());
        var replace = ImageFileOrientation.ReplaceFile;
        using var release = new ManualResetEventSlim();
        PendingOrientationSaves.ContinueInBackground = true;
        try
        {
            ImageFileOrientation.ReplaceFile = (source, destination, backup) =>
            {
                release.Wait(TimeSpan.FromSeconds(20));
                replace(source, destination, backup);
            };
            var background = new ViewerViewModel(store);
            await background.OpenPathAsync(jpeg);
            background.RotateClockwiseCommand.Execute(null);
            background.RotateClockwiseCommand.Execute(null);
            background.RotateClockwiseCommand.Execute(null);
            var stopwatch = Stopwatch.StartNew();
            background.Close();
            Check(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"closing does not wait for a slow save ({stopwatch.ElapsedMilliseconds} ms)");
            Check(!PendingOrientationSaves.WaitForExit(TimeSpan.FromMilliseconds(100)), "the process can wait for the save before exiting");

            // 保存が終わる前に同じ画像を開くと、保存した後の画像を表示します。
            var next = new ViewerViewModel(store);
            var opening = next.OpenPathAsync(jpeg);
            await Task.Delay(200);
            Check(!opening.IsCompleted, "opening the same image waits for its save");
            release.Set();
            await opening;
            Check(ImageFileOrientation.ReadJpegOrientation(File.ReadAllBytes(jpeg)) == 8, "the background save finishes with the latest orientation");
            Check(next.CurrentImage!.PixelWidth == 32, "the reopened image shows the saved orientation");
            Check(PendingOrientationSaves.WaitForExit(TimeSpan.FromSeconds(5)), "no save remains");
            next.Close();
        }
        finally
        {
            release.Set();
            PendingOrientationSaves.ContinueInBackground = false;
            ImageFileOrientation.ReplaceFile = replace;
        }
    }

    private static async Task DeleteAsync(FileFixture fixture)
    {
        var bitmap = ToBitmap(new uint[,] { { 0xFF102030 } });
        string a = fixture.Write("a.png", EncodePng(bitmap)), b = fixture.Write("b.png", EncodePng(bitmap));
        string c = fixture.Write("c.png", EncodePng(bitmap)), d = fixture.Write("d.png", EncodePng(bitmap));
        var store = fixture.CreateStore();
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        // 新しい項目を持たない以前の設定ファイルでは、初期値を使います。
        File.WriteAllText(store.FilePath, JsonSerializer.Serialize(new { restoreLastImage = true, lastImagePath = b }));
        var legacy = store.Load();
        Check(legacy.ConfirmBeforeDelete && !legacy.SaveOrientationToFile, "older settings use the default delete and save options");

        var vm = new ViewerViewModel(store);
        var confirmed = new List<string>();
        var recycled = new List<string>();
        bool confirm = true;
        Func<string, bool> recycle = path => { File.Delete(path); return true; };
        vm.ConfirmDeletion = name => { confirmed.Add(name); return confirm; };
        vm.MoveToRecycleBin = path => { recycled.Add(path); return recycle(path); };
        try
        {
            await vm.InitializeAsync([]);
            CheckImage(vm, b, "2 / 4");

            confirm = false;
            await vm.DeleteImageCommand.ExecuteAsync(null);
            Check(confirmed.SequenceEqual(["b.png"]) && recycled.Count == 0 && File.Exists(b), "declining the confirmation keeps the file");
            CheckImage(vm, b, "2 / 4");

            confirm = true;
            await vm.DeleteImageCommand.ExecuteAsync(null);
            Check(!File.Exists(b) && recycled.SequenceEqual([b]), "confirming moves the displayed file");
            CheckImage(vm, c, "2 / 3");
            Check(vm.StatusMessage.Contains("「b.png」をごみ箱へ移動しました", StringComparison.Ordinal), "the move is reported");

            recycle = _ => false;
            await vm.DeleteImageCommand.ExecuteAsync(null);
            Check(File.Exists(c) && vm.StatusMessage.Contains("取り消しました", StringComparison.Ordinal), "a cancelled Windows prompt keeps the image");
            CheckImage(vm, c, "2 / 3");
            recycle = _ => throw new IOException("使用中です。");
            await vm.DeleteImageCommand.ExecuteAsync(null);
            Check(vm.StatusMessage.Contains("移動できませんでした", StringComparison.Ordinal) && vm.StatusMessage.Contains("使用中です", StringComparison.Ordinal),
                "a failed move is reported");
            CheckImage(vm, c, "2 / 3");

            recycle = path => { File.Delete(path); return true; };
            vm.ConfirmBeforeDelete = false;
            Check(!store.Load().ConfirmBeforeDelete, "the confirmation setting is stored immediately");
            confirmed.Clear();
            await vm.NextImageCommand.ExecuteAsync(null);
            CheckImage(vm, d, "3 / 3");
            await vm.DeleteImageCommand.ExecuteAsync(null);
            Check(confirmed.Count == 0 && !File.Exists(d), "turning the confirmation off deletes without asking");
            CheckImage(vm, a, "1 / 2");

            // 削除した次の画像が壊れている場合は、さらに次の画像を表示します。
            File.WriteAllText(c, "This PNG is deliberately corrupt.");
            await vm.DeleteImageCommand.ExecuteAsync(null);
            Check(vm.CurrentImage is null && vm.IsEmpty && vm.PositionText == "画像がありません" && !vm.IsBusy,
                "deleting with only unreadable images left empties the viewer");
            Check(vm.StatusMessage.Contains("他に読み込める画像がありません", StringComparison.Ordinal), "unreadable remaining images are reported");
            Check(!vm.DeleteImageCommand.CanExecute(null) && !vm.RotateClockwiseCommand.CanExecute(null) && !vm.CopyImageCommand.CanExecute(null),
                "file actions are unavailable without an image");
            Check(store.Load().LastImagePath is null, "the deleted image is not reopened at the next startup");

            string e = fixture.Write("e.png", EncodePng(bitmap));
            string f = fixture.Write("f.png", EncodePng(bitmap));
            File.Delete(c);
            await vm.OpenPathAsync(f);
            CheckImage(vm, f, "2 / 2");
            await vm.DeleteImageCommand.ExecuteAsync(null);
            CheckImage(vm, e, "1 / 1");
            Check(!vm.HasMultipleImages, "one remaining image disables navigation");
            await vm.DeleteImageCommand.ExecuteAsync(null);
            Check(vm.IsEmpty && vm.CurrentImagePath is null && vm.ImageDetails == ""
                && vm.StatusMessage.Contains("他の画像はありません", StringComparison.Ordinal), "deleting the only image empties the viewer");
            await vm.OpenPathAsync(fixture.ImageDirectory);
            Check(vm.IsEmpty && !vm.IsBusy, "the emptied folder has no images to open");
        }
        finally { vm.Close(); }
    }

    private static async Task UiAsync(FileFixture fixture)
    {
        EnsureApplication();
        string a = fixture.Write("a.png", EncodePng(ToBitmap(new uint[,] { { 0xFFFF0000, 0xFF00FF00, 0xFF0000FF }, { 0xFF00FFFF, 0xFFFF00FF, 0xFFFFFF00 } })));
        string b = fixture.Write("b.png", EncodePng(ToBitmap(new uint[,] { { 0xFF101010 } })));
        var store = fixture.CreateStore();
        var window = new ViewerWindow([a], store);
        // ウィンドウが設定した確認とごみ箱を、検証用の処理に置き換えます。
        var confirmed = new List<string>();
        window.ViewModel.ConfirmDeletion = name => { confirmed.Add(name); return true; };
        window.ViewModel.MoveToRecycleBin = path => { File.Delete(path); return true; };
        PrepareWindow(window);
        try
        {
            window.Show();
            await WaitAsync(() => window.IsLoaded && window.ViewModel.HasImage && !window.ViewModel.IsBusy, "file action viewer did not load");
            var vm = window.ViewModel;
            var viewer = (ViewerImage)window.FindName("ImageViewer");
            Check(window.ViewModel.GetOwnerHandle() == new WindowInteropHelper(window).Handle, "Windows dialogs are owned by the viewer");

            // 3×2 の画像の左上の画素で、操作ごとの向きを確かめます。最後の上下反転で元の向きに戻ります。
            foreach (var (key, width, first) in new[] { (Key.R, 2, 0xFF00FFFFu), (Key.H, 2, 0xFFFF0000u), (Key.L, 3, 0xFF00FFFFu), (Key.V, 3, 0xFFFF0000u) })
            {
                RaiseKey(window, key);
                await LayoutAsync(window);
                Check(vm.CurrentImage!.PixelWidth == width && Pixels(vm.CurrentImage)[0, 0] == first, $"{key} changes the displayed orientation");
            }
            Check(ReferenceEquals(viewer.ImageSource, vm.CurrentImage), "the viewport displays the rotated bitmap");
            RaiseKey(window, Key.R);
            await LayoutAsync(window);
            Check(vm.ImageDetails.StartsWith("2 × 3 px", StringComparison.Ordinal), "image details follow the displayed orientation");

            var menu = viewer.ContextMenu ?? throw new InvalidOperationException("the image has no context menu");
            var items = menu.Items.OfType<MenuItem>().ToArray();
            string[] headers = ["画像をコピー", "パスをコピー", "右に回転", "左に回転", "左右反転", "上下反転", "エクスプローラーで表示", "プログラムから開く…", "ごみ箱へ移動"];
            Check(items.Select(item => (string)item.Header).SequenceEqual(headers), "the context menu lists the file actions in order");
            foreach (var preference in new[] { ThemePreference.Light, ThemePreference.Dark })
            {
                vm.Theme = preference;
                menu.PlacementTarget = viewer;
                menu.IsOpen = true;
                await LayoutAsync(window);
                Check(ReferenceEquals(menu.DataContext, vm) && items.All(item => item.Command?.CanExecute(null) == true),
                    $"{preference}: every menu command is bound and available");
                var surface = (Border)VisualTreeHelper.GetChild(menu, 0);
                var expected = ((SolidColorBrush)window.FindResource("SurfaceBrush")).Color;
                Check(surface.Background is SolidColorBrush brush && brush.Color == expected && items[0].Foreground is SolidColorBrush text
                    && text.Color == ((SolidColorBrush)window.FindResource("PrimaryText")).Color, $"{preference}: the menu follows the theme");
                SaveVisual(menu, Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview", $"viewer-context-menu-{preference.ToString().ToLowerInvariant()}.png"));
                menu.IsOpen = false;
                await LayoutAsync(window);
            }

            var more = (Button)window.FindName("MoreActionsButton");
            Check(more.IsVisible && more.IsEnabled && ((Button)window.FindName("RotateClockwiseButton")).IsVisible, "the toolbar shows rotation and more actions");
            more.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await LayoutAsync(window);
            var opened = OpenContextMenus().ToArray();
            Check(opened.Length == 1 && !ReferenceEquals(opened[0], menu) && ReferenceEquals(opened[0].PlacementTarget, more)
                && ReferenceEquals(opened[0].DataContext, vm), "the more button opens its own copy of the menu");
            opened[0].IsOpen = false;
            await LayoutAsync(window);

            RaiseKey(window, Key.Delete);
            await WaitAsync(() => !vm.IsBusy && vm.CurrentImagePath == b, "Delete did not show the next image");
            Check(confirmed.SequenceEqual(["a.png"]) && !File.Exists(a), "the Delete key asks and moves the image");
            Check(vm.CurrentImage!.PixelWidth == 1 && vm.PositionText == "1 / 1", "the next image is shown without the previous rotation");

            var settings = new ViewerSettingsWindow(vm) { Owner = window };
            PrepareWindow(settings);
            try
            {
                settings.Show();
                await WaitAsync(() => settings.IsLoaded, "settings did not load");
                await LayoutAsync(settings);
                var save = (CheckBox)settings.FindName("SaveOrientationCheckBox");
                var confirm = (CheckBox)settings.FindName("ConfirmDeleteCheckBox");
                Check(save.IsChecked == false && confirm.IsChecked == true, "settings show the default file options");
                save.IsChecked = true;
                confirm.IsChecked = false;
                await LayoutAsync(settings);
                var stored = store.Load();
                Check(vm.SaveOrientationToFile && !vm.ConfirmBeforeDelete && stored.SaveOrientationToFile && !stored.ConfirmBeforeDelete,
                    "the file option checkboxes update and store the settings");
                ((FrameworkElement)settings.FindName("FileOperationSettingsCard")).BringIntoView();
                await LayoutAsync(settings);
                SaveVisual(settings, Path.Combine(AppContext.BaseDirectory, "artifacts", "ui-preview", "viewer-file-settings.png"));
            }
            finally { settings.Close(); }

            RaiseKey(window, Key.Delete);
            await WaitAsync(() => !vm.IsBusy && vm.IsEmpty, "deleting the last image did not empty the viewer");
            Check(confirmed.Count == 1, "Delete follows the confirmation setting");
            Check(!((Button)window.FindName("MoreActionsButton")).IsEnabled, "the more button is disabled without an image");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<ContextMenu> OpenContextMenus()
    {
        foreach (var source in PresentationSource.CurrentSources.OfType<HwndSource>())
        {
            if (source.RootVisual is not DependencyObject root) continue;
            foreach (var menu in SelfAndDescendants<ContextMenu>(root))
                if (menu.IsOpen) yield return menu;
        }
    }

    private static void CheckImage(ViewerViewModel vm, string path, string position)
    {
        Check(string.Equals(vm.CurrentImagePath, path, StringComparison.OrdinalIgnoreCase), $"expected {Path.GetFileName(path)}, got {vm.CurrentImagePath}");
        Check(vm.HasImage && vm.PositionText == position && !vm.IsBusy, $"expected position {position}, got {vm.PositionText}");
    }

    private static byte[] EncodeQuadrantJpeg()
    {
        using var image = new Mat(32, 48, MatType.CV_8UC3);
        image[new OpenCvSharp.Rect(0, 0, 24, 16)].SetTo(ToScalar(Red));
        image[new OpenCvSharp.Rect(24, 0, 24, 16)].SetTo(ToScalar(Green));
        image[new OpenCvSharp.Rect(0, 16, 24, 16)].SetTo(ToScalar(Blue));
        image[new OpenCvSharp.Rect(24, 16, 24, 16)].SetTo(ToScalar(White));
        Cv2.ImEncode(".jpg", image, out var bytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, 95));
        return bytes;
    }

    private static Scalar ToScalar(Color color) => new(color.B, color.G, color.R);

    /// <summary>四分割の各色の中心を調べ、参照の配置と比べます。JPEG の圧縮誤差を許容します。</summary>
    private static void CheckQuadrants(BitmapSource image, Color[,] expected, bool portrait, string message)
    {
        int rows = expected.GetLength(0), columns = expected.GetLength(1);
        var pixels = Pixels(image);
        int height = pixels.GetLength(0), width = pixels.GetLength(1);
        // 元の画像は 48×32 の横長です。
        Check(portrait ? width == 32 && height == 48 : width == 48 && height == 32, $"{message}: unexpected dimensions {width}x{height}");
        for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
            {
                uint actual = pixels[(2 * row + 1) * height / (2 * rows), (2 * column + 1) * width / (2 * columns)];
                var color = expected[row, column];
                int error = Math.Abs((int)((actual >> 16) & 0xFF) - color.R) + Math.Abs((int)((actual >> 8) & 0xFF) - color.G)
                    + Math.Abs((int)(actual & 0xFF) - color.B);
                Check(error < 60, $"{message}: quadrant {row},{column} expected {color}, got #{actual:X8}");
            }
    }

    private static Color[,] ApplyReference(Color[,] grid, ImageOrientation orientation)
    {
        var result = grid;
        if (orientation.Mirrored) result = FlipHorizontal(result);
        for (int i = 0; i < orientation.QuarterTurns; i++) result = RotateClockwise(result);
        return result;
    }

    private static T[,] RotateClockwise<T>(T[,] source)
    {
        int height = source.GetLength(0), width = source.GetLength(1);
        var result = new T[width, height];
        for (int y = 0; y < width; y++)
            for (int x = 0; x < height; x++) result[y, x] = source[height - 1 - x, y];
        return result;
    }

    private static T[,] RotateCounterclockwise<T>(T[,] source)
    {
        int height = source.GetLength(0), width = source.GetLength(1);
        var result = new T[width, height];
        for (int y = 0; y < width; y++)
            for (int x = 0; x < height; x++) result[y, x] = source[x, width - 1 - y];
        return result;
    }

    private static T[,] FlipHorizontal<T>(T[,] source)
    {
        int height = source.GetLength(0), width = source.GetLength(1);
        var result = new T[height, width];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) result[y, x] = source[y, width - 1 - x];
        return result;
    }

    private static T[,] FlipVertical<T>(T[,] source)
    {
        int height = source.GetLength(0), width = source.GetLength(1);
        var result = new T[height, width];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) result[y, x] = source[height - 1 - y, x];
        return result;
    }

    private static T[,] Transpose<T>(T[,] source)
    {
        int height = source.GetLength(0), width = source.GetLength(1);
        var result = new T[width, height];
        for (int y = 0; y < width; y++)
            for (int x = 0; x < height; x++) result[y, x] = source[x, y];
        return result;
    }

    private static BitmapSource ToBitmap(uint[,] pixels)
    {
        int height = pixels.GetLength(0), width = pixels.GetLength(1);
        var data = new uint[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) data[y * width + x] = pixels[y, x];
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, data, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>画素を Bgra32 の値（0xAARRGGBB）の配列で返します。</summary>
    private static uint[,] Pixels(BitmapSource bitmap)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        int width = converted.PixelWidth, height = converted.PixelHeight;
        var data = new uint[width * height];
        converted.CopyPixels(data, width * 4, 0);
        var result = new uint[height, width];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++) result[y, x] = data[y * width + x];
        return result;
    }

    private static void CheckPixels(uint[,] actual, uint[,] expected, string message)
    {
        Check(actual.GetLength(0) == expected.GetLength(0) && actual.GetLength(1) == expected.GetLength(1),
            $"{message}: expected {expected.GetLength(1)}x{expected.GetLength(0)}, got {actual.GetLength(1)}x{actual.GetLength(0)}");
        for (int y = 0; y < actual.GetLength(0); y++)
            for (int x = 0; x < actual.GetLength(1); x++)
                Check(actual[y, x] == expected[y, x], $"{message}: pixel {x},{y} expected #{expected[y, x]:X8}, got #{actual[y, x]:X8}");
    }

    private static BitmapSource DecodeWic(byte[] data)
    {
        using var stream = new MemoryStream(data);
        return BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
            BitmapCacheOption.OnLoad).Frames[0];
    }

    private static BitmapMetadata ReadWicMetadata(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        return (BitmapMetadata)frame.Metadata;
    }

    private static byte[] EncodePng(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(data);
        return output.ToArray();
    }

    // JPEG の組み立て。

    private static int FindSegment(byte[] jpeg, byte marker)
    {
        int position = 2;
        while (position + 4 <= jpeg.Length && jpeg[position] == 0xFF && jpeg[position + 1] != 0xDA)
        {
            if (jpeg[position + 1] == marker) return position;
            position += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(position + 2));
        }
        return -1;
    }

    private static int ScanStart(byte[] jpeg)
    {
        int position = 2;
        while (jpeg[position + 1] != 0xDA) position += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(position + 2));
        return position;
    }

    private static byte[] RemoveSegment(byte[] jpeg, byte marker)
    {
        int start = FindSegment(jpeg, marker);
        if (start < 0) return jpeg;
        int end = start + 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(start + 2));
        return [.. jpeg[..start], .. jpeg[end..]];
    }

    private static byte[] InsertAfterSoi(byte[] jpeg, byte[] segment) => [.. jpeg[..2], .. segment, .. jpeg[2..]];

    private static (ushort Type, uint Count, byte[] Value) Ascii(string text) => (2, (uint)text.Length + 1, [.. Encoding.ASCII.GetBytes(text), 0]);

    private static (ushort Type, uint Count, byte[] Value) Short(ushort value) => (3, 1, [(byte)value, (byte)(value >> 8)]);

    /// <summary>IFD0 だけを持つ EXIF（APP1）。値は 4 バイト以内に収まるものだけを使います。</summary>
    private static byte[] Exif(bool little, params (ushort Tag, (ushort Type, uint Count, byte[] Value) Field)[] entries)
    {
        var tiff = new List<byte>();
        void U16(ushort value) => tiff.AddRange(little ? [(byte)value, (byte)(value >> 8)] : [(byte)(value >> 8), (byte)value]);
        void U32(uint value) => tiff.AddRange(little
            ? [(byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)]
            : [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
        tiff.AddRange(little ? "II"u8.ToArray() : "MM"u8.ToArray());
        U16(42);
        U32(8);
        U16((ushort)entries.Length);
        foreach (var (tag, (type, count, value)) in entries)
        {
            U16(tag);
            U16(type);
            U32(count);
            // SHORT は記録した順序で値を書きます。ASCII はそのまま左詰めにします。
            byte[] field = new byte[4];
            if (type == 3 && !little) { field[0] = value[1]; field[1] = value[0]; }
            else value.CopyTo(field, 0);
            tiff.AddRange(field);
        }
        U32(0);
        byte[] payload = [.. "Exif\0\0"u8, .. tiff];
        return [0xFF, 0xE1, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];
    }

    // PNG の組み立て。

    private readonly record struct Png(string Type, int Start, int Length);

    private static List<Png> PngChunks(byte[] png)
    {
        var chunks = new List<Png>();
        for (int position = 8; position + 12 <= png.Length;)
        {
            int length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(position));
            chunks.Add(new Png(Encoding.ASCII.GetString(png, position + 4, 4), position, length));
            position += 12 + length;
        }
        return chunks;
    }

    private static byte[] ChunkData(byte[] png, Png chunk) => png.AsSpan(chunk.Start + 8, chunk.Length).ToArray();

    private static byte[] ChunkData(byte[] png, List<Png> chunks, string type) => ChunkData(png, chunks.Single(chunk => chunk.Type == type));

    private static void CheckCrcs(byte[] png, string message)
    {
        foreach (var chunk in PngChunks(png))
        {
            uint stored = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(chunk.Start + 8 + chunk.Length));
            Check(stored == ImageFileOrientation.Crc32(png.AsSpan(chunk.Start + 4, 4), png.AsSpan(chunk.Start + 8, chunk.Length)),
                $"{message}: {chunk.Type} has a valid CRC");
        }
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        byte[] name = Encoding.ASCII.GetBytes(type);
        byte[] crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, ImageFileOrientation.Crc32(name, data));
        return [.. BigEndian((uint)data.Length), .. name, .. data, .. crc];
    }

    private static byte[] BigEndian(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] InsertChunk(byte[] png, string after, byte[] chunk)
    {
        var target = PngChunks(png).First(item => item.Type == after);
        int end = target.Start + 12 + target.Length;
        return [.. png[..end], .. chunk, .. png[end..]];
    }

    private static byte[] RemoveAncillaryChunks(byte[] png)
    {
        var output = new List<byte>(png[..8]);
        foreach (var chunk in PngChunks(png).Where(chunk => char.IsUpper(chunk.Type[0])))
            output.AddRange(png.AsSpan(chunk.Start, chunk.Length + 12).ToArray());
        return [.. output];
    }

    private static byte[] InsertBeforeData(byte[] png, byte[] chunk)
    {
        int start = PngChunks(png).First(item => item.Type == "IDAT").Start;
        return [.. png[..start], .. chunk, .. png[start..]];
    }

    private static byte[] InsertBeforeEnd(byte[] png, byte[] chunk)
    {
        int start = PngChunks(png).Last().Start;
        return [.. png[..start], .. chunk, .. png[start..]];
    }

    // 共通の補助。

    private static async Task ExpectAsync<T>(Action action, string message) where T : Exception
    {
        try { await Task.Run(action); }
        catch (T) { return; }
        throw new InvalidOperationException($"{message} must throw {typeof(T).Name}.");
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
            await Task.Delay(10);
        }
    }

    private static async Task LayoutAsync(Window window)
    {
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void RaiseKey(Window window, Key key)
    {
        var source = PresentationSource.FromVisual(window) ?? throw new InvalidOperationException("missing window presentation source");
        var args = new KeyEventArgs(InputManager.Current.PrimaryKeyboardDevice, source, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        window.RaiseEvent(args);
        Check(args.Handled, $"{key} is handled by the window");
    }

    private static IEnumerable<T> SelfAndDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T self) yield return self;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var item in SelfAndDescendants<T>(VisualTreeHelper.GetChild(parent, i))) yield return item;
    }

    private static void SaveVisual(FrameworkElement element, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var visual = element is Window window ? (FrameworkElement)window.Content : element;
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

    private sealed class FileFixture
    {
        private readonly string artifacts = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "artifacts"));
        public string RootDirectory { get; }
        public string ImageDirectory { get; }

        public FileFixture()
        {
            RootDirectory = Path.Combine(artifacts, $"ファイル操作-{Guid.NewGuid():N}");
            ImageDirectory = Path.Combine(RootDirectory, "画像 フォルダー");
            Directory.CreateDirectory(ImageDirectory);
        }

        public string Write(string name, byte[] data)
        {
            string path = Path.Combine(ImageDirectory, name);
            File.WriteAllBytes(path, data);
            return path;
        }

        public ViewerSettingsStore CreateStore() => new(Path.Combine(RootDirectory, "settings", "settings.json"));

        public void Cleanup()
        {
            string absolute = Path.GetFullPath(RootDirectory);
            Check(absolute.StartsWith(artifacts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "file action fixture cleanup stays inside artifacts");
            foreach (var file in Directory.GetFiles(absolute, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            // 終了した先読みのデコードがファイルを閉じるまで、短い間だけ待ちます。
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (true)
            {
                try
                {
                    Directory.Delete(absolute, recursive: true);
                    return;
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }
}
