using ImageViewer.Models;
using System.IO;

namespace ImageViewer.Helpers;

/// <summary>
/// 起動時に渡された画像を、WPF とウィンドウの準備と並行して読み込みます。
/// 常駐していないときの起動では、WPF の準備と画像のデコードがそれぞれ数百ミリ秒かかるため、順に行うより早く表示できます。
/// 常駐中も、パスを受け取った時点で始め、ウィンドウを作る間に読み込みます。
/// 最初に画像を開くときに一度だけ使い、別の画像を開いた場合や、読み込みの後にファイルが変わった場合は捨てます。
/// </summary>
internal static class StartupImageDecode
{
    private static readonly object Sync = new();
    private static Pending? pending;

    /// <summary>
    /// Program.Main と、常駐中にパスを受け取ったときに呼びます。画像ファイルのパスが渡されたときだけ、背景で読み込みを始めます。
    /// 同じ画像の読み込みがすでにあればそれを使い、別の画像の読み込みは手放します。
    /// </summary>
    internal static void Start(string[] args, ViewerSettingsStore? settingsStore = null)
    {
        if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal)) return;
        string path;
        try { path = Path.GetFullPath(args[0]); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        if (!DirectoryImageCatalog.IsSupported(path)) return;
        Pending? replaced;
        lock (Sync)
        {
            if (pending is not null && string.Equals(pending.Path, path, StringComparison.OrdinalIgnoreCase)) return;
            replaced = pending;
            var entry = new Pending(path, settingsStore ?? new ViewerSettingsStore());
            entry.Work = Task.Run(() => Decode(entry));
            pending = entry;
        }
        if (replaced is not null) Release(replaced);
    }

    private static void Release(Pending entry)
        => _ = entry.Work.ContinueWith(task => task.Result?.Image.Dispose(), TaskScheduler.Default);

    /// <summary>
    /// 先に読み込んだ画像を受け取ります。使えないときは null を返し、呼び出し側が通常どおり読み込みます。
    /// 最初の呼び出しで、使わなかった画像も手放します。
    /// </summary>
    internal static async Task<DecodedViewerImage?> TakeAsync(string path, bool decodeAnimation)
    {
        Pending? entry;
        lock (Sync)
        {
            entry = pending;
            pending = null;
        }
        if (entry is null) return null;
        if (!string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase))
        {
            // 別の画像を開く場合は待たずに、読み込みが終わってから手放します。
            Release(entry);
            return null;
        }
        var result = await entry.Work.ConfigureAwait(false);
        if (result is null) return null;
        // 読み込みの後に書き換え・削除された画像は表示しません。
        if (result.DecodeAnimation != decodeAnimation || ReadVersion(path) != result.Version)
        {
            result.Image.Dispose();
            return null;
        }
        return result.Image;
    }

    private static Result? Decode(Pending entry)
    {
        try
        {
            if (!File.Exists(entry.Path)) return null;
            ViewerSettings settings;
            try { settings = entry.SettingsStore.Load(); }
            catch (Exception) { settings = new ViewerSettings(); }
            bool decodeAnimation = settings.PlayAnimations;
            var before = ReadVersion(entry.Path);
            var image = ViewerImageDecoder.Decode(entry.Path, decodeAnimation);
            if (ReadVersion(entry.Path) != before)
            {
                image.Dispose();
                return null;
            }
            return new Result(image, decodeAnimation, before);
        }
        catch (Exception)
        {
            // 失敗した場合は、ウィンドウが通常どおり読み込み、エラーを表示します。
            return null;
        }
    }

    private static FileVersion? ReadVersion(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileVersion(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private sealed class Pending(string path, ViewerSettingsStore settingsStore)
    {
        internal string Path { get; } = path;
        internal ViewerSettingsStore SettingsStore { get; } = settingsStore;
        internal Task<Result?> Work { get; set; } = Task.FromResult<Result?>(null);
    }

    private sealed record Result(DecodedViewerImage Image, bool DecodeAnimation, FileVersion? Version);

    private sealed record FileVersion(long Length, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc);
}
