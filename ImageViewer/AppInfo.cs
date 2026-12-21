namespace ImageViewer;

/// <summary>アプリの名前です。</summary>
/// <remarks>
/// 画面に出す名前は <see cref="DisplayName"/> です。
/// <see cref="RegisteredName"/> は、Windows の RegisteredApplications の値の名前や、既定のアプリの設定画面の URI に使う内部の識別子で、
/// 1.8 以前から入れている利用者の登録を引き継ぐため、名前を変えた後も「Image Viewer」のままにします（画面には出ません）。
/// </remarks>
public static class AppInfo
{
    /// <summary>画面に出す名前（日本語）。</summary>
    public const string DisplayName = "アニメーション画像ビューアー";

    /// <summary>英語の名前。英語のインストーラーや文書、Store の英語の掲載で使います。</summary>
    public const string EnglishDisplayName = "Animated Image Viewer";

    /// <summary>RegisteredApplications の値の名前。画面には出ない識別子なので変えません。</summary>
    public const string RegisteredName = "Image Viewer";
}
