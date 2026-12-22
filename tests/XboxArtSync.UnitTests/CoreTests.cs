using System.Text.Json;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using XboxArtSync.Core;
using XboxArtSync.Infrastructure;

namespace XboxArtSync.UnitTests;

public sealed class CoreTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "xas-tests-" + Guid.NewGuid().ToString("N"));
    public CoreTests() { Directory.CreateDirectory(_temp); }
    public void Dispose() { Directory.Delete(_temp, true); }

    [Theory]
    [InlineData("Steam-1245620.png", 1245620L)]
    [InlineData("steam_1245620.png", 1245620L)]
    [InlineData("STEAM_2429640.PNG", 2429640L)]
    [InlineData("steam-1091500.PNG", 1091500L)]
    [InlineData("steam_553850_v2.png", 553850L)]
    [InlineData("STEAM_3949040_V2.PNG", 3949040L)]
    public void ParsesSteamAppIds(string name, long expected)
    {
        Assert.True(SteamXboxCacheProvider.TryParseAppId(name, out var actual)); Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("steam_42.png", 1)]
    [InlineData("steam_42_v2.png", 2)]
    [InlineData("steam_42_v10.png", 10)]
    public void ParsesSteamRevisions(string name, int expected)
    {
        Assert.True(SteamXboxCacheProvider.TryParseFileName(name, out var appId, out var revision));
        Assert.Equal((42L, expected), (appId, revision));
    }

    [Theory]
    [InlineData("Steam-nope.png")]
    [InlineData("Steam-1.jpg")]
    [InlineData("../Steam-1.png")]
    [InlineData("steam_1_v.png")]
    [InlineData("steam_1_v0.png")]
    [InlineData("steam_1_v2_v3.png")]
    public void RejectsInvalidSteamNames(string name) => Assert.False(SteamXboxCacheProvider.TryParseAppId(name, out _));

    [Fact]
    public async Task DiscoversVersionedSteamArtworkAndPrefersLatestRevision()
    {
        await MakePngAsync(Path.Combine(_temp, "steam_42.png"), 200, 300);
        await MakePngAsync(Path.Combine(_temp, "steam_42_v2.png"), 400, 600);
        await MakePngAsync(Path.Combine(_temp, "steam_84_v2.png"), 200, 300);
        var items = await new SteamXboxCacheProvider().DiscoverAsync(_temp, new(), default);
        Assert.Collection(items,
            item => { Assert.Equal(new GameIdentity("steam", "42"), item.Identity); Assert.Equal("steam_42_v2.png", item.FileName); },
            item => { Assert.Equal(new GameIdentity("steam", "84"), item.Identity); Assert.Equal("steam_84_v2.png", item.FileName); });
    }

    [Fact]
    public async Task DiscoversOnlyCompatiblePngFiles()
    {
        await MakePngAsync(Path.Combine(_temp, "Steam-42.png"), 200, 300);
        await MakePngAsync(Path.Combine(_temp, "steam_84.png"), 200, 300);
        await MakePngAsync(Path.Combine(_temp, "other.png"), 200, 300);
        var items = await new SteamXboxCacheProvider().DiscoverAsync(_temp, new(), default);
        Assert.Collection(items,
            item => { Assert.Equal(new GameIdentity("steam", "42"), item.Identity); Assert.Equal((200, 300), (item.Width, item.Height)); },
            item => Assert.Equal(new GameIdentity("steam", "84"), item.Identity));
    }

    [Fact]
    public async Task DiscoversEpicArtworkAndResolvesLocalTitle()
    {
        const string gameId = "9773aa1aa54f4f7b80e44bef04986cea:530145df28a24424923f5828cc9031a1:Sugar";
        var cache = Path.Combine(_temp, "epic-cache");
        var manifests = Path.Combine(_temp, "epic-manifests");
        Directory.CreateDirectory(cache); Directory.CreateDirectory(manifests);
        await MakePngAsync(Path.Combine(cache, "epic_9773aa1aa54f4f7b80e44bef04986cea_530145df28a24424923f5828cc9031a1_Sugar.png"), 182, 184);
        await File.WriteAllTextAsync(Path.Combine(manifests, "rocket.item"),
            "{\"DisplayName\":\"Rocket League®\",\"AppName\":\"Sugar\",\"CatalogItemId\":\"530145df28a24424923f5828cc9031a1\",\"CatalogNamespace\":\"9773aa1aa54f4f7b80e44bef04986cea\"}");

        var items = await new EpicXboxCacheProvider().DiscoverAsync(cache,
            new() { EpicManifestDirectory = manifests }, default);

        var item = Assert.Single(items);
        Assert.Equal(new GameIdentity("epic", gameId), item.Identity);
        Assert.Equal("Rocket League®", item.DiscoveredTitle);
    }

    [Fact]
    public async Task DiscoversEpicArtworkFromBetaLauncherCache()
    {
        const string gameId = "9773aa1aa54f4f7b80e44bef04986cea:530145df28a24424923f5828cc9031a1:Sugar";
        var cache = Path.Combine(_temp, "epic-cache-beta");
        var betaRoot = Path.Combine(_temp, "epic-beta-root");
        var accountDir = Path.Combine(betaRoot, "cache", "prod", "account", "user123");
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(accountDir);
        await MakePngAsync(Path.Combine(cache, "epic_9773aa1aa54f4f7b80e44bef04986cea_530145df28a24424923f5828cc9031a1_Sugar.png"), 182, 184);
        await File.WriteAllTextAsync(Path.Combine(accountDir, "library-cache.json"),
            "{\"items\":[{\"relationshipId\":\"9773aa1aa54f4f7b80e44bef04986cea:530145df28a24424923f5828cc9031a1:Sugar\",\"title\":\"Rocket League®\"}]}");

        var items = await new EpicXboxCacheProvider().DiscoverAsync(cache,
            new() { EpicManifestDirectory = betaRoot }, default);

        var item = Assert.Single(items);
        Assert.Equal(new GameIdentity("epic", gameId), item.Identity);
        Assert.Equal("Rocket League®", item.DiscoveredTitle);
    }

    [Theory]
    [InlineData("epic_9773aa1aa54f4f7b80e44bef04986cea_530145df28a24424923f5828cc9031a1_Sugar.png", true)]
    [InlineData("epic_bad_Sugar.png", false)]
    [InlineData("epic.manifest", false)]
    public void ParsesEpicCacheIdentity(string fileName, bool expected)
    {
        Assert.Equal(expected, new EpicXboxCacheProvider().TryParseIdentity(fileName, out _));
    }

    [Fact]
    public void MultiLibrarySourceValidationRejectsBackupAndWrongProviderFolders()
    {
        var root = Path.Combine(_temp, "ThirdPartyLibraries");
        var epic = Path.Combine(root, "epic");
        var backup = Path.Combine(root, "steam_bkp");
        Directory.CreateDirectory(epic); Directory.CreateDirectory(backup);
        const string file = "epic_9773aa1aa54f4f7b80e44bef04986cea_530145df28a24424923f5828cc9031a1_Sugar.png";
        var provider = new EpicXboxCacheProvider();
        Assert.True(provider.TryParseIdentity(file, out var identity));
        var discovery = new LibraryArtworkDiscoveryService([new SteamXboxCacheProvider(), provider]);
        Assert.True(discovery.ValidateSource(root, Path.Combine(epic, file), identity!));
        Assert.False(discovery.ValidateSource(root, Path.Combine(backup, file), identity!));
    }

    [Fact]
    public void RankingPrefersTargetAspectAndLanguage()
    {
        var game = new ResolvedGame(new("steam", "1"), 2, "Game");
        var config = ArtworkProfileSettings.Apply(new(), ArtworkProfile.Poster);
        var candidates = new[]
        {
            new ArtworkCandidate(1, "https://x/1", 600, 900, "it", false, false, 10, []),
            new ArtworkCandidate(2, "https://x/2", 600, 900, "en", false, false, 5, []),
            new ArtworkCandidate(3, "https://x/3", 900, 600, "en", false, false, 10, [])
        };
        Assert.Equal(2, new ArtworkRankingService().Select(game, candidates, config).Candidate.Id);
    }

    [Fact]
    public void SquareProfilePrefersSquareCandidateAndFallsBackToPortrait()
    {
        var game = new ResolvedGame(new("steam", "1"), 2, "Game");
        var square = new ArtworkCandidate(1, "https://x/square", 1024, 1024, null, false, false, 0, []);
        var portrait = new ArtworkCandidate(2, "https://x/poster", 600, 900, "en", false, false, 10, []);
        var ranking = new ArtworkRankingService();

        var preferred = ranking.Select(game, [portrait, square], new());
        Assert.Equal(square.Id, preferred.Candidate.Id);
        Assert.Contains("preferred aspect match", preferred.Reasons);

        var fallback = ranking.Select(game, [portrait], new());
        Assert.Equal(portrait.Id, fallback.Candidate.Id);
        Assert.Contains("aspect fallback with blurred backdrop", fallback.Reasons);
        Assert.Contains("aspect fallback with center crop",
            ranking.Select(game, [portrait], new() { FitMode = FitMode.Crop }).Reasons);
    }

    [Fact]
    public void ArtworkProfilesApplyAndInferExpectedDimensions()
    {
        var defaults = new ToolConfiguration();
        Assert.Equal(ArtworkProfile.XboxSquare, ArtworkProfileSettings.Infer(defaults));
        Assert.Equal((600, 600, 400, 400, FitMode.Blur),
            (defaults.TargetWidth, defaults.TargetHeight, defaults.MinimumWidth, defaults.MinimumHeight, defaults.FitMode));
        Assert.Equal(ArtworkProfile.XboxSquare, ArtworkProfileSettings.Infer(defaults with { FitMode = FitMode.Crop }));

        var poster = ArtworkProfileSettings.Apply(defaults, ArtworkProfile.Poster);
        Assert.Equal(ArtworkProfile.Poster, ArtworkProfileSettings.Infer(poster));
        Assert.Equal((600, 900, 400, 600, FitMode.Crop),
            (poster.TargetWidth, poster.TargetHeight, poster.MinimumWidth, poster.MinimumHeight, poster.FitMode));
    }

    [Fact]
    public void RankingFiltersResolutionAnimationAndNsfw()
    {
        var candidates = new[]
        {
            new ArtworkCandidate(1, "https://x", 100, 100, "en", false, false, 10, []),
            new ArtworkCandidate(2, "https://x", 600, 900, "en", true, false, 10, []),
            new ArtworkCandidate(3, "https://x", 600, 900, "en", false, true, 10, []),
            new ArtworkCandidate(4, "https://x", 600, 900, "en", false, false, 0, [])
        };
        Assert.Equal(4, new ArtworkRankingService().Select(new(new("steam", "1"), 1, "g"), candidates, new()).Candidate.Id);
    }

    [Fact]
    public void RankingReportsActionableSelectionFailure()
    {
        var exception = Assert.Throws<ArtworkSelectionException>(() => new ArtworkRankingService().Select(
            new(new("steam", "1"), 10, "Game"),
            [new(1, "https://x", 342, 482, "en", false, false, 1, [])],
            new() { MinimumWidth = 800, MinimumHeight = 1200 }));
        Assert.Contains("800x1200", exception.Message, StringComparison.Ordinal);
        Assert.Contains("1 candidate", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlannerSkipsGameWithoutSuitableArtworkAndContinues()
    {
        var artwork = new[]
        {
            new CachedGameArtwork("one", "steam_1.png", new("steam", "1"), null, "a", 182, 184, 1, default),
            new CachedGameArtwork("two", "steam_2.png", new("steam", "2"), null, "b", 182, 184, 1, default)
        };
        var plan = await new SyncPlanner(new SelectionFakeApi(), new ArtworkRankingService(), new PolicyEvaluator(), new EmptyManifestStore())
            .CreateAsync(artwork, new(), default);
        Assert.Equal(new GameIdentity("steam", "2"), Assert.Single(plan.Entries).Identity);
        var issue = Assert.Single(plan.Issues);
        Assert.Equal(new GameIdentity("steam", "1"), issue.Identity);
        Assert.Equal("no-suitable-artwork", issue.Code);
    }

    [Fact]
    public async Task PlannerPrefersOfficialArtworkAndFallsBackToSteamGridDb()
    {
        var artwork = new[]
        {
            new CachedGameArtwork("two", "steam_2.png", new("steam", "2"), null, "b", 182, 184, 1, default),
            new CachedGameArtwork("three", "steam_3.png", new("steam", "3"), null, "c", 182, 184, 1, default)
        };
        var plan = await new SyncPlanner(new SelectionFakeApi(), new ArtworkRankingService(), new PolicyEvaluator(), new EmptyManifestStore(),
            new FakeOfficialSource("2")).CreateAsync(artwork, new(), default);
        var official = plan.Entries.Single(x => x.Identity.Id == "2");
        Assert.Equal(("https://official/2", "Game 2", SyncPlanner.OfficialArtworkScore, FitMode.Blur),
            (official.ImageUrl, official.GameTitle, official.RankingScore, official.FitMode));
        Assert.Equal("https://x/cover", plan.Entries.Single(x => x.Identity.Id == "3").ImageUrl);

        var disabled = await new SyncPlanner(new SelectionFakeApi(), new ArtworkRankingService(), new PolicyEvaluator(), new EmptyManifestStore(),
            new FakeOfficialSource("2")).CreateAsync(artwork, new() { PreferOfficialArtwork = false }, default);
        Assert.All(disabled.Entries, entry => Assert.Equal("https://x/cover", entry.ImageUrl));
    }

    [Fact]
    public void SquareCropConfigurationIsReplacedWhenMovingToBlur()
    {
        var identity = new GameIdentity("steam", "1");
        var item = new CachedGameArtwork("x", "steam_1_v2.png", identity, null, "replacement", 600, 600, 1, default);
        var manifest = new BackupManifest(2, "o", default, "1", "x", "b", "original", "replacement", identity, 2, 3, "g", "success")
        { TargetWidth = 600, TargetHeight = 600, FitMode = FitMode.Crop };
        Assert.True(new PolicyEvaluator().ShouldReplace(item, new(), manifest));
    }

    [Fact]
    public void LowResolutionPolicyIsIdempotent()
    {
        var identity = new GameIdentity("steam", "1");
        var item = new CachedGameArtwork("x", "Steam-1.png", identity, null, "replacement", 200, 300, 1, default);
        var manifest = new BackupManifest(2, "o", default, "1", "x", "b", "original", "replacement", identity, 2, 3, "g", "success")
        {
            TargetWidth = 600,
            TargetHeight = 600,
            FitMode = FitMode.Blur
        };
        Assert.False(new PolicyEvaluator().ShouldReplace(item, new(), manifest));
        Assert.True(new PolicyEvaluator().ShouldReplace(item with { Sha256 = "regenerated" }, new(), manifest));
        Assert.True(new PolicyEvaluator().ShouldReplace(item, ArtworkProfileSettings.Apply(new(), ArtworkProfile.Poster), manifest));
        Assert.True(new PolicyEvaluator().ShouldReplace(item, new(), manifest with { TargetWidth = null }));
    }

    [Fact]
    public void ManifestRoundTrips()
    {
        var value = new BackupManifest(2, "o", DateTimeOffset.UtcNow, "1", "s", "b", "a", "r", new("steam", "1"), 2, 3, "g", "success")
        {
            TargetWidth = 600,
            TargetHeight = 600,
            FitMode = FitMode.Crop
        };
        Assert.Equal(value, JsonSerializer.Deserialize<BackupManifest>(JsonSerializer.Serialize(value)));
    }

    [Fact]
    public void ConfigurationValidationRejectsUnsafeLimits()
    {
        Assert.Throws<InvalidDataException>(() => ConfigurationService.Validate(new() { MaxConcurrency = 0 }));
        ConfigurationService.Validate(new());
    }

    [Fact]
    public async Task ConfigurationAcceptsCommentsAndTrailingCommas()
    {
        var previous = Environment.GetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT");
        Environment.SetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT", Path.Combine(_temp, "json-friendly"));
        try
        {
            var service = new ConfigurationService();
            Directory.CreateDirectory(Path.GetDirectoryName(service.ConfigurationPath)!);
            await File.WriteAllTextAsync(service.ConfigurationPath,
                "{ // User configuration\n \"schemaVersion\": 1,\n \"preferredLanguage\": \"it\",\n}");
            Assert.Equal("it", (await service.LoadAsync(default)).PreferredLanguage);
        }
        finally { Environment.SetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT", previous); }
    }

    [Fact]
    public async Task MalformedConfigurationProducesActionableError()
    {
        var previous = Environment.GetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT");
        Environment.SetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT", Path.Combine(_temp, "json-invalid"));
        try
        {
            var service = new ConfigurationService();
            Directory.CreateDirectory(Path.GetDirectoryName(service.ConfigurationPath)!);
            await File.WriteAllTextAsync(service.ConfigurationPath, "{ \"schemaVersion\": 1,, }");
            var exception = await Assert.ThrowsAsync<InvalidDataException>(() => service.LoadAsync(default));
            Assert.Contains("invalid JSON at line", exception.Message, StringComparison.Ordinal);
            Assert.Contains("config init", exception.Message, StringComparison.Ordinal);
        }
        finally { Environment.SetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT", previous); }
    }

    [Fact]
    public void DebouncerSuppressesDuplicateEvents()
    {
        var now = DateTimeOffset.UtcNow; var subject = new Debouncer(TimeSpan.FromSeconds(2));
        Assert.True(subject.ShouldProcess("x", now)); Assert.False(subject.ShouldProcess("x", now.AddSeconds(1))); Assert.True(subject.ShouldProcess("x", now.AddSeconds(3)));
    }

    [Fact]
    public void ConfigurationPrecedenceUsesCliThenEnvironmentThenFile()
    {
        Assert.Equal("cli", ApiKeyResolver.Resolve("cli", "env", "file"));
        Assert.Equal("env", ApiKeyResolver.Resolve(null, "env", "file"));
        Assert.Equal("file", ApiKeyResolver.Resolve(" ", null, "file"));
    }

    [Fact]
    public void ExitCodesDistinguishPartialFailure()
    {
        Assert.Equal(0, ExitCodeSelector.ForSyncResults([new("x", new("steam", "1"), "success", null, "o")]));
        Assert.Equal(1, ExitCodeSelector.ForSyncResults([new("x", new("steam", "1"), "failed", "x", null)]));
    }

    private static async Task MakePngAsync(string path, int width, int height)
    {
        using var image = new Image<Rgba32>(width, height); await image.SaveAsPngAsync(path);
    }

    private sealed class SelectionFakeApi : ISteamGridDbClient
    {
        public Task<ResolvedGame> ResolveGameAsync(GameIdentity identity, string? discoveredTitle, CancellationToken cancellationToken) =>
            Task.FromResult(new ResolvedGame(identity, long.Parse(identity.Id, System.Globalization.CultureInfo.InvariantCulture) + 100, $"Game {identity.Id}"));

        public Task<IReadOnlyList<ArtworkCandidate>> GetGridsAsync(long gameId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ArtworkCandidate>>(gameId == 101
                ? [new(1, "https://x/small", 100, 100, "en", false, false, 1, [])]
                : [new(2, "https://x/cover", 600, 900, "en", false, false, 1, [])]);
    }

    private sealed class FakeOfficialSource(string appIdWithArt) : IOfficialArtworkSource
    {
        public Task<ArtworkCandidate?> FindAsync(GameIdentity identity, string? title, CancellationToken cancellationToken) =>
            Task.FromResult(identity.Id == appIdWithArt
                ? new ArtworkCandidate(0, $"https://official/{identity.Id}", 600, 900, null, false, false, 0, ["official"])
                : null);
    }

    private sealed class EmptyManifestStore : IManifestStore
    {
        public Task WriteAsync(BackupManifest manifest, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<BackupManifest>> ReadAllAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BackupManifest>>([]);
    }
}
