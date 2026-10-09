using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageViewer.Helpers.Ocr;
using ImageViewer.Models;
using OpenCvSharp;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageViewer.ViewModels;

/// <summary>
/// 文字認識の追加ファイルの取得・削除と、認識の実行を管理します。
/// 追加ファイルは、利用者がダウンロードを選んだときだけ取得します。
/// </summary>
public partial class OcrViewModel : ObservableObject, IDisposable
{
    private readonly OcrPackage package;
    private readonly SemaphoreSlim recognitionGate = new(1, 1);
    private PaddleOcrEngine? engine;
    private CancellationTokenSource? downloadCancellation;
    private int activeRecognitions;
    private bool isDisposed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotInstalled))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyCanExecuteChangedFor(nameof(DownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallCommand))]
    private bool isInstalled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyCanExecuteChangedFor(nameof(DownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelDownloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(UninstallCommand))]
    private bool isDownloading;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UninstallCommand))]
    private bool isRecognizing;

    [ObservableProperty] private double downloadProgress;
    [ObservableProperty] private string downloadProgressText = "";
    [ObservableProperty] private string statusMessage = "";
    [ObservableProperty] private string device = "";

    public OcrViewModel(string? rootDirectory = null, HttpClient? httpClient = null)
        : this(new OcrPackage(rootDirectory, httpClient)) { }

    internal OcrViewModel(OcrPackage package)
    {
        this.package = package;
        // ONNX Runtime を読み込む前に、前回削除しきれなかったファイルを片付けます。
        try { package.RemoveObsoleteFiles(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        isInstalled = package.IsInstalled;
    }

    public bool IsNotInstalled => !IsInstalled;
    public string InstallDirectory => package.InstallDirectory;
    public string DownloadSizeText => $"約{OcrPackage.DownloadBytes / 1_000_000.0:0} MB";
    public string InstalledSizeText => $"約{OcrPackage.InstalledBytes / 1_000_000.0:0} MB";
    public string SummaryText => IsDownloading ? "ダウンロード中…"
        : IsInstalled ? "インストール済み" : "インストールされていません";

    private bool CanDownload() => !IsInstalled && !IsDownloading && !isDisposed;

    /// <summary>ONNX Runtime、DirectML、PP-OCRv6 small を取得します。</summary>
    [RelayCommand(CanExecute = nameof(CanDownload))]
    private async Task DownloadAsync()
    {
        downloadCancellation = new CancellationTokenSource();
        IsDownloading = true;
        StatusMessage = "";
        DownloadProgress = 0;
        try
        {
            var progress = new Progress<OcrDownloadProgress>(value =>
            {
                DownloadProgress = value.Fraction;
                DownloadProgressText = $"{value.DownloadedBytes / 1_000_000.0:0.0} / {value.TotalBytes / 1_000_000.0:0.0} MB";
            });
            await package.InstallAsync(progress, downloadCancellation.Token);
            IsInstalled = package.IsInstalled;
            StatusMessage = "文字認識を使えるようになりました。";
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "ダウンロードを中止しました。";
        }
        catch (Exception ex)
        {
            // 通信、保存、検証のどの失敗でも、案内を表示してアプリを終了させません。
            StatusMessage = $"ダウンロードできませんでした。 {ex.Message}";
        }
        finally
        {
            downloadCancellation.Dispose();
            downloadCancellation = null;
            IsDownloading = false;
            DownloadProgressText = "";
        }
    }

    [RelayCommand(CanExecute = nameof(IsDownloading))]
    private void CancelDownload() => downloadCancellation?.Cancel();

    private bool CanUninstall() => IsInstalled && !IsDownloading && !IsRecognizing;

    [RelayCommand(CanExecute = nameof(CanUninstall))]
    private void Uninstall()
    {
        engine?.Dispose();
        engine = null;
        Device = "";
        try
        {
            bool removed = package.Uninstall();
            StatusMessage = removed ? "文字認識のファイルを削除しました。"
                : "文字認識のファイルを削除しました。使用中のファイルは次回の起動時に削除されます。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"文字認識のファイルを削除できませんでした。 {ex.Message}";
        }
        IsInstalled = package.IsInstalled;
    }

    /// <summary>表示中の画像から文字を認識します。最初の実行ではモデルを読み込むため時間がかかります。</summary>
    public async Task<OcrResult> RecognizeAsync(BitmapSource bitmap, CancellationToken cancellationToken)
    {
        if (!IsInstalled) throw new InvalidOperationException("文字認識のファイルがインストールされていません。");
        if (!bitmap.IsFrozen) bitmap = bitmap.Clone();
        if (!bitmap.IsFrozen) bitmap.Freeze();

        activeRecognitions++;
        IsRecognizing = true;
        try
        {
            // ONNX Runtime のセッションを共有するため、認識は 1 枚ずつ行います。
            await recognitionGate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (engine is null)
                {
                    // モデルの読み込みは画像ごとのキャンセルと切り離し、読み込んだら必ず保持します。
                    var directory = package.InstallDirectory;
                    engine = await Task.Run(() => PaddleOcrEngine.Create(directory));
                    Device = engine.Device;
                }
                var current = engine;
                var result = await Task.Run(() =>
                {
                    using var bgr = ToBgrMat(bitmap);
                    return current.Recognize(bgr, cancellationToken);
                }, cancellationToken);
                // GPU で失敗して CPU に切り替えた場合も、表示を合わせます。
                Device = current.Device;
                if (isDisposed) throw new OperationCanceledException(cancellationToken);
                return result;
            }
            finally
            {
                recognitionGate.Release();
            }
        }
        finally
        {
            IsRecognizing = --activeRecognitions > 0;
            // 認識中にウィンドウが閉じられた場合は、実行が終わってからモデルを解放します。
            if (isDisposed && activeRecognitions == 0)
            {
                engine?.Dispose();
                engine = null;
            }
        }
    }

    /// <summary>WPF の画像を BGR の 8 ビット画像にします。透明な部分は白い背景に重ねます。</summary>
    internal static Mat ToBgrMat(BitmapSource bitmap)
    {
        BitmapSource bgra = bitmap.Format == PixelFormats.Bgra32
            ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        int width = bgra.PixelWidth, height = bgra.PixelHeight, stride = width * 4;
        var pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);
        var bgr = new byte[width * height * 3];
        for (int i = 0, j = 0; i < pixels.Length; i += 4, j += 3)
        {
            int alpha = pixels[i + 3];
            for (int c = 0; c < 3; c++)
                bgr[j + c] = (byte)((pixels[i + c] * alpha + 255 * (255 - alpha) + 127) / 255);
        }
        var mat = new Mat(height, width, MatType.CV_8UC3);
        Marshal.Copy(bgr, 0, mat.Data, bgr.Length);
        return mat;
    }

    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;
        downloadCancellation?.Cancel();
        if (activeRecognitions > 0) return;
        engine?.Dispose();
        engine = null;
    }
}
