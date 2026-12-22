using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageViewer.Helpers;
using ImageViewer.Helpers.Ocr;
using ImageViewer.Helpers.Resident;
using ImageViewer.Helpers.Update;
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
    // 最後に読み込んだ、または保存した設定。ほかのウィンドウの変更で古くなるため、保存するときは変えた項目だけを渡します。
    private ViewerSettings settings;
    // まだ保存できていない変更。次に保存するときに、まとめて書きます。
    private readonly List<Action<ViewerSettings>> unsavedChanges = [];
    // 保存済みの設定を画面に反映している間は、保存し直しません。
    private bool isRefreshingSettings;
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
    // 向きを適用する前の、表示中の画像またはアニメーションのフレーム。
    private BitmapSource? displayedFrame;
    // 読み込んだ画像に対する表示中の向きと、画像ファイルに保存済みの向き。
    private ImageOrientation orientation;
    private ImageOrientation savedOrientation;
    private Task? orientationSaveLoop;
    private Task? orientationSaveWork;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(RotateClockwiseCommand))]
    [NotifyCanExecuteChangedFor(nameof(RotateCounterclockwiseCommand))]
    [NotifyCanExecuteChangedFor(nameof(FlipHorizontalCommand))]
    [NotifyCanExecuteChangedFor(nameof(FlipVerticalCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteImageCommand))]
    private bool isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImage))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyCanExecuteChangedFor(nameof(RecognizeTextCommand))]
    [NotifyCanExecuteChangedFor(nameof(RotateClockwiseCommand))]
    [NotifyCanExecuteChangedFor(nameof(RotateCounterclockwiseCommand))]
    [NotifyCanExecuteChangedFor(nameof(FlipHorizontalCommand))]
    [NotifyCanExecuteChangedFor(nameof(FlipVerticalCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyImageCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyPathCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShowInExplorerCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenWithCommand))]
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
    [ObservableProperty] private bool residentMode;
    [ObservableProperty] private bool keepOcrModelLoaded;
    [ObservableProperty] private bool playAnimations = true;
    [ObservableProperty] private bool preserveViewportOnFrameChange;
    [ObservableProperty] private bool isAnimationFrameLoading;
    [ObservableProperty] private bool confirmBeforeDelete = true;
    [ObservableProperty] private bool saveOrientationToFile;
    [ObservableProperty] private bool saveLossyWebP;
    [ObservableProperty] private bool saveAnimations;
    [ObservableProperty] private bool saveWithoutMetadata;

    /// <summary>Windows のダイアログの所有者にするウィンドウ。</summary>
    internal Func<IntPtr> GetOwnerHandle { get; set; } = () => IntPtr.Zero;

    /// <summary>ごみ箱へ移動する前の確認。引数はファイル名で、移動する場合に true を返します。ウィンドウが所有者を指定して差し替えます。</summary>
    internal Func<string, bool> ConfirmDeletion { get; set; } = name => MessageBox.Show(
        DeletionQuestion(name), AppInfo.DisplayName, MessageBoxButton.YesNo, MessageBoxImage.Question,
        MessageBoxResult.Yes) == MessageBoxResult.Yes;

    /// <summary>ごみ箱へ移動する処理。取り消した場合は false を返します。検証では差し替えて、利用者のごみ箱に送りません。</summary>
    internal Func<string, bool> MoveToRecycleBin { get; set; }

    /// <summary>
    /// フォルダーを表示しているエクスプローラーの並び順を読みます。引数はフォルダーと開いたファイルです。
    /// 開いたファイルを検索結果で選んでいる場合は、その検索結果を返します。
    /// 該当する窓がなければ null を返し、ファイル名の自然順で切り替えます。並び順の検証では、固定の順序を返す処理に差し替えます。
    /// </summary>
    internal Func<string, string?, Task<ExplorerViewItems?>> ReadExplorerOrder { get; set; } = ExplorerViewOrder.ReadAsync;

    /// <summary>文字列をクリップボードへ送る処理。README のデモ録画（tools/DemoRecorder）では差し替えて、利用者のクリップボードに触れません。</summary>
    internal Action<string> SetClipboardTextAction { get; set; } = Clipboard.SetText;

    internal static string DeletionQuestion(string name) => $"「{name}」をごみ箱へ移動しますか？";

    public bool HasImage => CurrentImage is not null;
    public OcrViewModel Ocr { get; }
    public UpdateViewModel Update { get; }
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
            UpdateSettings(saved => saved.Theme = value);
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
    public string FileName => CurrentImagePath is null ? AppInfo.DisplayName : Path.GetFileName(CurrentImagePath);
    public string WindowTitle => CurrentImagePath is null ? AppInfo.DisplayName : $"{FileName} — {AppInfo.DisplayName}";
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

    internal ViewerViewModel(ViewerSettingsStore? store, StaticImagePrefetch prefetch, UpdateViewModel? update = null)
    {
        imagePrefetch = prefetch;
        MoveToRecycleBin = path => ShellFileActions.MoveToRecycleBin(path, GetOwnerHandle());
        settingsStore = store ?? new ViewerSettingsStore();
        try { settings = settingsStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            settings = new ViewerSettings();
            StatusMessage = $"設定を読み込めませんでした。初期設定で起動します。 {ex.Message}";
        }
        // 初期化では保存を発生させません。
        restoreLastImage = settings.RestoreLastImage;
        residentMode = settings.ResidentMode;
        keepOcrModelLoaded = settings.KeepOcrModelLoaded;
        playAnimations = settings.PlayAnimations;
        confirmBeforeDelete = settings.ConfirmBeforeDelete;
        saveOrientationToFile = settings.SaveOrientationToFile;
        saveLossyWebP = settings.SaveLossyWebP;
        saveAnimations = settings.SaveAnimations;
        saveWithoutMetadata = settings.SaveWithoutMetadata;
        theme = Enum.IsDefined(settings.Theme) ? settings.Theme : ThemePreference.System;
        settings.Theme = theme;
        // 文字認識のファイルは設定と同じフォルダーに置きます。検証では一時フォルダーの設定を使うため、通常の保存先に触れません。
        string settingsDirectory = Path.GetDirectoryName(settingsStore.FilePath)!;
        Ocr = new OcrViewModel(Path.Combine(settingsDirectory, "ocr"));
        Ocr.SelectedModel = Enum.IsDefined(settings.OcrModel) ? settings.OcrModel : OcrModelKind.Small;
        settings.OcrModel = Ocr.SelectedModel;
        Ocr.PropertyChanged += Ocr_PropertyChanged;
        // 常駐の設定がオンのとき、閉じる際に PP-OCR のエンジンを手放さず、次のウィンドウへ引き継ぎます。
        Ocr.EngineCache = OcrEngineCache.Shared;
        Ocr.KeepEngine = settings.KeepOcrModelLoaded;
        Update = update ?? new UpdateViewModel(new AppUpdateService(downloadDirectory: Path.Combine(settingsDirectory, "updates")));
        Update.CheckForUpdatesOnStartup = settings.CheckForUpdatesOnStartup;
        Update.GetReopenImagePath = () => CurrentImagePath;
        Update.PropertyChanged += Update_PropertyChanged;
        playbackTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(10),
        };
        playbackTimer.Tick += PlaybackTimer_Tick;
    }

    partial void OnRestoreLastImageChanged(bool value)
    {
        UpdateSettings(saved => saved.RestoreLastImage = value);
    }

    partial void OnResidentModeChanged(bool value)
    {
        if (isRefreshingSettings) return;
        UpdateSettings(saved => saved.ResidentMode = value);
        ResidentService.ApplySettings(settings, changedByUser: true);
    }

    partial void OnKeepOcrModelLoadedChanged(bool value)
    {
        Ocr.KeepEngine = value;
        if (isRefreshingSettings) return;
        UpdateSettings(saved => saved.KeepOcrModelLoaded = value);
        ResidentService.ApplySettings(settings, changedByUser: true);
    }

    partial void OnConfirmBeforeDeleteChanged(bool value)
    {
        UpdateSettings(saved => saved.ConfirmBeforeDelete = value);
    }

    partial void OnSaveOrientationToFileChanged(bool value)
    {
        UpdateSettings(saved => saved.SaveOrientationToFile = value);
    }

    partial void OnSaveLossyWebPChanged(bool value)
    {
        UpdateSettings(saved => saved.SaveLossyWebP = value);
    }

    partial void OnSaveAnimationsChanged(bool value)
    {
        UpdateSettings(saved => saved.SaveAnimations = value);
    }

    partial void OnSaveWithoutMetadataChanged(bool value)
    {
        UpdateSettings(saved => saved.SaveWithoutMetadata = value);
    }

    private OrientationSaveOptions SaveOptions => new(SaveLossyWebP, SaveAnimations, SaveWithoutMetadata);

    partial void OnPlayAnimationsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAnimationFirstFrame));
        UpdateSettings(saved => saved.PlayAnimations = value);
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
            await FlushOrientationSaveAsync();
            string fullPath = Path.GetFullPath(path);
            bool isDirectory = Directory.Exists(fullPath);
            if (!isDirectory && (!File.Exists(fullPath) || !DirectoryImageCatalog.IsSupported(fullPath)))
                throw new IOException("対応する画像ファイルが見つかりません。");
            string directory = isDirectory ? fullPath : Path.GetDirectoryName(fullPath)!;
            // エクスプローラーで並べ替えた順に切り替えられるよう、フォルダーの列挙と並行して表示順を読みます。
            var catalog = Task.Run(() => DirectoryImageCatalog.Read(directory));
            var view = await ReadExplorerOrder(directory, isDirectory ? null : fullPath);
            // 検索結果から開いた場合は、フォルダーの画像ではなく検索結果の順に切り替えます。
            string[]? found = view is { IsFolder: false } ? DirectoryImageCatalog.FromView(view.Paths) : null;
            var paths = found is not null && found.Contains(fullPath, StringComparer.OrdinalIgnoreCase) ? found
                : DirectoryImageCatalog.ApplyViewOrder(await catalog, view?.IsFolder == true ? view.Paths : null);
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
            await PendingOrientationSaves.WaitAsync(paths[index]);
            // 起動時に渡された画像は、Program.Main が始めた読み込みの結果を使います。
            var bitmap = await StartupImageDecode.TakeAsync(paths[index], decodeAnimation)
                ?? await DecodeAsync(paths[index], decodeAnimation);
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
        try
        {
            await FlushOrientationSaveAsync();
            // 壊れた画像や削除済み画像はスキップして、最大一周で打ち切ります。
            int count = imagePaths.Length, start = currentIndex;
            var (shown, firstError) = await ShowFirstLoadableAsync(
                Enumerable.Range(1, count - 1).Select(offset => (start + direction * offset + count) % count));
            if (isClosed) return;
            if (!shown) StatusMessage = $"他に読み込める画像がありません。 {firstError}";
            else if (firstError is not null) StatusMessage = "読み込めない画像をスキップしました。";
        }
        finally { IsBusy = false; }
    }

    /// <summary>候補の順に読み込み、最初に読み込めた画像を表示します。読み込めなかった最初の理由も返します。</summary>
    private async Task<(bool Shown, string? FirstError)> ShowFirstLoadableAsync(IEnumerable<int> indices)
    {
        string? firstError = null;
        foreach (int index in indices)
        {
            try
            {
                StatusMessage = "画像を読み込み中…";
                bool decodeAnimation = PlayAnimations;
                var bitmap = await DecodeAsync(imagePaths[index], decodeAnimation);
                if (isClosed) { bitmap.Dispose(); return (false, firstError); }
                SetCurrentImage(index, bitmap, decodeAnimation);
                return (true, firstError);
            }
            catch (Exception ex) { firstError ??= ex.Message; }
        }
        return (false, firstError);
    }

    /// <summary>表示中の画像をごみ箱へ移動し、同じフォルダーの次の画像を表示します。</summary>
    [RelayCommand(CanExecute = nameof(CanEditImage))]
    private async Task DeleteImageAsync()
    {
        if (!CanEditImage()) return;
        string path = CurrentImagePath!;
        string name = Path.GetFileName(path);
        IsBusy = true;
        try
        {
            await FlushOrientationSaveAsync();
            RefreshSettings();
            if (isClosed || (ConfirmBeforeDelete && !ConfirmDeletion(name))) return;
            bool moved;
            try { moved = MoveToRecycleBin(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                StatusMessage = $"「{name}」をごみ箱へ移動できませんでした。 {ex.Message}";
                return;
            }
            if (isClosed) return;
            if (!moved)
            {
                StatusMessage = "ごみ箱への移動を取り消しました。";
                return;
            }

            string deleted = $"「{name}」をごみ箱へ移動しました。";
            // 削除した画像の位置に、次の画像が繰り上がります。最後の画像を削除した場合は先頭へ戻ります。
            int start = currentIndex;
            imagePaths = imagePaths.Where((_, index) => index != start).ToArray();
            int count = imagePaths.Length;
            var (shown, firstError) = count == 0 ? (false, null)
                : await ShowFirstLoadableAsync(Enumerable.Range(0, count).Select(offset => (start + offset) % count));
            if (isClosed) return;
            if (shown)
            {
                StatusMessage = firstError is null ? deleted : $"{deleted} 読み込めない画像をスキップしました。";
                return;
            }
            ClearCurrentImage();
            StatusMessage = count == 0 ? $"{deleted} 他の画像はありません。"
                : $"{deleted} 他に読み込める画像がありません。 {firstError}";
        }
        finally { IsBusy = false; }
    }

    /// <summary>画像を表示していない状態に戻します。</summary>
    private void ClearCurrentImage()
    {
        PausePlayback();
        InvalidateFrameRequests();
        imagePrefetch.Clear();
        pendingAnimationReload = false;
        pendingAnimationFrameIndex = -1;
        IsAnimationFrameLoading = false;
        ReleaseDecodedImage(decodedImage);
        decodedImage = null;
        decodedForAnimation = false;
        animationTimeline = null;
        displayedFrame = null;
        orientation = savedOrientation = ImageOrientation.Identity;
        imagePaths = [];
        currentIndex = -1;
        CurrentImagePath = null;
        CurrentImage = null;
        PositionText = "画像がありません";
        ImageDetails = "";
        OnPropertyChanged(nameof(HasMultipleImages));
        RefreshAnimationProperties();
        CancelRecognition();
        OcrResult = null;
        OcrMessage = "";
        // 削除した画像を、次回の起動時に開こうとしないようにします。
        UpdateSettings(saved => saved.LastImagePath = null);
    }

    private async Task<DecodedViewerImage> DecodeAsync(string path, bool decodeAnimation)
    {
        await PendingOrientationSaves.WaitAsync(path);
        return await imagePrefetch.LoadAsync(path, decodeAnimation);
    }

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
        // 回転・反転は画像ごとの表示です。保存した場合は、次に開いたときにファイルの内容として表示されます。
        orientation = savedOrientation = ImageOrientation.Identity;
        displayedFrame = bitmap;
        // 新しいファイルでは全体表示に戻し、同じファイルのフレーム更新では位置を維持します。
        PreserveViewportOnFrameChange = false;
        currentIndex = index;
        CurrentImagePath = imagePaths[index];
        FolderPath = Path.GetDirectoryName(CurrentImagePath)!;
        PositionText = $"{index + 1} / {imagePaths.Length}";
        OnPropertyChanged(nameof(HasMultipleImages));
        CurrentImage = bitmap;
        UpdateImageDetails();
        PreserveViewportOnFrameChange = image.IsAnimated;
        StatusMessage = "← → 画像切り替え   ·   Ctrl＋ホイール 拡大・縮小   ·   右ドラッグ 移動   ·   右クリック メニュー";
        string displayedPath = CurrentImagePath;
        UpdateSettings(saved => saved.LastImagePath = displayedPath);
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
        if (e.PropertyName == nameof(OcrViewModel.SelectedModel))
        {
            var model = Ocr.SelectedModel;
            UpdateSettings(saved => saved.OcrModel = model);
            RefreshRecognitionForNewImage();
        }
        if (e.PropertyName == nameof(OcrViewModel.IsInstalled) && !Ocr.IsInstalled)
        {
            CancelRecognition();
            OcrResult = null;
            OcrMessage = "";
        }
    }

    private void Update_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateViewModel.CheckForUpdatesOnStartup))
        {
            bool value = Update.CheckForUpdatesOnStartup;
            UpdateSettings(saved => saved.CheckForUpdatesOnStartup = value);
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
            SetClipboardTextAction(text);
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

    private bool CanEditImage() => HasImage && CurrentImagePath is not null && !IsBusy && !isClosed;

    [RelayCommand(CanExecute = nameof(CanEditImage))]
    private void RotateClockwise() => ChangeOrientation(orientation.RotateClockwise(), "右に 90° 回転しました。");

    [RelayCommand(CanExecute = nameof(CanEditImage))]
    private void RotateCounterclockwise() => ChangeOrientation(orientation.RotateCounterclockwise(), "左に 90° 回転しました。");

    [RelayCommand(CanExecute = nameof(CanEditImage))]
    private void FlipHorizontal() => ChangeOrientation(orientation.FlipHorizontal(), "左右に反転しました。");

    [RelayCommand(CanExecute = nameof(CanEditImage))]
    private void FlipVertical() => ChangeOrientation(orientation.FlipVertical(), "上下に反転しました。");

    private void ChangeOrientation(ImageOrientation next, string message)
    {
        if (!CanEditImage() || displayedFrame is null || decodedImage is null) return;
        RefreshSettings();
        orientation = next;
        // 静止画は全体表示に戻します。アニメーションは縦横の大きさが変わらなければ、倍率と位置を保ちます。
        CurrentImage = ApplyOrientation(displayedFrame);
        UpdateImageDetails();
        // 認識した文字の枠は回転前の位置を指すため、パネルを開いている場合は認識し直します。
        RefreshRecognitionForNewImage();
        string path = CurrentImagePath!;
        if (!SaveOrientationToFile) StatusMessage = message;
        else if (!ImageFileOrientation.IsSupported(path))
            StatusMessage = $"{message} この形式は上書き保存に対応していないため、表示だけを変更しました。";
        else if (orientationSaveLoop is not { IsCompleted: false })
        {
            // 保存中に続けて操作した場合は、実行中の保存が終わってから、最新の向きをまとめて保存します。
            orientationSaveLoop = SaveOrientationAsync(path);
        }
    }

    private BitmapSource ApplyOrientation(BitmapSource frame)
    {
        if (orientation.IsIdentity) return frame;
        var rotated = new TransformedBitmap(frame, orientation.ToTransform());
        rotated.Freeze();
        return rotated;
    }

    private async Task SaveOrientationAsync(string path)
    {
        // 保存の途中で設定をオフにした場合は、それ以降の向きを保存しません。
        while (!isClosed && SaveOrientationToFile && orientation != savedOrientation)
        {
            var target = orientation;
            // ファイルはすでに保存済みの向きになっているため、そこからの差分だけを適用します。
            var change = savedOrientation.Inverse().Then(target);
            var options = SaveOptions;
            StatusMessage = "向きを画像ファイルに保存しています…";
            // アニメーションはフレームごとに進み具合を表示します。
            var progress = new Progress<string>(step =>
            {
                if (!isClosed && orientationSaveWork is { IsCompleted: false }) StatusMessage = $"向きを画像ファイルに保存しています（{step}）…";
            });
            var work = Task.Run(() =>
            {
                var saved = ImageFileOrientation.Apply(path, change, options, progress);
                savedOrientation = target;
                return saved;
            });
            orientationSaveWork = work;
            OrientationSaveResult result;
            try { result = await work; }
            catch (OrientationSaveSkippedException ex)
            {
                // 設定や画像の内容により保存しなかった場合は、ファイルを変えずに表示だけを回転します。
                if (!isClosed) StatusMessage = $"{ex.Message} 表示だけを回転しています。";
                return;
            }
            catch (Exception ex)
            {
                // 読み取り専用のファイルや未対応のデータでも、表示の向きはそのまま使えます。
                if (!isClosed) StatusMessage = $"向きを保存できませんでした。表示だけを変更しています。 {ex.Message}";
                return;
            }
            if (isClosed) return;
            UpdateImageDetails();
            if (orientation == savedOrientation)
                StatusMessage = result == OrientationSaveResult.SavedWithoutMetadata
                    ? $"向きを「{Path.GetFileName(path)}」に保存しました。メタデータは引き継いでいません。"
                    : $"向きを「{Path.GetFileName(path)}」に保存しました。";
        }
    }

    /// <summary>画像を切り替える前に、表示中の画像の向きの保存が終わるのを待ちます。</summary>
    internal Task FlushOrientationSaveAsync() => orientationSaveLoop ?? Task.CompletedTask;

    /// <summary>
    /// 閉じるときに保存中の処理を終わらせ、続けて保存する予定だった最新の向きも保存します。
    /// アプリの実行中は背景で続け、常駐中のほかのウィンドウを止めません。プロセスの終了前に、残っている保存を待ちます。
    /// </summary>
    private void FinishOrientationSave()
    {
        if (orientationSaveLoop is not { IsCompleted: false } || CurrentImagePath is not { } path || !SaveOrientationToFile) return;
        var running = orientationSaveWork;
        var options = SaveOptions;
        var target = orientation;
        async Task FinishAsync()
        {
            try
            {
                if (running is not null) await running.ConfigureAwait(false);
                if (target != savedOrientation)
                    ImageFileOrientation.Apply(path, savedOrientation.Inverse().Then(target), options);
            }
            catch (Exception)
            {
                // 閉じた後は結果を表示できません。保存しなかった場合も、元のファイルはそのまま残ります。
            }
        }
        if (PendingOrientationSaves.ContinueInBackground) PendingOrientationSaves.Add(path, FinishAsync);
        else Task.Run(FinishAsync).Wait(TimeSpan.FromMinutes(10));
    }

    private void UpdateImageDetails()
    {
        if (CurrentImagePath is not { } path || CurrentImage is not { } image)
        {
            ImageDetails = "";
            return;
        }
        ImageDetails = $"{image.PixelWidth:N0} × {image.PixelHeight:N0} px  ·  {Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}"
            + FormatFileSize(path);
    }

    /// <summary>表示中の画像（回転・反転を含む）をクリップボードにコピーします。PNG 形式も加え、透明度を保ちます。</summary>
    [RelayCommand(CanExecute = nameof(HasImage))]
    private async Task CopyImageAsync()
    {
        if (CurrentImage is not { } image) return;
        try
        {
            byte[] png = await Task.Run(() =>
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                return stream.ToArray();
            });
            if (isClosed) return;
            var data = new DataObject();
            data.SetImage(image);
            data.SetData("PNG", new MemoryStream(png));
            Clipboard.SetDataObject(data, copy: true);
            StatusMessage = "画像をコピーしました。";
        }
        catch (Exception ex) when (ex is ExternalException or OutOfMemoryException or NotSupportedException)
        {
            if (!isClosed) StatusMessage = $"画像をコピーできませんでした。 {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasImage))]
    private void CopyPath()
    {
        if (CurrentImagePath is { } path) SetClipboardText(path, "ファイルのパスをコピーしました。");
    }

    [RelayCommand(CanExecute = nameof(HasImage))]
    private void ShowInExplorer()
    {
        if (CurrentImagePath is not { } path) return;
        try { ShellFileActions.ShowInExplorer(path); }
        catch (Exception ex) when (ex is COMException or ArgumentException or IOException)
        {
            StatusMessage = $"エクスプローラーで表示できませんでした。 {ex.Message}";
        }
    }

    /// <summary>Windows の「プログラムから開く」で、表示中の画像を別のアプリで開きます。</summary>
    [RelayCommand(CanExecute = nameof(HasImage))]
    private void OpenWith()
    {
        if (CurrentImagePath is not { } path) return;
        try { ShellFileActions.OpenWith(path, GetOwnerHandle()); }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or IOException)
        {
            StatusMessage = $"「プログラムから開く」を表示できませんでした。 {ex.Message}";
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

    /// <summary>Shift＋←/→ で再生位置を動かす量です。</summary>
    internal const double SeekStepMilliseconds = 1000;

    [RelayCommand(CanExecute = nameof(CanControlAnimation))]
    private void SeekBackward() => SeekBy(-SeekStepMilliseconds);

    [RelayCommand(CanExecute = nameof(CanControlAnimation))]
    private void SeekForward() => SeekBy(SeekStepMilliseconds);

    /// <summary>再生位置を前後に動かします。フレーム移動と違い、再生中は移動した位置から再生を続けます。</summary>
    private void SeekBy(double milliseconds)
    {
        bool wasPlaying = IsPlaying;
        PausePlayback();
        InvalidateFrameRequests();
        playbackElapsedMilliseconds = Math.Clamp(animationPositionMilliseconds + milliseconds, 0, AnimationDurationMilliseconds);
        DisplayAnimationPosition(playbackElapsedMilliseconds, animationTimeline!.GetFrameIndex(playbackElapsedMilliseconds));
        if (wasPlaying) StartPlayback();
    }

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
        displayedFrame = frame;
        CurrentImage = ApplyOrientation(frame);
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

    /// <summary>1 つの項目の変更を保存します。保存できなかった変更は、次に保存するときに一緒に書きます。</summary>
    private void UpdateSettings(Action<ViewerSettings> change)
    {
        if (isRefreshingSettings) return;
        change(settings);
        unsavedChanges.Add(change);
        SaveSettings();
    }

    /// <summary>まだ保存していない変更を保存します。変更がなければ何も書きません。</summary>
    public void SaveSettings()
    {
        if (unsavedChanges.Count == 0) return;
        try
        {
            settings = settingsStore.Update(saved =>
            {
                foreach (var change in unsavedChanges) change(saved);
            });
            unsavedChanges.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"設定を保存できませんでした。 {ex.Message}";
        }
    }

    /// <summary>
    /// ほかのウィンドウで変えた設定を反映します。設定画面を開くときと、画像ファイルを上書き・削除する直前に呼び、
    /// ほかのウィンドウでオフにした自動保存などを、古い設定のまま続けないようにします。
    /// 表示中の画像の見え方が変わる設定（テーマ、アニメーション、文字認識のモデル）は、このウィンドウの選択のままにします。
    /// </summary>
    public void RefreshSettings()
    {
        // 保存できていない変更があるときは、このウィンドウでの選択を優先します。
        if (unsavedChanges.Count > 0) return;
        ViewerSettings latest;
        try { latest = settingsStore.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return; }
        settings = latest;
        isRefreshingSettings = true;
        try
        {
            RestoreLastImage = latest.RestoreLastImage;
            ResidentMode = latest.ResidentMode;
            KeepOcrModelLoaded = latest.KeepOcrModelLoaded;
            ConfirmBeforeDelete = latest.ConfirmBeforeDelete;
            SaveOrientationToFile = latest.SaveOrientationToFile;
            SaveLossyWebP = latest.SaveLossyWebP;
            SaveAnimations = latest.SaveAnimations;
            SaveWithoutMetadata = latest.SaveWithoutMetadata;
            Update.CheckForUpdatesOnStartup = latest.CheckForUpdatesOnStartup;
        }
        finally { isRefreshingSettings = false; }
    }

    public void Close()
    {
        isClosed = true;
        FinishOrientationSave();
        CancelRecognition();
        Ocr.PropertyChanged -= Ocr_PropertyChanged;
        Ocr.Dispose();
        Update.PropertyChanged -= Update_PropertyChanged;
        Update.Dispose();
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
