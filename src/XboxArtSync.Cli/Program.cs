using System.CommandLine;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XboxArtSync.Core;
using XboxArtSync.Infrastructure;

namespace XboxArtSync.Cli;

public static class Program
{
    public static Task<int> Main(string[] args) => XboxArtSyncApp.RunAsync(args);
}

internal static class XboxArtSyncApp
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };
    private static readonly Option<string?> ApiKey = new("--api-key") { Description = "SteamGridDB API key (never logged).", Recursive = true };
    private static readonly Option<string?> CacheDirectory = new("--cache-directory") { Description = "Override the Xbox ThirdPartyLibraries directory.", Recursive = true };
    private static readonly Option<string?> Library = new("--library") { Description = "Library to process: all, steam, epic, or custom (games added to the Xbox app by hand).", Recursive = true };
    private static readonly Option<string?> Language = new("--language") { Description = "Preferred artwork language.", Recursive = true };
    private static readonly Option<bool> Json = new("--json") { Description = "Write machine-readable JSON.", Recursive = true };
    private static readonly Option<bool> Verbose = new("--verbose") { Description = "Show selection details.", Recursive = true };
    private static readonly Option<bool> Quiet = new("--quiet") { Description = "Suppress non-error human output.", Recursive = true };
    private static readonly Option<bool> NoColor = new("--no-color") { Description = "Disable ANSI color output.", Recursive = true };

    public static async Task<int> RunAsync(string[] args)
    {
        var serviceCollection = new ServiceCollection().AddLogging(x => x.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning))
            .AddSingleton<IConfigurationService, ConfigurationService>()
            .AddSingleton<ILibraryArtworkProvider, SteamXboxCacheProvider>()
            .AddSingleton<ILibraryArtworkProvider, EpicXboxCacheProvider>()
            .AddSingleton<ILibraryArtworkProvider, CustomLibraryXboxCacheProvider>()
            .AddSingleton<LibraryArtworkDiscoveryService>()
            .AddSingleton<IManifestStore, ManifestStore>().AddSingleton<ArtworkRankingService>().AddSingleton<PolicyEvaluator>()
            .AddSingleton<RestoreService>().AddSingleton<WatchService>();
        serviceCollection.AddHttpClient();
        var services = serviceCollection.BuildServiceProvider();
        var root = BuildRoot(services);
        try { return await root.Parse(args).InvokeAsync(); }
        catch (InvalidDataException ex) { Console.Error.WriteLine(ex.Message); return ExitCodes.InvalidInput; }
        catch (DirectoryNotFoundException ex) { Console.Error.WriteLine(ex.Message); return ExitCodes.CacheUnavailable; }
        catch (SteamGridDbException ex) { Console.Error.WriteLine(ex.Message); return ex.IsAuthenticationFailure ? ExitCodes.Authentication : ExitCodes.Network; }
        catch (OperationCanceledException) { return ExitCodes.PartialFailure; }
        catch (IOException ex) { Console.Error.WriteLine(ex.Message); return ExitCodes.FileOperation; }
        catch (JsonException ex) { Console.Error.WriteLine($"Invalid JSON at line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1}: {ex.Message}"); return ExitCodes.InvalidInput; }
        catch (Exception ex) { Console.Error.WriteLine($"Unexpected error: {ex.Message}"); return ExitCodes.PartialFailure; }
    }

    private static RootCommand BuildRoot(IServiceProvider services)
    {
        var root = new RootCommand("Safely synchronize Xbox App Steam artwork with SteamGridDB.");
        root.Options.Add(ApiKey); root.Options.Add(CacheDirectory); root.Options.Add(Library); root.Options.Add(Language); root.Options.Add(Json);
        root.Options.Add(Verbose); root.Options.Add(Quiet); root.Options.Add(NoColor);
        root.Subcommands.Add(Scan(services)); root.Subcommands.Add(Plan(services)); root.Subcommands.Add(Apply(services));
        root.Subcommands.Add(Sync(services)); root.Subcommands.Add(Restore(services)); root.Subcommands.Add(Status(services));
        root.Subcommands.Add(Config(services)); root.Subcommands.Add(Watch(services));
        return root;
    }

    private static Command Scan(IServiceProvider services)
    {
        var command = new Command("scan", "Discover compatible Xbox Steam cache artwork.");
        command.SetAction(async (p, ct) =>
        {
            var (config, cache) = await ContextAsync(p, services, ct);
            var items = await DiscoverAsync(p, services, config, cache, ct);
            var manifests = await services.GetRequiredService<IManifestStore>().ReadAllAsync(ct);
            SteamGridDbClient? api = null;
            if (ApiKeyResolver.Resolve(p.GetValue(ApiKey), Environment.GetEnvironmentVariable("STEAMGRIDDB_API_KEY"), config.ApiKey) is not null)
                api = CreateApi(p, services, config, true);
            var output = new List<ScanItem>();
            foreach (var item in items)
            {
                string? title = null;
                if (api is not null)
                {
                    try { title = (await api.ResolveGameAsync(item.Identity, item.DiscoveredTitle, ct)).Title; }
                    catch (Exception ex) when (ex is SteamGridDbException or GameResolutionException)
                    { Console.Error.WriteLine($"Could not resolve {item.Identity}: {ex.Message}"); }
                }
                output.Add(new(item.FileName, item.Identity.Library, item.Identity.Id, title ?? item.DiscoveredTitle,
                    item.Width, item.Height, item.Sha256,
                    manifests.Any(m => m.Identity == item.Identity && File.Exists(m.BackupPath)),
                    manifests.Any(m => m.Identity == item.Identity && m.ReplacementSha256 == item.Sha256)));
            }
            Write(p, output, output.Count == 0 ? "No compatible third-party library artwork files found." : string.Join(Environment.NewLine,
                output.Select(x => $"{x.FileName}  {x.Library}:{x.GameId}  {x.Title ?? "unresolved"}  {x.Width}x{x.Height}  managed={x.Managed}")));
            return ExitCodes.Success;
        });
        return command;
    }

    private static Command Plan(IServiceProvider services)
    {
        var output = new Option<FileInfo?>("--output") { Description = "Save a reusable JSON plan." };
        var only = new Option<string?>("--only") { Description = "Only this library game ID (or library:id)." };
        var exclude = new Option<string[]>("--exclude") { Description = "Exclude library game IDs (or library:id).", AllowMultipleArgumentsPerToken = true };
        var command = new Command("plan", "Resolve and rank artwork without modifying cache files.");
        command.Options.Add(output); command.Options.Add(only); command.Options.Add(exclude);
        command.SetAction(async (p, ct) => await PlanAction(p, services, p.GetValue(output), p.GetValue(only), p.GetValue(exclude) ?? [], true, ct));
        return command;
    }

    private static async Task<int> PlanAction(System.CommandLine.ParseResult p, IServiceProvider services, FileInfo? output,
        string? only, string[] exclude, bool cacheWrites, CancellationToken ct)
    {
        var (config, cache) = await ContextAsync(p, services, ct);
        var items = await DiscoverAsync(p, services, config, cache, ct);
        items = Filter(items, only, exclude);
        var client = CreateApi(p, services, config, cacheWrites);
        var planner = new SyncPlanner(client, services.GetRequiredService<ArtworkRankingService>(),
            services.GetRequiredService<PolicyEvaluator>(), services.GetRequiredService<IManifestStore>(),
                CreateOfficialSource(services, config));
        var plan = await planner.CreateAsync(items, config, ct);
        if (output is not null) await WriteJsonFileAsync(output.FullName, plan, ct);
        Write(p, plan, FormatPlan(plan, p.GetValue(Verbose)));
        return plan.Issues.Count == 0 ? ExitCodes.Success : ExitCodes.PartialFailure;
    }

    private static Command Apply(IServiceProvider services)
    {
        var planArg = new Argument<FileInfo>("plan") { Description = "Plan JSON created by the plan command." };
        var yes = new Option<bool>("--yes") { Description = "Confirm unattended replacement." };
        var force = new Option<bool>("--force") { Description = "Allow stale plan entries." };
        var command = new Command("apply", "Apply a reusable plan transactionally."); command.Arguments.Add(planArg);
        command.Options.Add(yes); command.Options.Add(force);
        command.SetAction(async (p, ct) =>
        {
            var plan = await ReadJsonFileAsync<SyncPlan>(p.GetValue(planArg)!.FullName, ct);
            if (!await ConfirmAsync(p.GetValue(yes), plan.Entries.Count, ct)) return ExitCodes.ConfirmationRequired;
            var (config, cache) = await ContextAsync(p, services, ct);
            ValidatePlan(plan, cache, services);
            return await ExecutePlanAsync(p, services, plan, config, p.GetValue(force), ct);
        }); return command;
    }

    private static Command Sync(IServiceProvider services)
    {
        var dry = new Option<bool>("--dry-run") { Description = "Plan only; write nothing." };
        var yes = new Option<bool>("--yes") { Description = "Confirm unattended replacement." };
        var force = new Option<bool>("--force"); var only = new Option<string?>("--only");
        var exclude = new Option<string[]>("--exclude") { AllowMultipleArgumentsPerToken = true };
        var policy = new Option<string?>("--policy") { Description = "missing|low-resolution|unmanaged|always" };
        var command = new Command("sync", "Scan, plan, and apply artwork.");
        command.Options.Add(dry); command.Options.Add(yes); command.Options.Add(force); command.Options.Add(only); command.Options.Add(exclude); command.Options.Add(policy);
        command.SetAction(async (p, ct) =>
        {
            var (config, cache) = await ContextAsync(p, services, ct);
            if (p.GetValue(policy) is { } policyText) config = config with { SelectionPolicy = ParsePolicy(policyText) };
            var items = await DiscoverAsync(p, services, config, cache, ct);
            items = Filter(items, p.GetValue(only), p.GetValue(exclude) ?? []);
            var client = CreateApi(p, services, config, !p.GetValue(dry));
            var plan = await new SyncPlanner(client, services.GetRequiredService<ArtworkRankingService>(), services.GetRequiredService<PolicyEvaluator>(),
                services.GetRequiredService<IManifestStore>(),
                CreateOfficialSource(services, config)).CreateAsync(items, config, ct);
            ReportPlanIssues(plan);
            if (p.GetValue(dry))
            {
                Write(p, plan, $"Dry run: {plan.Entries.Count} replacement(s) planned, {plan.Issues.Count} skipped; no files written.");
                return plan.Issues.Count == 0 ? ExitCodes.Success : ExitCodes.PartialFailure;
            }
            if (!await ConfirmAsync(p.GetValue(yes), plan.Entries.Count, ct)) return ExitCodes.ConfirmationRequired;
            var result = await ExecutePlanAsync(p, services, plan, config, p.GetValue(force), ct);
            return result == ExitCodes.Success && plan.Issues.Count > 0 ? ExitCodes.PartialFailure : result;
        }); return command;
    }

    private static Command Restore(IServiceProvider services)
    {
        var latest = new Option<bool>("--latest"); var operation = new Option<string?>("--operation");
        var appId = new Option<long?>("--app-id") { Description = "Restore the latest backup for a Steam App ID." };
        var gameId = new Option<string?>("--game-id") { Description = "Restore the latest backup for library:id." };
        var all = new Option<bool>("--all");
        var force = new Option<bool>("--force") { Description = "Overwrite a destination changed since synchronization." };
        var command = new Command("restore", "Restore originals from verified backups.");
        command.Options.Add(latest); command.Options.Add(operation); command.Options.Add(appId); command.Options.Add(gameId); command.Options.Add(all); command.Options.Add(force);
        command.SetAction(async (p, ct) =>
        {
            var history = await services.GetRequiredService<IManifestStore>().ReadAllAsync(ct);
            IEnumerable<BackupManifest> selected = p.GetValue(all) ? history.GroupBy(x => x.Identity).Select(group => group.First()) : p.GetValue(operation) is { } op ? history.Where(x => x.OperationId == op) :
                p.GetValue(appId) is { } id ? history.Where(x => x.Identity == new GameIdentity("steam", id.ToString(System.Globalization.CultureInfo.InvariantCulture))).Take(1) :
                p.GetValue(gameId) is { } identity ? history.Where(x => MatchesSelector(x.Identity, identity)).Take(1) :
                p.GetValue(latest) ? history.Take(1) : [];
            var array = selected.ToArray();
            if (array.Length == 0) throw new InvalidDataException("Select a backup with --latest, --operation, --app-id, or --all.");
            var results = new List<SyncResult>(); var service = services.GetRequiredService<RestoreService>();
            foreach (var item in array) results.Add(await service.RestoreAsync(item, p.GetValue(force), ct));
            Write(p, results, string.Join(Environment.NewLine, results.Select(x => $"{x.Identity}: {x.Status}{(x.Message is null ? "" : " - " + x.Message)}")));
            return results.All(x => x.Status == "restored") ? 0 : ExitCodes.PartialFailure;
        }); return command;
    }

    private static Command Status(IServiceProvider services)
    {
        var command = new Command("status", "Summarize cache and backup state.");
        command.SetAction(async (p, ct) =>
        {
            var (config, cache) = await ContextAsync(p, services, ct);
            var items = await DiscoverAsync(p, services, config, cache, ct);
            var history = await services.GetRequiredService<IManifestStore>().ReadAllAsync(ct);
            var status = new
            {
                Detected = items.Count,
                Managed = items.Count(x => history.Any(m => m.Identity == x.Identity && m.ReplacementSha256 == x.Sha256)),
                LatestSynchronizationUtc = history.Count > 0 ? history[0].TimestampUtc : (DateTimeOffset?)null,
                FailedOrIncomplete = history.Count(x => x.Status != "success"),
                AvailableBackups = history.Count(x => File.Exists(x.BackupPath)),
                ConfigurationPath = services.GetRequiredService<IConfigurationService>().ConfigurationPath
            };
            Write(p, status, $"Detected: {status.Detected}\nManaged: {status.Managed}\nLatest sync: {status.LatestSynchronizationUtc?.ToString("u") ?? "never"}\nBackups: {status.AvailableBackups}\nConfig: {status.ConfigurationPath}");
            return 0;
        }); return command;
    }

    private static Command Config(IServiceProvider services)
    {
        var command = new Command("config", "Initialize, inspect, and update configuration.");
        var init = new Command("init", "Create a default configuration file.");
        init.SetAction(async (_, ct) => { var service = services.GetRequiredService<IConfigurationService>(); await service.SaveAsync(new(), ct); Console.WriteLine(service.ConfigurationPath); });
        var show = new Command("show", "Show configuration (secrets redacted).");
        show.SetAction(async (_, ct) => { var value = await services.GetRequiredService<IConfigurationService>().LoadAsync(ct); Console.WriteLine(JsonSerializer.Serialize(value with { ApiKey = string.IsNullOrEmpty(value.ApiKey) ? null : "***" }, JsonOptions)); });
        var path = new Command("path", "Print the configuration path."); path.SetAction(_ => Console.WriteLine(services.GetRequiredService<IConfigurationService>().ConfigurationPath));
        var keyArg = new Argument<string>("key"); var valueArg = new Argument<string>("value");
        var set = new Command("set", "Set a supported configuration value."); set.Arguments.Add(keyArg); set.Arguments.Add(valueArg);
        set.SetAction(async (p, ct) =>
        {
            var service = services.GetRequiredService<IConfigurationService>(); var config = await service.LoadAsync(ct);
            var key = p.GetValue(keyArg) ?? throw new InvalidDataException("Configuration key is required.");
            var value = p.GetValue(valueArg) ?? throw new InvalidDataException("Configuration value is required.");
            config = key.ToLowerInvariant() switch
            {
                "language" or "preferredlanguage" => config with { PreferredLanguage = value },
                "cachedirectory" => config with { CacheDirectory = value },
                "librariesdirectory" => config with { LibrariesDirectory = value },
                "epicmanifestdirectory" => config with { EpicManifestDirectory = value },
                "artworkprofile" or "profile" => ArtworkProfileSettings.Apply(config, ParseArtworkProfile(value)),
                "fitmode" => config with { FitMode = Enum.Parse<FitMode>(value, true) },
                "selectionpolicy" or "policy" => config with { SelectionPolicy = Enum.Parse<SelectionPolicy>(value.Replace("-", ""), true) },
                "targetwidth" => config with { TargetWidth = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) },
                "targetheight" => config with { TargetHeight = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) },
                _ => throw new InvalidDataException($"Unsupported configuration key: {key}")
            };
            config = config with { ArtworkProfile = ArtworkProfileSettings.Infer(config) };
            await service.SaveAsync(config, ct); Console.WriteLine("Configuration updated.");
        });
        command.Subcommands.Add(init); command.Subcommands.Add(show); command.Subcommands.Add(path); command.Subcommands.Add(set); return command;
    }

    private static Command Watch(IServiceProvider services)
    {
        var yes = new Option<bool>("--yes") { Description = "Required for unattended replacement." };
        var interval = new Option<string?>("--interval") { Description = "Reconciliation interval, for example 15m or 00:15:00." };
        var command = new Command("watch", "Monitor and reconcile regenerated Xbox cache artwork."); command.Options.Add(yes); command.Options.Add(interval);
        command.SetAction(async (p, ct) =>
        {
            if (!p.GetValue(yes)) { Console.Error.WriteLine("watch requires --yes."); return ExitCodes.ConfirmationRequired; }
            var (config, cache) = await ContextAsync(p, services, ct);
            var period = p.GetValue(interval) is { } intervalText ? ParseDuration(intervalText) : TimeSpan.FromMinutes(config.WatchReconciliationMinutes);
            Console.Error.WriteLine($"Watching {cache}. Press Ctrl+C to stop.");
            await services.GetRequiredService<WatchService>().RunAsync(cache, period, config.MaxConcurrency, async (_, token) =>
            {
                var items = await DiscoverAsync(p, services, config, cache, token);
                var planner = new SyncPlanner(CreateApi(p, services, config, true), services.GetRequiredService<ArtworkRankingService>(),
                    services.GetRequiredService<PolicyEvaluator>(), services.GetRequiredService<IManifestStore>(),
                CreateOfficialSource(services, config));
                var plan = await planner.CreateAsync(items, config, token);
                ReportPlanIssues(plan);
                await ExecutePlanAsync(p, services, plan, config, false, token);
            }, ct); return 0;
        }); return command;
    }

    private static async Task<(ToolConfiguration Config, string Cache)> ContextAsync(System.CommandLine.ParseResult p, IServiceProvider services, CancellationToken ct)
    {
        var config = await services.GetRequiredService<IConfigurationService>().LoadAsync(ct);
        if (p.GetValue(Language) is { } language) config = config with { PreferredLanguage = language };
        var cache = p.GetValue(CacheDirectory) ?? config.LibrariesDirectory ?? config.CacheDirectory ?? AppPaths.DefaultLibrariesDirectory;
        var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(cache));
        if (services.GetRequiredService<LibraryArtworkDiscoveryService>().Providers.Any(provider =>
                provider.CacheSubdirectory.Equals(Path.GetFileName(fullPath), StringComparison.OrdinalIgnoreCase)))
            fullPath = Path.GetDirectoryName(fullPath)!;
        return (config, fullPath);
    }

    private static SteamGridDbClient CreateApi(System.CommandLine.ParseResult p, IServiceProvider services, ToolConfiguration config, bool cacheWrites)
    {
        var key = ApiKeyResolver.Resolve(p.GetValue(ApiKey), Environment.GetEnvironmentVariable("STEAMGRIDDB_API_KEY"), config.ApiKey);
        if (string.IsNullOrWhiteSpace(key)) throw new SteamGridDbException("SteamGridDB API key is missing. Use --api-key, STEAMGRIDDB_API_KEY, or config.json.", 401);
        var factory = services.GetRequiredService<IHttpClientFactory>();
        return new SteamGridDbClient(factory.CreateClient("steamgriddb"), key, config, services.GetRequiredService<ILogger<SteamGridDbClient>>(), cacheWrites);
    }

    private static Task<IReadOnlyList<CachedGameArtwork>> DiscoverAsync(System.CommandLine.ParseResult p,
        IServiceProvider services, ToolConfiguration config, string librariesDirectory, CancellationToken ct) =>
        services.GetRequiredService<LibraryArtworkDiscoveryService>()
            .DiscoverAsync(librariesDirectory, config, p.GetValue(Library), ct);

    private static CachedGameArtwork[] Filter(IReadOnlyList<CachedGameArtwork> items, string? only, string[] exclude) =>
        items.Where(item => (string.IsNullOrWhiteSpace(only) || MatchesSelector(item.Identity, only)) &&
            !exclude.Any(value => MatchesSelector(item.Identity, value))).ToArray();

    private static bool MatchesSelector(GameIdentity identity, string selector) =>
        identity.Id.Equals(selector, StringComparison.OrdinalIgnoreCase) ||
        identity.Key.Equals(selector, StringComparison.OrdinalIgnoreCase);

    private static CompositeOfficialArtworkSource CreateOfficialSource(IServiceProvider services, ToolConfiguration config) =>
        CompositeOfficialArtworkSource.CreateDefault(services.GetRequiredService<IHttpClientFactory>().CreateClient("official-artwork"), config);

    private static async Task<int> ExecutePlanAsync(System.CommandLine.ParseResult p, IServiceProvider services, SyncPlan plan, ToolConfiguration config, bool force, CancellationToken ct)
    {
        var factory = services.GetRequiredService<IHttpClientFactory>();
        var executor = new SyncExecutor(new ImageProcessingService(factory.CreateClient("artwork")), services.GetRequiredService<IManifestStore>());
        var results = new List<SyncResult>();
        foreach (var entry in plan.Entries) results.Add(await executor.ExecuteAsync(entry, config, force, ct));
        Write(p, results, results.Count == 0 ? "Nothing to apply." : string.Join(Environment.NewLine, results.Select(x => $"{x.Identity}: {x.Status}{(x.Message is null ? "" : " - " + x.Message)}")));
        return ExitCodeSelector.ForSyncResults(results);
    }

    private static SelectionPolicy ParsePolicy(string value) => value.ToLowerInvariant() switch
    {
        "missing" => SelectionPolicy.Missing,
        "low-resolution" or "lowresolution" => SelectionPolicy.LowResolution,
        "unmanaged" => SelectionPolicy.Unmanaged,
        "always" => SelectionPolicy.Always,
        _ => throw new InvalidDataException($"Unknown selection policy: {value}")
    };

    private static ArtworkProfile ParseArtworkProfile(string value) => value.ToLowerInvariant() switch
    {
        "xbox-square" or "xboxsquare" or "square" => ArtworkProfile.XboxSquare,
        "poster" or "portrait" => ArtworkProfile.Poster,
        "custom" => ArtworkProfile.Custom,
        _ => throw new InvalidDataException($"Unknown artwork profile: {value}. Use xbox-square, poster, or custom.")
    };

    private static TimeSpan ParseDuration(string value)
    {
        if (value.EndsWith('m') && double.TryParse(value[..^1], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var minutes) && minutes > 0) return TimeSpan.FromMinutes(minutes);
        if (TimeSpan.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var duration) && duration > TimeSpan.Zero) return duration;
        throw new InvalidDataException($"Invalid interval '{value}'. Use 15m or hh:mm:ss.");
    }

    private static string FormatPlan(SyncPlan plan, bool verbose)
    {
        var lines = plan.Entries.Select(entry =>
            $"{entry.Identity} {entry.GameTitle} -> image {entry.SteamGridDbImageId} score {entry.RankingScore:F1}" +
            (verbose ? $" ({string.Join(", ", entry.RankingReasons)})" : "")).ToList();
        lines.AddRange(plan.Issues.Select(issue =>
            $"{issue.Identity} {issue.GameTitle}: skipped [{issue.Code}] - {issue.Message}"));
        return lines.Count == 0 ? "No artwork needs replacement." : string.Join(Environment.NewLine, lines);
    }

    private static void ReportPlanIssues(SyncPlan plan)
    {
        foreach (var issue in plan.Issues)
            Console.Error.WriteLine($"{issue.Identity} ({issue.GameTitle}) skipped: {issue.Message}");
    }

    private static void ValidatePlan(SyncPlan plan, string cacheDirectory, IServiceProvider services)
    {
        if (plan.SchemaVersion != 2) throw new InvalidDataException($"Unsupported plan schema {plan.SchemaVersion}; generate a new plan.");
        var discovery = services.GetRequiredService<LibraryArtworkDiscoveryService>();
        foreach (var entry in plan.Entries)
        {
            if (!discovery.ValidateSource(cacheDirectory, entry.SourcePath, entry.Identity))
                throw new InvalidDataException($"Plan source is outside the selected library cache or has an invalid filename: {entry.SourcePath}");
        }
    }

    private static async Task<bool> ConfirmAsync(bool yes, int count, CancellationToken ct)
    {
        if (count == 0) return true; if (yes) return true;
        if (Console.IsInputRedirected) { Console.Error.WriteLine("Confirmation required; pass --yes."); return false; }
        Console.Error.Write($"Replace {count} artwork file(s)? [y/N] ");
        var line = await Console.In.ReadLineAsync(ct); return string.Equals(line, "y", StringComparison.OrdinalIgnoreCase) || string.Equals(line, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static void Write<T>(System.CommandLine.ParseResult p, T value, string human)
    {
        if (p.GetValue(Json)) Console.Out.WriteLine(JsonSerializer.Serialize(value, JsonOptions));
        else if (!p.GetValue(Quiet)) Console.Out.WriteLine(human);
    }

    private static async Task WriteJsonFileAsync<T>(string path, T value, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, ct);
    }

    private static async Task<T> ReadJsonFileAsync<T>(string path, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, ct) ??
                throw new InvalidDataException($"JSON file is empty: {path}");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"JSON file contains invalid JSON at line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1}: {path}", ex);
        }
    }

    private sealed record ScanItem(string FileName, string Library, string GameId, string? Title, int Width, int Height,
        string Sha256, bool BackupExists, bool Managed);
}
