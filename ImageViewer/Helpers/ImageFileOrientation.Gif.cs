using ImageViewer.Models;
using System.Buffers.Binary;
using System.IO;

namespace ImageViewer.Helpers;

internal static partial class ImageFileOrientation
{
    private const int MaximumLzwCodes = 4096;

    /// <summary>
    /// GIF の各フレームのパレットの番号を並べ替えて保存し直します。色の数や画質は変わりません。
    /// フレームの表示時間、消去の方法、透明色、ループ回数、コメントなどの拡張ブロックは、そのまま引き継ぎます。
    /// </summary>
    internal static byte[] RotateGif(byte[] gif, ImageOrientation change, OrientationSaveOptions options, IProgress<string>? progress = null)
    {
        if (gif.Length < 13) throw InvalidGif();
        int canvasWidth = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(6));
        int canvasHeight = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(8));
        int position = 13 + ColorTableSize(gif[10]);
        if (position > gif.Length) throw InvalidGif();
        int frameCount = CountGifFrames(gif, position), frameNumber = 0;
        if (frameCount > 1 && !options.Animations) throw AnimationsDisabled();

        using var output = new MemoryStream(gif.Length);
        output.Write(gif, 0, 13);
        output.Write(gif, 13, position - 13);
        if (change.SwapsDimensions)
        {
            output.Position = 6;
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteUInt16LittleEndian(size, (ushort)canvasHeight);
            BinaryPrimitives.WriteUInt16LittleEndian(size[2..], (ushort)canvasWidth);
            output.Write(size);
            output.Position = output.Length;
        }
        while (true)
        {
            if (position >= gif.Length) throw InvalidGif();
            byte introducer = gif[position];
            if (introducer == 0x3B)
            {
                output.WriteByte(0x3B);
                return output.ToArray();
            }
            if (introducer == 0x21)
            {
                if (position + 2 > gif.Length) throw InvalidGif();
                // 文字を描く拡張ブロックは、位置を持つため回転できません。
                if (gif[position + 1] == 0x01) throw new NotSupportedException("文字を描くブロックを含む GIF は保存できません。");
                int end = SkipSubBlocks(gif, position + 2);
                output.Write(gif, position, end - position);
                position = end;
                continue;
            }
            if (introducer != 0x2C || position + 10 > gif.Length) throw InvalidGif();
            if (frameCount > 1) progress?.Report($"{++frameNumber:N0} / {frameCount:N0} フレーム");
            int left = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(position + 1));
            int top = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(position + 3));
            int width = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(position + 5));
            int height = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(position + 7));
            byte flags = gif[position + 9];
            if (width == 0 || height == 0 || left + width > canvasWidth || top + height > canvasHeight)
                throw new NotSupportedException("画面の範囲からはみ出すフレームを含む GIF は保存できません。");
            int tableEnd = position + 10 + ColorTableSize(flags);
            if (tableEnd >= gif.Length) throw InvalidGif();
            int minimumCodeSize = gif[tableEnd];
            int dataEnd = SkipSubBlocks(gif, tableEnd + 1);
            byte[] indices = DecodeLzw(ReadSubBlocks(gif, tableEnd + 1), minimumCodeSize, width * height);
            var pixels = new byte[height, width];
            bool interlaced = (flags & 0x40) != 0;
            int row = 0;
            foreach (int y in interlaced ? InterlacedRows(height) : Enumerable.Range(0, height))
                Buffer.BlockCopy(indices, row++ * width, pixels, y * width, width);
            var rotated = Transform(pixels, change);
            var rectangle = TransformRectangle(left, top, width, height, canvasWidth, canvasHeight, change);

            Span<byte> descriptor = stackalloc byte[10];
            descriptor[0] = 0x2C;
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[1..], (ushort)rectangle.X);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[3..], (ushort)rectangle.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[5..], (ushort)rectangle.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(descriptor[7..], (ushort)rectangle.Height);
            // 並べ替えた後の行は上から順に書くため、インターレースは解除します。
            descriptor[9] = (byte)(flags & ~0x40);
            output.Write(descriptor);
            output.Write(gif, position + 10, tableEnd - position - 10);
            output.WriteByte((byte)minimumCodeSize);
            byte[] flat = new byte[rotated.Length];
            Buffer.BlockCopy(rotated, 0, flat, 0, flat.Length);
            WriteSubBlocks(output, EncodeLzw(flat, minimumCodeSize));
            position = dataEnd;
        }
    }

    private static int CountGifFrames(byte[] gif, int position)
    {
        int frames = 0;
        while (position < gif.Length && gif[position] != 0x3B)
        {
            if (gif[position] == 0x21)
            {
                position = SkipSubBlocks(gif, position + 2);
                continue;
            }
            if (gif[position] != 0x2C || position + 10 > gif.Length) throw InvalidGif();
            frames++;
            int tableEnd = position + 10 + ColorTableSize(gif[position + 9]);
            position = SkipSubBlocks(gif, tableEnd + 1);
        }
        return frames;
    }

    private static int ColorTableSize(byte flags) => (flags & 0x80) != 0 ? 3 << ((flags & 0x07) + 1) : 0;

    private static IEnumerable<int> InterlacedRows(int height)
    {
        foreach (var (start, step) in new[] { (0, 8), (4, 8), (2, 4), (1, 2) })
            for (int y = start; y < height; y += step) yield return y;
    }

    private static int SkipSubBlocks(byte[] gif, int position)
    {
        while (true)
        {
            if (position >= gif.Length) throw InvalidGif();
            int length = gif[position];
            position += 1 + length;
            if (length == 0) return position;
        }
    }

    private static byte[] ReadSubBlocks(byte[] gif, int position)
    {
        using var data = new MemoryStream();
        while (true)
        {
            int length = gif[position];
            if (length == 0) return data.ToArray();
            data.Write(gif, position + 1, length);
            position += 1 + length;
        }
    }

    private static void WriteSubBlocks(Stream output, byte[] data)
    {
        for (int offset = 0; offset < data.Length; offset += 255)
        {
            int length = Math.Min(255, data.Length - offset);
            output.WriteByte((byte)length);
            output.Write(data, offset, length);
        }
        output.WriteByte(0);
    }

    /// <summary>GIF の LZW を展開します。画素が足りない場合は、途中で切れたデータとして扱います。</summary>
    internal static byte[] DecodeLzw(byte[] data, int minimumCodeSize, int pixelCount)
    {
        if (minimumCodeSize is < 2 or > 8) throw InvalidGif();
        int clear = 1 << minimumCodeSize, end = clear + 1;
        var prefix = new short[MaximumLzwCodes];
        var suffix = new byte[MaximumLzwCodes];
        var first = new byte[MaximumLzwCodes];
        var length = new short[MaximumLzwCodes];
        for (int code = 0; code < clear; code++)
        {
            suffix[code] = first[code] = (byte)code;
            length[code] = 1;
        }
        var output = new byte[pixelCount];
        int written = 0, codeSize = minimumCodeSize + 1, next = end + 1, previous = -1;
        int bits = 0, bitCount = 0, position = 0;
        while (written < pixelCount)
        {
            while (bitCount < codeSize && position < data.Length)
            {
                bits |= data[position++] << bitCount;
                bitCount += 8;
            }
            if (bitCount < codeSize) break;
            int code = bits & ((1 << codeSize) - 1);
            bits >>= codeSize;
            bitCount -= codeSize;
            if (code == clear)
            {
                codeSize = minimumCodeSize + 1;
                next = end + 1;
                previous = -1;
                continue;
            }
            if (code == end) break;
            int emit;
            if (previous < 0)
            {
                if (code >= clear) throw InvalidGif();
                emit = code;
            }
            else if (code < next)
            {
                emit = code;
                AddCode(previous, first[code]);
            }
            else if (code == next)
            {
                AddCode(previous, first[previous]);
                emit = code;
            }
            else throw InvalidGif();
            // 辞書の文字列は末尾からたどるため、後ろから書き込みます。
            int count = length[emit];
            int stop = Math.Min(written + count, pixelCount);
            for (int c = emit, i = written + count - 1; i >= written; c = prefix[c], i--)
                if (i < stop) output[i] = suffix[c];
            written = stop;
            previous = code;
        }
        if (written < pixelCount) throw new InvalidDataException("GIF の画像データが途中で切れているため、保存できません。");
        return output;

        void AddCode(int previousCode, byte firstByte)
        {
            if (next >= MaximumLzwCodes) return;
            prefix[next] = (short)previousCode;
            suffix[next] = firstByte;
            first[next] = first[previousCode];
            length[next] = (short)(length[previousCode] + 1);
            next++;
            if (next == 1 << codeSize && codeSize < 12) codeSize++;
        }
    }

    /// <summary>GIF の LZW で圧縮します。辞書が埋まったときはクリア符号を出して作り直します。</summary>
    internal static byte[] EncodeLzw(byte[] indices, int minimumCodeSize)
    {
        int clear = 1 << minimumCodeSize, end = clear + 1;
        int codeSize = minimumCodeSize + 1, next = end + 1;
        var dictionary = new Dictionary<int, int>();
        using var output = new MemoryStream(indices.Length / 2 + 16);
        int bits = 0, bitCount = 0;
        void Emit(int code)
        {
            bits |= code << bitCount;
            bitCount += codeSize;
            while (bitCount >= 8)
            {
                output.WriteByte((byte)bits);
                bits >>= 8;
                bitCount -= 8;
            }
        }

        Emit(clear);
        if (indices.Length == 0)
        {
            Emit(end);
            if (bitCount > 0) output.WriteByte((byte)bits);
            return output.ToArray();
        }
        int current = indices[0];
        for (int i = 1; i < indices.Length; i++)
        {
            byte value = indices[i];
            int key = (current << 8) | value;
            if (dictionary.TryGetValue(key, out int code))
            {
                current = code;
                continue;
            }
            Emit(current);
            if (next < MaximumLzwCodes)
            {
                dictionary[key] = next++;
                // 展開する側は 1 符号遅れて辞書に加えるため、次の符号を読む前に符号の幅を合わせます。
                if (next > 1 << codeSize && codeSize < 12) codeSize++;
            }
            else
            {
                Emit(clear);
                dictionary.Clear();
                codeSize = minimumCodeSize + 1;
                next = end + 1;
            }
            current = value;
        }
        Emit(current);
        Emit(end);
        if (bitCount > 0) output.WriteByte((byte)bits);
        return output.ToArray();
    }

    private static Exception InvalidGif() => new InvalidDataException("GIF のデータが不正なため、保存できません。");
}
