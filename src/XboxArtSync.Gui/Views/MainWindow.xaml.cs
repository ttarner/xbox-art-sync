using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using XboxArtSync.Gui.ViewModels;

namespace XboxArtSync.Gui.Views;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _shell = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _shell;

        _shell.PickFolder = initial =>
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Choose the Xbox app's ThirdPartyLibraries folder",
                InitialDirectory = Directory.Exists(initial) ? initial : string.Empty
            };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        };
        _shell.FocusApiKey = () => Dispatcher.BeginInvoke(SettingsPanel.FocusApiKey, DispatcherPriority.ContextIdle);

        InputBindings.Add(new KeyBinding(new ViewModels.Command(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }), Key.F, ModifierKeys.Control));

        Loaded += async (_, _) => await _shell.InitializeAsync();
        Closed += (_, _) => _shell.Dispose();
    }
}
