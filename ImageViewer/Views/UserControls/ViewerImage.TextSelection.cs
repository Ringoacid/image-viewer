using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ImageViewer.Helpers.Ocr;

namespace ImageViewer.Views.UserControls;

/// <summary>文字認識の結果を、画像の上でドラッグして選択する操作。</summary>
public partial class ViewerImage
{
    // 行の枠の外側でも、画面上でこの距離までは選択を始められます。
    private const double TextHitMargin = 4;
    private static readonly Brush SelectionFill = Freeze(new SolidColorBrush(Color.FromArgb(0x80, 0x17, 0x6B, 0xD9)));

    private OcrTextPosition? selectionAnchor;
    private OcrTextPosition? selectionFocus;
    private bool isSelectingText;

    /// <summary>コピーボタンで実行するコマンド。引数は選択した文字列です。</summary>
    public static readonly DependencyProperty CopyTextCommandProperty = DependencyProperty.Register(
        nameof(CopyTextCommand), typeof(ICommand), typeof(ViewerImage));

    public ICommand? CopyTextCommand
    {
        get => (ICommand?)GetValue(CopyTextCommandProperty);
        set => SetValue(CopyTextCommandProperty, value);
    }

    /// <summary>選択範囲が変わったときに発生します。</summary>
    public event EventHandler? TextSelectionChanged;

    /// <summary>画像の上で文字を選択できる状態かどうか。</summary>
    public bool HasTextRegions => TextRegions is { Count: > 0 } && textOverlayBox.Visibility == Visibility.Visible;

    /// <summary>マウスで範囲を選択している途中かどうか。</summary>
    public bool IsSelectingText => isSelectingText;

    public bool HasTextSelection => HasTextRegions && selectionAnchor is { } anchor && selectionFocus is { } focus && anchor != focus;

    public string SelectedText => HasTextSelection
        ? OcrTextLayout.GetText(TextRegions!, selectionAnchor!.Value, selectionFocus!.Value) : "";

    /// <summary>選択範囲を、行を改行でつないだ認識結果の文字列の中の位置で返します。</summary>
    public (int Start, int Length)? SelectedTextRange
    {
        get
        {
            if (!HasTextSelection) return null;
            int anchor = OcrTextLayout.TextOffset(TextRegions!, selectionAnchor!.Value);
            int focus = OcrTextLayout.TextOffset(TextRegions!, selectionFocus!.Value);
            return (Math.Min(anchor, focus), Math.Abs(focus - anchor));
        }
    }

    public void SelectAllText()
    {
        if (!HasTextRegions) return;
        var lines = TextRegions!;
        SetTextSelection(new OcrTextPosition(0, 0), new OcrTextPosition(lines.Count - 1, lines[^1].GlyphCount));
    }

    /// <summary>認識結果の文字列の中の範囲を、画像の上でも選択します。</summary>
    public void SelectTextRange(int start, int length)
    {
        if (!HasTextRegions) return;
        if (length <= 0)
        {
            ClearTextSelection();
            return;
        }
        SetTextSelection(OcrTextLayout.PositionAt(TextRegions!, start), OcrTextLayout.PositionAt(TextRegions!, start + length));
    }

    public void ClearTextSelection()
    {
        if (selectionAnchor is null && selectionFocus is null) return;
        SetTextSelection(null, null);
    }

    /// <summary>この位置（このコントロールの座標）に、選択できる文字があるかどうか。</summary>
    public bool HitTestText(Point position)
        => HasTextRegions && TextLineAt(TranslatePoint(position, textLayer)) is not null;

    private int? TextLineAt(Point imagePoint)
        => OcrTextLayout.LineAt(TextRegions!, imagePoint, TextHitMargin / Math.Max(Zoom, 0.01));

