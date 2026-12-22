using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DemoRecorder;

/// <summary>
/// 1 本の録画。ウィンドウの中身を一定の間隔で RenderTargetBitmap に描き出し、変わったコマだけを PNG に保存します。
/// 画面（デスクトップ）は一切撮りません。カーソルと押したキーは、アプリの上に合成して描きます。
/// 時間は実時間です。再生中のアニメーションも、アプリ本体のタイマーのまま動きます。
/// </summary>
internal sealed class FrameRecorder
{
    public const int CanvasWidth = 1280;
    public const int CanvasHeight = 720;
    private static readonly TimeSpan CaptureInterval = TimeSpan.FromMilliseconds(40);

    private readonly Window window;
    private readonly FrameworkElement content;
    private readonly string frameDirectory;
    private readonly Stopwatch clock = new();
    private readonly List<(TimeSpan At, string File)> frames = [];
    private readonly List<Task> writers = [];
    private TimeSpan skipped;
    private bool holding;
    private byte[]? lastPixels;
    private CancellationTokenSource? cancellation;
    private Task? loop;

    // 合成するカーソルと、押したキーの表示
    private Point cursor = new(CanvasWidth * 0.7, CanvasHeight * 0.75);
    private bool cursorVisible;
    private bool cursorPressed;
    private TimeSpan lastClick = TimeSpan.FromDays(-1);
    private string? keyText;
    private TimeSpan keyShownAt = TimeSpan.FromDays(-1);

    public FrameRecorder(Window window, string frameDirectory)
    {
        this.window = window;
        content = (FrameworkElement)window.Content;
        this.frameDirectory = frameDirectory;
        Directory.CreateDirectory(frameDirectory);
        foreach (var old in Directory.EnumerateFiles(frameDirectory, "*.png")) File.Delete(old);
    }

    /// <summary>録画した時間。<see cref="SkipAsync"/> で外した時間は含みません。</summary>
    public TimeSpan Elapsed => clock.Elapsed - skipped;

    public int FrameCount => frames.Count;

