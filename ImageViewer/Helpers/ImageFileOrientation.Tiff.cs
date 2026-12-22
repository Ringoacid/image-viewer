using ImageViewer.Models;
using OpenCvSharp;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;

namespace ImageViewer.Helpers;

internal static partial class ImageFileOrientation
{
    // 画素の並びや圧縮を表すため、保存し直すと値が変わる TIFF のタグ。メタデータの比較から外します。
    private static readonly HashSet<string> TiffStructureQueries = new(
        new[] { 254, 256, 257, 258, 259, 262, 273, 277, 278, 279, 282, 283, 284, 296, 317, 322, 323, 324, 325, 338, 339 }
            .Select(tag => $"/ifd/{{ushort={tag}}}"), StringComparer.Ordinal);

    // 画素を並べ替えるので、保存した後の向きは常に 1（そのまま）です。
    private const string TiffOrientationQuery = "/ifd/{ushort=274}";

    // EXIF の画素数。縦横が入れ替わる回転では、値を入れ替えて保存します。
    private const string ExifPixelWidthQuery = "/ifd/exif/{ushort=40962}";
    private const string ExifPixelHeightQuery = "/ifd/exif/{ushort=40963}";

    /// <summary>
    /// TIFF を WIC で保存し直し、元のメタデータと色の情報を写します。保存した後に読み直して、
    /// 画素の並び以外のメタデータがすべて同じ値で残っているかを確かめます。
    /// </summary>
    private static byte[] RotateTiff(byte[] data, ImageOrientation change, OrientationSaveOptions options, out OrientationSaveResult result)
    {
        result = OrientationSaveResult.Saved;
        using var input = new MemoryStream(data, writable: false);
        var decoder = BitmapDecoder.Create(input,
            BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        // ビューアは 1 ページ目だけを表示するため、2 ページ目以降を回転するかどうかを決められません。
        if (decoder.Frames.Count != 1) throw new OrientationSaveSkippedException("複数ページの TIFF は保存しません。");
        var frame = decoder.Frames[0];
        var original = frame.Metadata as BitmapMetadata;
        // 表示中の画像は、記録済みの向きを適用した後の見た目です。画素の並びから見て、その向きと今回の変更を続けて適用します。
        change = ReadTiffOrientation(original).Then(change);
        var rotated = new TransformedBitmap(frame, change.ToTransform());
        var compression = TiffCompression(original);
        string? failure;
        try
        {
            var metadata = original?.Clone();
            if (metadata is not null && change.SwapsDimensions) SwapExifPixelSize(metadata);
            if (metadata?.ContainsQuery(TiffOrientationQuery) == true) metadata.SetQuery(TiffOrientationQuery, (ushort)1);
            byte[] encoded = EncodeTiff(rotated, metadata, frame.ColorContexts, compression);
            failure = original is null ? null : FindMissingMetadata(original, encoded, change);
            if (failure is null) return encoded;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException
            or COMException or FileFormatException or IOException)
        {
            failure = ex.Message;
        }
        if (!options.WithoutMetadata)
            throw new OrientationSaveSkippedException(
                $"TIFF のメタデータを写せなかったため、保存しませんでした（{failure}）。「メタデータを保てない形式も保存する」をオンにすると、メタデータなしで保存します。");
        result = OrientationSaveResult.SavedWithoutMetadata;
        return EncodeTiff(rotated, null, null, compression);
    }

    private static byte[] EncodeTiff(BitmapSource image, BitmapMetadata? metadata,
        System.Collections.ObjectModel.ReadOnlyCollection<System.Windows.Media.ColorContext>? colorContexts, TiffCompressOption compression)
    {
        var encoder = new TiffBitmapEncoder { Compression = compression };
        encoder.Frames.Add(BitmapFrame.Create(image, null, metadata, colorContexts));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    /// <summary>元の圧縮方式に近い、劣化のない圧縮方式。JPEG 圧縮の TIFF も、画質を落とさないよう可逆で保存します。</summary>
    private static TiffCompressOption TiffCompression(BitmapMetadata? metadata)
    {
        object? value = null;
        try { value = metadata?.GetQuery("/ifd/{ushort=259}"); }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or COMException) { }
        return Convert.ToInt32(value ?? 0) switch
        {
            1 => TiffCompressOption.None,
            2 or 3 => TiffCompressOption.Ccitt3,
            4 => TiffCompressOption.Ccitt4,
            5 => TiffCompressOption.Lzw,
            32773 => TiffCompressOption.Rle,
            _ => TiffCompressOption.Zip,
        };
    }

    /// <summary>TIFF に記録された向き。記録がないときと、値が正しくないときは、そのままの向きとして扱います。</summary>
    private static ImageOrientation ReadTiffOrientation(BitmapMetadata? metadata)
    {
        try
        {
            return metadata?.ContainsQuery(TiffOrientationQuery) == true
                ? ImageOrientation.FromExif(Convert.ToInt32(metadata.GetQuery(TiffOrientationQuery), System.Globalization.CultureInfo.InvariantCulture))
                : ImageOrientation.Identity;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or COMException
            or InvalidCastException or FormatException or OverflowException) { return ImageOrientation.Identity; }
    }

    private static void SwapExifPixelSize(BitmapMetadata metadata)
    {
        if (!metadata.ContainsQuery(ExifPixelWidthQuery) || !metadata.ContainsQuery(ExifPixelHeightQuery)) return;
        object width = metadata.GetQuery(ExifPixelWidthQuery), height = metadata.GetQuery(ExifPixelHeightQuery);
        metadata.SetQuery(ExifPixelWidthQuery, height);
        metadata.SetQuery(ExifPixelHeightQuery, width);
    }

    /// <summary>保存した TIFF を読み直し、元のメタデータで消えた項目や値が変わった項目を探します。すべて残っていれば null を返します。</summary>
    internal static string? FindMissingMetadata(BitmapMetadata original, byte[] encoded, ImageOrientation change)
    {
        using var stream = new MemoryStream(encoded, writable: false);
        var written = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var after = written.Metadata is BitmapMetadata metadata ? FlattenMetadata(metadata) : [];
        foreach (var (query, value) in FlattenMetadata(original))
        {
            if (TiffStructureQueries.Contains(query) || query == TiffOrientationQuery) continue;
            string expected = value;
            // 画素数の項目は、縦横を入れ替えて保存しています。
            if (change.SwapsDimensions && query == "/ifd/{ushort=34665}/{ushort=40962}") expected = FlattenValue(original, ExifPixelHeightQuery) ?? value;
            if (change.SwapsDimensions && query == "/ifd/{ushort=34665}/{ushort=40963}") expected = FlattenValue(original, ExifPixelWidthQuery) ?? value;
            if (!after.TryGetValue(query, out var actual)) return $"{query} が失われます";
            if (actual != expected) return $"{query} の値が変わります";
        }
        return null;
    }

    private static string? FlattenValue(BitmapMetadata metadata, string query)
    {
        try { return metadata.ContainsQuery(query) ? DescribeMetadata(metadata.GetQuery(query)) : null; }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or COMException) { return null; }
    }

