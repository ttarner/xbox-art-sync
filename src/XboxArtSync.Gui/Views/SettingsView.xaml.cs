using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using XboxArtSync.Gui.ViewModels;

namespace XboxArtSync.Gui.Views;

public partial class SettingsView : UserControl
{
    private bool _syncing;

    public SettingsView()
    {
        InitializeComponent();
        // PasswordBox.Password can't be bound, so copy the key in each time the panel opens.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is not true || DataContext is not ShellViewModel shell) return;
            _syncing = true;
            ApiKeyBox.Password = shell.Settings.ApiKey;
            _syncing = false;
        };
    }

    public void FocusApiKey()
    {
        ApiKeyBox.Focus();
        ApiKeyBox.SelectAll();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!_syncing && DataContext is ShellViewModel shell)
            shell.Settings.ApiKey = ApiKeyBox.Password;
    }

    private void OnNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        e.Handled = true;
    }
}