    public void Start()
    {
        clock.Start();
        cancellation = new CancellationTokenSource();
        loop = RunAsync(cancellation.Token);
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var started = clock.Elapsed;
            if (!holding) CaptureOnce();
            var wait = CaptureInterval - (clock.Elapsed - started);
            try { await Task.Delay(wait > TimeSpan.FromMilliseconds(1) ? wait : TimeSpan.FromMilliseconds(1), token); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>録画を止め、PNG の保存を待って、コマの一覧（ffmpeg の concat 形式）を書きます。</summary>
    public async Task<string> StopAsync()
    {
        cancellation!.Cancel();
        try { await loop!; } catch (OperationCanceledException) { }
        CaptureOnce();
        var end = Elapsed;
        await Task.WhenAll(writers);
        var listPath = Path.Combine(frameDirectory, "frames.txt");
        using var writer = new StreamWriter(listPath, false, new System.Text.UTF8Encoding(false));
        for (int i = 0; i < frames.Count; i++)
        {
            var next = i + 1 < frames.Count ? frames[i + 1].At : end;
            var duration = Math.Max((next - frames[i].At).TotalSeconds, 0.001);
            writer.WriteLine($"file '{frames[i].File.Replace('\\', '/')}'");
            writer.WriteLine($"duration {duration.ToString("0.######", CultureInfo.InvariantCulture)}");
        }
        // concat は最後のコマの長さを、もう一度同じファイルを書かないと反映しません。
        writer.WriteLine($"file '{frames[^1].File.Replace('\\', '/')}'");
        return listPath;
    }

    /// <summary>
    /// 処理が終わるまでの時間を、録画から外します。認識の待ち時間のように、映したくない待ちに使います。
    /// その間はコマを撮らず、終わったあとの時間は途切れずにつながります。
    /// </summary>
    public async Task SkipAsync(Func<Task> work)
    {
        holding = true;
        var started = clock.Elapsed;
        try { await work(); }
        finally
        {
            skipped += clock.Elapsed - started;
            holding = false;
        }
    }

    // ---- カーソルとキーの合成 ----

    public void ShowCursor(Point at)
    {
        cursor = at;
        cursorVisible = true;
    }

    public void HideCursor() => cursorVisible = false;

    public Point CursorPosition => cursor;

    public void SetPressed(bool pressed) => cursorPressed = pressed;

    /// <summary>カーソルを、なめらかに動かします（開始と終わりはゆっくり）。</summary>
    public async Task MoveCursorAsync(Point to, int milliseconds)
    {
        cursorVisible = true;
        var from = cursor;
        var started = clock.Elapsed;
        while (true)
        {
            double t = Math.Min((clock.Elapsed - started).TotalMilliseconds / Math.Max(milliseconds, 1), 1);
            double e = t * t * (3 - 2 * t);
            cursor = new Point(from.X + (to.X - from.X) * e, from.Y + (to.Y - from.Y) * e);
            if (t >= 1) break;
            await Task.Delay(12);
        }
    }

    /// <summary>クリックした印（円の波紋）を出します。</summary>
    public void Click() => lastClick = Elapsed;

    /// <summary>押したキーを、画面の左下に約 1 秒表示します。</summary>
    public void ShowKey(string text)
    {
        keyText = text;
        keyShownAt = Elapsed;
    }

    // ---- 描画 ----

    private void CaptureOnce()
    {
        window.UpdateLayout();
        var pixels = new byte[CanvasWidth * CanvasHeight * 4];
        var bitmap = new RenderTargetBitmap(CanvasWidth, CanvasHeight, 96, 96, PixelFormats.Pbgra32);

        double contentWidth = content.ActualWidth, contentHeight = content.ActualHeight;
        if (contentWidth <= 0 || contentHeight <= 0) return;
        if (Math.Abs(contentWidth - CanvasWidth) < 0.5 && Math.Abs(contentHeight - CanvasHeight) < 0.5)
        {
            bitmap.Render(content);
        }
        else
        {
            // 全画面のように大きさが違うときは、縦横比を保って収め、余りは黒にします。
            var scaled = new DrawingVisual();
            using (var dc = scaled.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, CanvasWidth, CanvasHeight));
                double scale = Math.Min(CanvasWidth / contentWidth, CanvasHeight / contentHeight);
                dc.PushTransform(new TranslateTransform((CanvasWidth - contentWidth * scale) / 2, (CanvasHeight - contentHeight * scale) / 2));
                dc.PushTransform(new ScaleTransform(scale, scale));
                var brush = new VisualBrush(content)
                {
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, contentWidth, contentHeight),
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(0, 0, contentWidth, contentHeight),
                    Stretch = Stretch.Fill,
                };
                dc.DrawRectangle(brush, null, new Rect(0, 0, contentWidth, contentHeight));
                dc.Pop();
                dc.Pop();
            }
            bitmap.Render(scaled);
        }
        bitmap.Render(DrawOverlay());
        bitmap.CopyPixels(pixels, CanvasWidth * 4, 0);

        if (lastPixels is not null && pixels.AsSpan().SequenceEqual(lastPixels)) return;
        lastPixels = pixels;
        var path = Path.Combine(frameDirectory, $"f{frames.Count:D5}.png");
        frames.Add((Elapsed, path));
        var frozen = BitmapSource.Create(CanvasWidth, CanvasHeight, 96, 96, PixelFormats.Pbgra32, null, pixels, CanvasWidth * 4);
        frozen.Freeze();
        writers.Add(Task.Run(() =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frozen));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }));
    }

    private Visual DrawOverlay()
    {
        var visual = new DrawingVisual();
        using var dc = visual.RenderOpen();
        var now = Elapsed;

        if (keyText is not null)
        {
            double age = (now - keyShownAt).TotalMilliseconds;
            if (age is >= 0 and < 1200)
            {
                double alpha = age < 900 ? 1 : 1 - (age - 900) / 300;
                var text = new FormattedText(keyText, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface("Yu Gothic UI, Segoe UI"), 24, Brushes.White, 1.0);
                var box = new Rect(24, CanvasHeight - 168, text.Width + 36, text.Height + 16);
                dc.PushOpacity(alpha);
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(0xE0, 0x1F, 0x29, 0x37)), null, box, 8, 8);
                dc.DrawText(text, new Point(box.X + 18, box.Y + 8));
                dc.Pop();
            }
        }

        if (!cursorVisible) return visual;

        double click = (now - lastClick).TotalMilliseconds;
        if (click is >= 0 and < 450)
        {
            double t = click / 450;
            dc.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb((byte)(200 * (1 - t)), 0x17, 0x6B, 0xD9)), 3),
                cursor, 8 + 22 * t, 8 + 22 * t);
        }
        if (cursorPressed)
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(0x50, 0x17, 0x6B, 0xD9)), null, cursor, 15, 15);

        // 矢印の先が cursor の位置に来るようにします。
        var arrow = new StreamGeometry();
        using (var g = arrow.Open())
        {
            g.BeginFigure(new Point(0, 0), true, true);
            g.PolyLineTo([new Point(0, 18), new Point(4.6, 13.8), new Point(7.6, 21), new Point(10.6, 19.8),
                new Point(7.7, 12.8), new Point(13.5, 12.4)], true, false);
        }
        arrow.Transform = new TranslateTransform(cursor.X, cursor.Y);
        dc.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1.3) { LineJoin = PenLineJoin.Round }, arrow);
        return visual;
    }
}
