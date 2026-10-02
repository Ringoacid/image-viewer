namespace ImageViewer.Helpers;

/// <summary>フレームごとの表示時間から、シーク位置とループ終了を求めます。</summary>
public sealed class AnimationTimeline
{
    private readonly double[] frameStarts;

    public int FrameCount => frameStarts.Length - 1;
    public double DurationMilliseconds => frameStarts[^1];

    public AnimationTimeline(IReadOnlyList<TimeSpan> durations)
    {
        ArgumentNullException.ThrowIfNull(durations);
        if (durations.Count == 0) throw new ArgumentException("フレームがありません。", nameof(durations));
        frameStarts = new double[durations.Count + 1];
        for (int index = 0; index < durations.Count; index++)
        {
            double duration = durations[index].TotalMilliseconds;
            if (!double.IsFinite(duration) || duration <= 0)
                throw new ArgumentException("フレームの表示時間は正の値にしてください。", nameof(durations));
            frameStarts[index + 1] = frameStarts[index] + duration;
        }
    }

    public double GetFrameStart(int index) => frameStarts[Math.Clamp(index, 0, FrameCount - 1)];

    public int GetFrameIndex(double positionMilliseconds)
    {
        double position = double.IsFinite(positionMilliseconds)
            ? Math.Clamp(positionMilliseconds, 0, DurationMilliseconds) : 0;
        int index = Array.BinarySearch(frameStarts, position);
        return Math.Clamp(index >= 0 ? index : ~index - 1, 0, FrameCount - 1);
    }

    /// <param name="elapsedMilliseconds">再生開始からの累積時間。ループの時間を含みます。</param>
    /// <param name="loopCount">総再生回数。0は無限ループです。</param>
    public AnimationPosition Locate(double elapsedMilliseconds, int loopCount)
    {
        double elapsed = double.IsFinite(elapsedMilliseconds) ? Math.Max(0, elapsedMilliseconds) : 0;
        if (loopCount > 0 && elapsed >= DurationMilliseconds * loopCount)
            return new AnimationPosition(DurationMilliseconds, FrameCount - 1, true);
        double position = elapsed % DurationMilliseconds;
        return new AnimationPosition(position, GetFrameIndex(position), false);
    }
}

public readonly record struct AnimationPosition(double Milliseconds, int FrameIndex, bool IsComplete);
