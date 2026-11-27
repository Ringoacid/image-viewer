namespace ImageViewer.Helpers.Update;

/// <summary>更新情報の取得またはダウンロードに使った経路。</summary>
public enum AppUpdateSource
{
    GitHubApi,
    GhCli,
}

/// <summary>現在実行しているアプリの配布形式。</summary>
public enum AppInstallKind
{
    Installer,
    Portable,
}

/// <summary>GitHub Release に添付された配布ファイル。</summary>
public sealed record AppReleaseAsset(
    string Name,
    string DownloadUrl,
    long Size,
    string? Sha256);

/// <summary>GitHub Release の公開情報。</summary>
public sealed record AppReleaseInfo(
    string TagName,
    Version Version,
    string Name,
    string Body,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<AppReleaseAsset> Assets,
    AppUpdateSource Source);

/// <summary>更新確認の結果。</summary>
public sealed record AppUpdateCheckResult(
    Version CurrentVersion,
    AppReleaseInfo? LatestRelease,
    AppReleaseAsset? TargetAsset,
    AppInstallKind InstallKind,
    bool IsUpdateAvailable);

/// <summary>更新ファイルのダウンロード進捗。</summary>
public readonly record struct AppUpdateDownloadProgress(long DownloadedBytes, long TotalBytes)
{
    public bool IsIndeterminate => TotalBytes <= 0;
    public double Fraction => TotalBytes <= 0 ? 0 : Math.Clamp((double)DownloadedBytes / TotalBytes, 0, 1);
}

/// <summary>更新の確認・取得・適用中に発生した、利用者へ案内するエラー。</summary>
public sealed class AppUpdateException : Exception
{
    public AppUpdateException(string message) : base(message) { }
    public AppUpdateException(string message, Exception innerException) : base(message, innerException) { }
}
