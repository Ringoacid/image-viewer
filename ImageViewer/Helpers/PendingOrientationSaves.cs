using System.IO;

namespace ImageViewer.Helpers;

/// <summary>
/// ウィンドウを閉じた後も続いている、回転の保存。同じプロセスのほかのウィンドウを止めないよう背景で行い、
/// プロセスを終了する前にだけ待ちます。
/// </summary>
internal static class PendingOrientationSaves
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Task> Saves = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>背景で保存を続けるかどうか。プロセスの終了時に <see cref="WaitForExit"/> を呼ぶアプリだけがオンにします。</summary>
    internal static bool ContinueInBackground { get; set; }

    /// <param name="save">失敗しても例外を投げない処理。</param>
    internal static void Add(string path, Func<Task> save)
    {
        string key = Path.GetFullPath(path);
        lock (Sync)
        {
            // 同じ画像の保存が続いているときは、終わってから行います。
            Task previous = Saves.GetValueOrDefault(key, Task.CompletedTask);
            Task current = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                await save().ConfigureAwait(false);
            });
            Saves[key] = current;
            _ = current.ContinueWith(_ =>
            {
                lock (Sync)
                {
                    if (Saves.TryGetValue(key, out var latest) && ReferenceEquals(latest, current)) Saves.Remove(key);
                }
            }, TaskScheduler.Default);
        }
    }

    /// <summary>画像を開く前に、閉じたウィンドウによる同じ画像の保存が終わるのを待ちます。</summary>
    internal static Task WaitAsync(string path)
    {
        lock (Sync)
        {
            return Saves.Count == 0 ? Task.CompletedTask : Saves.GetValueOrDefault(Path.GetFullPath(path), Task.CompletedTask);
        }
    }

    /// <summary>続いている保存がすべて終わるまで待ちます。待たずに終了すると、保存の途中でプロセスが終わり、一時ファイルが残ります。</summary>
    internal static bool WaitForExit(TimeSpan timeout)
    {
        Task[] running;
        lock (Sync) running = [.. Saves.Values];
        try { return Task.WaitAll(running, timeout); }
        catch (AggregateException) { return true; }
    }
}
