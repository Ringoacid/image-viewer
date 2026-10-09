using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageViewer.Helpers;
using ImageViewer.Models;
using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ImageViewer.ViewModels.Windows;

/// <summary>画像の閲覧とフォルダー内の移動、起動時の復元を管理します。</summary>
public partial class ViewerViewModel : ObservableObject
{
    private readonly ViewerSettingsStore settingsStore;
    private readonly ViewerSettings settings;
    private readonly StaticImagePrefetch imagePrefetch;
    private string[] imagePaths = [];
    private int currentIndex = -1;
    private bool isClosed;
    private ThemePreference theme = ThemePreference.System;
    private DecodedViewerImage? decodedImage;
    private AnimationTimeline? animationTimeline;
    private readonly DispatcherTimer playbackTimer;
    private readonly Stopwatch playbackClock = new();
    private double playbackElapsedMilliseconds;
    private double animationPositionMilliseconds;
    private int currentAnimationFrameIndex;
    private bool isPlaying;
    private bool decodedForAnimation;
    private bool pendingAnimationReload;
    private Task? animationFrameTask;
    private int pendingAnimationFrameIndex = -1;
    private long frameRequestEpoch;
    private long frameRequestSequence;
    private long renderedFrameRequestSequence;
    private int displayedAnimationFrameIndex;
    private CancellationTokenSource? recognitionCancellation;
    private BitmapSource? recognizedImage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextImageCommand))]
    private bool isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImage))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(RecognizeTextCommand))]
    private BitmapSource? currentImage;

    /// <summary>表示中の画像に対する文字認識の結果。画像が変わると消去します。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOcrResult))]
    [NotifyPropertyChangedFor(nameof(RecognizedText))]
    [NotifyPropertyChangedFor(nameof(OcrSummary))]
    [NotifyCanExecuteChangedFor(nameof(CopyRecognizedTextCommand))]
    private OcrResult? ocrResult;

    [ObservableProperty] private bool isOcrPanelOpen;
    [ObservableProperty] private string ocrMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileName))]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private string? currentImagePath;

    [ObservableProperty] private string folderPath = "";
    [ObservableProperty] private string positionText = "画像がありません";
    [ObservableProperty] private string imageDetails = "";
    [ObservableProperty] private string statusMessage = "画像を開くか、このウィンドウにドロップしてください。";
    [ObservableProperty] private bool restoreLastImage;
    [ObservableProperty] private bool playAnimations = true;
    [ObservableProperty] private bool preserveViewportOnFrameChange;
    [ObservableProperty] private bool isAnimationFrameLoading;

    public bool HasImage => CurrentImage is not null;
    public OcrViewModel Ocr { get; }
    public bool HasOcrResult => OcrResult is { Lines.Count: > 0 };
    public string RecognizedText => OcrResult?.Text ?? "";
    public string OcrSummary => OcrResult is null ? ""
        : $"{OcrResult.Lines.Count:N0} 行  ·  {OcrResult.Elapsed.TotalSeconds:0.0} 秒  ·  {OcrResult.Device}";
    public bool IsEmpty => !HasImage;
    public ThemePreference Theme
    {
        get => theme;
        set
        {
            if (!Enum.IsDefined(value)) value = ThemePreference.System;
            if (!SetProperty(ref theme, value)) return;
            settings.Theme = value;
            SaveSettings();
            OnPropertyChanged(nameof(IsSystemTheme));
            OnPropertyChanged(nameof(IsLightTheme));
            OnPropertyChanged(nameof(IsDarkTheme));
        }
    }
    public bool IsSystemTheme
    {
        get => Theme == ThemePreference.System;
        set { if (value) Theme = ThemePreference.System; }
    }
    public bool IsLightTheme
    {
        get => Theme == ThemePreference.Light;
        set { if (value) Theme = ThemePreference.Light; }
    }
    public bool IsDarkTheme
    {
        get => Theme == ThemePreference.Dark;
        set { if (value) Theme = ThemePreference.Dark; }
    }
    /// <summary>同じフォルダーに移動先の画像があるかどうか。読み込み中も変化しません。</summary>
    public bool HasMultipleImages => imagePaths.Length > 1;
    public string FileName => CurrentImagePath is null ? "Image Viewer" : Path.GetFileName(CurrentImagePath);
    public string WindowTitle => CurrentImagePath is null ? "Image Viewer" : $"{FileName} — Image Viewer";
    public bool ShowAnimationFirstFrame
    {
        get => !PlayAnimations;
        set => PlayAnimations = !value;
    }
    public bool HasAnimation => PlayAnimations && decodedImage?.IsAnimated == true;
    public int AnimationFrameCount => HasAnimation ? decodedImage!.Frames.Count : 0;
    public int CurrentAnimationFrameIndex => currentAnimationFrameIndex;
    public double AnimationDurationMilliseconds => HasAnimation ? animationTimeline!.DurationMilliseconds : 0;
    public bool IsPlaying
    {
        get => isPlaying;
        private set
        {
            if (SetProperty(ref isPlaying, value)) OnPropertyChanged(nameof(PlayPauseText));
        }
    }
    public string PlayPauseText => IsPlaying ? "一時停止" : "再生";
    public string AnimationFrameText => HasAnimation ? $"{displayedAnimationFrameIndex + 1:N0} / {AnimationFrameCount:N0} フレーム" : "";
    public string AnimationTimeText => HasAnimation
        ? $"{FormatPlaybackTime(animationPositionMilliseconds)} / {FormatPlaybackTime(AnimationDurationMilliseconds)}" : "";
    public double AnimationPositionMilliseconds
    {
        get => animationPositionMilliseconds;
        set
        {
            if (!HasAnimation || isClosed || !double.IsFinite(value)) return;
            PausePlayback();
            InvalidateFrameRequests();
            playbackElapsedMilliseconds = Math.Clamp(value, 0, AnimationDurationMilliseconds);
            DisplayAnimationPosition(playbackElapsedMilliseconds, animationTimeline!.GetFrameIndex(playbackElapsedMilliseconds));
        }
    }

    public ViewerViewModel(ViewerSettingsStore? store = null) : this(store, new StaticImagePrefetch()) { }

    internal ViewerViewModel(ViewerSettingsStore? store, StaticImagePrefetch prefetch)
    {
        imagePrefetch = prefetch;
        settingsStore = store ?? new ViewerSettingsStore();
        try { settings = settingsStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            settings = new ViewerSettings();
            StatusMessage = $"設定を読み込めませんでした。初期設定で起動します。 {ex.Message}";
        }
        // 初期化では保存を発生させません。
        restoreLastImage = settings.RestoreLastImage;
        playAnimations = settings.PlayAnimations;
        theme = Enum.IsDefined(settings.Theme) ? settings.Theme : ThemePreference.System;
        settings.Theme = theme;
        // 文字認識のファイルは設定と同じフォルダーに置きます。検証では一時フォルダーの設定を使うため、通常の保存先に触れません。
        Ocr = new OcrViewModel(Path.Combine(Path.GetDirectoryName(settingsStore.FilePath)!, "ocr"));
        Ocr.PropertyChanged += Ocr_PropertyChanged;
        playbackTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(10),
        };
        playbackTimer.Tick += PlaybackTimer_Tick;
    }

    partial void OnRestoreLastImageChanged(bool value)
    {
        settings.RestoreLastImage = value;
        SaveSettings();
    }

    partial void OnPlayAnimationsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAnimationFirstFrame));
        settings.PlayAnimations = value;
        SaveSettings();
        PausePlayback();
        InvalidateFrameRequests();
        playbackElapsedMilliseconds = 0;
        if (decodedImage is not null) DisplayAnimationPosition(0, 0);
        RefreshAnimationProperties();
        if (!value || isClosed) return;
        if (decodedForAnimation) StartPlayback();
        else if (CurrentImagePath is not null && IsAnimationFormat(CurrentImagePath))
        {
            pendingAnimationReload = true;
            ReloadAnimationIfNeeded();
        }
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (!value) ReloadAnimationIfNeeded();
    }

    private void ReloadAnimationIfNeeded()
    {
        if (IsBusy || isClosed || !pendingAnimationReload) return;
        pendingAnimationReload = false;
        if (PlayAnimations && CurrentImagePath is not null && !decodedForAnimation)
            _ = OpenPathAsync(CurrentImagePath);
    }

    public async Task InitializeAsync(string[] args)
    {
        if (args.Length > 0) await OpenPathAsync(args[0]);
        else if (RestoreLastImage && !string.IsNullOrWhiteSpace(settings.LastImagePath))
        {
            if (File.Exists(settings.LastImagePath)) await OpenPathAsync(settings.LastImagePath);
            else StatusMessage = "前回の画像が見つかりません。画像を開いてください。";
        }
    }

    private bool CanOpen() => !IsBusy;
    private bool CanNavigate() => !IsBusy && imagePaths.Length > 1;

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task OpenImageAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "画像を開く",
            Filter = $"画像ファイル|{string.Join(';', DirectoryImageCatalog.Extensions.Select(ext => $"*{ext}"))}|すべてのファイル|*.*",
            Multiselect = false, CheckFileExists = true
        };
        if (Directory.Exists(FolderPath)) dialog.InitialDirectory = FolderPath;
        if (dialog.ShowDialog() == true) await OpenPathAsync(dialog.FileName);
    }

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private async Task OpenFolderAsync()
    {
        var dialog = new OpenFolderDialog { Title = "画像のあるフォルダーを開く", Multiselect = false };
        if (Directory.Exists(FolderPath)) dialog.InitialDirectory = FolderPath;
        if (dialog.ShowDialog() == true) await OpenPathAsync(dialog.FolderName);
    }

    public async Task OpenPathAsync(string path)
    {
        if (IsBusy || isClosed) return;
        IsBusy = true;
        imagePrefetch.Clear();
        try
        {
            string fullPath = Path.GetFullPath(path);
            bool isDirectory = Directory.Exists(fullPath);
            if (!isDirectory && (!File.Exists(fullPath) || !DirectoryImageCatalog.IsSupported(fullPath)))
                throw new IOException("対応する画像ファイルが見つかりません。");
            string directory = isDirectory ? fullPath : Path.GetDirectoryName(fullPath)!;
            var paths = await Task.Run(() => DirectoryImageCatalog.Read(directory));
            if (isClosed) return;
            if (paths.Length == 0)
            {
                StatusMessage = "このフォルダーの直下に対応する画像がありません。";
                return;
            }
            int index = isDirectory ? 0 : Array.FindIndex(paths,
                item => string.Equals(item, fullPath, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new IOException("画像ファイルが移動または削除されました。");
            StatusMessage = "画像を読み込み中…";
            bool decodeAnimation = PlayAnimations;
            var bitmap = await DecodeAsync(paths[index], decodeAnimation);
            if (isClosed) { bitmap.Dispose(); return; }
            imagePaths = paths;
            SetCurrentImage(index, bitmap, decodeAnimation);
        }
        catch (Exception ex)
        {
            if (!isClosed) StatusMessage = $"画像を開けませんでした。 {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanNavigate))]
    private Task PreviousImageAsync() => NavigateAsync(-1);
    [RelayCommand(CanExecute = nameof(CanNavigate))]
    private Task NextImageAsync() => NavigateAsync(1);

    private async Task NavigateAsync(int direction)
    {
        if (!CanNavigate() || isClosed) return;
        IsBusy = true;
        string? firstError = null;
        try
        {
            // 壊れた画像や削除済み画像はスキップして、最大一周で打ち切ります。
            for (int offset = 1; offset < imagePaths.Length; offset++)
            {
                int index = (currentIndex + direction * offset + imagePaths.Length) % imagePaths.Length;
                try
                {
                    StatusMessage = "画像を読み込み中…";
                    bool decodeAnimation = PlayAnimations;
                    var bitmap = await DecodeAsync(imagePaths[index], decodeAnimation);
                    if (isClosed) { bitmap.Dispose(); return; }
                    SetCurrentImage(index, bitmap, decodeAnimation);
                    if (firstError is not null) StatusMessage = "読み込めない画像をスキップしました。";
                    return;
                }
                catch (Exception ex) { firstError ??= ex.Message; }
            }
            StatusMessage = $"他に読み込める画像がありません。 {firstError}";
        }
        finally { IsBusy = false; }
    }

    private Task<DecodedViewerImage> DecodeAsync(string path, bool decodeAnimation)
        => imagePrefetch.LoadAsync(path, decodeAnimation);

    private void SetCurrentImage(int index, DecodedViewerImage image, bool decodeAnimation)
    {
        PausePlayback();
        InvalidateFrameRequests();
        pendingAnimationReload = !decodeAnimation && PlayAnimations;
        var previousImage = decodedImage;
        decodedImage = image;
        pendingAnimationFrameIndex = -1;
        IsAnimationFrameLoading = false;
        ReleaseDecodedImage(previousImage);
        decodedForAnimation = decodeAnimation;
        animationTimeline = image.IsAnimated ? new AnimationTimeline(image.FrameDurations) : null;
        playbackElapsedMilliseconds = animationPositionMilliseconds = 0;
        currentAnimationFrameIndex = 0;
        displayedAnimationFrameIndex = 0;
        renderedFrameRequestSequence = frameRequestSequence;
        var bitmap = image.Frames[0];
        // 新しいファイルでは全体表示に戻し、同じファイルのフレーム更新では位置を維持します。
        PreserveViewportOnFrameChange = false;
        currentIndex = index;
        CurrentImagePath = imagePaths[index];
        FolderPath = Path.GetDirectoryName(CurrentImagePath)!;
        PositionText = $"{index + 1} / {imagePaths.Length}";
        ImageDetails = $"{bitmap.PixelWidth:N0} × {bitmap.PixelHeight:N0} px  ·  {Path.GetExtension(CurrentImagePath).TrimStart('.').ToUpperInvariant()}"
            + FormatFileSize(CurrentImagePath);
        OnPropertyChanged(nameof(HasMultipleImages));
        CurrentImage = bitmap;
        PreserveViewportOnFrameChange = image.IsAnimated;
        settings.LastImagePath = CurrentImagePath;
        StatusMessage = "← → 画像切り替え   ·   Ctrl＋ホイール 拡大・縮小   ·   右ドラッグ 移動";
        SaveSettings();
        RefreshAnimationProperties();
        StartPlayback();
        // 再生を始めた後に呼び出し、認識する場合はアニメーションを一時停止させます。
        RefreshRecognitionForNewImage();
        ScheduleNextImage();
    }

    partial void OnCurrentImageChanged(BitmapSource? value)
    {
        // アニメーションのフレームが変わったときは、前のフレームの枠を残しません。
        if (OcrResult is not null && !ReferenceEquals(value, recognizedImage))
        {
            OcrResult = null;
            OcrMessage = "表示中のフレームが変わりました。もう一度認識してください。";
        }
    }

    private void Ocr_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(OcrViewModel.IsInstalled) && !Ocr.IsInstalled)
        {
            CancelRecognition();
            OcrResult = null;
            OcrMessage = "";
        }
    }

    private bool CanRecognizeText() => HasImage && !isClosed;

    /// <summary>文字認識のパネルを開き、インストール済みであれば表示中の画像を認識します。</summary>
    [RelayCommand(CanExecute = nameof(CanRecognizeText))]
    private async Task RecognizeTextAsync()
    {
        IsOcrPanelOpen = true;
        // 未インストールのときは、パネルでダウンロードを案内するだけで通信しません。
        if (Ocr.IsInstalled) await RunRecognitionAsync();
    }

    /// <summary>パネルの案内から追加ファイルを取得し、そのまま表示中の画像を認識します。</summary>
    [RelayCommand]
    private async Task DownloadOcrAsync()
    {
        if (!Ocr.DownloadCommand.CanExecute(null)) return;
        await Ocr.DownloadCommand.ExecuteAsync(null);
        if (Ocr.IsInstalled && IsOcrPanelOpen && HasImage && !isClosed) await RunRecognitionAsync();
    }

    [RelayCommand]
    private void CloseOcrPanel()
    {
        IsOcrPanelOpen = false;
        CancelRecognition();
        OcrResult = null;
        OcrMessage = "";
    }

    [RelayCommand(CanExecute = nameof(HasOcrResult))]
    private void CopyRecognizedText() => SetClipboardText(RecognizedText, "認識した文字をコピーしました。");

    /// <summary>画像の上で選択した文字をコピーします。</summary>
    [RelayCommand]
    private void CopyText(string? text)
    {
        if (!string.IsNullOrEmpty(text)) SetClipboardText(text, "選択した文字をコピーしました。");
    }

    private void SetClipboardText(string text, string message)
    {
        try
        {
            Clipboard.SetText(text);
            StatusMessage = message;
        }
        catch (ExternalException ex)
        {
            StatusMessage = $"クリップボードにコピーできませんでした。 {ex.Message}";
        }
    }

    private void RefreshRecognitionForNewImage()
    {
        CancelRecognition();
        OcrResult = null;
        OcrMessage = "";
        // パネルを開いたまま画像を切り替えた場合は、新しい画像も続けて認識します。
        if (IsOcrPanelOpen && Ocr.IsInstalled) _ = RunRecognitionAsync();
    }

    private void CancelRecognition()
    {
        recognitionCancellation?.Cancel();
        recognitionCancellation = null;
    }

    private async Task RunRecognitionAsync()
    {
        if (CurrentImage is not { } image || !Ocr.IsInstalled || isClosed) return;
        CancelRecognition();
        var cancellation = recognitionCancellation = new CancellationTokenSource();
        // 再生中のフレームと枠がずれないよう、認識する前に一時停止します。
        PausePlayback();
        OcrResult = null;
        recognizedImage = image;
        OcrMessage = "文字を認識しています…";
        try
        {
            var result = await Ocr.RecognizeAsync(image, cancellation.Token);
            if (cancellation.IsCancellationRequested || isClosed) return;
            if (!ReferenceEquals(image, CurrentImage))
            {
                // 認識中にアニメーションを再生した場合は、別のフレームに枠を重ねません。
                OcrMessage = "表示中のフレームが変わりました。もう一度認識してください。";
                return;
            }
            OcrResult = result;
            OcrMessage = result.Lines.Count == 0 ? "文字が見つかりませんでした。" : "";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // ネイティブ DLL の読み込み、ONNX Runtime、OpenCV、メモリー不足など、失敗の原因が多岐にわたるため、
            // 画像を開く処理と同じく、パネルに表示してアプリを終了させません。
            if (!cancellation.IsCancellationRequested && !isClosed) OcrMessage = $"文字を認識できませんでした。 {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(recognitionCancellation, cancellation)) recognitionCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ScheduleNextImage()
    {
        // GIF/WebP の再生・再読み込みには先読みを持ち込まず、次の静止画だけを保持します。
        imagePrefetch.Schedule(!isClosed && imagePaths.Length > 1 && CurrentImagePath is not null
            && !IsAnimationFormat(CurrentImagePath) && decodedImage?.IsAnimated == false
            ? imagePaths[(currentIndex + 1) % imagePaths.Length] : null);
    }

    private bool CanControlAnimation() => HasAnimation && !isClosed;

    [RelayCommand(CanExecute = nameof(CanControlAnimation))]
    private void TogglePlayback()
    {
        if (IsPlaying) PausePlayback();
        else StartPlayback();
    }

    [RelayCommand(CanExecute = nameof(CanControlAnimation))]
    private void StopAnimation()
    {
        PausePlayback();
        InvalidateFrameRequests();
        playbackElapsedMilliseconds = 0;
        DisplayAnimationPosition(0, 0);
    }

    [RelayCommand(CanExecute = nameof(CanControlAnimation))]
    private void PreviousFrame() => StepFrame(-1);

    [RelayCommand(CanExecute = nameof(CanControlAnimation))]
    private void NextFrame() => StepFrame(1);

    private void StepFrame(int direction)
    {
        PausePlayback();
        InvalidateFrameRequests();
        int index = Math.Clamp(currentAnimationFrameIndex + direction, 0, AnimationFrameCount - 1);
        playbackElapsedMilliseconds = animationTimeline!.GetFrameStart(index);
        DisplayAnimationPosition(playbackElapsedMilliseconds, index);
    }

    private void StartPlayback()
    {
        if (!HasAnimation || isClosed || IsPlaying) return;
        if (animationPositionMilliseconds >= AnimationDurationMilliseconds)
        {
            InvalidateFrameRequests();
            playbackElapsedMilliseconds = 0;
            DisplayAnimationPosition(0, 0);
        }
        IsPlaying = true;
        playbackClock.Restart();
        playbackTimer.Start();
    }

    public void PausePlayback()
    {
        if (IsPlaying)
        {
            UpdatePlayback();
            playbackElapsedMilliseconds += playbackClock.Elapsed.TotalMilliseconds;
        }
        playbackTimer.Stop();
        playbackClock.Reset();
        IsPlaying = false;
    }

    private void PlaybackTimer_Tick(object? sender, EventArgs e) => UpdatePlayback();

    private void UpdatePlayback()
    {
        if (!IsPlaying || animationTimeline is null || decodedImage is null) return;
        var position = animationTimeline.Locate(playbackElapsedMilliseconds + playbackClock.Elapsed.TotalMilliseconds,
            decodedImage.LoopCount);
        DisplayAnimationPosition(position.Milliseconds, position.FrameIndex);
        if (position.IsComplete)
        {
            playbackTimer.Stop();
            playbackClock.Stop();
            IsPlaying = false;
        }
    }

    private void DisplayAnimationPosition(double milliseconds, int frameIndex)
    {
        if (decodedImage is null) return;
        if (SetProperty(ref animationPositionMilliseconds, milliseconds, nameof(AnimationPositionMilliseconds)))
            OnPropertyChanged(nameof(AnimationTimeText));
        if (currentAnimationFrameIndex != frameIndex)
        {
            currentAnimationFrameIndex = frameIndex;
            frameRequestSequence++;
            OnPropertyChanged(nameof(CurrentAnimationFrameIndex));
        }
        if (decodedImage.TryGetCachedFrame(frameIndex, out var frame))
        {
            pendingAnimationFrameIndex = -1;
            IsAnimationFrameLoading = false;
            DisplayDecodedFrame(frame!, frameIndex, frameRequestSequence);
        }
        else
        {
            // 長いアニメーションの未展開フレームは、入力操作を止めずに読み込みます。
            // 読み込み中の位置変更は最新の要求だけを残し、処理を積み上げません。
            pendingAnimationFrameIndex = frameIndex;
            IsAnimationFrameLoading = true;
            if (animationFrameTask?.IsCompleted != false)
                animationFrameTask = LoadPendingAnimationFramesAsync();
        }
    }

    private async Task LoadPendingAnimationFramesAsync()
    {
        try
        {
            while (!isClosed && decodedImage is not null && pendingAnimationFrameIndex >= 0)
            {
                var image = decodedImage;
                int frameIndex = pendingAnimationFrameIndex;
                long epoch = frameRequestEpoch;
                long sequence = frameRequestSequence;
                pendingAnimationFrameIndex = -1;
                try
                {
                    var frame = await Task.Run(() => image.Frames[frameIndex]);
                    if (!isClosed && ReferenceEquals(image, decodedImage) && epoch == frameRequestEpoch
                        && sequence >= renderedFrameRequestSequence)
                    {
                        bool isCurrentFrame = frameIndex == currentAnimationFrameIndex;
                        // デコードが表示時間より遅い場合も、完了したフレームを表示して再生を続けます。
                        // シーク中は最新位置だけを採用し、表示済みの新しいフレームへ巻き戻しません。
                        if (isCurrentFrame || (IsPlaying && pendingAnimationFrameIndex >= 0))
                        {
                            DisplayDecodedFrame(frame, frameIndex, sequence);
                            if (isCurrentFrame)
                            {
                                IsAnimationFrameLoading = false;
                                pendingAnimationFrameIndex = -1;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!isClosed && ReferenceEquals(image, decodedImage))
                    {
                        PausePlayback();
                        pendingAnimationFrameIndex = -1;
                        IsAnimationFrameLoading = false;
                        StatusMessage = $"アニメーションのフレームを読み込めませんでした。 {ex.Message}";
                    }
                }
            }
        }
        finally { animationFrameTask = null; }
    }

    private void DisplayDecodedFrame(BitmapSource frame, int frameIndex, long sequence)
    {
        CurrentImage = frame;
        renderedFrameRequestSequence = sequence;
        if (displayedAnimationFrameIndex == frameIndex) return;
        displayedAnimationFrameIndex = frameIndex;
        OnPropertyChanged(nameof(AnimationFrameText));
    }

    private void InvalidateFrameRequests()
    {
        frameRequestEpoch++;
        frameRequestSequence++;
    }

    private static void ReleaseDecodedImage(DecodedViewerImage? image)
    {
        // デコーダーの処理中に別ファイルへ移動した場合も、UI スレッドでは待ちません。
        if (image is not null) _ = Task.Run(image.Dispose);
    }

    private void RefreshAnimationProperties()
    {
        OnPropertyChanged(nameof(HasAnimation));
        OnPropertyChanged(nameof(AnimationFrameCount));
        OnPropertyChanged(nameof(CurrentAnimationFrameIndex));
        OnPropertyChanged(nameof(AnimationPositionMilliseconds));
        OnPropertyChanged(nameof(AnimationDurationMilliseconds));
        OnPropertyChanged(nameof(AnimationTimeText));
        OnPropertyChanged(nameof(AnimationFrameText));
        TogglePlaybackCommand.NotifyCanExecuteChanged();
        StopAnimationCommand.NotifyCanExecuteChanged();
        PreviousFrameCommand.NotifyCanExecuteChanged();
        NextFrameCommand.NotifyCanExecuteChanged();
    }

    private static bool IsAnimationFormat(string path) =>
        Path.GetExtension(path).Equals(".gif", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(path).Equals(".webp", StringComparison.OrdinalIgnoreCase);

    private static string FormatFileSize(string path)
    {
        long bytes;
        // 表示後に削除された場合などは、サイズを省略します。
        try { bytes = new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
        string[] units = ["B", "KB", "MB", "GB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"  ·  {bytes:N0} B" : $"  ·  {size:0.#} {units[unit]}";
    }

    private static string FormatPlaybackTime(double milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}")
            : string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");
    }

    public void SaveSettings()
    {
        try { settingsStore.Save(settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"設定を保存できませんでした。 {ex.Message}";
        }
    }

    public void Close()
    {
        isClosed = true;
        CancelRecognition();
        Ocr.PropertyChanged -= Ocr_PropertyChanged;
        Ocr.Dispose();
        imagePrefetch.Dispose();
        PausePlayback();
        InvalidateFrameRequests();
        playbackTimer.Tick -= PlaybackTimer_Tick;
        pendingAnimationFrameIndex = -1;
        IsAnimationFrameLoading = false;
        ReleaseDecodedImage(decodedImage);
        decodedImage = null;
        animationTimeline = null;
        RefreshAnimationProperties();
        SaveSettings();
    }
}
