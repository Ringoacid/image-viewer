using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace ImageViewer.Helpers.Ocr;

/// <summary>
/// HTTP の Range 要求で、リモートのファイルを読み取り専用のシーク可能なストリームとして扱います。
/// ZipArchive に渡し、目次と必要なエントリーの範囲だけを取得するために使います。
/// </summary>
internal sealed class HttpRangeStream : Stream
{
    // ZIP の目次は小さな読み取りを繰り返すため、まとめて取得して要求の回数を抑えます。
    private const int BlockSize = 1024 * 1024;

    private readonly HttpClient http;
    private readonly Uri uri;
    private readonly Action<long>? onBytes;
    private readonly CancellationToken cancellationToken;
    private readonly long length;
    private byte[] buffer = [];
    private long bufferStart;
    private long position;
    private long downloadedBytes;

    public HttpRangeStream(HttpClient http, Uri uri, Action<long>? onBytes, CancellationToken cancellationToken)
    {
        this.http = http;
        this.uri = uri;
        this.onBytes = onBytes;
        this.cancellationToken = cancellationToken;
        // 先頭 1 バイトを要求し、Range 要求に対応していることと全体のサイズを確認します。
        using var response = SendRange(0, 0);
        length = response.Content.Headers.ContentRange?.Length
            ?? throw new NotSupportedException("取得元が全体のサイズを返しませんでした。");
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] destination, int offset, int count) => Read(destination.AsSpan(offset, count));

    public override int Read(Span<byte> destination)
    {
        if (destination.IsEmpty || position >= length) return 0;
        if (position < bufferStart || position >= bufferStart + buffer.Length)
            Fill(position, Math.Max(destination.Length, BlockSize));
        int offset = (int)(position - bufferStart);
        int count = Math.Min(destination.Length, buffer.Length - offset);
        buffer.AsSpan(offset, count).CopyTo(destination);
        position += count;
        return count;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            SeekOrigin.End => length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (target < 0) throw new IOException("ストリームの先頭より前には移動できません。");
        position = target;
        return position;
    }

    private void Fill(long start, int count)
    {
        long end = Math.Min(length, start + count) - 1;
        using var response = SendRange(start, end);
        using var content = response.Content.ReadAsStream(cancellationToken);
        var data = new byte[end - start + 1];
        content.ReadExactly(data);
        buffer = data;
        bufferStart = start;
        downloadedBytes += data.Length;
        onBytes?.Invoke(downloadedBytes);
    }

    private HttpResponseMessage SendRange(long start, long end)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(start, end);
        var response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            response.EnsureSuccessStatusCode();
            // 全体が返ってきた場合は、数百 MB を読み込まずに中止します。
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != start)
                throw new NotSupportedException("取得元が部分的なダウンロードに対応していません。");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] source, int offset, int count) => throw new NotSupportedException();
}
