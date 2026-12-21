namespace ImageViewer;

/// <summary>
/// 配布の形（GitHub 版か Microsoft Store 版か）によって変わる機能をまとめます。
/// Store 版は <c>dotnet publish -p:Distribution=Store</c> でビルドし、<c>STORE_BUILD</c> が定義されます。
/// </summary>
/// <remarks>
/// Store 版では、Store の決まりに合わない機能を外します。
/// <list type="bullet">
/// <item>既定のアプリの変更（UserChoice のハッシュの生成と、Windows の設定画面の自動操作）。ソースもビルドから外します。</item>
/// <item>GitHub Releases を見る自前の更新確認とインストール。更新は Store が届けます。</item>
/// <item>HKCU の Run を使うサインイン時の自動起動。MSIX ではレジストリへの書き込みが仮想化されて効かないためです。</item>
/// </list>
/// </remarks>
public static class AppEdition
{
#if STORE_BUILD
    public const bool IsStore = true;
#else
    public const bool IsStore = false;
#endif

    /// <summary>GitHub Releases から更新を確認し、インストールできるかどうか。</summary>
    public static bool SelfUpdateEnabled => !IsStore;

    /// <summary>既定のアプリを自分で変更する処理（関連付けの専用引数）を持つかどうか。</summary>
    public static bool ManagesDefaultAssociations => !IsStore;

    /// <summary>サインイン時の自動起動を HKCU の Run に登録できるかどうか。</summary>
    public static bool CanRegisterAutostart => !IsStore;

    /// <summary>常駐の通信の名前に付ける区別。Store 版と GitHub 版を両方入れても、互いの常駐プロセスへ渡さないようにします。</summary>
    internal static string ResidentNamePrefix => IsStore ? "ImageViewer.Store" : "ImageViewer";
}
