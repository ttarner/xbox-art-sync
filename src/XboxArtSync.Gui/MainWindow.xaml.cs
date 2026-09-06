using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using XboxArtSync.Core;
using XboxArtSync.Infrastructure;

namespace XboxArtSync.Gui;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "WPF owns the window lifetime; owned resources are disposed by the Closed handler.")]
public partial class MainWindow : Window
{
    private readonly ConfigurationService _configurationService = new();
    private readonly ManifestStore _manifestStore = new();
    private readonly SteamXboxCacheProvider _steamProvider = new();
    private readonly EpicXboxCacheProvider _epicProvider = new();
    private readonly HttpClient _previewHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private LibraryArtworkDiscoveryService _discovery = null!;
    private ToolConfiguration _configuration = new();
    private IReadOnlyList<CachedGameArtwork> _discovered = [];
    private SyncPlan? _plan;
    private bool _writingConfiguration;
    private CancellationTokenSource? _operationCancellation;
    private CancellationTokenSource? _previewCancellation;

    public ObservableCollection<GameRow> Games { get; } = [];

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        _discovery = new([_steamProvider, _epicProvider]);
        PolicyComboBox.ItemsSource = Enum.GetValues<SelectionPolicy>();
        Loaded += MainWindow_Loaded;
        Closed += (_, _) =>
        {
            _operationCancellation?.Cancel();
            _previewCancellation?.Cancel();
            _previewHttp.Dispose();
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _configuration = await _configurationService.LoadAsync(CancellationToken.None);
            LibrariesPathTextBox.Text = ResolveLibrariesDirectory(_configuration);
            WriteConfigurationToControls(_configuration);
            StatusTextBlock.Text = string.IsNullOrWhiteSpace(_configuration.ApiKey)
                ? "Ready. Scan is local-only; planning requires a SteamGridDB API key."
                : "Ready. A SteamGridDB API key is available from config.json.";
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e) =>
        await RunBusyAsync("Scanning installed artwork…", ScanAsync);

    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        var configuration = ReadConfigurationFromControls();
        var root = NormalizeLibrariesDirectory(LibrariesPathTextBox.Text);
        var selectedLibrary = SelectedLibrary();
        var discovered = await _discovery.DiscoverAsync(root, configuration, selectedLibrary, cancellationToken);
        var manifests = await _manifestStore.ReadAllAsync(cancellationToken);

