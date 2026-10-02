using System.Windows;

using ImageViewer.Helpers.Associations;

namespace ImageViewer;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (AssociationCommandLine.TryRun(e.Args, out int exitCode))
        {
            Shutdown(exitCode);
            return;
        }
        MainWindow = new ImageViewer.Views.Windows.ViewerWindow(e.Args);
        MainWindow.Show();
    }
}
