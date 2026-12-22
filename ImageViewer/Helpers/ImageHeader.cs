using System.Buffers.Binary;
using System.IO;

namespace ImageViewer.Helpers;

/// <summary>画素を展開せずに、画像のヘッダーから大きさと色の数だけを読みます。</summary>
/// <param name="Channels">展開した画素の色の数（透明度を含む）。</param>
/// <param name="BytesPerChannel">展開した画素の、1 色あたりのバイト数。</param>
internal sealed record ImageHeader(long Width, long Height, int Channels = 3, int BytesPerChannel = 1)
{
    /// <summary>
    /// 読み込みの途中で同時に使うメモリの、1 画素あたりのバイト数。8 bit の画像はデコーダーと表示用の 2 か所に、
    /// それより深い画像はデコーダー、8 bit に直した画素、表示用の 3 か所に持ちます。
    /// </summary>
    public long DecodingBytesPerPixel => Channels * (BytesPerChannel == 1 ? 2L : BytesPerChannel + 2L);

    /// <summary>画像の大きさと色の数。対応していない形式や、大きさを読み取れないデータでは null を返します。</summary>
    public static ImageHeader? Read(Stream stream)
    {
        Span<byte> head = stackalloc byte[32];
        stream.Position = 0;
        int length = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (length < head.Length) return null;
        try
        {
            if (head[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
                return new(BinaryPrimitives.ReadUInt32BigEndian(head[16..]), BinaryPrimitives.ReadUInt32BigEndian(head[20..]),
                    head[25] switch { 0 => 1, 4 or 6 => 4, _ => 3 }, head[24] == 16 ? 2 : 1);
            if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
                return new(BinaryPrimitives.ReadUInt16LittleEndian(head[6..]), BinaryPrimitives.ReadUInt16LittleEndian(head[8..]), 4);
            if (head.StartsWith("BM"u8))
                return BinaryPrimitives.ReadUInt32LittleEndian(head[14..]) == 12
                    ? new(BinaryPrimitives.ReadUInt16LittleEndian(head[18..]), BinaryPrimitives.ReadUInt16LittleEndian(head[20..]))
                    : new(Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(head[18..])), Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(head[22..])),
                        BinaryPrimitives.ReadUInt16LittleEndian(head[28..]) == 32 ? 4 : 3);
            if (head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return ReadWebP(head);
            if (head[0] == 0xFF && head[1] == 0xD8) return ReadJpeg(stream);
            if (head.StartsWith("II*\0"u8) || head.StartsWith("MM\0*"u8)) return ReadTiff(stream, head);
        }
        catch (EndOfStreamException) { }
        return null;
    }

    private static ImageHeader? ReadWebP(ReadOnlySpan<byte> head)
    {
        var chunk = head[12..16];
        if (chunk.SequenceEqual("VP8X"u8)) return new(ReadUInt24(head[24..]) + 1, ReadUInt24(head[27..]) + 1, 4);
        if (chunk.SequenceEqual("VP8L"u8))
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(head[21..]);
            return new((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1, 4);
        }
        if (chunk.SequenceEqual("VP8 "u8))
            return new(BinaryPrimitives.ReadUInt16LittleEndian(head[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(head[28..]) & 0x3FFF);
        return null;

        static long ReadUInt24(ReadOnlySpan<byte> data) => data[0] | (data[1] << 8) | (data[2] << 16);
    }

    private static ImageHeader? ReadJpeg(Stream stream)
    {
        stream.Position = 2;
        Span<byte> segment = stackalloc byte[7];
        while (true)
        {
            int marker = stream.ReadByte();
            if (marker != 0xFF) return null;
            while (marker == 0xFF) marker = stream.ReadByte(); // 詰め物の 0xFF を読み飛ばします。
            if (marker is -1 or 0xD9 or 0xDA) return null;
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) continue;
            stream.ReadExactly(segment[..2]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(segment);
            if (length < 2) return null;
            // フレームヘッダー（SOF0～SOF15。DHT・JPG・DAC を除く）に大きさがあります。
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                stream.ReadExactly(segment[..6]);
                return new(BinaryPrimitives.ReadUInt16BigEndian(segment[3..]), BinaryPrimitives.ReadUInt16BigEndian(segment[1..]), segment[5] == 1 ? 1 : 3);
            }
            stream.Position += length - 2;
        }
    }

    private static ImageHeader? ReadTiff(Stream stream, ReadOnlySpan<byte> head)
    {
        bool little = head[0] == 'I';
        stream.Position = Read32(head[4..], little);
        Span<byte> entry = stackalloc byte[12];
        stream.ReadExactly(entry[..2]);
        int count = Read16(entry, little);
        long width = 0, height = 0, bits = 1, bitsOffset = 0;
        int channels = 1;
        for (int i = 0; i < count; i++)
        {
            stream.ReadExactly(entry);
            int tag = Read16(entry, little);
            if (tag > 277) break; // 項目は番号の順に並んでいます。
            long value = Read16(entry[2..], little) == 3 ? Read16(entry[8..], little) : Read32(entry[8..], little);
            switch (tag)
            {
                case 256: width = value; break;
                case 257: height = value; break;
                // 色が 3 つ以上のときは、値そのものではなく、値のある場所が入っています。
                case 258 when Read32(entry[4..], little) > 2: bitsOffset = Read32(entry[8..], little); break;
                case 258: bits = value; break;
                case 262 when value == 3: channels = 3; break; // パレット
                case 277: channels = Math.Max(channels, (int)Math.Clamp(value, 1, 4)); break;
            }
        }
        if (bitsOffset > 0)
        {
            stream.Position = bitsOffset;
            stream.ReadExactly(entry[..2]);
            bits = Read16(entry, little);
        }
        return width > 0 && height > 0 ? new(width, height, channels, (int)Math.Clamp((bits + 7) / 8, 1, 8)) : null;

        static int Read16(ReadOnlySpan<byte> data, bool little) =>
            little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);
        static long Read32(ReadOnlySpan<byte> data, bool little) =>
            little ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);
    }
}