    private void ViewerImage_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!HasTextRegions || IsInsideCopyButton(e.OriginalSource)) return;
        if (BeginTextSelection(e.GetPosition(textLayer), e.ClickCount, captureMouse: true))
        {
            Focus();
            e.Handled = true;
        }
    }

    /// <summary>
    /// 画像のピクセル座標でクリックした位置から選択を始めます。ダブルクリックでは行全体を選択します。
    /// 文字のない場所では選択を解除し、false を返して既存の操作（ダブルクリックでの全画面など）に任せます。
    /// </summary>
    internal bool BeginTextSelection(Point imagePoint, int clickCount, bool captureMouse)
    {
        if (!HasTextRegions) return false;
        if (TextLineAt(imagePoint) is not int line)
        {
            ClearTextSelection();
            return false;
        }
        var lines = TextRegions!;
        if (clickCount >= 2)
        {
            // 日本語は単語の区切りが分からないため、ダブルクリックでは行全体を選択します。
            SetTextSelection(new OcrTextPosition(line, 0), new OcrTextPosition(line, lines[line].GlyphCount));
            return true;
        }
        if (captureMouse && !contentGrid.CaptureMouse()) return true;
        var position = new OcrTextPosition(line, OcrTextLayout.GlyphAt(lines[line], imagePoint));
        isSelectingText = true;
        contentGrid.Cursor = Cursors.IBeam;
        SetTextSelection(position, position);
        return true;
    }

    /// <summary>ドラッグ中の位置（画像のピクセル座標）まで選択を広げます。行の間では最も近い行を使います。</summary>
    internal void ExtendTextSelection(Point imagePoint)
    {
        if (!isSelectingText || !HasTextRegions) return;
        var lines = TextRegions!;
        int line = TextLineAt(imagePoint) ?? OcrTextLayout.NearestLine(lines, imagePoint);
        if (line >= 0) SetTextSelection(selectionAnchor, new OcrTextPosition(line, OcrTextLayout.GlyphAt(lines[line], imagePoint)));
    }

    private void ViewerImage_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!isSelectingText) return;
        EndTextSelection();
        e.Handled = true;
    }

    /// <summary>ドラッグ中は選択範囲を広げ、それ以外では文字の上でカーソルを I ビームにします。</summary>
    private bool UpdateTextSelectionOnMouseMove(MouseEventArgs e)
    {
        if (!HasTextRegions)
        {
            contentGrid.ClearValue(CursorProperty);
            return false;
        }
        var point = e.GetPosition(textLayer);
        if (!isSelectingText)
        {
            if (TextLineAt(point) is not null) contentGrid.Cursor = Cursors.IBeam;
            else contentGrid.ClearValue(CursorProperty);
            return false;
        }
        if (e.LeftButton != MouseButtonState.Pressed || !contentGrid.IsMouseCaptured)
        {
            EndTextSelection();
            return true;
        }
        ExtendTextSelection(point);
        return true;
    }

    internal void EndTextSelection()
    {
        bool wasSelecting = isSelectingText;
        isSelectingText = false;
        if (contentGrid.IsMouseCaptured) contentGrid.ReleaseMouseCapture();
        UpdateCopySelectionButton();
        // ドラッグ中の変化を待っていた側に、決まった選択範囲を知らせます。
        if (wasSelecting) TextSelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetTextSelection(OcrTextPosition? anchor, OcrTextPosition? focus)
    {
        if (selectionAnchor == anchor && selectionFocus == focus) return;
        selectionAnchor = anchor;
        selectionFocus = focus;
        selectionOverlay.Children.Clear();
        if (HasTextSelection)
        {
            foreach (var quad in OcrTextLayout.SelectionQuads(TextRegions!, anchor!.Value, focus!.Value))
                selectionOverlay.Children.Add(new Polygon { Points = new PointCollection(quad), Fill = SelectionFill });
        }
        UpdateCopySelectionButton();
        TextSelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>選択範囲の終わりの近くに、コピーボタンを置きます。ドラッグ中と、範囲が見えないときは隠します。</summary>
    private void UpdateCopySelectionButton()
    {
        if (!HasTextSelection || isSelectingText)
        {
            copySelectionButton.Visibility = Visibility.Collapsed;
            return;
        }
        var lastQuad = OcrTextLayout.SelectionQuads(TextRegions!, selectionAnchor!.Value, selectionFocus!.Value).Last();
        var corner = textLayer.TranslatePoint(lastQuad[2], selectionChrome);
        copySelectionButton.Visibility = Visibility.Visible;
        copySelectionButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = copySelectionButton.DesiredSize;
        double viewportWidth = scrollViewer.ViewportWidth, viewportHeight = scrollViewer.ViewportHeight;
        if (corner.X < 0 || corner.Y < 0 || corner.X > viewportWidth || corner.Y > viewportHeight)
        {
            copySelectionButton.Visibility = Visibility.Collapsed;
            return;
        }
        Canvas.SetLeft(copySelectionButton, Math.Clamp(corner.X - size.Width, 4, Math.Max(4, viewportWidth - size.Width - 4)));
        Canvas.SetTop(copySelectionButton, Math.Clamp(corner.Y + 6, 4, Math.Max(4, viewportHeight - size.Height - 4)));
    }

    private void CopySelectionButton_Click(object sender, RoutedEventArgs e)
    {
        var text = SelectedText;
        if (text.Length > 0 && CopyTextCommand?.CanExecute(text) == true) CopyTextCommand.Execute(text);
        Focus();
    }

    private bool IsInsideCopyButton(object source)
    {
        for (var node = source as DependencyObject; node is not null;
             node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, copySelectionButton)) return true;
        }
        return false;
    }
}
