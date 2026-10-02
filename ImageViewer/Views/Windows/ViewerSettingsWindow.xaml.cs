using ImageViewer.ViewModels.Windows;
using ImageViewer.Helpers;
using System.ComponentModel;
using System.Windows;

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