        _configuration = configuration;
        _discovered = discovered;
        _plan = null;
        Games.Clear();
        foreach (var item in discovered)
        {
            var managed = manifests.Any(manifest => manifest.Identity == item.Identity &&
                manifest.ReplacementSha256.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase));
            Games.Add(new GameRow(item)
            {
                Status = managed ? "Managed; no plan built" : "Discovered"
            });
        }

        StatusTextBlock.Text = discovered.Count == 0
            ? "No compatible artwork was found in the selected library."
            : $"Found {discovered.Count} game{(discovered.Count == 1 ? string.Empty : "s")}. Build a plan to find replacements.";
    }

    private async void PlanButton_Click(object sender, RoutedEventArgs e) =>
        await RunBusyAsync("Resolving games and ranking artwork…", BuildPlanAsync);

    private async Task BuildPlanAsync(CancellationToken cancellationToken)
    {
        await ScanAsync(cancellationToken);
        if (_discovered.Count == 0) return;

        var configuration = ReadConfigurationFromControls();
        var apiKey = ApiKeyResolver.Resolve(ApiKeyPasswordBox.Password,
            Environment.GetEnvironmentVariable("STEAMGRIDDB_API_KEY"), _configuration.ApiKey);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidDataException("SteamGridDB API key is missing. Enter it in Artwork and API settings, set STEAMGRIDDB_API_KEY, or save it in config.json.");

        using var apiHttp = new HttpClient();
        var api = new SteamGridDbClient(apiHttp, apiKey, configuration,
            NullLogger<SteamGridDbClient>.Instance, cacheWrites: true);
        var planner = new SyncPlanner(api, new ArtworkRankingService(), new PolicyEvaluator(), _manifestStore);
        _plan = await planner.CreateAsync(_discovered, configuration, cancellationToken);
        _configuration = configuration;

        var entries = _plan.Entries.ToDictionary(entry => entry.Identity);
        var issues = _plan.Issues.ToDictionary(issue => issue.Identity);
        foreach (var row in Games)
        {
            row.PlanEntry = entries.GetValueOrDefault(row.Artwork.Identity);
            row.IsIncluded = row.PlanEntry is not null;
            if (row.PlanEntry is not null)
            {
                row.Title = row.PlanEntry.GameTitle;
                row.Status = $"Planned: image {row.PlanEntry.SteamGridDbImageId}, score {row.PlanEntry.RankingScore:F1}";
            }
            else if (issues.TryGetValue(row.Artwork.Identity, out var issue))
            {
                row.Status = $"Skipped: {issue.Message}";
            }
            else
            {
                row.Status = "No replacement required by current policy";
            }
        }

        GamesDataGrid.Items.Refresh();
        StatusTextBlock.Text = $"Plan ready: {_plan.Entries.Count} replacement(s), {_plan.Issues.Count} skipped. Review selections before applying.";
        if (GamesDataGrid.SelectedItem is GameRow selected)
            await ShowPreviewAsync(selected);
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = Games.Where(row => row.IsIncluded && row.PlanEntry is not null)
            .Select(row => row.PlanEntry!).ToArray();
        if (_plan is null || selected.Length == 0)
        {
            MessageBox.Show("Build a plan and select at least one replacement first.", "XboxArtSync",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirmation = MessageBox.Show(
            $"Replace artwork for {selected.Length} game{(selected.Length == 1 ? string.Empty : "s")}?\n\n" +
            "Original files will be backed up before replacement.",
            "Confirm artwork replacement", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirmation != MessageBoxResult.Yes) return;

        await RunBusyAsync("Applying selected artwork…", cancellationToken => ApplyAsync(selected, cancellationToken));
    }

    private async Task ApplyAsync(IReadOnlyList<SyncPlanEntry> entries, CancellationToken cancellationToken)
    {
        var root = NormalizeLibrariesDirectory(LibrariesPathTextBox.Text);
        if (entries.Any(entry => !_discovery.ValidateSource(root, entry.SourcePath, entry.Identity)))
            throw new InvalidDataException("The plan contains an artwork path outside the selected Xbox library directory. Scan and build a new plan.");

        using var imageHttp = new HttpClient();
        var executor = new SyncExecutor(new ImageProcessingService(imageHttp), _manifestStore);
        var completed = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await executor.ExecuteAsync(entry, _configuration, force: false, cancellationToken);
            var row = Games.First(game => game.Artwork.Identity == entry.Identity);
            row.Status = result.Status + (result.Message is null ? string.Empty : $": {result.Message}");
            if (result.Status is "success" or "unchanged") row.IsIncluded = false;
            StatusTextBlock.Text = $"Applied {++completed} of {entries.Count}…";
        }

        StatusTextBlock.Text = $"Finished applying {entries.Count} replacement(s). Select a game to refresh its preview.";
        if (GamesDataGrid.SelectedItem is GameRow selected)
            await ShowPreviewAsync(selected);
    }

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (GamesDataGrid.SelectedItem is not GameRow selected)
        {
            MessageBox.Show("Select a game to restore.", "XboxArtSync", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirmation = MessageBox.Show($"Restore the latest verified backup for {selected.Title}?",
            "Confirm restore", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirmation != MessageBoxResult.Yes) return;

        await RunBusyAsync("Restoring verified backup…", async cancellationToken =>
        {
            var history = await _manifestStore.ReadAllAsync(cancellationToken);
            var manifest = history.FirstOrDefault(item => item.Identity == selected.Artwork.Identity && item.Status == "success")
                ?? throw new InvalidDataException($"No backup is available for {selected.Artwork.Identity}.");
            var service = new RestoreService([_steamProvider, _epicProvider]);
            var result = await service.RestoreAsync(manifest, force: false, cancellationToken);
            selected.Status = result.Status + (result.Message is null ? string.Empty : $": {result.Message}");
            StatusTextBlock.Text = result.Status == "restored" ? $"Restored {selected.Title}." : $"Restore {result.Status}: {result.Message}";
            await ShowPreviewAsync(selected);
        });
    }

    private async void SaveSettingsButton_Click(object sender, RoutedEventArgs e) =>
        await RunBusyAsync("Saving configuration…", async cancellationToken =>
        {
            var configuration = ReadConfigurationFromControls() with
            {
                LibrariesDirectory = NormalizeLibrariesDirectory(LibrariesPathTextBox.Text),
                ApiKey = SaveApiKeyCheckBox.IsChecked == true && !string.IsNullOrWhiteSpace(ApiKeyPasswordBox.Password)
                    ? ApiKeyPasswordBox.Password
                    : _configuration.ApiKey
            };
            await _configurationService.SaveAsync(configuration, cancellationToken);
            _configuration = configuration;
            StatusTextBlock.Text = $"Settings saved to {_configurationService.ConfigurationPath}.";
        });

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select the Xbox ThirdPartyLibraries directory",
            InitialDirectory = Directory.Exists(LibrariesPathTextBox.Text)
                ? LibrariesPathTextBox.Text
                : AppPaths.DefaultLibrariesDirectory
        };
        if (dialog.ShowDialog(this) == true)
            LibrariesPathTextBox.Text = dialog.FolderName;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => _operationCancellation?.Cancel();

    private async void GamesDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GamesDataGrid.SelectedItem is GameRow selected)
            await ShowPreviewAsync(selected);
        else
            ClearPreview();
    }

    private async Task ShowPreviewAsync(GameRow row)
    {
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = new CancellationTokenSource();
        var cancellationToken = _previewCancellation.Token;
        ClearPreview();
        SelectionDetailsTextBlock.Text = row.PlanEntry is null
            ? row.Artwork.Identity.ToString()
            : $"{row.PlanEntry.Identity}\n{row.PlanEntry.TargetWidth}×{row.PlanEntry.TargetHeight} · {row.PlanEntry.FitMode}\n{string.Join(" · ", row.PlanEntry.RankingReasons)}";
        try
        {
            CurrentArtworkImage.Source = await LoadBitmapAsync(row.Artwork.SourcePath, local: true, cancellationToken);
            if (row.PlanEntry is not null)
                ProposedArtworkImage.Source = await LoadBitmapAsync(row.PlanEntry.ImageUrl, local: false, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SelectionDetailsTextBlock.Text += $"\nPreview unavailable: {ex.Message}";
        }
    }

    private async Task<BitmapImage> LoadBitmapAsync(string source, bool local, CancellationToken cancellationToken)
    {
        byte[] bytes;
        if (local)
        {
            bytes = await File.ReadAllBytesAsync(source, cancellationToken);
        }
        else
        {
            using var response = await _previewHttp.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > 25 * 1024 * 1024)
                throw new InvalidDataException("Preview image exceeds the 25 MiB limit.");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = new MemoryStream();
            var buffer = new byte[81920];
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                if (output.Length + read > 25 * 1024 * 1024)
                    throw new InvalidDataException("Preview image exceeds the 25 MiB limit.");
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            bytes = output.ToArray();
        }

        await using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private async Task RunBusyAsync(string message, Func<CancellationToken, Task> operation)
    {
        if (_operationCancellation is not null) return;
        _operationCancellation = new CancellationTokenSource();
        SetBusy(true, message);
        try
        {
            await operation(_operationCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "Operation cancelled.";
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            _operationCancellation.Dispose();
            _operationCancellation = null;
            SetBusy(false, StatusTextBlock.Text);
        }
    }

    private void SetBusy(bool busy, string status)
    {
        ScanButton.IsEnabled = !busy;
        PlanButton.IsEnabled = !busy;
        ApplyButton.IsEnabled = !busy;
        RestoreButton.IsEnabled = !busy;
        SaveSettingsButton.IsEnabled = !busy;
        BrowseButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        ProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StatusTextBlock.Text = status;
    }

    private void ShowError(Exception exception)
    {
        var message = exception switch
        {
            SteamGridDbException { IsAuthenticationFailure: true } => "SteamGridDB rejected the API key. Check the key and try again.",
            SteamGridDbException => exception.Message,
            UnauthorizedAccessException => $"Access was denied: {exception.Message}",
            _ => exception.Message
        };
        StatusTextBlock.Text = $"Error: {message}";
        MessageBox.Show(message, "XboxArtSync", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private ToolConfiguration ReadConfigurationFromControls()
    {
        var targetWidth = ReadPositiveInt(TargetWidthTextBox, "Target width");
        var targetHeight = ReadPositiveInt(TargetHeightTextBox, "Target height");
        var minimumWidth = ReadPositiveInt(MinimumWidthTextBox, "Minimum width");
        var minimumHeight = ReadPositiveInt(MinimumHeightTextBox, "Minimum height");
        var configuration = _configuration with
        {
            LibrariesDirectory = NormalizeLibrariesDirectory(LibrariesPathTextBox.Text),
            TargetWidth = targetWidth,
            TargetHeight = targetHeight,
            MinimumWidth = minimumWidth,
            MinimumHeight = minimumHeight,
            SelectionPolicy = PolicyComboBox.SelectedItem is SelectionPolicy policy ? policy : SelectionPolicy.LowResolution,
            AllowUpscale = AllowUpscaleCheckBox.IsChecked == true
        };
        configuration = configuration with { ArtworkProfile = ArtworkProfileSettings.Infer(configuration) };
        ConfigurationService.Validate(configuration);
        return configuration;
    }

    private void WriteConfigurationToControls(ToolConfiguration configuration)
    {
        _writingConfiguration = true;
        try
        {
            WriteProfileDimensions(configuration);
            var inferred = ArtworkProfileSettings.Infer(configuration);
            ArtworkProfileComboBox.SelectedItem = ArtworkProfileComboBox.Items.OfType<ComboBoxItem>()
                .First(item => item.Tag?.ToString() == inferred.ToString());
            PolicyComboBox.SelectedItem = configuration.SelectionPolicy;
            AllowUpscaleCheckBox.IsChecked = configuration.AllowUpscale;
        }
        finally { _writingConfiguration = false; }
    }

    private void ArtworkProfileComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_writingConfiguration || ArtworkProfileComboBox.SelectedItem is not ComboBoxItem item ||
            !Enum.TryParse<ArtworkProfile>(item.Tag?.ToString(), out var profile)) return;
        _configuration = ArtworkProfileSettings.Apply(_configuration, profile);
        if (profile != ArtworkProfile.Custom) WriteProfileDimensions(_configuration);
    }

    private void WriteProfileDimensions(ToolConfiguration configuration)
    {
        TargetWidthTextBox.Text = configuration.TargetWidth.ToString(CultureInfo.InvariantCulture);
        TargetHeightTextBox.Text = configuration.TargetHeight.ToString(CultureInfo.InvariantCulture);
        MinimumWidthTextBox.Text = configuration.MinimumWidth.ToString(CultureInfo.InvariantCulture);
        MinimumHeightTextBox.Text = configuration.MinimumHeight.ToString(CultureInfo.InvariantCulture);
    }

    private static int ReadPositiveInt(TextBox control, string label)
    {
        if (!int.TryParse(control.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0)
            throw new InvalidDataException($"{label} must be a positive whole number.");
        return value;
    }

    private string SelectedLibrary() =>
        (LibraryComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";

    private string NormalizeLibrariesDirectory(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("Select the Xbox ThirdPartyLibraries directory.");
        var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim()));
        if (_discovery.Providers.Any(provider =>
                provider.CacheSubdirectory.Equals(Path.GetFileName(fullPath), StringComparison.OrdinalIgnoreCase)))
            fullPath = Path.GetDirectoryName(fullPath)!;
        return fullPath;
    }

    private static string ResolveLibrariesDirectory(ToolConfiguration configuration) =>
        configuration.LibrariesDirectory ?? configuration.CacheDirectory ?? AppPaths.DefaultLibrariesDirectory;

    private void ClearPreview()
    {
        CurrentArtworkImage.Source = null;
        ProposedArtworkImage.Source = null;
        SelectionDetailsTextBlock.Text = string.Empty;
    }
}

public sealed class GameRow(CachedGameArtwork artwork) : INotifyPropertyChanged
{
    private string _title = artwork.DiscoveredTitle ?? artwork.Identity.Id;
    private string _status = "Discovered";
    private bool _isIncluded;

    public CachedGameArtwork Artwork { get; } = artwork;
    public string Library => Artwork.Identity.Library;
    public string Resolution => $"{Artwork.Width}×{Artwork.Height}";
    public SyncPlanEntry? PlanEntry { get; set; }

    public string Title
    {
        get => _title;
        set => SetField(ref _title, value);
    }

    public string Status
    {
        get => _status;
        set => SetField(ref _status, value);
    }

    public bool IsIncluded
    {
        get => _isIncluded;
        set => SetField(ref _isIncluded, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
