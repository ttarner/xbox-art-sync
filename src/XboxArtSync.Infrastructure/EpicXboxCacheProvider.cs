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
        var directory = string.IsNullOrWhiteSpace(configuredDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Epic", "EpicGamesLauncher", "Data", "Manifests")
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredDirectory));
        if (!Directory.Exists(directory)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
        return result;
    }

    [GeneratedRegex(@"^epic_([0-9a-f]{32})_([0-9a-f]{32})_(.+)\.png$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EpicFileRegex();

    private sealed record EpicInstallManifest(string? DisplayName, string? AppName, string? CatalogItemId, string? CatalogNamespace);
}
