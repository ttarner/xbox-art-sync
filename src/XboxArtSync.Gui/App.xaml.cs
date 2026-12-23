using System.Windows;
using System.Windows.Threading;
using XboxArtSync.Gui.Infrastructure;
using XboxArtSync.Gui.Views;

namespace XboxArtSync.Gui;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
        Theming.Initialize();

        var window = new MainWindow();
        Theming.Attach(window);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Theming.Shutdown();
        base.OnExit(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"Unexpected error: {e.Exception.Message}", "XboxArtSync",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
