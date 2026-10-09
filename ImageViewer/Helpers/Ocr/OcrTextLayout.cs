using System.Windows;
using ImageViewer.Models;

namespace ImageViewer.Helpers.Ocr;

/// <summary>認識結果の中の文字の境目。Glyph は行の先頭から数えた位置で、0 は行頭、文字数と同じ値は行末です。</summary>
public readonly record struct OcrTextPosition(int Line, int Glyph) : IComparable<OcrTextPosition>
{
    public int CompareTo(OcrTextPosition other) => Line != other.Line ? Line.CompareTo(other.Line) : Glyph.CompareTo(other.Glyph);
    public static bool operator <(OcrTextPosition left, OcrTextPosition right) => left.CompareTo(right) < 0;
    public static bool operator >(OcrTextPosition left, OcrTextPosition right) => left.CompareTo(right) > 0;
    public static bool operator <=(OcrTextPosition left, OcrTextPosition right) => left.CompareTo(right) <= 0;
    public static bool operator >=(OcrTextPosition left, OcrTextPosition right) => left.CompareTo(right) >= 0;
}

/// <summary>
/// 画像のピクセル座標と、認識結果の文字の位置を対応させます。
/// 選択した文字列は、行を改行でつないだ OcrResult.Text の一部と一致します。
/// </summary>
public static class OcrTextLayout
{
    private static readonly string LineSeparator = Environment.NewLine;

    /// <summary>点が、読み取り方向に沿って行のどこにあるか（0〜1）。</summary>
    public static double Project(OcrTextLine line, Point point)
    {
        var (start, end) = Axis(line);
        var direction = end - start;
        double length = direction.LengthSquared;
        return length == 0 ? 0 : Math.Clamp(Vector.Multiply(point - start, direction) / length, 0, 1);
    }

    /// <summary>点に最も近い文字の境目。文字の中心より手前なら、その文字の前になります。</summary>
    public static int GlyphAt(OcrTextLine line, Point point)
    {
        double position = Project(line, point);
        int glyph = 0;
        while (glyph < line.GlyphCount && line.GlyphCenters[glyph] < position) glyph++;
        return glyph;
    }

    /// <summary>文字の境目が、行のどこにあるか（0〜1）。隣り合う文字の中心の中間を境目とします。</summary>
    public static double Boundary(OcrTextLine line, int glyph)
    {
        if (glyph <= 0 || line.GlyphCount == 0) return 0;
        if (glyph >= line.GlyphCount) return 1;
        return (line.GlyphCenters[glyph - 1] + line.GlyphCenters[glyph]) / 2;
    }

    /// <summary>行の中で start から end までの文字を囲む四角形。</summary>
    public static Point[] RangeQuad(OcrTextLine line, int start, int end)
    {
        var q = line.Quad;
        double from = Boundary(line, start), to = Boundary(line, end);
        if (line.IsVertical)
        {
            Point Left(double t) => Lerp(q[0], q[3], t);
            Point Right(double t) => Lerp(q[1], q[2], t);
            return [Left(from), Right(from), Right(to), Left(to)];
        }
        Point Top(double t) => Lerp(q[0], q[1], t);
        Point Bottom(double t) => Lerp(q[3], q[2], t);
        return [Top(from), Top(to), Bottom(to), Bottom(from)];
    }

    /// <summary>点から行の四角形までの距離。内側では 0 です。</summary>
    public static double DistanceTo(OcrTextLine line, Point point)
    {
        var q = line.Quad;
        bool? clockwise = null;
        bool inside = true;
        double distance = double.MaxValue;
        for (int i = 0; i < q.Count; i++)
        {
            Point a = q[i], b = q[(i + 1) % q.Count];
            double cross = Vector.CrossProduct(b - a, point - a);
            if (cross != 0)
            {
                clockwise ??= cross > 0;
                if (clockwise != cross > 0) inside = false;
            }
            distance = Math.Min(distance, SegmentDistance(point, a, b));
        }
        return inside ? 0 : distance;
    }

