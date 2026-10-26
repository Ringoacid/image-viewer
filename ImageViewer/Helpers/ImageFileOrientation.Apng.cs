using ImageViewer.Models;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ImageViewer.Helpers;

internal static partial class ImageFileOrientation
{
    private static byte[] RotatePngOrApng(byte[] png, ImageOrientation change, OrientationSaveOptions options, IProgress<string>? progress)
    {
        if (!ReadPngChunks(png).Any(chunk => chunk.Type == "acTL")) return RotatePng(png, change);
        if (!options.Animations) throw AnimationsDisabled();
        return RotateApng(png, change, progress);
    }

    /// <summary>
    /// アニメーション PNG の全フレームの画素を並べ替えて保存し直します。パレット、ビット深度、透明色は変わりません。
    /// フレームの表示時間、消去と重ね方、補助チャンクは引き継ぎ、シーケンス番号は付け直します。
    /// </summary>
    internal static byte[] RotateApng(byte[] png, ImageOrientation change, IProgress<string>? progress = null)
    {
        var chunks = ReadPngChunks(png);
        var header = png.AsSpan(chunks[0].DataStart, 13);
        int canvasWidth = (int)BinaryPrimitives.ReadUInt32BigEndian(header);
        int canvasHeight = (int)BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        int bitDepth = header[8], colorType = header[9];
        if (header[12] != 0) throw new NotSupportedException("インターレースのアニメーション PNG は保存できません。");
        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw InvalidPng() };
        int bitsPerPixel = channels * bitDepth;
        if (bitsPerPixel is 0 or > 64) throw InvalidPng();

