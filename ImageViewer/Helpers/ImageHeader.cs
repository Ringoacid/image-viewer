using System.Buffers.Binary;
using System.IO;

namespace ImageViewer.Helpers;

/// <summary>画素を展開せずに、画像のヘッダーから大きさだけを読みます。</summary>
internal static class ImageHeader
{
    /// <summary>画像の幅と高さ。対応していない形式や、大きさを読み取れないデータでは null を返します。</summary>
    public static (long Width, long Height)? ReadSize(Stream stream)
    {
        Span<byte> head = stackalloc byte[32];
        stream.Position = 0;
        int length = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        if (length < head.Length) return null;
        try
        {
            if (head[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
                return (BinaryPrimitives.ReadUInt32BigEndian(head[16..]), BinaryPrimitives.ReadUInt32BigEndian(head[20..]));
            if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
                return (BinaryPrimitives.ReadUInt16LittleEndian(head[6..]), BinaryPrimitives.ReadUInt16LittleEndian(head[8..]));
            if (head.StartsWith("BM"u8))
                return BinaryPrimitives.ReadUInt32LittleEndian(head[14..]) == 12
                    ? (BinaryPrimitives.ReadUInt16LittleEndian(head[18..]), BinaryPrimitives.ReadUInt16LittleEndian(head[20..]))
                    : (Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(head[18..])), Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(head[22..])));
            if (head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return ReadWebP(head);
            if (head[0] == 0xFF && head[1] == 0xD8) return ReadJpeg(stream);
            if (head.StartsWith("II*\0"u8) || head.StartsWith("MM\0*"u8)) return ReadTiff(stream, head);
        }
        catch (EndOfStreamException) { }
        return null;
    }

    private static (long, long)? ReadWebP(ReadOnlySpan<byte> head)
    {
        var chunk = head[12..16];
        if (chunk.SequenceEqual("VP8X"u8)) return (ReadUInt24(head[24..]) + 1, ReadUInt24(head[27..]) + 1);
        if (chunk.SequenceEqual("VP8L"u8))
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(head[21..]);
            return ((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1);
        }
        if (chunk.SequenceEqual("VP8 "u8))
            return (BinaryPrimitives.ReadUInt16LittleEndian(head[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(head[28..]) & 0x3FFF);
        return null;

        static long ReadUInt24(ReadOnlySpan<byte> data) => data[0] | (data[1] << 8) | (data[2] << 16);
    }

    private static (long, long)? ReadJpeg(Stream stream)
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
                stream.ReadExactly(segment[..5]);
                return (BinaryPrimitives.ReadUInt16BigEndian(segment[3..]), BinaryPrimitives.ReadUInt16BigEndian(segment[1..]));
            }
            stream.Position += length - 2;
        }
    }

    private static (long, long)? ReadTiff(Stream stream, ReadOnlySpan<byte> head)
    {
        bool little = head[0] == 'I';
        stream.Position = Read32(head[4..], little);
        Span<byte> entry = stackalloc byte[12];
        stream.ReadExactly(entry[..2]);
        int count = Read16(entry, little);
        long width = 0, height = 0;
        for (int i = 0; i < count && (width == 0 || height == 0); i++)
        {
            stream.ReadExactly(entry);
            int tag = Read16(entry, little);
            if (tag is not (256 or 257)) continue;
            long value = Read16(entry[2..], little) == 3 ? Read16(entry[8..], little) : Read32(entry[8..], little);
            if (tag == 256) width = value;
            else height = value;
        }
        return width > 0 && height > 0 ? (width, height) : null;

        static int Read16(ReadOnlySpan<byte> data, bool little) =>
            little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);
        static long Read32(ReadOnlySpan<byte> data, bool little) =>
            little ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);
    }
}
