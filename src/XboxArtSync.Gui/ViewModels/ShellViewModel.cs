using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using XboxArtSync.Core;
using XboxArtSync.Gui.Infrastructure;
using XboxArtSync.Infrastructure;

namespace XboxArtSync.Gui.ViewModels;

/// <summary>The main window: library scan, finding covers, applying and restoring them.</summary>
public sealed class ShellViewModel : ObservableObject, IDisposable
{
    private readonly ConfigurationService _configurationService = new();
    private readonly ManifestStore _manifests = new();
    private readonly ILibraryArtworkProvider[] _providers =
        [new SteamXboxCacheProvider(), new EpicXboxCacheProvider(), new CustomLibraryXboxCacheProvider()];
    private readonly LibraryArtworkDiscoveryService _discovery;
    private readonly HttpClient _previewHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly Dictionary<string, BitmapSource> _previewCache = [];

    private ToolConfiguration _config = new();
    private string? _sessionApiKey;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _covers;
    private CancellationTokenSource? _preview;

    private string _library = "all";
    private string _search = string.Empty;
    private GameViewModel? _selected;
    private BitmapSource? _proposedPreview;
    private bool _isPreviewLoading;
    private string? _previewError;
    private bool _isSettingsOpen;
    private DialogViewModel? _dialog;
    private bool _isBusy;
    private string _busyText = string.Empty;
    private double _progress;
    private bool _isIndeterminate = true;
    private string? _notice;
    private string? _scanError;

    public ShellViewModel()
    {
        _discovery = new(_providers);
        View = CollectionViewSource.GetDefaultView(Games);
        View.Filter = Matches;
        View.SortDescriptions.Add(new SortDescription(nameof(GameViewModel.Title), ListSortDirection.Ascending));

        ScanCommand = new Command(() => RunAsync("Scanning library…", ScanAsync), () => !IsBusy);
        FindCoversCommand = new Command(FindCoversAsync, () => !IsBusy && Games.Count > 0);
        ApplyCommand = new Command(ApplyAsync, () => !IsBusy && IncludedCount > 0);
        RestoreCommand = new Command(RestoreAsync, () => !IsBusy && Selected?.HasBackup == true);
        CancelCommand = new Command(() => _operation?.Cancel(), () => IsBusy);
        SelectAllCommand = new Command(() => SetIncluded(true));
        SelectNoneCommand = new Command(() => SetIncluded(false));
        SetLibraryCommand = new Command(parameter => Library = parameter as string ?? "all");
        CloseDetailsCommand = new Command(() => Selected = null);
        OpenSettingsCommand = new Command(() => OpenSettings(focusApiKey: false));
        CloseSettingsCommand = new Command(() => IsSettingsOpen = false);
        SaveSettingsCommand = new Command(SaveSettingsAsync);
        BrowseCommand = new Command(Browse);
        EscapeCommand = new Command(Escape);
    }

    // ── View hooks ──────────────────────────────────────────────────────
    public Func<string, string?>? PickFolder { get; set; }
    public Action? FocusApiKey { get; set; }

    // ── Collections & filters ───────────────────────────────────────────
    public ObservableCollection<GameViewModel> Games { get; } = [];
    public ICollectionView View { get; }
    public SettingsViewModel Settings { get; } = new();

    public string Library
    {
        get => _library;
        set { if (Set(ref _library, value)) RefreshView(); }
    }

    public string Search
    {
        get => _search;
        set { if (Set(ref _search, value)) RefreshView(); }
    }