    /// <summary>入れ子のメタデータをたどり、各項目のクエリと値を文字列にします。</summary>
    private static Dictionary<string, string> FlattenMetadata(BitmapMetadata metadata, string prefix = "")
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string query in metadata)
        {
            object value;
            try { value = metadata.GetQuery(query); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException or COMException)
            {
                result[prefix + query] = "読み取れない値";
                continue;
            }
            if (value is BitmapMetadata child)
                foreach (var (childQuery, childValue) in FlattenMetadata(child, prefix + query)) result[childQuery] = childValue;
            else result[prefix + query] = DescribeMetadata(value);
        }
        return result;
    }

    private static string DescribeMetadata(object? value) => value switch
    {
        null => "",
        BitmapMetadataBlob blob => Convert.ToBase64String(blob.GetBlobValue()),
        Array array => string.Join(",", array.Cast<object>()),
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>
    /// PNM や Radiance HDR などは OpenCV で保存し直します。OpenCV はメタデータを書き出さないため、許可した場合だけ保存します。
    /// 画素はビット深度と透明度を保ったまま回転します。
    /// </summary>
    private static byte[] RotateWithOpenCv(byte[] data, string extension, ImageOrientation change, OrientationSaveOptions options,
        out OrientationSaveResult result)
    {
        if (!options.WithoutMetadata)
            throw new OrientationSaveSkippedException($"この形式はメタデータを保てないため、保存しませんでした。{EnableInSettings}");
        result = OrientationSaveResult.SavedWithoutMetadata;
        using var image = Cv2.ImDecode(data, ImreadModes.Unchanged);
        if (image.Empty()) throw new IOException("この画像を読み込めないため、保存できません。");
        using var rotated = new Mat();
        if (change.Mirrored) Cv2.Flip(image, rotated, FlipMode.Y);
        else image.CopyTo(rotated);
        if (change.QuarterTurns != 0)
            Cv2.Rotate(rotated, rotated, change.QuarterTurns switch
            {
                1 => RotateFlags.Rotate90Clockwise,
                2 => RotateFlags.Rotate180,
                _ => RotateFlags.Rotate90Counterclockwise,
            });
        // PXM は PNM の別名です。OpenCV は書き出すときの拡張子として PXM を受け付けないため、PNM として書き出します。
        string format = extension.Equals(".pxm", StringComparison.OrdinalIgnoreCase) ? ".pnm" : extension;
        try
        {
            if (Cv2.ImEncode(format, rotated, out var encoded)) return encoded;
        }
        catch (OpenCVException ex)
        {
            throw new IOException($"この形式では保存できません。 {ex.Message}", ex);
        }
        throw new IOException("この形式では保存できません。");
    }
}