    /// <summary>点を含む行。行の外側でも margin 以内であれば、最も近い行を返します。</summary>
    public static int? LineAt(IReadOnlyList<OcrTextLine> lines, Point point, double margin)
    {
        int nearest = NearestLine(lines, point);
        return nearest >= 0 && DistanceTo(lines[nearest], point) <= margin ? nearest : null;
    }

    /// <summary>点に最も近い行。行がない場合は −1 です。</summary>
    public static int NearestLine(IReadOnlyList<OcrTextLine> lines, Point point)
    {
        int nearest = -1;
        double best = double.MaxValue;
        for (int i = 0; i < lines.Count; i++)
        {
            double distance = DistanceTo(lines[i], point);
            if (distance < best)
            {
                best = distance;
                nearest = i;
            }
        }
        return nearest;
    }

    /// <summary>OcrResult.Text の中での文字の位置。</summary>
    public static int TextOffset(IReadOnlyList<OcrTextLine> lines, OcrTextPosition position)
    {
        int offset = 0;
        for (int i = 0; i < position.Line; i++) offset += lines[i].Text.Length + LineSeparator.Length;
        var line = lines[position.Line];
        return offset + line.GlyphOffsets[Math.Clamp(position.Glyph, 0, line.GlyphCount)];
    }

    /// <summary>OcrResult.Text の中の位置に対応する文字の境目。改行の途中は行末として扱います。</summary>
    public static OcrTextPosition PositionAt(IReadOnlyList<OcrTextLine> lines, int offset)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (offset <= line.Text.Length || i == lines.Count - 1)
            {
                int glyph = 0;
                while (glyph < line.GlyphCount && line.GlyphOffsets[glyph + 1] <= offset) glyph++;
                return new OcrTextPosition(i, glyph);
            }
            offset -= line.Text.Length + LineSeparator.Length;
            if (offset < 0) return new OcrTextPosition(i, line.GlyphCount);
        }
        return new OcrTextPosition(0, 0);
    }

    /// <summary>2 つの境目の間にある文字列。行をまたぐ場合は改行でつなぎます。</summary>
    public static string GetText(IReadOnlyList<OcrTextLine> lines, OcrTextPosition anchor, OcrTextPosition focus)
    {
        var (start, end) = anchor <= focus ? (anchor, focus) : (focus, anchor);
        var parts = new List<string>();
        for (int i = start.Line; i <= end.Line; i++)
        {
            var line = lines[i];
            int from = line.GlyphOffsets[i == start.Line ? start.Glyph : 0];
            int to = line.GlyphOffsets[i == end.Line ? end.Glyph : line.GlyphCount];
            parts.Add(line.Text[from..to]);
        }
        return string.Join(LineSeparator, parts);
    }

    /// <summary>2 つの境目の間にある文字を、行ごとの四角形で返します。</summary>
    public static IEnumerable<Point[]> SelectionQuads(IReadOnlyList<OcrTextLine> lines, OcrTextPosition anchor, OcrTextPosition focus)
    {
        var (start, end) = anchor <= focus ? (anchor, focus) : (focus, anchor);
        for (int i = start.Line; i <= end.Line; i++)
        {
            int from = i == start.Line ? start.Glyph : 0;
            int to = i == end.Line ? end.Glyph : lines[i].GlyphCount;
            if (to > from) yield return RangeQuad(lines[i], from, to);
        }
    }

    private static (Point Start, Point End) Axis(OcrTextLine line)
    {
        var q = line.Quad;
        return line.IsVertical ? (Middle(q[0], q[1]), Middle(q[3], q[2])) : (Middle(q[0], q[3]), Middle(q[1], q[2]));
    }

    private static Point Middle(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
    private static Point Lerp(Point a, Point b, double t) => a + (b - a) * t;

    private static double SegmentDistance(Point point, Point a, Point b)
    {
        var segment = b - a;
        double length = segment.LengthSquared;
        double t = length == 0 ? 0 : Math.Clamp(Vector.Multiply(point - a, segment) / length, 0, 1);
        return (point - (a + segment * t)).Length;
    }
}
