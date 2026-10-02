using System.Windows.Media.Imaging;

namespace ImageViewer.Models;

/// <summary>表示用の静止画、またはキャンバス全体に合成済みのアニメーションフレーム。</summary>
public sealed class DecodedViewerImage : IDisposable
{
    private readonly ICachedViewerFrames? ownedFrames;
    public IReadOnlyList<BitmapSource> Frames { get; }
    public IReadOnlyList<TimeSpan> FrameDurations { get; }

    /// <summary>再生の総回数。0 は無限、1 は一度だけ再生します。</summary>
    public int LoopCount { get; }
    public bool IsAnimated => Frames.Count > 1;

    /// <summary>キャッシュにないフレームは合成して取得します。バックグラウンドから呼び出せます。</summary>
    public BitmapSource GetFrame(int index) => Frames[index];

    /// <summary>デコード完了を待たずに、取得済みのフレームだけを調べます。</summary>
    public bool TryGetCachedFrame(int index, out BitmapSource? frame)
    {
        if (ownedFrames is not null) return ownedFrames.TryGetCachedFrame(index, out frame);
        if ((uint)index >= (uint)Frames.Count) throw new ArgumentOutOfRangeException(nameof(index));
        frame = Frames[index];
        return true;
    }

    public DecodedViewerImage(IReadOnlyList<BitmapSource> frames,
        IReadOnlyList<TimeSpan> frameDurations, int loopCount = 1)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(frameDurations);
        if (frames.Count == 0 || frames.Count != frameDurations.Count)
            throw new ArgumentException("フレームと表示時間の数が一致していません。");
        ArgumentOutOfRangeException.ThrowIfNegative(loopCount);

        var images = new BitmapSource[frames.Count];
        var durations = new TimeSpan[frames.Count];
        for (int i = 0; i < frames.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(frames[i]);
            if (frameDurations[i] <= TimeSpan.Zero)
                throw new ArgumentException("フレームの表示時間は正の値にしてください。", nameof(frameDurations));
            if (!frames[i].IsFrozen) frames[i].Freeze();
            images[i] = frames[i];
            durations[i] = frameDurations[i];
        }
        Frames = Array.AsReadOnly(images);
        FrameDurations = Array.AsReadOnly(durations);
        LoopCount = loopCount;
    }

    // 遅延コレクションを列挙・コピーせずに所有します。
    internal DecodedViewerImage(ICachedViewerFrames frames, IReadOnlyList<TimeSpan> frameDurations, int loopCount)
    {
        if (frames.Count == 0 || frames.Count != frameDurations.Count)
            throw new ArgumentException("フレームと表示時間の数が一致していません。");
        ArgumentOutOfRangeException.ThrowIfNegative(loopCount);
        Frames = ownedFrames = frames;
        FrameDurations = Array.AsReadOnly(frameDurations.ToArray());
        LoopCount = loopCount;
    }

    public void Dispose() => ownedFrames?.Dispose();
}

internal interface ICachedViewerFrames : IReadOnlyList<BitmapSource>, IDisposable
{
    bool TryGetCachedFrame(int index, out BitmapSource? frame);
}