    // ── Selection & preview ─────────────────────────────────────────────
    public GameViewModel? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            OnPropertyChanged(nameof(IsDetailsOpen));
            _ = LoadPreviewAsync();
            Command.Refresh();
        }
    }

    public bool IsDetailsOpen => Selected is not null;
    public BitmapSource? ProposedPreview { get => _proposedPreview; private set => Set(ref _proposedPreview, value); }
    public bool IsPreviewLoading { get => _isPreviewLoading; private set => Set(ref _isPreviewLoading, value); }
    public string? PreviewError { get => _previewError; private set => Set(ref _previewError, value); }

    // ── Overlays ────────────────────────────────────────────────────────
    public bool IsSettingsOpen { get => _isSettingsOpen; set => Set(ref _isSettingsOpen, value); }
    public DialogViewModel? Dialog { get => _dialog; private set => Set(ref _dialog, value); }

    // ── Busy state ──────────────────────────────────────────────────────
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsEmpty));
            Command.Refresh();
        }
    }

    public string BusyText { get => _busyText; private set => Set(ref _busyText, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public bool IsIndeterminate { get => _isIndeterminate; private set => Set(ref _isIndeterminate, value); }

    // ── Summary & empty state ───────────────────────────────────────────
    public string? Notice { get => _notice; private set => Set(ref _notice, value); }

    public string Summary
    {
        get
        {
            if (Games.Count == 0) return "No games";
            var parts = new List<string> { Plural(Games.Count, "game") };
            var lowRes = Games.Count(g => g.IsLowRes && !g.IsManaged);
            var planned = Games.Count(g => g.IsPlanned);
            var synced = Games.Count(g => g.IsManaged);
            if (lowRes > 0) parts.Add($"{lowRes} low-res");
            if (planned > 0) parts.Add(Plural(planned, "new cover"));
            if (synced > 0) parts.Add($"{synced} synced");
            return string.Join(" · ", parts);
        }
    }

    public int IncludedCount => Games.Count(g => g.IsIncluded && g.IsPlanned);
    public string ApplyText => IncludedCount > 0 ? $"Apply {IncludedCount}" : "Apply";
    public bool HasPlan => Games.Any(g => g.IsPlanned);

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ResolveApiKey());
    public bool ShowKeyBanner => !HasApiKey && Games.Count > 0;

    public bool IsEmpty => !IsBusy && View.IsEmpty;
    public bool HasNoGames => Games.Count == 0;

    public string EmptyTitle =>
        _scanError is not null ? "Library folder not found" :
        Games.Count == 0 ? "No games found" : "Nothing matches";

    public string EmptyText =>
        _scanError ?? (Games.Count == 0
            ? "Games from Steam, Epic Games and those added by hand show up here once the Xbox app has listed them."
            : "Try another library or search term.");

    /// <summary>Tile cover height for a 140 px wide tile, following the artwork profile's aspect ratio.</summary>
    public double CoverHeight => Math.Clamp(Math.Round(140.0 * _config.TargetHeight / Math.Max(1, _config.TargetWidth)), 100, 280);

    /// <summary>Side panel cover heights for 130 px (side by side) and 200 px (single) wide covers.</summary>
    public double PreviewHeight => Math.Round(CoverHeight * 130 / 140);
    public double LargePreviewHeight => Math.Round(CoverHeight * 200 / 140);

    // ── Commands ────────────────────────────────────────────────────────
    public Command ScanCommand { get; }
    public Command FindCoversCommand { get; }
    public Command ApplyCommand { get; }
    public Command RestoreCommand { get; }
    public Command CancelCommand { get; }
    public Command SelectAllCommand { get; }
    public Command SelectNoneCommand { get; }
    public Command SetLibraryCommand { get; }
    public Command CloseDetailsCommand { get; }
    public Command OpenSettingsCommand { get; }
    public Command CloseSettingsCommand { get; }
    public Command SaveSettingsCommand { get; }
    public Command BrowseCommand { get; }
    public Command EscapeCommand { get; }

    // ── Startup ─────────────────────────────────────────────────────────
    public async Task InitializeAsync()
    {
        try
        {
            _config = await _configurationService.LoadAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            await ShowErrorAsync("Couldn't read settings", $"{ex.Message}\n\nDefault settings are used until you save new ones.");
        }
        Settings.Load(_config, _sessionApiKey);
        RaiseCoverSize();
        RaiseSummary();
        await RunAsync("Scanning library…", ScanAsync);
    }

    // ── Scan ────────────────────────────────────────────────────────────
    private async Task ScanAsync(CancellationToken ct)
    {
        _covers?.Cancel();
        _scanError = null;

        IReadOnlyList<CachedGameArtwork> found;
        try
        {
            found = await _discovery.DiscoverAsync(LibrariesRoot(), _config, "all", ct);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or InvalidDataException)
        {
            Games.Clear();
            Selected = null;
            _scanError = ex is DirectoryNotFoundException
                ? "The Xbox app's library folder couldn't be found. Open the Xbox app once, or choose the folder in Settings."
                : ex.Message;
            RaiseSummary();
            return;
        }

        var history = await _manifests.ReadAllAsync(ct);
        var selectedIdentity = Selected?.Identity;

        foreach (var game in Games) game.PropertyChanged -= OnGameChanged;
        Games.Clear();
        foreach (var artwork in found)
        {
            var game = new GameViewModel(artwork,
                artwork.Width < _config.MinimumWidth || artwork.Height < _config.MinimumHeight)
            {
                IsManaged = history.Any(m => m.Identity == artwork.Identity &&
                    m.ReplacementSha256.Equals(artwork.Sha256, StringComparison.OrdinalIgnoreCase)),
                HasBackup = history.Any(m => m.Identity == artwork.Identity && m.Status == "success"),
            };
            // Steam caches carry no title; a past replacement remembers the one SteamGridDB resolved.
            if (artwork.DiscoveredTitle is null &&
                history.FirstOrDefault(m => m.Identity == artwork.Identity && !string.IsNullOrWhiteSpace(m.GameTitle)) is { } known)
                game.Title = known.GameTitle;
            game.PropertyChanged += OnGameChanged;
            Games.Add(game);
        }

        Selected = selectedIdentity is null ? null : Games.FirstOrDefault(g => g.Identity == selectedIdentity);
        RaiseSummary();
        _ = LoadCoversAsync([.. Games]);
    }

    private async Task LoadCoversAsync(IReadOnlyList<GameViewModel> games)
    {
        _covers?.Dispose();
        _covers = new CancellationTokenSource();
        var ct = _covers.Token;
        var queue = new ConcurrentQueue<GameViewModel>(games);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            while (!ct.IsCancellationRequested && queue.TryDequeue(out var game))
                await game.LoadCoverAsync(ct);
        }));
    }

    // ── Find covers ─────────────────────────────────────────────────────
    private async Task FindCoversAsync()
    {
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Notice = "Add a SteamGridDB API key to find covers.";
            OpenSettings(focusApiKey: true);
            return;
        }

        await RunAsync("Looking for covers…", async ct =>
        {
            await ScanAsync(ct);
            if (Games.Count == 0) return;

            BusyText = "Looking for covers…";
            using var apiHttp = new HttpClient();
            var api = new SteamGridDbClient(apiHttp, apiKey, _config, NullLogger<SteamGridDbClient>.Instance, cacheWrites: true);
            using var officialHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(_config.HttpTimeoutSeconds) };
            var planner = new SyncPlanner(api, new ArtworkRankingService(), new PolicyEvaluator(), _manifests,
                CompositeOfficialArtworkSource.CreateDefault(officialHttp, _config));
            var plan = await planner.CreateAsync(Games.Select(g => g.Artwork).ToArray(), _config, ct);

            var entries = plan.Entries.ToDictionary(e => e.Identity);
            var issues = plan.Issues.ToDictionary(i => i.Identity);
            foreach (var game in Games)
            {
                game.Plan = entries.GetValueOrDefault(game.Identity);
                game.IsIncluded = game.Plan is not null;
                game.Note = issues.GetValueOrDefault(game.Identity)?.Message;
                if (game.Plan is not null) game.Title = game.Plan.GameTitle;
            }

            View.Refresh();
            RaiseSummary();
            Notice = plan.Entries.Count == 0
                ? "Every cover is already fine."
                : $"Found {Plural(plan.Entries.Count, "new cover")}" +
                  (plan.Issues.Count > 0 ? $" · {plan.Issues.Count} skipped" : string.Empty) + ".";
            _ = LoadPreviewAsync();
        });
    }

    // ── Apply ───────────────────────────────────────────────────────────
    private async Task ApplyAsync()
    {
        var games = Games.Where(g => g.IsIncluded && g.Plan is not null).ToList();
        if (games.Count == 0) return;

        var confirmed = await AskAsync(
            $"Replace {Plural(games.Count, "cover")}?",
            "Close the Xbox app first so it doesn't hold on to its files. Every original is backed up and can be restored.",
            "Replace");
        if (!confirmed) return;

        await RunAsync("Applying covers…", async ct =>
        {
            var root = LibrariesRoot();
            if (games.Any(g => !_discovery.ValidateSource(root, g.Plan!.SourcePath, g.Identity)))
                throw new InvalidDataException("Some covers are outside the selected library folder. Scan again and retry.");

            IsIndeterminate = false;
            using var imageHttp = new HttpClient();
            var executor = new SyncExecutor(new ImageProcessingService(imageHttp), _manifests);
            int done = 0, failed = 0;
            foreach (var game in games)
            {
                ct.ThrowIfCancellationRequested();
                BusyText = $"Applying {done + 1} of {games.Count}…";
                var result = await executor.ExecuteAsync(game.Plan!, _config, force: false, ct);
                if (result.Status is "success" or "unchanged")
                {
                    game.Plan = null;
                    game.IsIncluded = false;
                    game.IsManaged = true;
                    game.HasBackup = true;
                    game.Failed = false;
                    game.Note = null;
                    await game.LoadCoverAsync(ct);
                }
                else
                {
                    failed++;
                    game.Failed = true;
                    game.Note = result.Message ?? result.Status;
                }
                Progress = ++done / (double)games.Count;
            }

            RaiseSummary();
            Notice = failed == 0
                ? $"Replaced {Plural(done, "cover")}."
                : $"Replaced {done - failed} of {done} · {failed} failed. Select a tile to see why.";
            _ = LoadPreviewAsync();
        });
    }

    // ── Restore ─────────────────────────────────────────────────────────
    private async Task RestoreAsync()
    {
        var game = Selected;
        if (game is null || !game.HasBackup) return;

        var confirmed = await AskAsync("Restore the original cover?",
            $"{game.Title} gets back the cover it had before XboxArtSync replaced it.", "Restore");
        if (!confirmed) return;

        await RunAsync("Restoring…", async ct =>
        {
            var manifest = (await _manifests.ReadAllAsync(ct))
                .FirstOrDefault(m => m.Identity == game.Identity && m.Status == "success");
            if (manifest is null)
            {
                game.HasBackup = false;
                Notice = $"No backup was found for {game.Title}.";
                return;
            }

            var result = await new RestoreService(_providers).RestoreAsync(manifest, force: false, ct);
            if (result.Status != "restored")
            {
                await ShowErrorAsync("Couldn't restore", result.Message ?? result.Status);
                return;
            }

            game.IsManaged = false;
            game.Failed = false;
            game.Note = null;
            game.HasBackup = (await _manifests.ReadAllAsync(ct))
                .Any(m => m.Identity == game.Identity && m.Status == "success");
            await game.LoadCoverAsync(ct);
            RaiseSummary();
            Notice = $"Restored the original cover of {game.Title}.";
        });
    }

    // ── Settings ────────────────────────────────────────────────────────
    private void OpenSettings(bool focusApiKey)
    {
        Settings.Load(_config, _sessionApiKey);
        IsSettingsOpen = true;
        if (focusApiKey) FocusApiKey?.Invoke();
    }

    private async Task SaveSettingsAsync()
    {
        ToolConfiguration updated;
        try
        {
            updated = Settings.ToConfiguration(_config);
            await _configurationService.SaveAsync(updated, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            await ShowErrorAsync("Couldn't save settings", ex.Message);
            return;
        }

        var previous = _config;
        _config = updated;
        _sessionApiKey = string.IsNullOrWhiteSpace(Settings.ApiKey) ? null : Settings.ApiKey.Trim();
        IsSettingsOpen = false;
        RaiseCoverSize();
        RaiseSummary();
        Notice = "Settings saved.";

        // A new folder or new artwork rules make the current scan and plan out of date.
        if (previous with { ApiKey = null } != updated with { ApiKey = null })
            await RunAsync("Scanning library…", ScanAsync);
    }

    private void Browse()
    {
        var current = Directory.Exists(Settings.LibrariesDirectory) ? Settings.LibrariesDirectory : AppPaths.DefaultLibrariesDirectory;
        var picked = PickFolder?.Invoke(current);
        if (!string.IsNullOrWhiteSpace(picked)) Settings.LibrariesDirectory = picked;
    }

    // ── Helpers ─────────────────────────────────────────────────────────
    private void Escape()
    {
        if (Dialog is not null) Dialog.Dismiss();
        else if (IsSettingsOpen) IsSettingsOpen = false;
        else Selected = null;
    }

    private void SetIncluded(bool included)
    {
        foreach (var game in View.Cast<GameViewModel>().Where(g => g.IsPlanned))
            game.IsIncluded = included;
    }

    private async Task LoadPreviewAsync()
    {
        _preview?.Cancel();
        _preview?.Dispose();
        _preview = new CancellationTokenSource();
        var ct = _preview.Token;

        ProposedPreview = null;
        PreviewError = null;
        var url = Selected?.Plan?.ImageUrl;
        if (url is null)
        {
            IsPreviewLoading = false;
            return;
        }
        if (_previewCache.TryGetValue(url, out var cached))
        {
            ProposedPreview = cached;
            IsPreviewLoading = false;
            return;
        }

        IsPreviewLoading = true;
        try
        {
            var image = await ImageLoader.FromUrlAsync(_previewHttp, url, 400, ct);
            _previewCache[url] = image;
            if (!ct.IsCancellationRequested) ProposedPreview = image;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or NotSupportedException or IOException)
        {
            PreviewError = "Preview unavailable";
        }
        if (!ct.IsCancellationRequested) IsPreviewLoading = false;
    }

    private async Task RunAsync(string text, Func<CancellationToken, Task> work)
    {
        if (_operation is not null) return;
        _operation = new CancellationTokenSource();
        BusyText = text;
        Progress = 0;
        IsIndeterminate = true;
        IsBusy = true;
        try
        {
            await work(_operation.Token);
        }
        catch (OperationCanceledException)
        {
            Notice = "Cancelled.";
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Something went wrong", Describe(ex));
        }
        finally
        {
            _operation.Dispose();
            _operation = null;
            IsBusy = false;
            RaiseSummary();
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        SteamGridDbException { IsAuthenticationFailure: true } => "SteamGridDB rejected the API key. Check it in Settings.",
        UnauthorizedAccessException => $"Access was denied. Close the Xbox app and try again.\n\n{ex.Message}",
        _ => ex.Message
    };

    private async Task<bool> AskAsync(string title, string message, string primary)
    {
        var dialog = new DialogViewModel(title, message, primary, "Cancel");
        Dialog = dialog;
        var result = await dialog.Result;
        if (Dialog == dialog) Dialog = null;
        return result;
    }

    private async Task ShowErrorAsync(string title, string message)
    {
        Notice = message.Split('\n')[0];
        var dialog = new DialogViewModel(title, message, "OK", null, isError: true);
        Dialog = dialog;
        await dialog.Result;
        if (Dialog == dialog) Dialog = null;
    }

    private string? ResolveApiKey() =>
        ApiKeyResolver.Resolve(_sessionApiKey, Environment.GetEnvironmentVariable("STEAMGRIDDB_API_KEY"), _config.ApiKey);

    /// <summary>The ThirdPartyLibraries folder; a direct <c>steam</c>/<c>epic</c> subfolder is accepted and normalized.</summary>
    private string LibrariesRoot()
    {
        var value = _config.LibrariesDirectory ?? _config.CacheDirectory ?? AppPaths.DefaultLibrariesDirectory;
        var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim()));
        if (_providers.Any(p => p.CacheSubdirectory.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)))
            path = Path.GetDirectoryName(path)!;
        return path;
    }

    private bool Matches(object item)
    {
        if (item is not GameViewModel game) return false;
        if (Library != "all" && game.Identity.Library != Library) return false;
        var query = Search.Trim();
        return query.Length == 0 ||
               game.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               game.Identity.Id.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshView()
    {
        View.Refresh();
        if (Selected is not null && !Matches(Selected)) Selected = null;
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void OnGameChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GameViewModel.IsIncluded) or nameof(GameViewModel.Badge))
            RaiseSummary();
        if (e.PropertyName is nameof(GameViewModel.HasBackup)) Command.Refresh();
    }

    private void RaiseSummary()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IncludedCount));
        OnPropertyChanged(nameof(ApplyText));
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(HasApiKey));
        OnPropertyChanged(nameof(ShowKeyBanner));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasNoGames));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyText));
        Command.Refresh();
    }

    private void RaiseCoverSize()
    {
        OnPropertyChanged(nameof(CoverHeight));
        OnPropertyChanged(nameof(PreviewHeight));
        OnPropertyChanged(nameof(LargePreviewHeight));
    }

    private static string Plural(int count, string noun) => $"{count} {noun}{(count == 1 ? string.Empty : "s")}";

    public void Dispose()
    {
        _operation?.Cancel();
        _covers?.Cancel();
        _covers?.Dispose();
        _preview?.Cancel();
        _preview?.Dispose();
        _previewHttp.Dispose();
    }
}
