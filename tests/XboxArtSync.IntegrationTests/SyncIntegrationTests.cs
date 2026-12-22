using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Microsoft.Extensions.Logging.Abstractions;
using XboxArtSync.Core;
using XboxArtSync.Infrastructure;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace XboxArtSync.IntegrationTests;

public sealed class SyncIntegrationTests : IDisposable
{
    private static readonly GameIdentity SteamOne = new("steam", "1");
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "xas-integration-" + Guid.NewGuid().ToString("N"));
    public SyncIntegrationTests() { Directory.CreateDirectory(_temp); Environment.SetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT", _temp); }
    public void Dispose() { Environment.SetEnvironmentVariable("XBOXARTSYNC_DATA_ROOT", null); Directory.Delete(_temp, true); }

    [Fact]
    public async Task TransactionalReplacementAndRestoreWork()
    {
        var source = Path.Combine(_temp, "steam_1.png"); var replacement = Path.Combine(_temp, "replacement.png");
        await MakePngAsync(source, 200, 300, Color.Red); await MakePngAsync(replacement, 600, 900, Color.Green);
        var original = await Hashing.Sha256Async(source, default); var store = new ManifestStore();
        var entry = new SyncPlanEntry(source, original, SteamOne, 2, 3, "Game", "https://example/image", 90, [], 600, 900, FitMode.Cover);
        var result = await new SyncExecutor(new CopyImageService(replacement), store).ExecuteAsync(entry, new(), false, default);
        Assert.Equal("success", result.Status); Assert.NotEqual(original, await Hashing.Sha256Async(source, default));
        var manifest = Assert.Single(await store.ReadAllAsync(default)); Assert.True(File.Exists(manifest.BackupPath));
        Assert.Equal(600, manifest.TargetWidth);
        Assert.Equal(900, manifest.TargetHeight);
        Assert.Equal(FitMode.Cover, manifest.FitMode);
        var restored = await new RestoreService([new SteamXboxCacheProvider()]).RestoreAsync(manifest, false, default);
        Assert.Equal("restored", restored.Status); Assert.Equal(original, await Hashing.Sha256Async(source, default));
    }

    [Fact]
    public async Task FailedDownloadLeavesOriginalIntact()
    {
        var source = Path.Combine(_temp, "steam_1.png"); await MakePngAsync(source, 200, 300, Color.Red);
        var hash = await Hashing.Sha256Async(source, default);
        var entry = new SyncPlanEntry(source, hash, SteamOne, 2, 3, "Game", "https://example/image", 1, [], 600, 900, FitMode.Cover);
        var result = await new SyncExecutor(new FailingImageService(), new ManifestStore()).ExecuteAsync(entry, new(), false, default);
        Assert.Equal("failed", result.Status); Assert.Equal(hash, await Hashing.Sha256Async(source, default));
    }

    [Fact]
    public async Task CropFitCenterCropsPortraitDownload()
    {
        await using var input = new MemoryStream();
        using (var portrait = new Image<Rgba32>(600, 900, Color.Purple))
            await portrait.SaveAsPngAsync(input);
        var bytes = input.ToArray();
        var handler = new DelegateHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes)
        });
        var output = Path.Combine(_temp, "square.png");

        await new ImageProcessingService(new HttpClient(handler)).ProcessDownloadAsync(
            "https://cdn.example/poster.png", output, new() { FitMode = FitMode.Crop }, default);

        var info = await Image.IdentifyAsync(output);
        Assert.NotNull(info);
        Assert.Equal((600, 600), (info.Width, info.Height));
    }

    [Fact]
    public async Task BlurFitKeepsWholePortraitAndFillsSidesWithBackdrop()
    {
        // A poster whose "title" is a red band at the very top: a center crop would cut it off.
        await using var input = new MemoryStream();
        using (var portrait = new Image<Rgba32>(600, 900, Color.Purple))
        {
            for (var y = 0; y < 60; y++)
                for (var x = 0; x < 600; x++)
                    portrait[x, y] = Color.Red;
            await portrait.SaveAsPngAsync(input);
        }
        var bytes = input.ToArray();
        var handler = new DelegateHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        var output = Path.Combine(_temp, "blur.png");

        await new ImageProcessingService(new HttpClient(handler)).ProcessDownloadAsync(
            "https://cdn.example/poster.png", output, new() { FitMode = FitMode.Blur }, default);

        using var result = await Image.LoadAsync<Rgba32>(output);
        Assert.Equal((600, 600), (result.Width, result.Height));
        Assert.Equal(new Rgba32(255, 0, 0, 255), result[300, 5]);     // title band survives (poster is 400x600, centered)
        Assert.Equal(Color.Purple.ToPixel<Rgba32>(), result[300, 400]);
        var side = result[20, 400];                                     // backdrop: darkened image, not a black bar
        Assert.True(side.R > 20 && side.B > 20 && side.R < 128, $"Unexpected backdrop pixel {side}");
    }

    [Fact]
    public async Task SteamOfficialSourceUsesLocalAssetHashThenFallsBack()
    {
        var steamRoot = Path.Combine(_temp, "Steam");
        const string hash = "8e19ddf4d639bfdd03f258279a74fd53d4d90adb";
        var hashed = Path.Combine(steamRoot, "appcache", "librarycache", "553850", hash);
        Directory.CreateDirectory(hashed);
        await File.WriteAllTextAsync(Path.Combine(hashed, "library_capsule.jpg"), "x");
        Assert.Equal(
            [$"{SteamOfficialArtworkSource.CdnBase}/553850/{hash}/library_capsule_2x.jpg", $"{SteamOfficialArtworkSource.CdnBase}/553850/library_600x900_2x.jpg"],
            SteamOfficialArtworkSource.CandidateUrls(553850, steamRoot));

        var requests = new List<string>();
        var handler = new DelegateHandler(request =>
        {
            requests.Add($"{request.Method} {request.RequestUri}");
            if (request.RequestUri!.AbsolutePath.Contains(hash, StringComparison.Ordinal))
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            var ok = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            ok.Content.Headers.ContentType = new("image/jpeg");
            return ok;
        });
        var source = new SteamOfficialArtworkSource(new HttpClient(handler), steamRoot);
        var found = await source.FindAsync(new("steam", "553850"), default);
        Assert.Equal($"{SteamOfficialArtworkSource.CdnBase}/553850/library_600x900_2x.jpg", found?.Url);
        Assert.All(requests, request => Assert.StartsWith("HEAD ", request, StringComparison.Ordinal));
        Assert.Null(await source.FindAsync(new("epic", "a:b:c"), default));
    }

    [Fact]
    public async Task StalePlanAndUserModifiedRestoreAreRefused()
    {
        var source = Path.Combine(_temp, "steam_1.png"); var replacement = Path.Combine(_temp, "replacement.png");
        await MakePngAsync(source, 200, 300, Color.Red); await MakePngAsync(replacement, 600, 900, Color.Green);
        var store = new ManifestStore(); var original = await Hashing.Sha256Async(source, default);
        var stale = new SyncPlanEntry(source, "wrong", SteamOne, 2, 3, "Game", "https://x", 1, [], 600, 900, FitMode.Cover);
        Assert.Equal("stale", (await new SyncExecutor(new CopyImageService(replacement), store).ExecuteAsync(stale, new(), false, default)).Status);
        var valid = stale with { SourceSha256 = original };
        await new SyncExecutor(new CopyImageService(replacement), store).ExecuteAsync(valid, new(), false, default);
        var manifest = Assert.Single(await store.ReadAllAsync(default)); await MakePngAsync(source, 400, 600, Color.Blue);
        Assert.Equal("refused", (await new RestoreService([new SteamXboxCacheProvider()]).RestoreAsync(manifest, false, default)).Status);
    }

    [Fact]
    public async Task PlannerUsesMockedSteamGridDbAndRetriesTransientFailure()
    {
        var calls = 0;
        var handler = new DelegateHandler(request =>
        {
            calls++;
            if (calls == 1) return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
            var json = request.RequestUri!.AbsolutePath.Contains("games/steam", StringComparison.Ordinal)
                ? "{\"success\":true,\"data\":{\"id\":20,\"name\":\"Mock Game\"}}"
                : "{\"success\":true,\"data\":[{\"id\":30,\"url\":\"https://cdn.example/grid.png\",\"width\":600,\"height\":900,\"language\":\"en\",\"score\":8,\"nsfw\":false,\"mime\":\"image/png\",\"style\":\"alternate\"}]}";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) };
        });
        var api = new SteamGridDbClient(new HttpClient(handler), "not-a-real-key", new(), NullLogger<SteamGridDbClient>.Instance, false);
        var source = Path.Combine(_temp, "steam_10.png"); await MakePngAsync(source, 200, 300, Color.Red);
        var discovered = await new SteamXboxCacheProvider().DiscoverAsync(_temp, new(), default);
        var plan = await new SyncPlanner(api, new ArtworkRankingService(), new PolicyEvaluator(), new ManifestStore()).CreateAsync(discovered, new ToolConfiguration(), default);
        var entry = Assert.Single(plan.Entries); Assert.Equal("Mock Game", entry.GameTitle); Assert.Equal(30, entry.SteamGridDbImageId); Assert.Equal(3, calls);
    }

    [Fact]
    public async Task EpicTitleSearchUsesExactNormalizedSteamGridDbMatch()
    {
        var handler = new DelegateHandler(request =>
        {
            var json = request.RequestUri!.AbsolutePath.Contains("search/autocomplete", StringComparison.Ordinal)
                ? "{\"success\":true,\"data\":[{\"id\":9,\"name\":\"Rocket League\",\"verified\":true},{\"id\":10,\"name\":\"Rocket League 2\",\"verified\":true}]}"
                : "{\"success\":true,\"data\":[]}";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(json) };
        });
        var api = new SteamGridDbClient(new HttpClient(handler), "not-a-real-key", new(), NullLogger<SteamGridDbClient>.Instance, false);
        var identity = new GameIdentity("epic", "namespace:item:Sugar");
        var game = await api.ResolveGameAsync(identity, "Rocket League®", default);
        Assert.Equal(identity, game.Identity); Assert.Equal(9, game.SteamGridDbGameId); Assert.Equal("Rocket League", game.Title);
    }

    [Fact]
    public async Task ReadsLegacySteamBackupManifestAsLibraryIdentity()
    {
        Directory.CreateDirectory(AppPaths.Manifests);
        await File.WriteAllTextAsync(Path.Combine(AppPaths.Manifests, "legacy.json"),
            "{\"schemaVersion\":1,\"operationId\":\"legacy\",\"timestampUtc\":\"2026-01-01T00:00:00Z\",\"toolVersion\":\"1.0\",\"sourcePath\":\"steam_42.png\",\"backupPath\":\"backup.png\",\"originalSha256\":\"a\",\"replacementSha256\":\"b\",\"steamAppId\":42,\"steamGridDbGameId\":2,\"steamGridDbImageId\":3,\"gameTitle\":\"Legacy\",\"status\":\"success\"}");
        var manifest = Assert.Single(await new ManifestStore().ReadAllAsync(default));
        Assert.Equal(new GameIdentity("steam", "42"), manifest.Identity);
        Assert.Equal(2, manifest.SchemaVersion);
    }

    private static async Task MakePngAsync(string path, int width, int height, Color color)
    { using var image = new Image<Rgba32>(width, height, color); await image.SaveAsPngAsync(path); }

    private sealed class CopyImageService(string replacement) : IImageProcessingService
    {
        public Task ProcessDownloadAsync(string url, string destination, ToolConfiguration configuration, CancellationToken ct) { File.Copy(replacement, destination); return Task.CompletedTask; }
        public Task<(int Width, int Height)> IdentifyAsync(string path, CancellationToken ct) => Task.FromResult((600, 900));
    }
    private sealed class FailingImageService : IImageProcessingService
    {
        public Task ProcessDownloadAsync(string url, string destination, ToolConfiguration configuration, CancellationToken ct) => throw new HttpRequestException("failed");
        public Task<(int Width, int Height)> IdentifyAsync(string path, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(callback(request));
    }
}
