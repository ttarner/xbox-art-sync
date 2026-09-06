using System.Windows;
using System.Windows.Threading;

namespace XboxArtSync.Gui;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += HandleUnhandledException;
        base.OnStartup(e);
    }

    private static void HandleUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"Unexpected error: {e.Exception.Message}", "XboxArtSync",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
