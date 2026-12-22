using ImageViewer.Models;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media.Imaging;

namespace ImageViewer.Helpers;

/// <summary>保存し直す形式ごとの許可。いずれも初期値は許可しません。</summary>
/// <param name="LossyWebP">非可逆圧縮の WebP を、画質が落ちることを承知で保存し直します。</param>
/// <param name="Animations">GIF、APNG、WebP のアニメーションも、全フレームを回転して保存します。</param>
/// <param name="WithoutMetadata">メタデータを引き継げない形式や画像も保存します。</param>
internal sealed record OrientationSaveOptions(bool LossyWebP = false, bool Animations = false, bool WithoutMetadata = false);

/// <summary>保存した結果。メタデータを引き継げずに保存した場合を区別します。</summary>
internal enum OrientationSaveResult
{
    Saved,
    SavedWithoutMetadata,
}

/// <summary>設定や画像の内容により、保存しなかったことを表します。元のファイルは変更していません。</summary>
internal sealed class OrientationSaveSkippedException(string message) : Exception(message);

/// <summary>
/// 回転・反転を画像ファイルに上書き保存します。形式は拡張子ではなく、ファイルの先頭のデータで判断します。
/// JPEG は画素を再圧縮せず、EXIF の Orientation だけを書き換えます。
/// PNG・BMP・TIFF・可逆圧縮の WebP・GIF は、画素を劣化なしで保存し直し、メタデータを引き継ぎます。
/// 非可逆圧縮の WebP、アニメーション、メタデータを引き継げない形式は、許可した場合だけ保存します。
/// </summary>
internal static partial class ImageFileOrientation
{
    private const ushort OrientationTag = 0x0112;
    private const string EnableInSettings = "設定でオンにできます。";

    public static bool IsSupported(string path) => DirectoryImageCatalog.IsSupported(path);

    /// <summary>ファイルの画像を、いまの見た目から <paramref name="change"/> だけ回転・反転した内容で置き換えます。</summary>
    /// <exception cref="OrientationSaveSkippedException">設定や画像の内容により保存しなかった場合。</exception>
    public static OrientationSaveResult Apply(string path, ImageOrientation change, OrientationSaveOptions? options = null,
        IProgress<string>? progress = null)
    {
        options ??= new OrientationSaveOptions();
        if (change.IsIdentity) return OrientationSaveResult.Saved;
        if (!IsSupported(path)) throw new OrientationSaveSkippedException("この形式の画像は保存できません。");
        var before = ReadVersion(path);
        byte[] original = File.ReadAllBytes(path);
        var result = OrientationSaveResult.Saved;
        ReadOnlyMemory<byte> updated = DetectFormat(original) switch
        {
            ImageFormat.Jpeg => RotateJpeg(original, change),
            ImageFormat.Png => RotatePngOrApng(original, change, options, progress),
            ImageFormat.Bmp => RotateBmp(original, change),
            ImageFormat.Gif => RotateGif(original, change, options, progress),
            ImageFormat.WebP => RotateWebP(original, change, options, progress),
            ImageFormat.Tiff => RotateTiff(original, change, options, out result),
            _ => RotateWithOpenCv(original, Path.GetExtension(path), change, options, out result),
        };
        // 読み込んだ後に別のアプリが書き換えた場合は、その内容を上書きしません。
        if (ReadVersion(path) != before) throw new IOException("保存する前に、画像ファイルが別のアプリで変更されました。");
        ReplaceContents(path, updated);
        return result;
    }

    private enum ImageFormat { Other, Jpeg, Png, Bmp, Gif, WebP, Tiff }

