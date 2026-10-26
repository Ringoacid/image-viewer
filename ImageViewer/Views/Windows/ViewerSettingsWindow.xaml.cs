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
        AppVersionText.Text = $"バージョン {typeof(ViewerSettingsWindow).Assembly.GetName().Version}";
        _ = new ViewerThemeController(this, viewModel);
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
            MessageBox.Show(this, $"Windowsの設定を開けませんでした。 {ex.Message}", "Image Viewer",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
