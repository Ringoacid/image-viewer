using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using ImageViewer.Models;

namespace ImageViewer.Views.UserControls;

/// <summary>
/// ズーム・スクロール・右ドラッグ操作に対応した画像ビューア。
/// </summary>
public partial class ViewerImage : UserControl
{
    private const double ZoomFactor = 1.1;
    private const double MinManualZoom = 0.1;
    private const double MaxZoom = 10.0;
    // 枠は画像の上に描くため、テーマではなく画像の上で見分けやすい色を使います。
    private static readonly Brush TextRegionFill = Freeze(new SolidColorBrush(Color.FromArgb(0x30, 0x17, 0x6B, 0xD9)));
    private static readonly Brush TextRegionStroke = Freeze(new SolidColorBrush(Color.FromRgb(0x17, 0x6B, 0xD9)));

    public static readonly DependencyProperty ImageSourceProperty =
        DependencyProperty.Register(
            nameof(ImageSource),
            typeof(ImageSource),
            typeof(ViewerImage),
            new FrameworkPropertyMetadata(null, OnImageSourceChanged));

    public static readonly DependencyProperty PreserveViewportOnFrameChangeProperty =
        DependencyProperty.Register(
            nameof(PreserveViewportOnFrameChange), typeof(bool), typeof(ViewerImage),
            new PropertyMetadata(false, OnFrameChangeModeChanged));

    public bool PreserveViewportOnFrameChange
    {
        get => (bool)GetValue(PreserveViewportOnFrameChangeProperty);
        set => SetValue(PreserveViewportOnFrameChangeProperty, value);
    }

