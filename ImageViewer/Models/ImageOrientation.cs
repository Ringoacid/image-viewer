using System.Windows.Media;

namespace ImageViewer.Models;

/// <summary>
/// 90 度単位の回転と左右反転を組み合わせた画像の向き。先に左右反転し、その後で時計回りに回転します。
/// </summary>
public readonly record struct ImageOrientation
{
    private ImageOrientation(int quarterTurns, bool mirrored)
    {
        QuarterTurns = ((quarterTurns % 4) + 4) % 4;
        Mirrored = mirrored;
    }

    public static ImageOrientation Identity => default;

    /// <summary>時計回りに 90 度回転する回数（0～3）。</summary>
    public int QuarterTurns { get; }

    /// <summary>回転する前に左右反転するかどうか。</summary>
    public bool Mirrored { get; }

    public bool IsIdentity => QuarterTurns == 0 && !Mirrored;

    /// <summary>縦横の大きさが入れ替わるかどうか。</summary>
    public bool SwapsDimensions => QuarterTurns % 2 == 1;

    public ImageOrientation RotateClockwise() => Then(new ImageOrientation(1, false));
    public ImageOrientation RotateCounterclockwise() => Then(new ImageOrientation(3, false));
    public ImageOrientation FlipHorizontal() => Then(new ImageOrientation(0, true));
    public ImageOrientation FlipVertical() => Then(new ImageOrientation(2, true));

    /// <summary>この向きを適用した後に、<paramref name="next"/> を適用した向き。</summary>
    public ImageOrientation Then(ImageOrientation next)
    {
        // 左右反転と回転の順序を入れ替えると、回転の向きが逆になります（F・R = R⁻¹・F）。
        return next.Mirrored
            ? new ImageOrientation(next.QuarterTurns - QuarterTurns, !Mirrored)
            : new ImageOrientation(next.QuarterTurns + QuarterTurns, Mirrored);
    }

    public ImageOrientation Inverse() => Mirrored ? this : new ImageOrientation(-QuarterTurns, false);

    /// <summary>WPF の TransformedBitmap に渡せる変換。</summary>
    public Transform ToTransform()
    {
        var group = new TransformGroup();
        if (Mirrored) group.Children.Add(new ScaleTransform(-1, 1));
        if (QuarterTurns != 0) group.Children.Add(new RotateTransform(90 * QuarterTurns));
        group.Freeze();
        return group;
    }

    /// <summary>EXIF の Orientation（1～8）が示す、保存された画素を正しく表示するための向き。範囲外は 1 として扱います。</summary>
    public static ImageOrientation FromExif(int value) => value switch
    {
        2 => new(0, true),
        3 => new(2, false),
        4 => new(2, true),
        5 => new(3, true),
        6 => new(1, false),
        7 => new(1, true),
        8 => new(3, false),
        _ => Identity,
    };

    public int ToExif() => (QuarterTurns, Mirrored) switch
    {
        (0, false) => 1,
        (0, true) => 2,
        (2, false) => 3,
        (2, true) => 4,
        (3, true) => 5,
        (1, false) => 6,
        (1, true) => 7,
        _ => 8,
    };
}
