using System.Windows;

namespace ImageViewer.Models;

/// <summary>
/// 文字認識で見つけた 1 行。Quad は画像のピクセル座標で、切り出した行の左上・右上・右下・左下の順です。
/// IsVertical の行は、Quad の上辺から下辺へ向かって読みます。
/// </summary>
/// <param name="GlyphCenters">各文字の中心が、行の読み始めから読み終わりまでのどの位置にあるか（0〜1）。</param>
/// <param name="GlyphOffsets">各文字が Text のどこから始まるか。末尾に Text の長さを加えた、文字数＋1 個の値です。</param>
public sealed record OcrTextLine(
    string Text,
    double Score,
    IReadOnlyList<Point> Quad,
    bool IsVertical,
    IReadOnlyList<double> GlyphCenters,
    IReadOnlyList<int> GlyphOffsets)
{
    /// <summary>文字の位置が分からない場合は、行の幅を文字数で等分します。</summary>
    public OcrTextLine(string text, double score, IReadOnlyList<Point> quad)
        : this(text, score, quad, false,
            Enumerable.Range(0, text.Length).Select(i => (i + 0.5) / text.Length).ToArray(),
            Enumerable.Range(0, text.Length + 1).ToArray())
    {
    }

    public int GlyphCount => GlyphCenters.Count;
}

/// <summary>1 枚の画像に対する文字認識の結果。</summary>
public sealed record OcrResult(IReadOnlyList<OcrTextLine> Lines, int ImageWidth, int ImageHeight, string Device, TimeSpan Elapsed)
{
    public string Text => string.Join(Environment.NewLine, Lines.Select(line => line.Text));
}