    private static readonly DependencyPropertyKey ZoomPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(Zoom),
            typeof(double),
            typeof(ViewerImage),
            new FrameworkPropertyMetadata(1.0));

    public static readonly DependencyProperty ZoomProperty = ZoomPropertyKey.DependencyProperty;

    public static readonly DependencyProperty IsFullScreenProperty = DependencyProperty.Register(
        nameof(IsFullScreen), typeof(bool), typeof(ViewerImage), new PropertyMetadata(false, OnFullScreenChanged));
    public bool IsFullScreen
    {
        get => (bool)GetValue(IsFullScreenProperty);
        set => SetValue(IsFullScreenProperty, value);
    }

    private static void OnFullScreenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var viewer = (ViewerImage)d;
        var visibility = (bool)e.NewValue ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        viewer.scrollViewer.HorizontalScrollBarVisibility = visibility;
        viewer.scrollViewer.VerticalScrollBarVisibility = visibility;
        viewer.UpdateTextOverlay();
        if (viewer._fitMode) viewer.QueueFit();
    }

    /// <summary>画像に重ねて表示する、文字認識で見つけた行。null の場合は表示しません。</summary>
    public static readonly DependencyProperty TextRegionsProperty = DependencyProperty.Register(
        nameof(TextRegions), typeof(IReadOnlyList<OcrTextLine>), typeof(ViewerImage),
        new PropertyMetadata(null, (d, _) => ((ViewerImage)d).UpdateTextOverlay()));

    public IReadOnlyList<OcrTextLine>? TextRegions
    {
        get => (IReadOnlyList<OcrTextLine>?)GetValue(TextRegionsProperty);
        set => SetValue(TextRegionsProperty, value);
    }

    public ImageSource? ImageSource
    {
        get => (ImageSource?)GetValue(ImageSourceProperty);
        set => SetValue(ImageSourceProperty, value);
    }

    /// <summary>100% 表示を 1.0 とする現在の倍率。</summary>
    public double Zoom => (double)GetValue(ZoomProperty);

    private double _imageWidth;
    private double _imageHeight;
    private bool _fitMode = true;
    private bool _fitQueued;
    private bool _isPanning;
    private Point _lastPanPosition;
    private Point _panStartPosition;
    private bool _panMoved;
    private Cursor? _cursorBeforePan;
    private Window? _ownerWindow;
    private bool _resetOnNextSourceChange = true;

    public ViewerImage()
    {
        InitializeComponent();
        scrollViewer.ScrollChanged += (_, _) => UpdateCopySelectionButton();
        textOverlayBox.SizeChanged += (_, _) => UpdateCopySelectionButton();
    }

    private static void OnImageSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ViewerImage control) return;

        if (control.PreserveViewportOnFrameChange && !control._resetOnNextSourceChange
            && e.NewValue is BitmapSource frame
            && frame.PixelWidth == control._imageWidth && frame.PixelHeight == control._imageHeight)
        {
            // アニメーションのフレーム更新ではズーム、スクロール、ドラッグを維持する。
            control.image.Source = frame;
            return;
        }
        control._resetOnNextSourceChange = false;

        control.EndPan();
        // BitmapSource の DPI メタデータに関わらず、1ピクセルを1 DIPで表示する。
        if (e.NewValue is BitmapSource bitmap)
        {
            control._imageWidth = bitmap.PixelWidth;
            control._imageHeight = bitmap.PixelHeight;
        }
        else if (e.NewValue is ImageSource source)
        {
            control._imageWidth = source.Width;
            control._imageHeight = source.Height;
        }
        else
        {
            control._imageWidth = 0;
            control._imageHeight = 0;
        }

        control._fitMode = true;
        control.UpdateTextOverlay();
        // Loaded 優先度の再計算は描画より後になるため、新画像の表示前に倍率を確定する。
        control.SetZoom(control.GetFitZoom());
        control.image.Source = e.NewValue as ImageSource;
        control.scrollViewer.ScrollToHorizontalOffset(0);
        control.scrollViewer.ScrollToVerticalOffset(0);
        control.QueueFit();
    }

    private static void OnFrameChangeModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (!(bool)e.NewValue) ((ViewerImage)d)._resetOnNextSourceChange = true;
    }

    public void ZoomIn() => ZoomAtViewportCenter(Zoom * ZoomFactor);

    public void ZoomOut() => ZoomAtViewportCenter(Zoom / ZoomFactor);

    public void ActualSize() => ZoomAtViewportCenter(1.0);

    public void FitToWindow()
    {
        _fitMode = true;
        EndPan();
        ApplyFit();
        QueueFit();
    }

    private bool HasImage => _imageWidth > 0 && _imageHeight > 0;

    private void ZoomAtViewportCenter(double zoom)
    {
        if (!HasImage) return;
        var center = new Point(scrollViewer.ViewportWidth / 2, scrollViewer.ViewportHeight / 2);
        ApplyZoom(zoom, center);
    }

    private void ApplyZoom(double zoom, Point anchor)
    {
        if (!HasImage) return;

        _fitMode = false;
        // 大きい画像の「全体表示」が10%未満でも、そこから連続して拡大できる。
        var minimum = Math.Min(MinManualZoom, GetFitZoom());
        zoom = Math.Clamp(zoom, minimum, MaxZoom);
        if (Math.Abs(zoom - Zoom) < double.Epsilon) return;

        var oldOrigin = image.TranslatePoint(new Point(), scrollViewer);
        var imagePoint = new Point((anchor.X - oldOrigin.X) / Zoom, (anchor.Y - oldOrigin.Y) / Zoom);
        SetZoom(zoom);
        scrollViewer.UpdateLayout();

        // 中央配置の余白も含めて計算し、マウス位置／画面中央の画像座標を保持する。
        var newOrigin = image.TranslatePoint(new Point(), scrollViewer);
        scrollViewer.ScrollToHorizontalOffset(
            scrollViewer.HorizontalOffset + newOrigin.X + imagePoint.X * zoom - anchor.X);
        scrollViewer.ScrollToVerticalOffset(
            scrollViewer.VerticalOffset + newOrigin.Y + imagePoint.Y * zoom - anchor.Y);
    }

    private void SetZoom(double zoom)
    {
        SetValue(ZoomPropertyKey, zoom);
        image.Width = _imageWidth * zoom;
        image.Height = _imageHeight * zoom;
        UpdateTextOverlayStroke();
    }

    private void UpdateTextOverlay()
    {
        textOverlay.Children.Clear();
        ClearTextSelection();
        var lines = TextRegions;
        // 全画面では画像だけを表示するため、枠も選択も使いません。
        if (lines is null || lines.Count == 0 || !HasImage || IsFullScreen)
        {
            textOverlayBox.Visibility = Visibility.Collapsed;
            // 文字の上で全画面にした場合も、I ビームのカーソルを残さず全画面のカーソル制御に任せます。
            contentGrid.ClearValue(CursorProperty);
            return;
        }
        textLayer.Width = _imageWidth;
        textLayer.Height = _imageHeight;
        foreach (var line in lines)
        {
            textOverlay.Children.Add(new Polygon
            {
                Points = new PointCollection(line.Quad),
                Fill = TextRegionFill,
                Stroke = TextRegionStroke,
                StrokeLineJoin = PenLineJoin.Round,
            });
        }
        textOverlayBox.Visibility = Visibility.Visible;
        UpdateTextOverlayStroke();
    }

    private static Brush Freeze(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private void UpdateTextOverlayStroke()
    {
        // 枠は画像と一緒に拡大・縮小されるため、画面上で約 1.5px になるよう線の太さを戻します。
        double thickness = 1.5 / Math.Max(Zoom, 0.01);
        foreach (var polygon in textOverlay.Children.OfType<Polygon>()) polygon.StrokeThickness = thickness;
    }

    private double GetFitZoom()
    {
        // Auto のスクロールバーが消えた後の利用可能領域を基準にする。
        var width = scrollViewer.ActualWidth - scrollViewer.BorderThickness.Left
            - scrollViewer.BorderThickness.Right - scrollViewer.Padding.Left - scrollViewer.Padding.Right;
        var height = scrollViewer.ActualHeight - scrollViewer.BorderThickness.Top
            - scrollViewer.BorderThickness.Bottom - scrollViewer.Padding.Top - scrollViewer.Padding.Bottom;
        if (!HasImage || width <= 0 || height <= 0) return 1.0;

        return Math.Min(1.0, Math.Min(width / _imageWidth, height / _imageHeight));
    }

    private void ApplyFit()
    {
        if (!_fitMode || !HasImage || scrollViewer.ActualWidth <= 0 || scrollViewer.ActualHeight <= 0) return;
        SetZoom(GetFitZoom());
        scrollViewer.ScrollToHorizontalOffset(0);
        scrollViewer.ScrollToVerticalOffset(0);
    }

    private void QueueFit()
    {
        if (_fitQueued) return;
        _fitQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _fitQueued = false;
            ApplyFit();
        }));
    }

    private void ViewerImage_Loaded(object sender, RoutedEventArgs e)
    {
        _ownerWindow = Window.GetWindow(this);
        if (_ownerWindow is not null) _ownerWindow.Deactivated += OwnerWindow_Deactivated;
        ApplyFit();
        QueueFit();
    }

    private void ViewerImage_Unloaded(object sender, RoutedEventArgs e)
    {
        EndPan();
        if (_ownerWindow is not null) _ownerWindow.Deactivated -= OwnerWindow_Deactivated;
        _ownerWindow = null;
    }

    private void OwnerWindow_Deactivated(object? sender, EventArgs e) => EndPan();

    private void ViewerImage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_fitMode)
        {
            ApplyFit();
            QueueFit();
        }
    }

    private void ViewerImage_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!HasImage) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            var multiplier = Math.Pow(ZoomFactor, e.Delta / 120.0);
            ApplyZoom(Zoom * multiplier, e.GetPosition(scrollViewer));
        }
        else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            scrollViewer.ScrollToHorizontalOffset(scrollViewer.HorizontalOffset - e.Delta / 2.0);
        }
        else
        {
            scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset - e.Delta / 2.0);
        }

        e.Handled = true;
    }

    private void ViewerImage_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!HasImage) return;

        var position = e.GetPosition(scrollViewer);
        if (position.X < 0 || position.Y < 0 || position.X > scrollViewer.ViewportWidth
            || position.Y > scrollViewer.ViewportHeight) return;
        if (!scrollViewer.CaptureMouse()) return;

        Focus();
        _panStartPosition = position;
        _panMoved = false;
        _lastPanPosition = position;
        _cursorBeforePan = scrollViewer.Cursor;
        scrollViewer.SetCurrentValue(CursorProperty, Cursors.SizeAll);
        _isPanning = true;
        e.Handled = true;
    }

    private void ViewerImage_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanning)
        {
            if (UpdateTextSelectionOnMouseMove(e)) e.Handled = true;
            return;
        }
        if (e.RightButton != MouseButtonState.Pressed || !scrollViewer.IsMouseCaptured)
        {
            EndPan();
            return;
        }

        var position = e.GetPosition(scrollViewer);
        var fromStart = position - _panStartPosition;
        if (Math.Abs(fromStart.X) > SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(fromStart.Y) > SystemParameters.MinimumVerticalDragDistance) _panMoved = true;
        var movement = _lastPanPosition - position;
        scrollViewer.ScrollToHorizontalOffset(scrollViewer.HorizontalOffset + movement.X);
        scrollViewer.ScrollToVerticalOffset(scrollViewer.VerticalOffset + movement.Y);
        _lastPanPosition = position;
        e.Handled = true;
    }

    private void ViewerImage_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanning) return;
        bool moved = _panMoved;
        EndPan();
        // ドラッグせずに離した場合は処理済みにせず、右クリックとして ContextMenu を開かせます。
        if (moved) e.Handled = true;
    }

    private void ViewerImage_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isPanning && !scrollViewer.IsMouseCaptured) EndPan();
        if (isSelectingText && !contentGrid.IsMouseCaptured) EndTextSelection();
    }

    private void EndPan()
    {
        if (!_isPanning) return;
        _isPanning = false;
        scrollViewer.SetCurrentValue(CursorProperty, _cursorBeforePan);
        _cursorBeforePan = null;
        if (scrollViewer.IsMouseCaptured) scrollViewer.ReleaseMouseCapture();
    }
}
