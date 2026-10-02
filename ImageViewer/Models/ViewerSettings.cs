namespace ImageViewer.Models;

/// <summary>
/// 画像ビューアの表示・起動設定と最後に表示した画像を保持します。
/// </summary>
public class ViewerSettings
{
    public bool RestoreLastImage { get; set; } = false;

    public bool PlayAnimations { get; set; } = true;

    public ThemePreference Theme { get; set; } = ThemePreference.System;

    public string? LastImagePath { get; set; }
}
