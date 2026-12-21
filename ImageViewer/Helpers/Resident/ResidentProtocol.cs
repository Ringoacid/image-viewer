using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace ImageViewer.Helpers.Resident;

/// <summary>常駐しているプロセスへ渡す要求。</summary>
/// <param name="OpenWindow">ウィンドウを開くかどうか。常駐プロセスの有無の確認だけのときは false。</param>
/// <param name="Path">開く画像やフォルダーのフルパス。空のときは、画像を指定せずに開きます。</param>
internal sealed record ResidentRequest(bool OpenWindow, string Path);

/// <summary>
/// 常駐しているプロセスと、後から起動したプロセスの間の通信です。
/// 後から起動したプロセスは、WPF を読み込む前にこの経路で常駐側へパスを渡し、すぐに終了します。
/// </summary>
/// <remarks>
/// 常駐しているプロセスだけが名前付きミューテックスを持ちます。クライアントはまずミューテックスの有無だけを調べるため、
/// 常駐していないときの通常の起動には、ほとんど時間が加わりません。
/// </remarks>
internal static class ResidentProtocol
{
    /// <summary>常駐した状態で、ウィンドウを開かずに起動するための引数（Windows のサインイン時の自動起動で使います）。</summary>
    public const string ResidentSwitch = "--resident";

    private const int ConnectTimeoutMilliseconds = 1000;
    private const int ReplyTimeoutMilliseconds = 3000;

    /// <summary>検証では、実際に常駐しているプロセスへ要求を送らないよう、名前を差し替えます。</summary>
    internal static string? NameSuffixOverride { get; set; }

    // サインインしているユーザーとセッションごとに分けます。
    private static string Suffix => NameSuffixOverride ?? $"{Environment.UserName}.{GetSessionId()}";
    public static string MutexName => $@"Local\{AppEdition.ResidentNamePrefix}.Resident.{Suffix}";
    public static string PipeName => $"{AppEdition.ResidentNamePrefix}.Resident.{Suffix}";

    /// <summary>
    /// 常駐しているプロセスがあれば、画像のパスを渡して true を返します。
    /// 常駐しているプロセスがない場合や、渡せなかった場合は false を返すので、呼び出し側が通常どおり起動します。
    /// </summary>
    public static bool TryForward(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        ResidentRequest request;
        if (args.Length == 1 && args[0].Equals(ResidentSwitch, StringComparison.OrdinalIgnoreCase))
            request = new ResidentRequest(false, "");
        // 関連付けの変更など、ほかのスイッチは通常の起動処理に任せます。
        else if (args.Any(argument => argument.StartsWith("--", StringComparison.Ordinal))) return false;
        else
        {
            string path = "";
            // 相対パスは、起動した側の作業フォルダーを基準に解決します。
            try { if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])) path = Path.GetFullPath(args[0]); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
            request = new ResidentRequest(true, path);
        }

        if (!Mutex.TryOpenExisting(MutexName, out var existing)) return false;
        existing.Dispose();
        try
        {
            return ForwardAsync(request).Wait(ReplyTimeoutMilliseconds + ConnectTimeoutMilliseconds);
        }
        catch (Exception ex) when (ex is AggregateException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return false;
        }
    }

    private static async Task<bool> ForwardAsync(ResidentRequest request)
    {
        using var cancellation = new CancellationTokenSource(ReplyTimeoutMilliseconds + ConnectTimeoutMilliseconds);
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(ConnectTimeoutMilliseconds, cancellation.Token);

        // 常駐側が前面に出られるよう、前面の権利を持つこちらから、常駐側のプロセスへ許可を渡します。
        var processId = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(processId, cancellation.Token);
        AllowSetForegroundWindow(BitConverter.ToInt32(processId));

        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(request.OpenWindow);
            writer.Write(request.Path);
        }
        await pipe.WriteAsync(buffer.ToArray(), cancellation.Token);
        await pipe.FlushAsync(cancellation.Token);

        var acknowledgement = new byte[1];
        await pipe.ReadExactlyAsync(acknowledgement, cancellation.Token);
        return acknowledgement[0] == 1;
    }

    /// <summary>常駐側の受付。接続のたびに要求を読み、受け取ったことを返してから <paramref name="onRequest"/> を呼びます。</summary>
    public sealed class Server : IDisposable
    {
        private readonly CancellationTokenSource cancellation = new();
        private readonly Action<ResidentRequest> onRequest;
        private Task? loop;

        public Server(Action<ResidentRequest> onRequest) => this.onRequest = onRequest;

        public void Start() => loop = Task.Run(() => AcceptLoopAsync(cancellation.Token));

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(token);
                }
                catch (OperationCanceledException)
                {
                    pipe?.Dispose();
                    return;
                }
                catch (IOException)
                {
                    pipe?.Dispose();
                    await Task.Delay(200, CancellationToken.None);
                    continue;
                }
                var connected = pipe;
                _ = Task.Run(() => HandleAsync(connected, token), CancellationToken.None);
            }
        }

        private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken token)
        {
            ResidentRequest request;
            try
            {
                using (pipe)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(ReplyTimeoutMilliseconds);
                    await pipe.WriteAsync(BitConverter.GetBytes(Environment.ProcessId), timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                    request = await ReadRequestAsync(pipe, timeout.Token);
                    await pipe.WriteAsync(new byte[] { 1 }, timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or EndOfStreamException or ObjectDisposedException)
            {
                return;
            }
            onRequest(request);
        }

        private static async Task<ResidentRequest> ReadRequestAsync(Stream stream, CancellationToken token)
        {
            // BinaryReader は同期で読むため、必要な長さだけ先に読み出します（真偽値 1 バイト＋文字列）。
            var head = new byte[1];
            await stream.ReadExactlyAsync(head, token);
            // 文字列の長さは 7 ビットごとの可変長整数です。
            int length = 0, shift = 0;
            var one = new byte[1];
            while (true)
            {
                await stream.ReadExactlyAsync(one, token);
                length |= (one[0] & 0x7F) << shift;
                if ((one[0] & 0x80) == 0) break;
                shift += 7;
                if (shift > 28) throw new IOException("パスの長さが正しくありません。");
            }
            if (length is < 0 or > 32768) throw new IOException("パスが長すぎます。");
            var text = new byte[length];
            await stream.ReadExactlyAsync(text, token);
            return new ResidentRequest(head[0] != 0, Encoding.UTF8.GetString(text));
        }

        public void Dispose()
        {
            cancellation.Cancel();
            try { loop?.Wait(1000); }
            catch (AggregateException) { }
            cancellation.Dispose();
        }
    }

    private static int GetSessionId() => ProcessIdToSessionId((uint)Environment.ProcessId, out uint session) ? (int)session : 0;

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
