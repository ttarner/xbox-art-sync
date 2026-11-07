using System.Text.Json;
using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

public sealed partial class EpicXboxCacheProvider : ILibraryArtworkProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public string Name => "Epic";
    public string CacheSubdirectory => "epic";

    public async Task<IReadOnlyList<CachedGameArtwork>> DiscoverAsync(
        string cacheDirectory, ToolConfiguration configuration, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(cacheDirectory)) return [];
        var titles = await LoadInstalledTitlesAsync(configuration.EpicManifestDirectory, cancellationToken);
        var result = new List<CachedGameArtwork>();
        foreach (var path in Directory.EnumerateFiles(cacheDirectory, "*.png", SearchOption.TopDirectoryOnly)
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryParseIdentity(path, out var identity) || identity is null) continue;
            try
            {
                var info = new FileInfo(path);
                var image = await Image.IdentifyAsync(path, cancellationToken) ?? throw new InvalidDataException("Not a supported image.");
                titles.TryGetValue(identity.Id, out var title);
                result.Add(new(path, info.Name, identity, title, await Hashing.Sha256Async(path, cancellationToken),
                    image.Width, image.Height, info.Length, info.LastWriteTimeUtc));
            }
            catch (IOException) { throw new IOException($"Cannot read cached artwork (it may be locked): {path}"); }
            catch (UnknownImageFormatException) { continue; }
        }
        return result;
    }

    public bool TryParseIdentity(string fileName, out GameIdentity? identity)
    {
        identity = null;
        var match = EpicFileRegex().Match(Path.GetFileName(fileName));
        if (!match.Success) return false;
        identity = new("epic", $"{match.Groups[1].Value.ToLowerInvariant()}:{match.Groups[2].Value.ToLowerInvariant()}:{match.Groups[3].Value}");
        return true;
    }

    private static async Task<IReadOnlyDictionary<string, string>> LoadInstalledTitlesAsync(string? configuredDirectory, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            var customDir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredDirectory));
            if (Directory.Exists(customDir))
            {
                await LoadLegacyManifestsAsync(customDir, result, cancellationToken);
                await LoadBetaManifestsAsync(customDir, result, cancellationToken);
            }
            return result;
        }

        // 1. Legacy Epic Games Launcher manifests (%ProgramData%\Epic\EpicGamesLauncher\Data\Manifests)
        var legacyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (Directory.Exists(legacyDir))
        {
            await LoadLegacyManifestsAsync(legacyDir, result, cancellationToken);
        }

        // 2. New Epic Games Launcher Preview / Beta manifests (%LOCALAPPDATA%\com.epicgames.eglv2)
        var betaDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "com.epicgames.eglv2");
        if (Directory.Exists(betaDir))
        {
            await LoadBetaManifestsAsync(betaDir, result, cancellationToken);
        }

        return result;
    }

    private static async Task LoadLegacyManifestsAsync(string directory, Dictionary<string, string> result, CancellationToken cancellationToken)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.item", SearchOption.TopDirectoryOnly).Take(10_000))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (new FileInfo(path).Length > 2 * 1024 * 1024) continue;
            try
            {
                await using var stream = File.OpenRead(path);
                var item = await JsonSerializer.DeserializeAsync<EpicInstallManifest>(stream, JsonOptions, cancellationToken);
                if (item is null || string.IsNullOrWhiteSpace(item.CatalogNamespace) ||
                    string.IsNullOrWhiteSpace(item.CatalogItemId) || string.IsNullOrWhiteSpace(item.AppName) ||
                    string.IsNullOrWhiteSpace(item.DisplayName)) continue;
                result[$"{item.CatalogNamespace}:{item.CatalogItemId}:{item.AppName}"] = item.DisplayName.Trim();
            }
            catch (JsonException) { continue; }
            catch (IOException) { continue; }
        }
    }

    private static async Task LoadBetaManifestsAsync(string rootDirectory, Dictionary<string, string> result, CancellationToken cancellationToken)
    {
        var directLibCache = Path.Combine(rootDirectory, "library-cache.json");
        if (File.Exists(directLibCache))
        {
            await ReadLibraryCacheFileAsync(directLibCache, result, cancellationToken);
        }

        var accountBase = Path.Combine(rootDirectory, "cache", "prod", "account");
        var accountDirs = Directory.Exists(accountBase)
            ? Directory.EnumerateDirectories(accountBase)
            : (Directory.Exists(Path.Combine(rootDirectory, "account")) ? Directory.EnumerateDirectories(Path.Combine(rootDirectory, "account")) : []);

        foreach (var accDir in accountDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var libCachePath = Path.Combine(accDir, "library-cache.json");
            if (File.Exists(libCachePath))
            {
                await ReadLibraryCacheFileAsync(libCachePath, result, cancellationToken);
            }
        }

        var catalogCachePath = Path.Combine(rootDirectory, "cache", "prod", "catalog-cache.json");
        if (!File.Exists(catalogCachePath))
        {
            catalogCachePath = Path.Combine(rootDirectory, "catalog-cache.json");
        }
        if (File.Exists(catalogCachePath))
        {
            try
            {
                await using var stream = File.OpenRead(catalogCachePath);
                var catCache = await JsonSerializer.DeserializeAsync<BetaCatalogCache>(stream, JsonOptions, cancellationToken);
                if (catCache?.Items is not null)
                {
                    foreach (var (key, entry) in catCache.Items)
                    {
                        var item = entry.Item;
                        if (item is null || string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.Namespace)) continue;
                        if (item.ReleaseInfo is null) continue;
                        foreach (var rel in item.ReleaseInfo)
                        {
                            if (!string.IsNullOrWhiteSpace(rel.AppId))
                            {
                                var relId = $"{item.Namespace}:{item.Id ?? key}:{rel.AppId}";
                                result.TryAdd(relId, item.Title.Trim());
                            }
                        }
                    }
                }
            }
            catch (JsonException) { }
            catch (IOException) { }
        }
    }

    private static async Task ReadLibraryCacheFileAsync(string filePath, Dictionary<string, string> result, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = File.OpenRead(filePath);
            var libCache = await JsonSerializer.DeserializeAsync<BetaLibraryCache>(stream, JsonOptions, cancellationToken);
            if (libCache?.Items is null) return;
            foreach (var item in libCache.Items)
            {
                if (!string.IsNullOrWhiteSpace(item.RelationshipId) && !string.IsNullOrWhiteSpace(item.Title))
                {
                    result[item.RelationshipId] = item.Title.Trim();
                }
            }
        }
        catch (JsonException) { }
        catch (IOException) { }
    }

    [GeneratedRegex(@"^epic_([0-9a-f]{32})_([0-9a-f]{32})_(.+)\.png$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpicFileRegex();

    private sealed record EpicInstallManifest(string? DisplayName, string? AppName, string? CatalogItemId, string? CatalogNamespace);
    private sealed record BetaLibraryCache(IReadOnlyList<BetaLibraryItem>? Items);
    private sealed record BetaLibraryItem(string? RelationshipId, string? Title);
    private sealed record BetaCatalogCache(IReadOnlyDictionary<string, BetaCatalogEntry>? Items);
    private sealed record BetaCatalogEntry(BetaCatalogItem? Item);
    private sealed record BetaCatalogItem(string? Id, string? Namespace, string? Title, IReadOnlyList<BetaReleaseInfo>? ReleaseInfo);
    private sealed record BetaReleaseInfo(string? AppId);
}
