using ImageViewer.ViewModels.Windows;
using ImageViewer.Helpers;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace ImageViewer.Views.Windows;

public partial class ViewerSettingsWindow : Window
{
    public ViewerSettingsWindow(ViewerViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        AppVersionText.Text = $"{AppInfo.DisplayName}  バージョン {typeof(ViewerSettingsWindow).Assembly.GetName().Version}";
        if (AppEdition.IsStore) ApplyStoreEdition();
        _ = new ViewerThemeController(this, viewModel);
    }

    /// <summary>Store 版では、自前の更新確認を隠し、自動起動と関連付けの説明を Store 版に合わせます。</summary>
    private void ApplyStoreEdition()
    {
        UpdateSettingsCard.Visibility = Visibility.Collapsed;
        ResidentHelpBadge.ToolTip = "オンにすると、ウィンドウを閉じてもアプリを通知領域に残し、次に画像を開くときは常駐しているアプリがすぐ表示します。常駐中は、画像やデコーダーなどを解放して、メモリと CPU の使用量をできるだけ抑えます。Windows へのサインイン時にも、ウィンドウを開かずに自動で起動します（Windows の設定の「スタートアップ」で止めることもできます）。通知領域のアイコンの右クリックから終了できます。初期設定はオフです。";
        AssociationHelpBadge.ToolTip = $"対応する画像形式で{AppInfo.DisplayName}を選べます。既定のアプリにするには、Windows の設定で、使いたい形式を選んでください。";
    }

    private void HelpBadge_Loaded(object sender, RoutedEventArgs e)
    {
        // 説明は ToolTip の文字列で書きます。読み上げ用の説明にも使い、キーボードでも開けるよう ToolTip に包みます。
        if (sender is not FrameworkElement badge || badge.ToolTip is not string text) return;
        AutomationProperties.SetHelpText(badge, text);
        badge.ToolTip = new ToolTip { Content = text, PlacementTarget = badge, Placement = PlacementMode.Bottom };
    }

    private void HelpBadge_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { ToolTip: ToolTip tip }) tip.IsOpen = true;
    }

    private void HelpBadge_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { ToolTip: ToolTip tip }) tip.IsOpen = false;
    }

    private void HelpBadge_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // クリックやタッチでも、フォーカスを移して説明を開いたままにします。
        ((UIElement)sender).Focus();
        e.Handled = true;
    }

    private void DefaultApps_Click(object sender, RoutedEventArgs e)
    {
        try { DefaultAppsSettings.Open(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"Windowsの設定を開けませんでした。 {ex.Message}", AppInfo.DisplayName,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