    private static ImageFormat DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return ImageFormat.Jpeg;
        if (data.StartsWith(PngSignature)) return ImageFormat.Png;
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return ImageFormat.Gif;
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)) return ImageFormat.WebP;
        if (data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8)) return ImageFormat.Tiff;
        if (data.StartsWith("BM"u8)) return ImageFormat.Bmp;
        return ImageFormat.Other;
    }

    private static OrientationSaveSkippedException AnimationsDisabled() =>
        new($"アニメーションの保存はオフのため、保存しませんでした。{EnableInSettings}");

    /// <summary>先に左右反転し、その後で時計回りに回転した画素の並び。</summary>
    internal static T[,] Transform<T>(T[,] source, ImageOrientation orientation)
    {
        int height = source.GetLength(0), width = source.GetLength(1);
        bool swap = orientation.SwapsDimensions;
        var result = new T[swap ? width : height, swap ? height : width];
        TransformInto(source, result, orientation);
        return result;
    }

    /// <summary>回転・反転した画素を、確保済みの配列に書き込みます。アニメーションのフレームごとに配列を作り直さずに済みます。</summary>
    internal static void TransformInto<T>(T[,] source, T[,] result, ImageOrientation orientation)
    {
        int height = source.GetLength(0), width = source.GetLength(1);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int tx = orientation.Mirrored ? width - 1 - x : x, ty = y, w = width, h = height;
                for (int turn = 0; turn < orientation.QuarterTurns; turn++)
                {
                    // 時計回りに 90 度回すと、(x, y) は (h - 1 - y, x) に移り、幅と高さが入れ替わります。
                    (tx, ty) = (h - 1 - ty, tx);
                    (w, h) = (h, w);
                }
                result[ty, tx] = source[y, x];
            }
        }
    }

    /// <summary>キャンバスの中の矩形（アニメーションのフレームの位置）を、キャンバスごと回転・反転した位置。</summary>
    internal static (int X, int Y, int Width, int Height) TransformRectangle(
        int x, int y, int width, int height, int canvasWidth, int canvasHeight, ImageOrientation orientation)
    {
        if (orientation.Mirrored) x = canvasWidth - x - width;
        for (int turn = 0; turn < orientation.QuarterTurns; turn++)
        {
            (x, y, width, height) = (canvasHeight - y - height, x, height, width);
            (canvasWidth, canvasHeight) = (canvasHeight, canvasWidth);
        }
        return (x, y, width, height);
    }

    /// <summary>JPEG の EXIF に記録された Orientation（1～8）。記録がなければ 1 を返します。</summary>
    internal static int ReadJpegOrientation(byte[] jpeg)
    {
        var exif = FindExif(jpeg);
        if (exif is null || FindIfdEntry(jpeg, exif.Value, OrientationTag) is not int entry) return 1;
        bool little = IsLittleEndian(jpeg, exif.Value.TiffStart);
        int value = ReadUInt16(jpeg, entry + 8, little);
        return value is >= 1 and <= 8 ? value : 1;
    }

    internal static byte[] RotateJpeg(byte[] jpeg, ImageOrientation change)
    {
        // 表示中の向きは、記録済みの向きを適用した後の見た目です。その後に今回の変更を重ねます。
        int orientation = ImageOrientation.FromExif(ReadJpegOrientation(jpeg)).Then(change).ToExif();
        var exif = FindExif(jpeg);
        if (exif is null) return InsertExif(jpeg, orientation);
        bool little = IsLittleEndian(jpeg, exif.Value.TiffStart);
        if (FindIfdEntry(jpeg, exif.Value, OrientationTag) is int entry)
        {
            // 既存の項目をその場で書き換えるため、他のメタデータの位置は変わりません。
            byte[] copy = (byte[])jpeg.Clone();
            WriteOrientationEntry(copy, entry, orientation, little);
            return copy;
        }
        return AppendIfdWithOrientation(jpeg, exif.Value, orientation, little);
    }

    private readonly record struct ExifSegment(int SegmentStart, int SegmentEnd, int TiffStart, int Ifd0);

    /// <summary>JPEG の先頭から画像データの直前までを調べ、最初の EXIF（APP1）を返します。</summary>
    private static ExifSegment? FindExif(byte[] jpeg)
    {
        foreach (var (marker, start, end) in ReadJpegSegments(jpeg))
        {
            if (marker != 0xE1) continue;
            int payload = start + 4;
            if (end - payload < 14 || !jpeg.AsSpan(payload, 6).SequenceEqual("Exif\0\0"u8)) continue;
            int tiff = payload + 6;
            bool little;
            if (jpeg[tiff] == 'I' && jpeg[tiff + 1] == 'I') little = true;
            else if (jpeg[tiff] == 'M' && jpeg[tiff + 1] == 'M') little = false;
            else throw InvalidJpeg();
            if (ReadUInt16(jpeg, tiff + 2, little) != 42) throw InvalidJpeg();
            long ifd0 = ReadUInt32(jpeg, tiff + 4, little);
            if (ifd0 < 8 || tiff + ifd0 + 2 > end) throw InvalidJpeg();
            int count = ReadUInt16(jpeg, tiff + (int)ifd0, little);
            if (tiff + ifd0 + 2 + 12L * count + 4 > end) throw InvalidJpeg();
            return new ExifSegment(start, end, tiff, (int)ifd0);
        }
        return null;
    }

    private static IEnumerable<(byte Marker, int Start, int End)> ReadJpegSegments(byte[] jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) throw InvalidJpeg();
        int position = 2;
        while (position + 4 <= jpeg.Length)
        {
            if (jpeg[position] != 0xFF) throw InvalidJpeg();
            byte marker = jpeg[position + 1];
            // マーカーの前の詰め物の 0xFF は読み飛ばします。
            if (marker == 0xFF) { position++; continue; }
            // 画像データ（SOS）以降にはメタデータを置きません。
            if (marker is 0xDA or 0xD9) yield break;
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) { position += 2; continue; }
            int length = ReadUInt16(jpeg, position + 2, little: false);
            if (length < 2 || position + 2 + length > jpeg.Length) throw InvalidJpeg();
            yield return (marker, position, position + 2 + length);
            position += 2 + length;
        }
        throw InvalidJpeg();
    }

    private static int? FindIfdEntry(byte[] jpeg, ExifSegment exif, ushort tag)
    {
        bool little = IsLittleEndian(jpeg, exif.TiffStart);
        int ifd = exif.TiffStart + exif.Ifd0;
        int count = ReadUInt16(jpeg, ifd, little);
        for (int i = 0; i < count; i++)
        {
            int entry = ifd + 2 + 12 * i;
            if (ReadUInt16(jpeg, entry, little) == tag) return entry;
        }
        return null;
    }

    private static void WriteOrientationEntry(byte[] buffer, int entry, int orientation, bool little)
    {
        // 型が SHORT 以外で記録されていても、規格どおりの SHORT 1 個に書き直します。
        WriteUInt16(buffer, entry, OrientationTag, little);
        WriteUInt16(buffer, entry + 2, 3, little);
        WriteUInt32(buffer, entry + 4, 1, little);
        WriteUInt16(buffer, entry + 8, (ushort)orientation, little);
        WriteUInt16(buffer, entry + 10, 0, little);
    }

    /// <summary>
    /// IFD0 に Orientation がない場合は、項目を加えた IFD0 を EXIF の末尾に作り直します。
    /// 既存のデータは動かさないため、他の項目が指す位置を書き換える必要はありません。
    /// </summary>
    private static byte[] AppendIfdWithOrientation(byte[] jpeg, ExifSegment exif, int orientation, bool little)
    {
        int oldIfd = exif.TiffStart + exif.Ifd0;
        int count = ReadUInt16(jpeg, oldIfd, little);
        int tiffLength = exif.SegmentEnd - exif.TiffStart;
        int padding = tiffLength % 2; // IFD は偶数の位置から始めます。
        int newIfdOffset = tiffLength + padding;
        int ifdSize = 2 + 12 * (count + 1) + 4;
        int segmentLength = exif.SegmentEnd - exif.SegmentStart - 2 + padding + ifdSize;
        if (segmentLength > ushort.MaxValue) throw new NotSupportedException("EXIF に向きの情報を追加する空きがありません。");

        byte[] ifd = new byte[ifdSize];
        WriteUInt16(ifd, 0, (ushort)(count + 1), little);
        int written = 0;
        bool inserted = false;
        for (int i = 0; i < count; i++)
        {
            int entry = oldIfd + 2 + 12 * i;
            // 項目はタグの番号順に並べる決まりです。
            if (!inserted && ReadUInt16(jpeg, entry, little) > OrientationTag)
            {
                WriteOrientationEntry(ifd, 2 + 12 * written++, orientation, little);
                inserted = true;
            }
            Array.Copy(jpeg, entry, ifd, 2 + 12 * written++, 12);
        }
        if (!inserted) WriteOrientationEntry(ifd, 2 + 12 * written, orientation, little);
        // 次の IFD（サムネイル）へのつながりは、元の IFD0 から引き継ぎます。
        Array.Copy(jpeg, oldIfd + 2 + 12 * count, ifd, ifdSize - 4, 4);

        byte[] result = new byte[jpeg.Length + padding + ifdSize];
        Array.Copy(jpeg, result, exif.SegmentEnd);
        Array.Copy(ifd, 0, result, exif.SegmentEnd + padding, ifdSize);
        Array.Copy(jpeg, exif.SegmentEnd, result, exif.SegmentEnd + padding + ifdSize, jpeg.Length - exif.SegmentEnd);
        WriteUInt16(result, exif.SegmentStart + 2, (ushort)segmentLength, little: false);
        WriteUInt32(result, exif.TiffStart + 4, (uint)newIfdOffset, little);
        return result;
    }

    /// <summary>EXIF のない JPEG に、Orientation だけを持つ EXIF を加えます。JFIF（APP0）があればその後に置きます。</summary>
    private static byte[] InsertExif(byte[] jpeg, int orientation)
    {
        int insertAt = 2;
        foreach (var (marker, _, end) in ReadJpegSegments(jpeg))
        {
            if (marker != 0xE0) break;
            insertAt = end;
        }
        byte[] segment =
        [
            0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
            (byte)'I', (byte)'I', 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
            0x01, 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0x00, 0x00, 0x00, 0x00,
        ];
        WriteOrientationEntry(segment, 20, orientation, little: true);
        byte[] result = new byte[jpeg.Length + segment.Length];
        Array.Copy(jpeg, result, insertAt);
        segment.CopyTo(result, insertAt);
        Array.Copy(jpeg, insertAt, result, insertAt + segment.Length, jpeg.Length - insertAt);
        return result;
    }

    private static Exception InvalidJpeg() => new InvalidDataException("JPEG のデータが不正なため、向きを保存できません。");

    private static bool IsLittleEndian(byte[] data, int tiffStart) => data[tiffStart] == 'I';

    private static ushort ReadUInt16(byte[] data, int offset, bool little) => little
        ? BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset)) : BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));

    private static uint ReadUInt32(byte[] data, int offset, bool little) => little
        ? BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)) : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));

    private static void WriteUInt16(byte[] data, int offset, ushort value, bool little)
    {
        if (little) BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), value);
        else BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset), value);
    }

    private static void WriteUInt32(byte[] data, int offset, uint value, bool little)
    {
        if (little) BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
        else BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset), value);
    }

    /// <summary>
    /// BMP を回転します。1 画素 32 ビットの BMP は、画素の値をそのまま並べ替えます。Windows のエンコーダーは 4 バイト目の透明度を
    /// 書き出さず、失ってしまうためです。画素以外（ヘッダーの色の定義や ICC プロファイル）は変わりません。
    /// </summary>
    internal static byte[] RotateBmp(byte[] bmp, ImageOrientation change)
    {
        const int fileHeader = 14;
        const uint noCompression = 0, bitFields = 3, alphaBitFields = 6;
        if (bmp.Length < fileHeader + 40 || ReadUInt32(bmp, fileHeader, little: true) < 40) return Reencode(bmp, change, new BmpBitmapEncoder());
        uint headerSize = ReadUInt32(bmp, fileHeader, little: true);
        int bitsPerPixel = ReadUInt16(bmp, fileHeader + 14, little: true);
        uint compression = ReadUInt32(bmp, fileHeader + 16, little: true);
        if (bitsPerPixel != 32 || compression is not (noCompression or bitFields or alphaBitFields))
        {
            // V4 以降のヘッダーは、透明度に使うビットを記録できます。
            if (bitsPerPixel == 16 && headerSize >= 56 && bmp.Length >= fileHeader + 56 && ReadUInt32(bmp, fileHeader + 52, little: true) != 0)
                throw new OrientationSaveSkippedException("透明度のある 16 ビットの BMP は、透明度を保てないため保存しません。");
            return Reencode(bmp, change, new BmpBitmapEncoder());
        }

        int width = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(fileHeader + 4));
        int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(fileHeader + 8));
        long offset = ReadUInt32(bmp, 10, little: true);
        long height = Math.Abs((long)signedHeight);
        if (width <= 0 || height is 0 or > int.MaxValue || offset < fileHeader + headerSize || offset + 4 * height * width > bmp.Length)
            throw new InvalidDataException("BMP のデータが不正なため、向きを保存できません。");

        byte[] result = (byte[])bmp.Clone();
        int columns = width, rows = (int)height;
        bool swap = change.SwapsDimensions, bottomUp = signedHeight > 0;
        int newColumns = swap ? rows : columns, newRows = swap ? columns : rows;
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(fileHeader + 4), newColumns);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(fileHeader + 8), bottomUp ? newRows : -newRows);
        if (swap)
        {
            // 縦横が入れ替わる回転では、横と縦の解像度も入れ替えます。
            bmp.AsSpan(fileHeader + 24, 4).CopyTo(result.AsSpan(fileHeader + 28));
            bmp.AsSpan(fileHeader + 28, 4).CopyTo(result.AsSpan(fileHeader + 24));
        }

        // 移動先の位置は x と y の 1 次式になるため、原点と、x・y を 1 進めたときの差から求めます。
        long Target(int x, int y)
        {
            var (tx, ty, _, _) = TransformRectangle(x, y, 1, 1, columns, rows, change);
            return ((bottomUp ? newRows - 1 - ty : ty) * (long)newColumns) + tx;
        }
        long origin = Target(0, 0);
        long stepX = columns > 1 ? Target(1, 0) - origin : 0, stepY = rows > 1 ? Target(0, 1) - origin : 0;
        var source = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bmp.AsSpan((int)offset, checked(4 * rows * columns)));
        var target = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(result.AsSpan((int)offset, checked(4 * rows * columns)));
        for (int y = 0; y < rows; y++)
        {
            var row = source.Slice((bottomUp ? rows - 1 - y : y) * columns, columns);
            long index = origin + stepY * y;
            for (int x = 0; x < row.Length; x++, index += stepX) target[(int)index] = row[x];
        }
        return result;
    }

    /// <summary>画素を Windows のエンコーダーで保存し直します。ビット深度、パレット、透明度はそのまま保ちます。</summary>
    private static byte[] Reencode(byte[] data, ImageOrientation change, BitmapEncoder encoder)
    {
        using var input = new MemoryStream(data, writable: false);
        var decoder = BitmapDecoder.Create(input,
            BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        // 2 ページ目以降を失わないよう、複数ページの画像は保存しません。
        if (decoder.Frames.Count != 1) throw new NotSupportedException("複数ページの画像は上書き保存に対応していません。");
        var frame = decoder.Frames[0];
        var rotated = new TransformedBitmap(frame, change.ToTransform());
        encoder.Frames.Add(BitmapFrame.Create(rotated));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private readonly record struct PngChunk(string Type, int Start, int DataLength)
    {
        public int DataStart => Start + 8;
        public int End => Start + 12 + DataLength;
        public bool IsCritical => char.IsUpper(Type[0]);
    }

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // 色の種類に依存するため、保存し直して色の種類やビット深度が変わった場合は引き継がないチャンク。
    private static readonly HashSet<string> PixelFormatDependentChunks = ["bKGD", "sBIT", "hIST"];

    // 画素の並びに依存せず、内容を変えずに引き継げる既知のチャンク。
    private static readonly HashSet<string> GeometryIndependentChunks =
    [
        "gAMA", "cHRM", "sRGB", "iCCP", "cICP", "mDCv", "cLLi", "sBIT", "bKGD", "hIST", "sPLT", "tIME", "tEXt", "zTXt", "iTXt", "eXIf", "pHYs",
    ];

    /// <summary>
    /// PNG の画素を保存し直し、元のファイルの補助チャンク（文字情報、色の情報、解像度など）を元の位置関係のまま加えます。
    /// </summary>
    internal static byte[] RotatePng(byte[] png, ImageOrientation change)
    {
        var original = ReadPngChunks(png);
        if (original.Any(chunk => chunk.Type is "acTL" or "fcTL" or "fdAT"))
            throw new NotSupportedException("アニメーション PNG は上書き保存に対応していません。");
        byte[] encoded = Reencode(png, change, new PngBitmapEncoder());
        var fresh = ReadPngChunks(encoded);
        var originalHeader = original[0];
        var freshHeader = fresh[0];
        bool sameFormat = png.AsSpan(originalHeader.DataStart + 8, 2).SequenceEqual(encoded.AsSpan(freshHeader.DataStart + 8, 2));

        int firstPalette = original.FindIndex(chunk => chunk.Type == "PLTE");
        int firstData = original.FindIndex(chunk => chunk.Type == "IDAT");
        int lastData = original.FindLastIndex(chunk => chunk.Type == "IDAT");
        var beforePalette = new List<PngChunk>();
        var beforeData = new List<PngChunk>();
        var afterData = new List<PngChunk>();
        for (int i = 1; i < original.Count; i++)
        {
            var chunk = original[i];
            if (chunk.IsCritical)
            {
                if (chunk.Type is "PLTE" or "IDAT" or "IEND") continue;
                throw new NotSupportedException($"この PNG には未対応の必須チャンク（{chunk.Type}）があるため、上書き保存できません。");
            }
            // 透明色は保存し直した画素の形式に合わせて、エンコーダーが書き出したものを使います。
            if (chunk.Type == "tRNS") continue;
            if (!GeometryIndependentChunks.Contains(chunk.Type) && !IsSafeToCopy(chunk.Type)) continue;
            if (!sameFormat && PixelFormatDependentChunks.Contains(chunk.Type)) continue;
            if (i > lastData) afterData.Add(chunk);
            else if (firstPalette >= 0 ? i < firstPalette : i < firstData) beforePalette.Add(chunk);
            else beforeData.Add(chunk);
        }

        using var output = new MemoryStream(encoded.Length + png.Length / 8);
        output.Write(PngSignature);
        WriteChunk(output, encoded, freshHeader);
        foreach (var chunk in beforePalette) WriteOriginalChunk(output, png, chunk, change);
        bool wroteBeforeData = false;
        foreach (var chunk in fresh.Skip(1))
        {
            // エンコーダーが書いた補助チャンクは、tRNS 以外は元のファイルのもので置き換えます。
            if (!chunk.IsCritical && chunk.Type != "tRNS") continue;
            if (chunk.Type == "IDAT" && !wroteBeforeData)
            {
                foreach (var extra in beforeData) WriteOriginalChunk(output, png, extra, change);
                wroteBeforeData = true;
            }
            if (chunk.Type == "IEND")
                foreach (var extra in afterData) WriteOriginalChunk(output, png, extra, change);
            WriteChunk(output, encoded, chunk);
        }
        return output.ToArray();
    }

    // チャンク名の 4 文字目が小文字なら、画素を変えた後も引き継いでよい補助チャンクです。
    private static bool IsSafeToCopy(string type) => char.IsLower(type[3]);

    private static List<PngChunk> ReadPngChunks(byte[] png)
    {
        if (png.Length < PngSignature.Length || !png.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature))
            throw new InvalidDataException("PNG のデータが不正なため、向きを保存できません。");
        var chunks = new List<PngChunk>();
        int position = PngSignature.Length;
        while (position + 12 <= png.Length)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(position));
            if (length > int.MaxValue || position + 12L + length > png.Length)
                throw new InvalidDataException("PNG のデータが途中で切れているため、向きを保存できません。");
            var chunk = new PngChunk(Encoding.ASCII.GetString(png, position + 4, 4), position, (int)length);
            chunks.Add(chunk);
            position = chunk.End;
            if (chunk.Type == "IEND") break;
        }
        if (chunks.Count == 0 || chunks[0].Type != "IHDR" || chunks[^1].Type != "IEND")
            throw new InvalidDataException("PNG のデータが不正なため、向きを保存できません。");
        return chunks;
    }

    private static void WriteChunk(Stream output, byte[] source, PngChunk chunk)
        => output.Write(source, chunk.Start, chunk.End - chunk.Start);

    private static void WriteOriginalChunk(Stream output, byte[] png, PngChunk chunk, ImageOrientation change)
    {
        if (chunk.Type != "pHYs" || !change.SwapsDimensions || chunk.DataLength != 9)
        {
            WriteChunk(output, png, chunk);
            return;
        }
        // 縦横が入れ替わる回転では、縦と横の解像度も入れ替えます。
        byte[] data = png.AsSpan(chunk.DataStart, 9).ToArray();
        png.AsSpan(chunk.DataStart + 4, 4).CopyTo(data.AsSpan(0, 4));
        png.AsSpan(chunk.DataStart, 4).CopyTo(data.AsSpan(4, 4));
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header, 9);
        "pHYs"u8.CopyTo(header[4..]);
        output.Write(header);
        output.Write(data);
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(header[4..], data));
        output.Write(crc);
    }

    private static readonly uint[] CrcTable = CreateCrcTable();

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    internal static uint Crc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in type) crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        foreach (byte value in data) crc = CrcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }

    /// <summary>ファイルの置き換え。引数は新しい内容、置き換える対象、元の内容の退避先です。検証では、途中で失敗する処理に差し替えます。</summary>
    internal static Action<string, string, string> ReplaceFile { get; set; } =
        (source, destination, backup) => File.Replace(source, destination, backup, ignoreMetadataErrors: true);

    /// <summary>
    /// 同じフォルダーの一時ファイルに書き込んでから置き換えます。途中で失敗しても元の画像は壊れません。
    /// 作成日時やアクセス権など、元のファイルの属性は Windows の置換処理で引き継ぎます。
    /// </summary>
    /// <remarks>
    /// Windows の置換処理は、元のファイルの名前を変えた後に失敗することがあります。元の内容の退避先を必ず指定し、
    /// 元の場所にファイルがあると確かめるまで、一時ファイルも退避したファイルも消しません。
    /// </remarks>
    private static void ReplaceContents(string path, ReadOnlyMemory<byte> contents)
    {
        string directory = Path.GetDirectoryName(path)!;
        string prefix = Path.Combine(directory, $"~{Path.GetFileName(path)}.{Guid.NewGuid():N}");
        string temporaryPath = prefix + ".tmp", backupPath = prefix + ".bak";
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(contents.Span);
                stream.Flush(flushToDisk: true);
            }
            ReplaceFile(temporaryPath, path, backupPath);
        }
        catch (Exception ex) when (!File.Exists(path) && (File.Exists(backupPath) || File.Exists(temporaryPath)))
        {
            // 元の場所からファイルがなくなっています。退避した元の内容を戻し、それもなければ新しい内容を置きます。
            string remaining = File.Exists(backupPath) ? backupPath : temporaryPath;
            try { File.Move(remaining, path); }
            catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"保存の途中で失敗し、元の名前に戻せませんでした。画像は「{remaining}」に残っています。", ex);
            }
            throw;
        }
        finally
        {
            if (File.Exists(path))
            {
                TryDelete(temporaryPath);
                TryDelete(backupPath);
            }
        }

        static void TryDelete(string file)
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 片付けの失敗で、元の保存エラーを隠さないようにします。
            }
        }
    }

    private static (long Length, DateTime LastWriteTimeUtc)? ReadVersion(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
    }
}
