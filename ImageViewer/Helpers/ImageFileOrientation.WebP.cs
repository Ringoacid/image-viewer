using ImageViewer.Models;
using SkiaSharp;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ImageViewer.Helpers;

internal static partial class ImageFileOrientation
{
    // 非可逆圧縮の WebP を保存し直すときの品質。
    internal const int LossyWebPQuality = 90;
    // 可逆圧縮での圧縮の手間（0～100）。大きいほど小さくなり、時間がかかります。
    private const int LosslessWebPEffort = 75;

    private readonly record struct RiffChunk(string Type, int Start, int Length)
    {
        public int DataStart => Start + 8;
        public int End => Start + 8 + Length + (Length & 1);
    }

    /// <summary>
    /// WebP の画素を回転して保存し直します。ICC プロファイル、EXIF、XMP、ループ回数、各フレームの表示時間は引き継ぎます。
    /// 可逆圧縮の画像は画素を劣化なしで保存し、非可逆圧縮の画像は許可した場合だけ保存し直します。
    /// アニメーションは各フレームをキャンバス全体に合成してから回転するため、ファイルが大きくなることがあります。
    /// </summary>
    internal static ReadOnlyMemory<byte> RotateWebP(byte[] webp, ImageOrientation change, OrientationSaveOptions options, IProgress<string>? progress = null)
    {
        var chunks = ReadRiffChunks(webp);
        bool animated = chunks.Any(chunk => chunk.Type is "ANIM" or "ANMF");
        bool lossy = chunks.Any(chunk => chunk.Type == "VP8 ")
            || chunks.Where(chunk => chunk.Type == "ANMF").Any(frame => ReadRiffChunks(webp, frame.DataStart + 16, frame.DataStart + frame.Length)
                .Any(inner => inner.Type == "VP8 "));
        if (animated && !options.Animations) throw AnimationsDisabled();
        if (lossy && !options.LossyWebP)
            throw new OrientationSaveSkippedException($"非可逆圧縮の WebP は保存し直すと画質が落ちるため、保存しませんでした。{EnableInSettings}");

        var vp8x = chunks.FirstOrDefault(chunk => chunk.Type == "VP8X");
        bool hadAlpha = vp8x.Type is not null && (webp[vp8x.DataStart] & 0x10) != 0;
        // 画像データと拡張の見出し以外のチャンク（ICC、EXIF、XMP、未知のチャンク）は、元の順序で引き継ぎます。
        var profile = chunks.Where(chunk => chunk.Type == "ICCP").ToList();
        var trailing = chunks.Where(chunk => chunk.Type is not ("VP8X" or "ICCP" or "ANIM" or "ANMF" or "VP8 " or "VP8L" or "ALPH")).ToList();

        // 元のデータを Skia へ複製せずに渡し、1 フレームずつ合成・回転・圧縮して書き出します。
        // 合成したフレームは保持しないため、長いアニメーションでもメモリーは元と保存後のファイルの大きさ程度です。
        var pinned = GCHandle.Alloc(webp, GCHandleType.Pinned);
        try
        {
            using var data = SKData.Create(pinned.AddrOfPinnedObject(), webp.Length, (_, _) => { })
                ?? throw new IOException("WebP の作業用メモリを確保できませんでした。");
            using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("WebP のデータが不正なため、保存できません。");
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            bool swap = change.SwapsDimensions;
            int width = swap ? info.Height : info.Width, height = swap ? info.Width : info.Height;
            using var canvas = new SKBitmap(info);
            if (canvas.GetPixels() == IntPtr.Zero) throw new IOException("WebP の作業用メモリを確保できませんでした。");
            using var work = new WebPFrameWork(info.Width, info.Height, change);

            // 保存後は元より少し大きくなることが多いため、途中で領域を広げ直さないよう余裕を持たせます。
            var output = new MemoryStream(checked(webp.Length + webp.Length / 4 + 1024 * 1024));
            output.Write("RIFF\0\0\0\0WEBP"u8);
            bool hasAlpha = hadAlpha;
            int flagsPosition;
            if (!animated)
            {
                DecodeFrame(codec, info, canvas, 0, -1);
                var image = EncodeWebPFrame(canvas, work, change, lossless: !lossy, webp: out var encoded);
                hasAlpha |= image.Any(chunk => chunk.Type == "ALPH");
                bool extended = vp8x.Type is not null || image.Any(chunk => chunk.Type == "ALPH");
                if (!extended && profile.Count == 0 && trailing.Count == 0) return encoded;
                flagsPosition = WriteVp8x(output, width, height, animated: false);
                foreach (var chunk in profile) CopyRiffChunk(output, webp, chunk);
                foreach (var chunk in image) CopyRiffChunk(output, encoded, chunk);
            }
            else
            {
                var frames = chunks.Where(chunk => chunk.Type == "ANMF").ToList();
                if (frames.Count != codec.FrameCount) throw new InvalidDataException("WebP のフレームの数が一致しないため、保存できません。");
                var animation = chunks.FirstOrDefault(chunk => chunk.Type == "ANIM");
                flagsPosition = WriteVp8x(output, width, height, animated: true);
                foreach (var chunk in profile) CopyRiffChunk(output, webp, chunk);
                if (animation.Type is not null) CopyRiffChunk(output, webp, animation);
                for (int index = 0; index < frames.Count; index++)
                {
                    progress?.Report($"{index + 1:N0} / {frames.Count:N0} フレーム");
                    // 前のフレームまでの合成結果に重ねます。Skia が各フレームの消去とブレンドを適用します。
                    DecodeFrame(codec, info, canvas, index, index == 0 ? -1 : index - 1);
                    var image = EncodeWebPFrame(canvas, work, change, lossless: !lossy, webp: out var encoded);
                    hasAlpha |= image.Any(chunk => chunk.Type == "ALPH");
                    // キャンバス全体のフレームで、前の表示を消さずに置き換えます（ブレンドなし）。表示時間は元のフレームのものです。
                    byte[] header = new byte[16];
                    Write24(header, 6, width - 1);
                    Write24(header, 9, height - 1);
                    webp.AsSpan(frames[index].DataStart + 12, 3).CopyTo(header.AsSpan(12, 3));
                    header[15] = 0x02;
                    int length = header.Length + image.Sum(chunk => 8 + chunk.Length + (chunk.Length & 1));
                    WriteRiffChunkHeader(output, "ANMF", length);
                    output.Write(header);
                    foreach (var chunk in image) CopyRiffChunk(output, encoded, chunk);
                }
            }
            foreach (var chunk in trailing) CopyRiffChunk(output, webp, chunk);

            // 透明度の有無は、すべてのフレームを圧縮した後に分かるため、最後に書き込みます。
            byte[] buffer = output.GetBuffer();
            buffer[flagsPosition] = (byte)((profile.Count > 0 ? 0x20 : 0) | (hasAlpha ? 0x10 : 0)
                | (trailing.Any(chunk => chunk.Type == "EXIF") ? 0x08 : 0)
                | (trailing.Any(chunk => chunk.Type == "XMP ") ? 0x04 : 0)
                | (animated ? 0x02 : 0));
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4), (uint)(output.Length - 8));
            return new ReadOnlyMemory<byte>(buffer, 0, (int)output.Length);
        }
        finally { pinned.Free(); }
    }

    private static void DecodeFrame(SKCodec codec, SKImageInfo info, SKBitmap canvas, int index, int prior)
    {
        if (prior < 0) canvas.Erase(SKColors.Transparent);
        var result = codec.GetPixels(info, canvas.GetPixels(), canvas.RowBytes, new SKCodecOptions(index, prior));
        if (result != SKCodecResult.Success)
            throw new InvalidDataException($"WebP の {index + 1} フレーム目を読み込めないため、保存できません。 {result}");
    }

    /// <summary>合成済みのキャンバスを回転して 1 枚の WebP にし、その画像データのチャンク（ALPH、VP8、VP8L）を返します。</summary>
    /// <summary>フレームの回転に使う作業領域。全フレームで同じものを使い、フレームごとに大きな配列を確保しません。</summary>
    private sealed class WebPFrameWork : IDisposable
    {
        public WebPFrameWork(int width, int height, ImageOrientation change)
        {
            bool swap = change.SwapsDimensions;
            Flat = new int[width * height];
            Source = new int[height, width];
            Rotated = new int[swap ? width : height, swap ? height : width];
            Target = new SKBitmap(new SKImageInfo(Rotated.GetLength(1), Rotated.GetLength(0), SKColorType.Bgra8888, SKAlphaType.Unpremul));
            if (Target.GetPixels() == IntPtr.Zero) throw new IOException("WebP の作業用メモリを確保できませんでした。");
        }

        public int[] Flat { get; }
        public int[,] Source { get; }
        public int[,] Rotated { get; }
        public SKBitmap Target { get; }

        public void Dispose() => Target.Dispose();
    }

    private static List<RiffChunk> EncodeWebPFrame(SKBitmap canvas, WebPFrameWork work, ImageOrientation change, bool lossless, out byte[] webp)
    {
        var pixels = work.Flat;
        Marshal.Copy(canvas.GetPixels(), pixels, 0, pixels.Length);
        Buffer.BlockCopy(pixels, 0, work.Source, 0, pixels.Length * 4);
        TransformInto(work.Source, work.Rotated, change);
        Buffer.BlockCopy(work.Rotated, 0, pixels, 0, pixels.Length * 4);
        Marshal.Copy(pixels, 0, work.Target.GetPixels(), pixels.Length);
        using var pixmap = work.Target.PeekPixels();
        using var encoded = pixmap.Encode(new SKWebpEncoderOptions(
            lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy,
            lossless ? LosslessWebPEffort : LossyWebPQuality)) ?? throw new IOException("WebP を保存できませんでした。");
        webp = encoded.ToArray();
        return ReadRiffChunks(webp).Where(chunk => chunk.Type is "ALPH" or "VP8 " or "VP8L").ToList();
    }

    /// <summary>拡張形式の見出しを書き、後から書き込むフラグの位置を返します。</summary>
    private static int WriteVp8x(MemoryStream output, int width, int height, bool animated)
    {
        byte[] data = new byte[10];
        data[0] = (byte)(animated ? 0x02 : 0);
        Write24(data, 4, width - 1);
        Write24(data, 7, height - 1);
        WriteRiffChunkHeader(output, "VP8X", data.Length);
        int flags = (int)output.Position;
        output.Write(data);
        return flags;
    }

    /// <summary>チャンクを写します。ファイルの末尾で埋め草のバイトが省かれていても、偶数の長さに揃えます。</summary>
    private static void CopyRiffChunk(Stream output, byte[] source, RiffChunk chunk)
    {
        output.Write(source, chunk.Start, 8 + chunk.Length);
        if ((chunk.Length & 1) != 0) output.WriteByte(0);
    }

    private static void WriteRiffChunkHeader(Stream output, string type, int length)
    {
        Span<byte> header = stackalloc byte[8];
        Encoding.ASCII.GetBytes(type, header);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)length);
        output.Write(header);
    }

    private static void Write24(byte[] destination, int offset, int value)
    {
        destination[offset] = (byte)value;
        destination[offset + 1] = (byte)(value >> 8);
        destination[offset + 2] = (byte)(value >> 16);
    }

    private static List<RiffChunk> ReadRiffChunks(byte[] webp) => ReadRiffChunks(webp, 12, webp.Length);

    private static List<RiffChunk> ReadRiffChunks(byte[] webp, int start, int end)
    {
        var chunks = new List<RiffChunk>();
        for (int position = start; position + 8 <= end;)
        {
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(webp.AsSpan(position + 4));
            if (length > int.MaxValue || position + 8L + length > end) throw new InvalidDataException("WebP のデータが途中で切れているため、保存できません。");
            var chunk = new RiffChunk(Encoding.ASCII.GetString(webp, position, 4), position, (int)length);
            chunks.Add(chunk);
            position = Math.Min(chunk.End, end);
        }
        return chunks;
    }
}
