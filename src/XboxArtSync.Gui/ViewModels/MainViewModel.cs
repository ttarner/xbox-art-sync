using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using XboxArtSync.Core;
using XboxArtSync.Infrastructure;

namespace XboxArtSync.Gui.ViewModels;

public sealed class MainViewModel : ViewModelBase, IDisposable
{
    private readonly ConfigurationService _configurationService = new();
    private readonly ManifestStore _manifestStore = new();
    private readonly SteamXboxCacheProvider _steamProvider = new();
    private readonly EpicXboxCacheProvider _epicProvider = new();
    private readonly CustomLibraryXboxCacheProvider _customProvider = new();
    private readonly HttpClient _previewHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly LibraryArtworkDiscoveryService _discovery;

    private ToolConfiguration _configuration = new();
    private IReadOnlyList<CachedGameArtwork> _discovered = [];
    private SyncPlan? _plan;
    private CancellationTokenSource? _operationCancellation;
    private CancellationTokenSource? _previewCancellation;

    private GameRowViewModel? _selectedGame;
    private BitmapImage? _currentArtworkImage;
    private BitmapImage? _proposedArtworkImage;
    private string _inspectorDetails = string.Empty;
    private IReadOnlyList<string> _rankingReasons = [];
    private bool _isPreviewLoading;

    private string _statusMessage = "Ready. Scan locally to explore installed library artwork.";
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private bool _isSettingsOpen;
    private string _searchText = string.Empty;
    private string _selectedLibrary = "all";
    private string _statusFilter = "all";

    public ObservableCollection<GameRowViewModel> Games { get; } = [];
    public ICollectionView FilteredGames { get; }
    public SettingsViewModel Settings { get; } = new();

    public Func<string, string?>? PickFolderAction { get; set; }
    public Func<string, string, bool>? ConfirmAction { get; set; }
    public Action<string, string>? ShowMessageAction { get; set; }
    public Action<string, string>? ShowErrorAction { get; set; }

    public MainViewModel()
    {
        _discovery = new([_steamProvider, _epicProvider, _customProvider]);
        FilteredGames = CollectionViewSource.GetDefaultView(Games);
        FilteredGames.Filter = FilterGameItem;

        ScanCommand = new RelayCommand(async () => await RunBusyAsync("Scanning installed artwork…", ScanAsync), () => !IsBusy);
        PlanCommand = new RelayCommand(async () => await RunBusyAsync("Resolving games and ranking artwork…", BuildPlanAsync), () => !IsBusy);
        ApplyCommand = new RelayCommand(async () => await ApplySelectedAsync(), () => CanApply);
        RestoreCommand = new RelayCommand(async () => await RestoreSelectedAsync(), () => !IsBusy);
        CancelCommand = new RelayCommand(CancelOperation, () => IsBusy);

        SelectAllCommand = new RelayCommand(() => SetSelection(true));
        DeselectAllCommand = new RelayCommand(() => SetSelection(false));
        ToggleSettingsCommand = new RelayCommand(() => IsSettingsOpen = !IsSettingsOpen);
        SaveSettingsCommand = new RelayCommand(async () => await SaveSettingsAsync());
        BrowseFolderCommand = new RelayCommand(BrowseFolder);
    }

    public RelayCommand ScanCommand { get; }
    public RelayCommand PlanCommand { get; }
    public RelayCommand ApplyCommand { get; }
    public RelayCommand RestoreCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand DeselectAllCommand { get; }
    public RelayCommand ToggleSettingsCommand { get; }
    public RelayCommand SaveSettingsCommand { get; }
    public RelayCommand BrowseFolderCommand { get; }

    public GameRowViewModel? SelectedGame
    {
        get => _selectedGame;
        set
        {
            if (SetField(ref _selectedGame, value))
            {
                _ = UpdatePreviewAsync(value);
                OnPropertyChanged(nameof(CanRestoreSelected));
            }
        }
    }

