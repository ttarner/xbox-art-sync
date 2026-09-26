using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using XboxArtSync.Gui.ViewModels;

namespace XboxArtSync.Gui;

public partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }

    public MainWindow()
    {
        InitializeComponent();
        ViewModel = new MainViewModel();
        DataContext = ViewModel;

        ViewModel.PickFolderAction = initialDir =>
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Select the Xbox ThirdPartyLibraries Directory",
                InitialDirectory = Directory.Exists(initialDir) ? initialDir : string.Empty
            };
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        };

        ViewModel.ConfirmAction = (message, title) =>
        {
            var result = MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question);
            return result == MessageBoxResult.Yes;
        };

        ViewModel.ShowMessageAction = (message, title) =>
        {
            MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        };

        ViewModel.ShowErrorAction = (message, title) =>
        {
            MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Error);
        };

        Loaded += MainWindow_Loaded;
        Closed += (_, _) => ViewModel.Dispose();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.InitializeAsync();
        SettingsApiKeyBox.Password = ViewModel.Settings.ApiKey;
        if (ViewModel.CanScan)
        {
            ViewModel.ScanCommand.Execute(null);
        }
    }

    private void PlatformFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && ViewModel is not null)
        {
            ViewModel.SelectedLibrary = tag;
        }
    }

    private void StatusFilter_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag } && ViewModel is not null)
        {
            ViewModel.StatusFilter = tag;
        }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.SearchText = string.Empty;
    }

    private void Backdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        ViewModel.IsSettingsOpen = false;
    }

    private void SettingsApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.Settings is not null)
        {
            ViewModel.Settings.ApiKey = SettingsApiKeyBox.Password;
        }
    }
}
