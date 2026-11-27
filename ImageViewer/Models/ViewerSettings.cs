namespace ImageViewer.Models;

/// <summary>
/// 画像ビューアの表示・起動設定と最後に表示した画像を保持します。
/// </summary>
public class ViewerSettings
{
    /// <summary>利用する文字認識モデル。</summary>
    public OcrModelKind OcrModel { get; set; } = OcrModelKind.Small;

    /// <summary>
    /// ウィンドウを閉じてもアプリを常駐させ、画像を開くときの起動を速くするかどうか。
    /// 常駐中は通知領域にアイコンを表示し、Windows へのサインイン時にも自動で起動します。
    /// </summary>
    public bool ResidentMode { get; set; } = false;

    /// <summary>常駐中も、PP-OCR のモデルを GPU（VRAM）に読み込んだままにするかどうか。</summary>
    public bool KeepOcrModelLoaded { get; set; } = false;

    public bool RestoreLastImage { get; set; } = false;

    public bool PlayAnimations { get; set; } = true;

    public ThemePreference Theme { get; set; } = ThemePreference.System;

    /// <summary>画像をごみ箱へ移動する前に確認するかどうか。</summary>
    public bool ConfirmBeforeDelete { get; set; } = true;

    /// <summary>回転・反転を画像ファイルに自動で上書き保存するかどうか。</summary>
    public bool SaveOrientationToFile { get; set; } = false;

    /// <summary>非可逆圧縮の WebP も、画質が落ちることを承知で保存し直すかどうか。</summary>
    public bool SaveLossyWebP { get; set; } = false;

    /// <summary>アニメーション（GIF、APNG、WebP）も、全フレームを回転して保存するかどうか。</summary>
    public bool SaveAnimations { get; set; } = false;

    /// <summary>メタデータを引き継げない形式も保存するかどうか。</summary>
    public bool SaveWithoutMetadata { get; set; } = false;

    /// <summary>起動時に GitHub Releases から更新を自動確認するかどうか。</summary>
    public bool CheckForUpdatesOnStartup { get; set; } = true;

    public string? LastImagePath { get; set; }
}