    public BitmapImage? CurrentArtworkImage
    {
        get => _currentArtworkImage;
        private set => SetField(ref _currentArtworkImage, value);
    }

    public BitmapImage? ProposedArtworkImage
    {
        get => _proposedArtworkImage;
        private set => SetField(ref _proposedArtworkImage, value);
    }

    public string InspectorDetails
    {
        get => _inspectorDetails;
        private set => SetField(ref _inspectorDetails, value);
    }

    public IReadOnlyList<string> RankingReasons
    {
        get => _rankingReasons;
        private set => SetField(ref _rankingReasons, value);
    }

    public bool IsPreviewLoading
    {
        get => _isPreviewLoading;
        private set => SetField(ref _isPreviewLoading, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetField(ref _statusMessage, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanScan));
                OnPropertyChanged(nameof(CanPlan));
                OnPropertyChanged(nameof(CanApply));
                RelayCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set => SetField(ref _busyMessage, value);
    }

    public bool IsSettingsOpen
    {
        get => _isSettingsOpen;
        set => SetField(ref _isSettingsOpen, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetField(ref _searchText, value))
            {
                FilteredGames.Refresh();
                UpdateCounts();
            }
        }
    }

    public string SelectedLibrary
    {
        get => _selectedLibrary;
        set
        {
            if (SetField(ref _selectedLibrary, value))
            {
                FilteredGames.Refresh();
                UpdateCounts();
            }
        }
    }

    public string StatusFilter
    {
        get => _statusFilter;
        set
        {
            if (SetField(ref _statusFilter, value))
            {
                FilteredGames.Refresh();
                UpdateCounts();
            }
        }
    }

    public int TotalGamesCount => Games.Count;
    public int LowResCount => Games.Count(g => g.IsLowResolution);
    public int PlannedCount => Games.Count(g => g.PlanEntry is not null);
    public int ManagedCount => Games.Count(g => g.IsManaged);
    public int SelectedCount => Games.Count(g => g.IsIncluded);

    public bool CanScan => !IsBusy;
    public bool CanPlan => !IsBusy && Games.Count > 0;
    public bool CanApply => !IsBusy && SelectedCount > 0;
    public bool CanRestoreSelected => !IsBusy && SelectedGame?.HasBackup == true;
    public bool HasIncludedPlanEntries => Games.Any(g => g.IsIncluded && g.PlanEntry is not null);

    public string ApplyButtonText
    {
        get
        {
            var withPlan = Games.Count(g => g.IsIncluded && g.PlanEntry is not null);
            if (withPlan > 0) return $"Apply ({withPlan})";
            var selected = SelectedCount;
            return selected > 0 ? $"Apply ({selected})" : "Apply";
        }
    }

    public string RestoreButtonText
    {
        get
        {
            var selected = SelectedCount;
            return selected > 0 ? $"Restore ({selected})" : "Restore";
        }
    }

    public async Task InitializeAsync()
    {
        try
        {
            _configuration = await _configurationService.LoadAsync(CancellationToken.None);
            Settings.LoadFrom(_configuration);

            StatusMessage = string.IsNullOrWhiteSpace(_configuration.ApiKey)
                ? "Ready. Scan is local-only; planning requires a SteamGridDB API key."
                : "Ready. SteamGridDB API key is configured.";
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
    }

    public void NotifyRowChanged()
    {
        UpdateCounts();
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(HasIncludedPlanEntries));
        RelayCommand.RaiseCanExecuteChanged();
    }

    private void UpdateCounts()
    {
        OnPropertyChanged(nameof(TotalGamesCount));
        OnPropertyChanged(nameof(LowResCount));
        OnPropertyChanged(nameof(PlannedCount));
        OnPropertyChanged(nameof(ManagedCount));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(HasIncludedPlanEntries));
        OnPropertyChanged(nameof(ApplyButtonText));
        OnPropertyChanged(nameof(RestoreButtonText));
    }

    private bool FilterGameItem(object item)
    {
        if (item is not GameRowViewModel row) return false;

        if (!string.Equals(SelectedLibrary, "all", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(row.Library, SelectedLibrary, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (StatusFilter == "planned" && row.PlanEntry is null) return false;
        if (StatusFilter == "managed" && !row.IsManaged) return false;
        if (StatusFilter == "lowres" && !row.IsLowResolution) return false;

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var search = SearchText.Trim();
            if (!row.Title.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                !row.Artwork.Identity.Id.Contains(search, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void SetSelection(bool included)
    {
        foreach (var item in FilteredGames.OfType<GameRowViewModel>())
        {
            item.IsIncluded = included;
        }
        NotifyRowChanged();
    }

    private async Task ScanAsync(CancellationToken cancellationToken)
    {
        var configuration = Settings.ToConfiguration(_configuration);
        var root = NormalizeLibrariesDirectory(Settings.LibrariesDirectory);
        var selectedLibrary = SelectedLibrary;
        var discovered = await _discovery.DiscoverAsync(root, configuration, selectedLibrary, cancellationToken);
        var manifests = await _manifestStore.ReadAllAsync(cancellationToken);

        _configuration = configuration;
        _discovered = discovered;
        _plan = null;

        Games.Clear();
        foreach (var item in discovered)
        {
            var hasBackup = manifests.Any(manifest => manifest.Identity == item.Identity && manifest.Status == "success");
            var managed = manifests.Any(manifest => manifest.Identity == item.Identity &&
                manifest.ReplacementSha256.Equals(item.Sha256, StringComparison.OrdinalIgnoreCase));
            var row = new GameRowViewModel(item)
            {
                IsManaged = managed,
                HasBackup = hasBackup,
                Status = managed
                    ? "Managed (backed up)"
                    : (hasBackup
                        ? "Modified (backup available)"
                        : (item.Width < 600 || item.Height < 600 ? "Low Resolution" : "Standard Resolution"))
            };
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(GameRowViewModel.IsIncluded))
                    NotifyRowChanged();
            };
            Games.Add(row);
        }

        UpdateCounts();
        OnPropertyChanged(nameof(CanPlan));
        RelayCommand.RaiseCanExecuteChanged();

        StatusMessage = discovered.Count == 0
            ? "No compatible artwork was found in the selected library directory."
            : $"Discovered {discovered.Count} game{(discovered.Count == 1 ? string.Empty : "s")}. Ready to build replacement plan.";
    }

    private async Task BuildPlanAsync(CancellationToken cancellationToken)
    {
        await ScanAsync(cancellationToken);
        if (_discovered.Count == 0) return;

        var configuration = Settings.ToConfiguration(_configuration);
        var apiKey = ApiKeyResolver.Resolve(Settings.ApiKey,
            Environment.GetEnvironmentVariable("STEAMGRIDDB_API_KEY"), _configuration.ApiKey);
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidDataException("SteamGridDB API key is missing. Add it in Settings, set STEAMGRIDDB_API_KEY, or save it to config.json.");

        using var apiHttp = new HttpClient();
        var api = new SteamGridDbClient(apiHttp, apiKey, configuration,
            NullLogger<SteamGridDbClient>.Instance, cacheWrites: true);
        using var officialHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(configuration.HttpTimeoutSeconds) };
        var planner = new SyncPlanner(api, new ArtworkRankingService(), new PolicyEvaluator(), _manifestStore,
            CompositeOfficialArtworkSource.CreateDefault(officialHttp, configuration));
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
                row.Status = $"Planned ({row.PlanEntry.TargetWidth}×{row.PlanEntry.TargetHeight}, score {row.PlanEntry.RankingScore:F1})";
            }
            else if (issues.TryGetValue(row.Artwork.Identity, out var issue))
            {
                row.Status = $"Skipped: {issue.Message}";
            }
            else
            {
                row.Status = "Kept: satisfied by policy";
            }
        }

        FilteredGames.Refresh();
        UpdateCounts();
        OnPropertyChanged(nameof(CanApply));
        RelayCommand.RaiseCanExecuteChanged();

        StatusMessage = $"Plan ready: {_plan.Entries.Count} replacement(s), {_plan.Issues.Count} skipped. Review selections before applying.";
        if (SelectedGame is not null)
            await UpdatePreviewAsync(SelectedGame);
    }

    private async Task ApplySelectedAsync()
    {
        var selected = Games.Where(row => row.IsIncluded && row.PlanEntry is not null)
            .Select(row => row.PlanEntry!).ToArray();
        if (_plan is null || selected.Length == 0)
        {
            var selectedGames = Games.Where(row => row.IsIncluded).ToList();
            if (selectedGames.Count > 0)
            {
                var buildPlan = ConfirmAction?.Invoke(
                    $"A replacement plan has not been built for the {selectedGames.Count} selected game{(selectedGames.Count == 1 ? string.Empty : "s")} yet.\n\nWould you like to build a plan for them now?",
                    "Build Plan First") ?? false;
                if (buildPlan)
                {
                    await RunBusyAsync("Resolving games and ranking artwork…", BuildPlanAsync);
                    return;
                }
            }

            ShowMessageAction?.Invoke("Build a plan and select at least one replacement first.", "XboxArtSync");
            return;
        }

        var confirmed = ConfirmAction?.Invoke(
            $"Replace artwork for {selected.Length} game{(selected.Length == 1 ? string.Empty : "s")}?\n\n" +
            "Original artwork files will be safely verified and backed up prior to replacement.",
            "Confirm artwork replacement") ?? true;
        if (!confirmed) return;

        await RunBusyAsync("Applying selected artwork…", async cancellationToken =>
        {
            var root = NormalizeLibrariesDirectory(Settings.LibrariesDirectory);
            if (selected.Any(entry => !_discovery.ValidateSource(root, entry.SourcePath, entry.Identity)))
                throw new InvalidDataException("The plan contains artwork outside the selected Xbox library directory. Please re-scan.");

            using var imageHttp = new HttpClient();
            var executor = new SyncExecutor(new ImageProcessingService(imageHttp), _manifestStore);
            var completed = 0;
            foreach (var entry in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await executor.ExecuteAsync(entry, _configuration, force: false, cancellationToken);
                var row = Games.FirstOrDefault(game => game.Artwork.Identity == entry.Identity);
                if (row is not null)
                {
                    row.Status = result.Status + (result.Message is null ? string.Empty : $": {result.Message}");
                    if (result.Status is "success" or "unchanged")
                    {
                        row.IsIncluded = false;
                        row.IsManaged = true;
                        row.HasBackup = true;
                    }
                }
                BusyMessage = $"Applying {++completed} of {selected.Length}…";
            }

            StatusMessage = $"Finished applying {selected.Length} replacement(s).";
            UpdateCounts();
            if (SelectedGame is not null)
                await UpdatePreviewAsync(SelectedGame);
        });
    }

    private async Task RestoreSelectedAsync()
    {
        if (SelectedGame is null)
        {
            ShowMessageAction?.Invoke("Select a game from the list to restore its verified original backup.", "XboxArtSync");
            return;
        }

        var history = await _manifestStore.ReadAllAsync(CancellationToken.None);
        var manifest = history.FirstOrDefault(item => item.Identity == SelectedGame.Artwork.Identity && item.Status == "success");
        if (manifest is null)
        {
            ShowMessageAction?.Invoke($"No backup is available for {SelectedGame.Title}.\n\nOriginal files are backed up automatically when artwork replacements are applied.", "XboxArtSync");
            return;
        }

        var confirmed = ConfirmAction?.Invoke(
            $"Restore the latest verified original backup for {SelectedGame.Title}?",
            "Confirm Restore") ?? true;
        if (!confirmed) return;

        await RunBusyAsync("Restoring original backup…", async cancellationToken =>
        {
            var service = new RestoreService([_steamProvider, _epicProvider, _customProvider]);
            var result = await service.RestoreAsync(manifest, force: false, cancellationToken);
            SelectedGame.Status = result.Status + (result.Message is null ? string.Empty : $": {result.Message}");
            if (result.Status == "restored")
            {
                SelectedGame.IsManaged = false;
            }
            StatusMessage = result.Status == "restored" ? $"Restored original artwork for {SelectedGame.Title}." : $"Restore {result.Status}: {result.Message}";
            UpdateCounts();
            await UpdatePreviewAsync(SelectedGame);
        });
    }

    private async Task SaveSettingsAsync()
    {
        await RunBusyAsync("Saving configuration…", async cancellationToken =>
        {
            var config = Settings.ToConfiguration(_configuration);
            await _configurationService.SaveAsync(config, cancellationToken);
            _configuration = config;
            IsSettingsOpen = false;
            StatusMessage = "Settings saved successfully.";
        });
    }

    private void BrowseFolder()
    {
        var current = Directory.Exists(Settings.LibrariesDirectory)
            ? Settings.LibrariesDirectory
            : AppPaths.DefaultLibrariesDirectory;
        var selected = PickFolderAction?.Invoke(current);
        if (!string.IsNullOrWhiteSpace(selected))
        {
            Settings.LibrariesDirectory = selected;
        }
    }

    private void CancelOperation() => _operationCancellation?.Cancel();

    private async Task UpdatePreviewAsync(GameRowViewModel? row)
    {
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = new CancellationTokenSource();
        var cancellationToken = _previewCancellation.Token;

        CurrentArtworkImage = null;
        ProposedArtworkImage = null;
        RankingReasons = [];

        if (row is null)
        {
            InspectorDetails = string.Empty;
            return;
        }

        IsPreviewLoading = true;
        InspectorDetails = row.PlanEntry is null
            ? $"{row.Artwork.Identity}\nCurrent cache: {row.Resolution}"
            : $"{row.PlanEntry.Identity}\nTarget: {row.PlanEntry.TargetWidth}×{row.PlanEntry.TargetHeight} · {row.PlanEntry.FitMode}";

        if (row.PlanEntry is not null)
        {
            RankingReasons = row.PlanEntry.RankingReasons;
        }

        try
        {
            CurrentArtworkImage = await LoadBitmapAsync(row.Artwork.SourcePath, local: true, cancellationToken);
            if (row.PlanEntry is not null)
            {
                ProposedArtworkImage = await LoadBitmapAsync(row.PlanEntry.ImageUrl, local: false, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            InspectorDetails += $"\nPreview error: {ex.Message}";
        }
        finally
        {
            IsPreviewLoading = false;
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
        IsBusy = true;
        BusyMessage = message;
        StatusMessage = message;
        try
        {
            await operation(_operationCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Operation cancelled.";
        }
        catch (Exception ex)
        {
            ShowError(ex);
        }
        finally
        {
            _operationCancellation.Dispose();
            _operationCancellation = null;
            IsBusy = false;
            BusyMessage = string.Empty;
        }
    }

    private void ShowError(Exception exception)
    {
        var message = exception switch
        {
            SteamGridDbException { IsAuthenticationFailure: true } => "SteamGridDB rejected the API key. Please check your key in Settings and try again.",
            SteamGridDbException => exception.Message,
            UnauthorizedAccessException => $"Access was denied: {exception.Message}",
            _ => exception.Message
        };
        StatusMessage = $"Error: {message}";
        ShowErrorAction?.Invoke(message, "XboxArtSync");
    }

    private string NormalizeLibrariesDirectory(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("Please select the Xbox ThirdPartyLibraries directory.");
        var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim()));
        if (_discovery.Providers.Any(provider =>
                provider.CacheSubdirectory.Equals(Path.GetFileName(fullPath), StringComparison.OrdinalIgnoreCase)))
            fullPath = Path.GetDirectoryName(fullPath)!;
        return fullPath;
    }

    public void Dispose()
    {
        _operationCancellation?.Cancel();
        _operationCancellation?.Dispose();
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewHttp.Dispose();
    }
}
