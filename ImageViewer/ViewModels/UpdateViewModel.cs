using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageViewer.Helpers.Update;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace ImageViewer.ViewModels;

/// <summary>
/// GitHub Releases の公開 API を使ったアプリの更新確認とインストールを管理します。
/// </summary>
public partial class UpdateViewModel : ObservableObject, IDisposable
{
    private readonly AppUpdateService service;
    private readonly Action<string> openUrl;
    private CancellationTokenSource? activeCancellation;
    private AppUpdateCheckResult? latestCheckResult;
    private bool isDisposed;
    // 同じプロセスのほかのウィンドウと、同時に更新を適用しないための印です。
    private static int installInProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool isDownloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    [NotifyCanExecuteChangedFor(nameof(CheckForUpdatesCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool isInstalling;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyPropertyChangedFor(nameof(IsBannerVisible))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    [NotifyCanExecuteChangedFor(nameof(InstallUpdateCommand))]
    private bool hasUpdate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    private bool isUpToDate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBannerVisible))]
    private bool isBannerDismissed;

    /// <summary>更新を適用できなかった理由。通知バーと設定画面に、次の更新を始めるまで表示します。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyPropertyChangedFor(nameof(IsBannerVisible))]
    private string failureMessage = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryText))]
    [NotifyPropertyChangedFor(nameof(BannerMessage))]
    private string latestVersionText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReleaseUrl))]
    [NotifyCanExecuteChangedFor(nameof(OpenReleasePageCommand))]
    private string latestReleaseUrl = "";

    [ObservableProperty] private double downloadProgress;
    [ObservableProperty] private bool isDownloadIndeterminate;
    [ObservableProperty] private string downloadProgressText = "";
    [ObservableProperty] private string statusMessage = "";
    [ObservableProperty] private bool checkForUpdatesOnStartup = true;

    /// <summary>更新スクリプトの起動後に、アプリを終了するためのコールバック。</summary>
    internal Action? RequestShutdown { get; set; }

    /// <summary>更新後の再起動時に開き直す画像パスを返すコールバック。</summary>
    internal Func<string?>? GetReopenImagePath { get; set; }

    public UpdateViewModel(AppUpdateService? service = null)
        : this(service ?? new AppUpdateService(), DefaultOpenUrl)
    { }

    internal UpdateViewModel(AppUpdateService service, Action<string> openUrl)
    {
        this.service = service;
        this.openUrl = openUrl;
        if (service.TakeLastFailure() is { } reason)
            failureMessage = $"前回の更新を適用できませんでした。元のバージョンのまま起動しています。 {reason}";
        // 前回の更新で残った一時ファイルがあれば静かに片付けます。
        try { service.CleanupOldDownloads(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public string CurrentVersionText => service.CurrentVersion.ToString();
    public AppInstallKind InstallKind => service.InstallKind;
    public string InstallKindText => InstallKind == AppInstallKind.Installer ? "インストーラー版" : "ポータブル版";
    public bool IsBusy => IsChecking || IsDownloading || IsInstalling;
    public bool CanInstallUpdate => HasUpdate && !IsBusy && !isDisposed;
    public bool IsBannerVisible => (HasUpdate || FailureMessage.Length > 0) && !IsBannerDismissed;
    public bool HasReleaseUrl => IsAllowedHttpsUrl(LatestReleaseUrl);

    public string SummaryText => IsInstalling ? "更新を準備しています…"
        : IsDownloading ? "更新をダウンロードしています…"
        : IsChecking ? "更新を確認しています…"
        : FailureMessage.Length > 0 ? FailureMessage
        : HasUpdate ? $"新しいバージョン {LatestVersionText} が利用可能です"
        : IsUpToDate ? "最新のバージョンです"
        : $"現在のバージョン: {CurrentVersionText}";

    public string BannerMessage => HasUpdate
        ? $"新しいバージョン {LatestVersionText} が利用可能です"
        : "";

    /// <summary>起動時の自動確認。設定がオンのときだけ静かに確認し、失敗時は案内を表示しません。</summary>
    public async Task CheckForUpdatesOnStartupAsync()
    {
        if (!CheckForUpdatesOnStartup || IsBusy || isDisposed) return;
        await CheckInternalAsync(silentOnFailure: true);
    }

    private bool CanCheckForUpdates() => !IsBusy && !isDisposed;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync() => CheckInternalAsync(silentOnFailure: false);

    private async Task CheckInternalAsync(bool silentOnFailure)
    {
        // Store 版の更新は Store が届けるため、GitHub Releases には問い合わせません。
        if (!AppEdition.SelfUpdateEnabled || IsBusy || isDisposed) return;
        activeCancellation = new CancellationTokenSource();
        IsChecking = true;
        if (!silentOnFailure) StatusMessage = "";

        try
        {
            var result = await service.CheckForUpdateAsync(activeCancellation.Token);
            if (isDisposed) return;

            latestCheckResult = result;
            LatestReleaseUrl = result.LatestRelease?.HtmlUrl ?? "";

            if (result.IsUpdateAvailable && result.LatestRelease is not null)
            {
                LatestVersionText = result.LatestRelease.Version.ToString();
                HasUpdate = true;
                IsUpToDate = false;
                IsBannerDismissed = false;
                string sizeText = result.TargetAsset is { Size: > 0 } asset ? $"・{FormatSize(asset.Size)}" : "";
                StatusMessage = $"{result.LatestRelease.Name} を確認しました（{InstallKindText}{sizeText}）。";
            }
            else if (result.LatestRelease is not null && result.LatestRelease.Version > result.CurrentVersion
                && result.TargetAsset is null)
            {
                HasUpdate = false;
                IsUpToDate = false;
                LatestVersionText = result.LatestRelease.Version.ToString();
                if (!silentOnFailure)
                {
                    StatusMessage = $"新しいバージョン {LatestVersionText} が見つかりましたが、{InstallKindText}の配布ファイルが含まれていません。";
                }
            }
            else
            {
                HasUpdate = false;
                IsUpToDate = true;
                FailureMessage = "";
                LatestVersionText = result.LatestRelease?.Version.ToString() ?? "";
                if (!silentOnFailure) StatusMessage = $"お使いの{AppInfo.DisplayName} {CurrentVersionText} は最新です。";
            }
        }
        catch (OperationCanceledException)
        {
            if (!silentOnFailure && !isDisposed) StatusMessage = "更新の確認を中止しました。";
        }
        catch (Exception ex)
        {
            if (!silentOnFailure && !isDisposed)
                StatusMessage = $"更新を確認できませんでした。 {ex.Message}";
        }
        finally
        {
            activeCancellation?.Dispose();
            activeCancellation = null;
            IsChecking = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (latestCheckResult is not { IsUpdateAvailable: true, LatestRelease: { } release, TargetAsset: { } asset })
            return;
        if (Interlocked.Exchange(ref installInProgress, 1) != 0)
        {
            StatusMessage = FailureMessage = "ほかのウィンドウで更新しています。";
            return;
        }

        activeCancellation = new CancellationTokenSource();
        FailureMessage = "";
        IsDownloading = true;
        DownloadProgress = 0;
        IsDownloadIndeterminate = asset.Size <= 0;
        DownloadProgressText = asset.Size > 0 ? $"0.0 / {asset.Size / 1_000_000.0:0.0} MB" : "ダウンロード中…";
        StatusMessage = "更新ファイルをダウンロードしています…";

        try
        {
            var progress = new Progress<AppUpdateDownloadProgress>(value =>
            {
                IsDownloadIndeterminate = value.IsIndeterminate;
                DownloadProgress = value.Fraction;
                DownloadProgressText = value.TotalBytes > 0
                    ? $"{value.DownloadedBytes / 1_000_000.0:0.0} / {value.TotalBytes / 1_000_000.0:0.0} MB"
                    : $"{value.DownloadedBytes / 1_000_000.0:0.0} MB";
            });

            string downloadedPath = await service.DownloadAssetAsync(release, asset, progress, activeCancellation.Token);
            if (isDisposed) return;

            IsDownloading = false;
            IsInstalling = true;
            StatusMessage = "更新を適用するため、アプリを再起動します…";

            string? reopenPath = GetReopenImagePath?.Invoke();
            await Task.Run(() => service.LaunchUpdateInstall(downloadedPath, latestCheckResult.InstallKind, reopenPath));
            if (isDisposed) return;

            RequestShutdown?.Invoke();
        }
        catch (OperationCanceledException)
        {
            if (!isDisposed) StatusMessage = "更新のダウンロードを中止しました。";
        }
        catch (Exception ex)
        {
            if (!isDisposed)
            {
                StatusMessage = FailureMessage = $"更新をインストールできませんでした。 {ex.Message}";
                IsBannerDismissed = false;
            }
        }
        finally
        {
            activeCancellation?.Dispose();
            activeCancellation = null;
            IsDownloading = false;
            IsInstalling = false;
            IsDownloadIndeterminate = false;
            DownloadProgressText = "";
            Volatile.Write(ref installInProgress, 0);
        }
    }

    private bool CanCancel() => IsChecking || IsDownloading;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => activeCancellation?.Cancel();

    [RelayCommand]
    private void DismissBanner() => IsBannerDismissed = true;

    [RelayCommand(CanExecute = nameof(HasReleaseUrl))]
    private void OpenReleasePage()
    {
        if (!IsAllowedHttpsUrl(LatestReleaseUrl)) return;
        try { openUrl(LatestReleaseUrl); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            StatusMessage = $"リリースページを開けませんでした。 {ex.Message}";
        }
    }

    private static bool IsAllowedHttpsUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static void DefaultOpenUrl(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static string FormatSize(long bytes) => bytes >= 1_000_000_000
        ? $"約 {bytes / 1_000_000_000.0:0.0} GB"
        : $"約 {bytes / 1_000_000.0:0.0} MB";

    public void Dispose()
    {
        if (isDisposed) return;
        isDisposed = true;
        activeCancellation?.Cancel();
        activeCancellation?.Dispose();
        activeCancellation = null;
    }
}
