using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using ImageViewer.Models;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;
using WpfPoint = System.Windows.Point;

namespace ImageViewer.Helpers.Ocr;

/// <summary>
/// PP-OCRv6 の文字検出・文字認識モデルを ONNX Runtime で実行します。
/// 前処理と後処理は、比較実験で使った RapidOCR 3.9.2 と PaddleOCR 3.7 の既定値に合わせています。
/// 文書の向き補正、歪み補正、行の向き分類は行いません。
/// </summary>
public sealed class PaddleOcrEngine : IDisposable
{
    // 検出：PaddleOCR の inference.yml と同じ ImageNet の平均・標準偏差を BGR の順に適用します。
    private static readonly float[] DetectionMean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] DetectionStd = [0.229f, 0.224f, 0.225f];
    private const int DetectionMaxSide = 4000;
    private const int DetectionMinSide = 64;
    private const float BinaryThreshold = 0.3f;
    private const double BoxThreshold = 0.6;
    private const double UnclipRatio = 1.5;
    private const int MaxCandidates = 1000;
    private const int MinBoxSize = 3;
    private const int SameLineThreshold = 10;
    // 認識：高さ 48px、幅は行の縦横比に合わせて最大 3200px にします。
    private const int RecognitionHeight = 48;
    private const int RecognitionBaseWidth = 320;
    private const int RecognitionMaxWidth = 3200;
    private const int RecognitionBatchSize = 6;
    private const double TextScoreThreshold = 0.5;

    private readonly (string Detection, string Recognition) models;
    private readonly string[] characters;
    private readonly RunOptions runOptions = new();
    private InferenceSession detection;
    private InferenceSession recognition;
    private bool usesDirectML;

    /// <summary>実行に使っているデバイスの表示名。</summary>
    public string Device => usesDirectML ? "GPU（DirectML）" : "CPU";

    private PaddleOcrEngine((string Detection, string Recognition) models, bool useDirectML)
    {
        this.models = models;
        (detection, recognition) = CreateSessions(models, useDirectML);
        usesDirectML = useDirectML;
        // 認識モデルのメタデータに辞書が入っています。先頭に CTC の空白、末尾にスペースを加えます。
        var dictionary = recognition.ModelMetadata.CustomMetadataMap["character"].Split('\n');
        characters = ["", .. dictionary, " "];
    }

    /// <summary>
    /// 導入済みのフォルダーからモデルを読み込みます。
    /// DirectML を使えない場合や preferGpu が false の場合は CPU で実行します。
    /// </summary>
    public static PaddleOcrEngine Create(OcrPackage package, bool preferGpu = true)
    {
        OcrNativeLibrary.Load(package.InstallDirectory);
        var models = (package.DetectionModelPath, package.RecognitionModelPath);
        if (preferGpu && OcrNativeLibrary.IsDirectMLLoaded)
        {
            try { return new PaddleOcrEngine(models, useDirectML: true); }
            catch (OnnxRuntimeException) { }
        }
        return new PaddleOcrEngine(models, useDirectML: false);
    }

    private static (InferenceSession Detection, InferenceSession Recognition) CreateSessions(
        (string Detection, string Recognition) models, bool useDirectML)
    {
        var detection = CreateSession(models.Detection, useDirectML);
        try
        {
            return (detection, CreateSession(models.Recognition, useDirectML));
        }
        catch
        {
            detection.Dispose();
            throw;
        }
    }

    private static InferenceSession CreateSession(string path, bool useDirectML)
    {
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
        };
        if (useDirectML)
        {
            // DirectML では、メモリパターンを無効にして逐次実行する必要があります。
            options.EnableMemoryPattern = false;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.AppendExecutionProvider_DML(0);
        }
        return new InferenceSession(path, options);
    }

    /// <summary>BGR の 8 ビット画像から文字を認識します。結果は上の行から順に並びます。</summary>
    public OcrResult Recognize(Mat bgr, CancellationToken cancellationToken = default)
    {
        if (bgr.Type() != MatType.CV_8UC3) throw new ArgumentException("BGR の 8 ビット画像を指定してください。", nameof(bgr));
        var stopwatch = Stopwatch.StartNew();
        List<OcrTextLine> lines;
        try
        {
            lines = RecognizeLines(bgr, cancellationToken);
        }
        catch (OnnxRuntimeException) when (usesDirectML)
        {
            // GPU のドライバーや D3D12 の状態によっては実行時に失敗するため、CPU でやり直します。
            var (cpuDetection, cpuRecognition) = CreateSessions(models, useDirectML: false);
            detection.Dispose();
            recognition.Dispose();
            (detection, recognition, usesDirectML) = (cpuDetection, cpuRecognition, false);
            lines = RecognizeLines(bgr, cancellationToken);
        }
        return new OcrResult(lines, bgr.Width, bgr.Height, Device, stopwatch.Elapsed);
    }

    private List<OcrTextLine> RecognizeLines(Mat image, CancellationToken cancellationToken)
    {
        // 検出用の画像だけを長辺 4000px 以内に縮小し、認識用の切り出しは元の画像から行います。
        double scale = Math.Min(1.0, (double)DetectionMaxSide / Math.Max(image.Width, image.Height));
        List<Point2f[]> boxes;
        if (scale < 1)
        {
            using var small = new Mat();
            Cv2.Resize(image, small, new Size(Math.Round(image.Width * scale), Math.Round(image.Height * scale)),
                interpolation: InterpolationFlags.Area);
            boxes = Detect(small);
        }
        else
        {
            boxes = Detect(image);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (boxes.Count == 0) return [];

        var quads = boxes.Select(box => box.Select(p => new Point2f((float)(p.X / scale), (float)(p.Y / scale))).ToArray()).ToList();
        var crops = new LineCrop?[quads.Count];
        try
        {
            for (int i = 0; i < quads.Count; i++) crops[i] = CropLine(image, quads[i]);
            var texts = RecognizeCrops(crops, cancellationToken);
            var lines = new List<OcrTextLine>();
            for (int i = 0; i < quads.Count; i++)
            {
                var decoded = texts[i];
                if (crops[i] is not { } crop || decoded.Score < TextScoreThreshold || string.IsNullOrWhiteSpace(decoded.Text)) continue;
                // 文字の位置を対応させるため、枠には切り出しに使った四角形を使います。
                lines.Add(new OcrTextLine(decoded.Text, decoded.Score, crop.Points.Select(p => new WpfPoint(p.X, p.Y)).ToArray(),
                    crop.IsVertical, decoded.GlyphCenters, decoded.GlyphOffsets));
            }
            return OrderVerticalLines(lines);
        }
        finally
        {
            foreach (var crop in crops) crop?.Image.Dispose();
        }
    }

    #region 文字検出

    private List<Point2f[]> Detect(Mat image)
    {
        int height = image.Height, width = image.Width;
        double ratio = Math.Min(height, width) < DetectionMinSide ? (double)DetectionMinSide / Math.Min(height, width) : 1.0;
        int resizeHeight = (int)(Math.Round((int)(height * ratio) / 32.0) * 32);
        int resizeWidth = (int)(Math.Round((int)(width * ratio) / 32.0) * 32);
        if (resizeHeight <= 0 || resizeWidth <= 0) return [];

        var input = new float[3 * resizeHeight * resizeWidth];
        using (var resized = new Mat())
        {
            Cv2.Resize(image, resized, new Size(resizeWidth, resizeHeight));
            var pixels = GetBytes(resized);
            int plane = resizeHeight * resizeWidth;
            for (int i = 0; i < plane; i++)
            {
                for (int c = 0; c < 3; c++)
                    input[c * plane + i] = (pixels[i * 3 + c] / 255f - DetectionMean[c]) / DetectionStd[c];
            }
        }

        using var probability = new Mat(resizeHeight, resizeWidth, MatType.CV_32FC1);
        using (var tensor = OrtValue.CreateTensorValueFromMemory(input, [1, 3, resizeHeight, resizeWidth]))
        using (var outputs = detection.Run(runOptions, detection.InputNames, [tensor], detection.OutputNames))
        {
            var shape = outputs[0].GetTensorTypeAndShape().Shape;
            if (shape.Length != 4 || shape[2] != resizeHeight || shape[3] != resizeWidth)
                throw new InvalidDataException("文字検出モデルの出力の形が想定と異なります。");
            var map = outputs[0].GetTensorDataAsSpan<float>()[..(resizeHeight * resizeWidth)].ToArray();
            Marshal.Copy(map, 0, probability.Data, map.Length);
        }
        return BoxesFromProbability(probability, width, height);
    }

    private static List<Point2f[]> BoxesFromProbability(Mat probability, int destinationWidth, int destinationHeight)
    {
        int width = probability.Width, height = probability.Height;
        using var bitmap = new Mat();
        Cv2.Threshold(probability, bitmap, BinaryThreshold, 255, ThresholdTypes.Binary);
        using var mask = new Mat();
        bitmap.ConvertTo(mask, MatType.CV_8UC1);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);

        var boxes = new List<Point2f[]>();
        foreach (var contour in contours.Take(MaxCandidates))
        {
            var (points, shortSide) = GetMiniBox(contour.Select(p => new Point2f(p.X, p.Y)));
            if (shortSide < MinBoxSize) continue;
            if (BoxScore(probability, points) < BoxThreshold) continue;

            var (expanded, expandedShortSide) = GetMiniBox(Unclip(points).Select(p => new Point2f(p.X, p.Y)));
            if (expandedShortSide < MinBoxSize + 2) continue;
            var box = expanded.Select(p => new Point(
                Math.Clamp(Math.Round(p.X / (double)width * destinationWidth), 0, destinationWidth),
                Math.Clamp(Math.Round(p.Y / (double)height * destinationHeight), 0, destinationHeight))).ToArray();

            box = OrderClockwise(box);
            for (int i = 0; i < box.Length; i++)
                box[i] = new Point(Math.Clamp(box[i].X, 0, destinationWidth - 1), Math.Clamp(box[i].Y, 0, destinationHeight - 1));
            if ((int)box[0].DistanceTo(box[1]) <= 3 || (int)box[0].DistanceTo(box[3]) <= 3) continue;
            boxes.Add(box.Select(p => new Point2f(p.X, p.Y)).ToArray());
        }
        return SortBoxes(boxes);
    }

    /// <summary>最小外接矩形の 4 点を、左上・右上・右下・左下の順で返します。</summary>
    private static (Point2f[] Points, float ShortSide) GetMiniBox(IEnumerable<Point2f> points)
    {
        var rect = Cv2.MinAreaRect(points);
        var sorted = rect.Points().OrderBy(p => p.X).ToArray();
        var (topLeft, bottomLeft) = sorted[1].Y > sorted[0].Y ? (sorted[0], sorted[1]) : (sorted[1], sorted[0]);
        var (topRight, bottomRight) = sorted[3].Y > sorted[2].Y ? (sorted[2], sorted[3]) : (sorted[3], sorted[2]);
        return ([topLeft, topRight, bottomRight, bottomLeft], Math.Min(rect.Size.Width, rect.Size.Height));
    }

    /// <summary>箱の内側にある確率の平均。</summary>
    private static double BoxScore(Mat probability, Point2f[] box)
    {
        int width = probability.Width, height = probability.Height;
        int xMin = Math.Clamp((int)Math.Floor(box.Min(p => p.X)), 0, width - 1);
        int xMax = Math.Clamp((int)Math.Ceiling(box.Max(p => p.X)), 0, width - 1);
        int yMin = Math.Clamp((int)Math.Floor(box.Min(p => p.Y)), 0, height - 1);
        int yMax = Math.Clamp((int)Math.Ceiling(box.Max(p => p.Y)), 0, height - 1);
        using var mask = new Mat(yMax - yMin + 1, xMax - xMin + 1, MatType.CV_8UC1, Scalar.All(0));
        Cv2.FillPoly(mask, [box.Select(p => new Point((int)(p.X - xMin), (int)(p.Y - yMin))).ToArray()], Scalar.All(1));
        using var region = new Mat(probability, new Rect(xMin, yMin, xMax - xMin + 1, yMax - yMin + 1));
        return Cv2.Mean(region, mask).Val0;
    }

    /// <summary>
    /// 箱を「面積 × 1.5 ÷ 周長」だけ外側へ広げます。
    /// pyclipper（Clipper 6.4.2）の丸い角での膨張を、凸多角形に限って移植したものです。
    /// Clipper: Copyright (c) 2010-2017 Angus Johnson. Boost Software License 1.0（全文は ThirdPartyNotices.md）。
    /// </summary>
    private static List<Point> Unclip(Point2f[] box)
    {
        double area = 0, perimeter = 0;
        for (int i = 0; i < box.Length; i++)
        {
            var a = box[i];
            var b = box[(i + 1) % box.Length];
            area += (double)a.X * b.Y - (double)b.X * a.Y;
            perimeter += Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));
        }
        double delta = Math.Abs(area) / 2 * UnclipRatio / perimeter;

        // Clipper は整数座標で計算するため、小数部を切り捨てて渡されます。
        var source = box.Select(p => (X: (double)(long)p.X, Y: (double)(long)p.Y)).ToList();
        double clipperArea = 0;
        for (int i = 0, j = source.Count - 1; i < source.Count; j = i++)
            clipperArea += (source[j].X + source[i].X) * (source[j].Y - source[i].Y);
        if (-clipperArea * 0.5 < 0) source.Reverse();

        int count = source.Count;
        var normals = new (double X, double Y)[count];
        for (int j = 0; j < count; j++)
        {
            var next = source[(j + 1) % count];
            double dx = next.X - source[j].X, dy = next.Y - source[j].Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            normals[j] = length == 0 ? (0, 0) : (dy / length, -dx / length);
        }

        const double ArcTolerance = 0.25;
        double tolerance = ArcTolerance > delta * 0.25 ? delta * 0.25 : ArcTolerance;
        double steps = Math.PI / Math.Acos(1 - tolerance / delta);
        if (steps > delta * Math.PI) steps = delta * Math.PI;
        double stepSin = Math.Sin(2 * Math.PI / steps), stepCos = Math.Cos(2 * Math.PI / steps);
        double stepsPerRadian = steps / (2 * Math.PI);

        static long Round(double value) => (long)Math.Round(value, MidpointRounding.AwayFromZero);
        var result = new List<Point>();
        for (int j = 0, k = count - 1; j < count; k = j++)
        {
            var point = source[j];
            double sinA = normals[k].X * normals[j].Y - normals[j].X * normals[k].Y;
            double cosA = normals[k].X * normals[j].X + normals[k].Y * normals[j].Y;
            if (Math.Abs(sinA * delta) < 1.0 && cosA > 0)
            {
                result.Add(new Point(Round(point.X + normals[k].X * delta), Round(point.Y + normals[k].Y * delta)));
                continue;
            }
            sinA = Math.Clamp(sinA, -1.0, 1.0);
            double angle = Math.Atan2(sinA, cosA);
            int stepCount = Math.Max((int)Math.Round(stepsPerRadian * Math.Abs(angle), MidpointRounding.AwayFromZero), 1);
            double x = normals[k].X, y = normals[k].Y;
            for (int i = 0; i < stepCount; i++)
            {
                result.Add(new Point(Round(point.X + x * delta), Round(point.Y + y * delta)));
                (x, y) = (x * stepCos - stepSin * y, x * stepSin + y * stepCos);
            }
            result.Add(new Point(Round(point.X + normals[j].X * delta), Round(point.Y + normals[j].Y * delta)));
        }
        return result;
    }

    /// <summary>x 座標で左右に分け、それぞれを y 座標で上下に分けて、左上・右上・右下・左下の順にします。</summary>
    private static Point[] OrderClockwise(Point[] points)
    {
        var sorted = points.OrderBy(p => p.X).ToArray();
        var left = sorted[..2].OrderBy(p => p.Y).ToArray();
        var right = sorted[2..].OrderBy(p => p.Y).ToArray();
        return [left[0], right[0], right[1], left[1]];
    }

    /// <summary>上から下へ並べ、左上の y 座標の差が 10px 未満で続く箱は同じ行として左から右へ並べます。</summary>
    private static List<Point2f[]> SortBoxes(List<Point2f[]> boxes)
    {
        var byY = boxes.OrderBy(box => box[0].Y).ToList();
        var lineIds = new int[byY.Count];
        for (int i = 1; i < byY.Count; i++)
            lineIds[i] = lineIds[i - 1] + (byY[i][0].Y - byY[i - 1][0].Y >= SameLineThreshold ? 1 : 0);
        return byY.Select((box, index) => (box, line: lineIds[index]))
            .OrderBy(item => item.line).ThenBy(item => item.box[0].X)
            .Select(item => item.box).ToList();
    }

    /// <summary>
    /// 縦書きの行が多い画像では、右の列から左の列へ、同じ列は上から下へ並べ直します。
    /// 右上の x 座標の差が 10px 未満で続く行は、同じ列として扱います。
    /// 「1」などの 1 文字だけの行は縦長になりやすいため、縦書きかどうかの判定には数えません。
    /// </summary>
    internal static List<OcrTextLine> OrderVerticalLines(List<OcrTextLine> lines)
    {
        var judged = lines.Where(line => line.GlyphCount >= 2).ToList();
        if (judged.Count(line => line.IsVertical) * 2 <= judged.Count) return lines;
        var byX = lines.OrderByDescending(line => line.Quad[1].X).ToList();
        var columnIds = new int[byX.Count];
        for (int i = 1; i < byX.Count; i++)
            columnIds[i] = columnIds[i - 1] + (byX[i - 1].Quad[1].X - byX[i].Quad[1].X >= SameLineThreshold ? 1 : 0);
        return byX.Select((line, index) => (line, column: columnIds[index]))
            .OrderBy(item => item.column).ThenBy(item => item.line.Quad[0].Y)
            .Select(item => item.line).ToList();
    }

    #endregion

    #region 文字認識

    /// <summary>切り出した行の画像と、切り出しに使った四角形（左上・右上・右下・左下）。</summary>
    private sealed record LineCrop(Mat Image, Point2f[] Points, bool IsVertical);

    /// <summary>認識結果の文字列と、各文字の位置。</summary>
    private sealed record DecodedLine(string Text, double Score, double[] GlyphCenters, int[] GlyphOffsets)
    {
        public static readonly DecodedLine Empty = new("", 0, [], [0]);
    }

    /// <summary>検出した四角形を最小外接矩形に直し、元の画像から水平に切り出します。縦長の行は 90 度回転します。</summary>
    private static LineCrop? CropLine(Mat image, Point2f[] quad)
    {
        var (points, _) = GetMiniBox(quad.Select(p => new Point2f((int)p.X, (int)p.Y)));
        int cropWidth = (int)Math.Max(points[0].DistanceTo(points[1]), points[2].DistanceTo(points[3]));
        int cropHeight = (int)Math.Max(points[0].DistanceTo(points[3]), points[1].DistanceTo(points[2]));
        if (cropWidth <= 0 || cropHeight <= 0) return null;
        Point2f[] target = [new(0, 0), new(cropWidth, 0), new(cropWidth, cropHeight), new(0, cropHeight)];
        using var transform = Cv2.GetPerspectiveTransform(points, target);
        var crop = new Mat();
        Cv2.WarpPerspective(image, crop, transform, new Size(cropWidth, cropHeight),
            InterpolationFlags.Cubic, BorderTypes.Replicate);
        if ((double)cropHeight / cropWidth < 1.5) return new LineCrop(crop, points, false);
        // 回転では縦横が入れ替わるため、別の Mat へ出力します。
        // 反時計回りに回すと、元の画像の上から下が、認識する画像の左から右になります。
        using (crop)
        {
            var rotated = new Mat();
            Cv2.Rotate(crop, rotated, RotateFlags.Rotate90Counterclockwise);
            return new LineCrop(rotated, points, true);
        }
    }

    private DecodedLine[] RecognizeCrops(LineCrop?[] lineCrops, CancellationToken cancellationToken)
    {
        var crops = lineCrops.Select(crop => crop?.Image).ToArray();
        var results = new DecodedLine[crops.Length];
        Array.Fill(results, DecodedLine.Empty);
        // 縦横比の近い行をまとめると、余白の少ないバッチになります。
        var order = Enumerable.Range(0, crops.Length).Where(i => crops[i] is not null)
            .OrderBy(i => crops[i]!.Width / (double)crops[i]!.Height).ToArray();
        for (int start = 0; start < order.Length; start += RecognitionBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = order.Skip(start).Take(RecognitionBatchSize).ToArray();
            double maxRatio = Math.Max((double)RecognitionBaseWidth / RecognitionHeight,
                batch.Max(i => crops[i]!.Width / (double)crops[i]!.Height));
            int batchWidth = Math.Min((int)(RecognitionHeight * maxRatio), RecognitionMaxWidth);
            int plane = RecognitionHeight * batchWidth;
            var input = new float[batch.Length * 3 * plane];
            var contentWidths = new int[batch.Length];
            for (int b = 0; b < batch.Length; b++)
                contentWidths[b] = WriteRecognitionInput(crops[batch[b]]!, input.AsSpan(b * 3 * plane, 3 * plane), batchWidth);

            using var tensor = OrtValue.CreateTensorValueFromMemory(input, [batch.Length, 3, RecognitionHeight, batchWidth]);
            using var outputs = recognition.Run(runOptions, recognition.InputNames, [tensor], recognition.OutputNames);
            var shape = outputs[0].GetTensorTypeAndShape().Shape;
            int steps = (int)shape[1], classes = (int)shape[2];
            if (classes != characters.Length)
                throw new InvalidDataException("文字認識モデルの出力と辞書の文字数が一致しません。");
            var probabilities = outputs[0].GetTensorDataAsSpan<float>();
            for (int b = 0; b < batch.Length; b++)
            {
                // 右側の 0 埋めを除いた、行の画像が占める時刻の数です。
                double contentSteps = steps * (double)contentWidths[b] / batchWidth;
                results[batch[b]] = DecodeCtc(probabilities.Slice(b * steps * classes, steps * classes), steps, classes, contentSteps);
            }
        }
        return results;
    }

    /// <summary>
    /// 行の縦横比を保って高さ 48px にし、(x / 255 − 0.5) / 0.5 で正規化して右側を 0 で埋めます。
    /// 戻り値は、0 で埋める前の行の画像の幅です。
    /// </summary>
    private static int WriteRecognitionInput(Mat crop, Span<float> destination, int batchWidth)
    {
        double ratio = crop.Width / (double)crop.Height;
        int ownWidth = (int)(RecognitionHeight * Math.Max((double)RecognitionBaseWidth / RecognitionHeight, ratio));
        int resizedWidth = ownWidth > RecognitionMaxWidth ? RecognitionMaxWidth
            : Math.Ceiling(RecognitionHeight * ratio) > ownWidth ? ownWidth : (int)Math.Ceiling(RecognitionHeight * ratio);
        resizedWidth = Math.Min(resizedWidth, batchWidth);
        using var resized = new Mat();
        Cv2.Resize(crop, resized, new Size(resizedWidth, RecognitionHeight));
        var pixels = GetBytes(resized);
        int plane = RecognitionHeight * batchWidth;
        for (int y = 0; y < RecognitionHeight; y++)
        {
            for (int x = 0; x < resizedWidth; x++)
            {
                int source = (y * resizedWidth + x) * 3;
                for (int c = 0; c < 3; c++)
                    destination[c * plane + y * batchWidth + x] = (pixels[source + c] / 255f - 0.5f) / 0.5f;
            }
        }
        return resizedWidth;
    }

    /// <summary>
    /// 各時刻で最も確率の高い文字を選び、連続する同じ文字と空白を除きます。信頼度は残した文字の確率の平均です。
    /// 同じ文字が続いた時刻の中央を、その文字の位置とします。
    /// </summary>
    private DecodedLine DecodeCtc(ReadOnlySpan<float> probabilities, int steps, int classes, double contentSteps)
    {
        var text = new System.Text.StringBuilder();
        var centers = new List<double>();
        var offsets = new List<int>();
        double total = 0;
        int previous = -1, runStart = 0;
        void CloseRun(int end)
        {
            if (previous > 0) centers.Add(Math.Clamp((runStart + end) / 2.0 / contentSteps, 0, 1));
        }
        for (int t = 0; t < steps; t++)
        {
            var row = probabilities.Slice(t * classes, classes);
            int index = 0;
            float best = row[0];
            for (int c = 1; c < classes; c++)
            {
                if (row[c] > best) { best = row[c]; index = c; }
            }
            if (index == previous) continue;
            CloseRun(t);
            if (index != 0)
            {
                offsets.Add(text.Length);
                text.Append(characters[index]);
                total += Math.Round(best, 5);
                runStart = t;
            }
            previous = index;
        }
        CloseRun(steps);
        offsets.Add(text.Length);
        int kept = centers.Count;
        return new DecodedLine(text.ToString(), kept == 0 ? 0 : Math.Round(total / kept, 5), [.. centers], [.. offsets]);
    }

    #endregion

    private static byte[] GetBytes(Mat mat)
    {
        if (!mat.IsContinuous()) throw new ArgumentException("連続したメモリーの画像を指定してください。", nameof(mat));
        var bytes = new byte[mat.Total() * mat.ElemSize()];
        Marshal.Copy(mat.Data, bytes, 0, bytes.Length);
        return bytes;
    }

    public void Dispose()
    {
        detection.Dispose();
        recognition.Dispose();
        runOptions.Dispose();
    }
}