        using var output = new MemoryStream(png.Length);
        output.Write(PngSignature);
        uint sequence = 0;
        int frameWidth = canvasWidth, frameHeight = canvasHeight;
        int frameCount = chunks.Count(chunk => chunk.Type == "fcTL"), frameNumber = 0;
        for (int index = 0; index < chunks.Count; index++)
        {
            var chunk = chunks[index];
            switch (chunk.Type)
            {
                case "IHDR":
                {
                    byte[] data = header.ToArray();
                    if (change.SwapsDimensions)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(data, (uint)canvasHeight);
                        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), (uint)canvasWidth);
                    }
                    WritePngChunk(output, "IHDR", data);
                    break;
                }
                case "fcTL":
                {
                    if (chunk.DataLength != 26) throw InvalidPng();
                    progress?.Report($"{++frameNumber:N0} / {frameCount:N0} フレーム");
                    byte[] data = png.AsSpan(chunk.DataStart, 26).ToArray();
                    frameWidth = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
                    frameHeight = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8));
                    int x = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12));
                    int y = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16));
                    if (frameWidth <= 0 || frameHeight <= 0 || (long)x + frameWidth > canvasWidth || (long)y + frameHeight > canvasHeight)
                        throw new NotSupportedException("画面の範囲からはみ出すフレームを含むアニメーション PNG は保存できません。");
                    var rectangle = TransformRectangle(x, y, frameWidth, frameHeight, canvasWidth, canvasHeight, change);
                    BinaryPrimitives.WriteUInt32BigEndian(data, sequence++);
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), (uint)rectangle.Width);
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), (uint)rectangle.Height);
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(12), (uint)rectangle.X);
                    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), (uint)rectangle.Y);
                    WritePngChunk(output, "fcTL", data);
                    break;
                }
                case "IDAT":
                case "fdAT":
                {
                    // 同じ種類のチャンクが続く間は、1 つのフレームの圧縮データです。
                    bool isDefault = chunk.Type == "IDAT";
                    using var compressed = new MemoryStream();
                    int last = index;
                    for (; last < chunks.Count && chunks[last].Type == chunk.Type; last++)
                    {
                        int skip = isDefault ? 0 : 4;
                        if (chunks[last].DataLength < skip) throw InvalidPng();
                        compressed.Write(png, chunks[last].DataStart + skip, chunks[last].DataLength - skip);
                    }
                    index = last - 1;
                    // 既定の画像は、アニメーションに含まれない場合もキャンバス全体の大きさです。
                    int width = isDefault ? canvasWidth : frameWidth, height = isDefault ? canvasHeight : frameHeight;
                    byte[] rotated = RotatePngImageData(compressed.ToArray(), width, height, bitsPerPixel, change);
                    if (isDefault) WritePngChunk(output, "IDAT", rotated);
                    else
                    {
                        byte[] data = new byte[rotated.Length + 4];
                        BinaryPrimitives.WriteUInt32BigEndian(data, sequence++);
                        rotated.CopyTo(data, 4);
                        WritePngChunk(output, "fdAT", data);
                    }
                    break;
                }
                default:
                    WriteOriginalChunk(output, png, chunk, change);
                    break;
            }
        }
        return output.ToArray();
    }

    /// <summary>zlib で圧縮されたフィルター済みの行を展開し、画素を並べ替えて、もう一度フィルターをかけて圧縮します。</summary>
    private static byte[] RotatePngImageData(byte[] compressed, int width, int height, int bitsPerPixel, ImageOrientation change)
    {
        int rowBytes = (width * bitsPerPixel + 7) / 8;
        int filterBytes = Math.Max(1, bitsPerPixel / 8);
        byte[] raw = new byte[checked(height * (rowBytes + 1))];
        using (var input = new ZLibStream(new MemoryStream(compressed, writable: false), CompressionMode.Decompress))
        {
            try { input.ReadExactly(raw); }
            catch (EndOfStreamException) { throw new InvalidDataException("アニメーション PNG の画像データが途中で切れているため、保存できません。"); }
        }

        var pixels = new ulong[height, width];
        byte[] previous = new byte[rowBytes], current = new byte[rowBytes];
        for (int y = 0; y < height; y++)
        {
            Unfilter(raw[y * (rowBytes + 1)], raw.AsSpan(y * (rowBytes + 1) + 1, rowBytes), previous, current, filterBytes);
            for (int x = 0; x < width; x++) pixels[y, x] = ReadPixel(current, x, bitsPerPixel);
            (previous, current) = (current, previous);
        }

        var rotated = Transform(pixels, change);
        int newHeight = rotated.GetLength(0), newWidth = rotated.GetLength(1);
        int newRowBytes = (newWidth * bitsPerPixel + 7) / 8;
        using var filtered = new MemoryStream(newHeight * (newRowBytes + 1));
        byte[] above = new byte[newRowBytes], row = new byte[newRowBytes], candidate = new byte[newRowBytes], best = new byte[newRowBytes];
        for (int y = 0; y < newHeight; y++)
        {
            Array.Clear(row);
            for (int x = 0; x < newWidth; x++) WritePixel(row, x, bitsPerPixel, rotated[y, x]);
            // 8 ビット以上の画素では、差分の絶対値の合計が最も小さいフィルターを選びます（libpng と同じ考え方）。
            int bestFilter = 0;
            long bestScore = long.MaxValue;
            for (int filter = 0; filter <= (bitsPerPixel >= 8 ? 4 : 0); filter++)
            {
                Filter(filter, row, above, candidate, filterBytes);
                long score = 0;
                foreach (byte value in candidate) score += value < 128 ? value : 256 - value;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestFilter = filter;
                    candidate.CopyTo(best, 0);
                }
            }
            filtered.WriteByte((byte)bestFilter);
            filtered.Write(best);
            (above, row) = (row, above);
        }
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true)) zlib.Write(filtered.GetBuffer(), 0, (int)filtered.Length);
        return output.ToArray();
    }

    private static ulong ReadPixel(byte[] row, int x, int bitsPerPixel)
    {
        if (bitsPerPixel < 8)
        {
            int bit = x * bitsPerPixel;
            return (ulong)((row[bit / 8] >> (8 - bitsPerPixel - bit % 8)) & ((1 << bitsPerPixel) - 1));
        }
        ulong value = 0;
        for (int i = 0, offset = x * (bitsPerPixel / 8); i < bitsPerPixel / 8; i++) value = (value << 8) | row[offset + i];
        return value;
    }

    private static void WritePixel(byte[] row, int x, int bitsPerPixel, ulong value)
    {
        if (bitsPerPixel < 8)
        {
            int bit = x * bitsPerPixel;
            row[bit / 8] |= (byte)(value << (8 - bitsPerPixel - bit % 8));
            return;
        }
        int bytes = bitsPerPixel / 8;
        for (int i = bytes - 1, offset = x * bytes; i >= 0; i--, value >>= 8) row[offset + i] = (byte)value;
    }

    private static void Unfilter(byte filter, ReadOnlySpan<byte> source, byte[] above, byte[] result, int bpp)
    {
        for (int i = 0; i < source.Length; i++)
        {
            int left = i >= bpp ? result[i - bpp] : 0, up = above[i], upperLeft = i >= bpp ? above[i - bpp] : 0;
            result[i] = (byte)(source[i] + filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => Paeth(left, up, upperLeft),
                _ => throw InvalidPng(),
            });
        }
    }

    private static void Filter(int filter, byte[] row, byte[] above, byte[] result, int bpp)
    {
        for (int i = 0; i < row.Length; i++)
        {
            int left = i >= bpp ? row[i - bpp] : 0, up = above[i], upperLeft = i >= bpp ? above[i - bpp] : 0;
            result[i] = (byte)(row[i] - filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                _ => Paeth(left, up, upperLeft),
            });
        }
    }

    private static int Paeth(int left, int up, int upperLeft)
    {
        int estimate = left + up - upperLeft;
        int toLeft = Math.Abs(estimate - left), toUp = Math.Abs(estimate - up), toUpperLeft = Math.Abs(estimate - upperLeft);
        return toLeft <= toUp && toLeft <= toUpperLeft ? left : toUp <= toUpperLeft ? up : upperLeft;
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(field, (uint)data.Length);
        output.Write(field);
        byte[] name = Encoding.ASCII.GetBytes(type);
        output.Write(name);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(field, Crc32(name, data));
        output.Write(field);
    }

    private static Exception InvalidPng() => new InvalidDataException("PNG のデータが不正なため、保存できません。");
}
