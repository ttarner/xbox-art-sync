using System.Text;
using System.Text.Json;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

/// <summary>
/// Finds an Epic game's official cover (the tall box art shown in the Epic library) from the catalog data that the
/// Epic Games Launcher caches locally: <c>catalog-cache.json</c> for the new launcher and <c>catcache.bin</c> for the
/// legacy one. The image itself is on Epic's CDN; nothing about the user is sent. Games added to the Xbox app by hand
/// (library <c>custom</c>) are matched by title against the catalog's base games.
/// </summary>
public sealed class EpicOfficialArtworkSource(HttpClient http, string? configuredDirectory = null, IReadOnlyList<string>? catalogFiles = null)
    : IOfficialArtworkSource
{
    private const long MaximumCatalogBytes = 64 * 1024 * 1024;

    /// <summary>Key image types in order of preference: portrait covers first, landscape art last.</summary>
    private static readonly string[] PreferredTypes =
        ["DieselGameBoxTall", "OfferImageTall", "DieselStoreFrontTall", "Thumbnail", "DieselGameBox", "DieselStoreFrontWide", "OfferImageWide"];

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private Catalog? _catalog;

    public async Task<ArtworkCandidate?> FindAsync(GameIdentity identity, string? title, CancellationToken cancellationToken)
    {
        IReadOnlyList<KeyImage>? images;
        if (identity.Library == "epic")
        {
            var parts = identity.Id.Split(':', 3);
            if (parts.Length != 3) return null;
            var catalog = await LoadCatalogAsync(cancellationToken);
            if (!catalog.ById.TryGetValue(CatalogKey(parts[0], parts[1]), out images)) return null;
        }
        else if (identity.Library == "custom" && !string.IsNullOrWhiteSpace(title))
        {
            var catalog = await LoadCatalogAsync(cancellationToken);
            if (!catalog.ByTitle.TryGetValue(SteamGridDbClient.NormalizeTitle(title), out images)) return null;
        }
        else return null;

        foreach (var image in SelectInPreferenceOrder(images))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await OfficialArtwork.ExistsAsync(http, image.Url, cancellationToken))
                return new(0, image.Url, image.Width, image.Height, null, false, false, 0, ["official"]);
        }
        return null;
    }

    /// <summary>Usable images, best first: preferred type, then largest.</summary>
    public static IEnumerable<KeyImage> SelectInPreferenceOrder(IEnumerable<KeyImage> images) => images
        .Where(image => Uri.TryCreate(image.Url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        .Where(image => Array.IndexOf(PreferredTypes, image.Type) >= 0)
        .OrderBy(image => Array.IndexOf(PreferredTypes, image.Type))
        .ThenByDescending(image => (long)image.Width * image.Height);

    private async Task<Catalog> LoadCatalogAsync(CancellationToken cancellationToken)
    {
        if (_catalog is not null) return _catalog;
        await _loadGate.WaitAsync(cancellationToken);
        try
        {
            if (_catalog is not null) return _catalog;
            var result = new Catalog();
            foreach (var path in catalogFiles ?? DefaultCatalogFiles(configuredDirectory))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length > MaximumCatalogBytes) continue;
                    var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                    if (path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                        bytes = Convert.FromBase64String(Encoding.ASCII.GetString(bytes).Trim());
                    using var document = JsonDocument.Parse(bytes);
                    foreach (var item in EnumerateCatalogItems(document.RootElement))
                        AddItem(item, result);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException) { }
            }
            return _catalog = result;
        }
        finally { _loadGate.Release(); }
    }

    /// <summary>New launcher: <c>{ "items": { id: { "item": {...} } } }</c>. Legacy launcher: <c>[ {...}, ... ]</c>.</summary>
    private static IEnumerable<JsonElement> EnumerateCatalogItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray()) yield return item;
        }
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in items.EnumerateObject())
                if (entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("item", out var item))
                    yield return item;
        }
    }

    private static void AddItem(JsonElement item, Catalog result)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("namespace", out var ns) || ns.ValueKind != JsonValueKind.String ||
            !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
            !item.TryGetProperty("keyImages", out var keyImages) || keyImages.ValueKind != JsonValueKind.Array) return;
        var images = new List<KeyImage>();
        foreach (var image in keyImages.EnumerateArray())
        {
            if (image.ValueKind != JsonValueKind.Object ||
                !image.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                !image.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String) continue;
            images.Add(new(type.GetString()!, url.GetString()!, ReadInt(image, "width"), ReadInt(image, "height")));
        }
        if (images.Count == 0) return;
        result.ById.TryAdd(CatalogKey(ns.GetString()!, id.GetString()!), images);
        // Only base games take part in title matching, so a title never resolves to a DLC or add-on.
        if (IsBaseGame(item) && item.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String &&
            SteamGridDbClient.NormalizeTitle(title.GetString()!) is { Length: > 0 } normalized)
            result.ByTitle.TryAdd(normalized, images);
    }

    private static bool IsBaseGame(JsonElement item)
    {
        if (item.TryGetProperty("mainGameItem", out var main) && main.ValueKind != JsonValueKind.Null) return false;
        if (!item.TryGetProperty("categories", out var categories) || categories.ValueKind != JsonValueKind.Array) return false;
        return categories.EnumerateArray().Any(category => category.ValueKind == JsonValueKind.Object &&
            category.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String && path.GetString() == "games");
    }

    private sealed class Catalog
    {
        public Dictionary<string, IReadOnlyList<KeyImage>> ById { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, IReadOnlyList<KeyImage>> ByTitle { get; } = new(StringComparer.Ordinal);
    }

    private static int ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static string CatalogKey(string catalogNamespace, string catalogItemId) => $"{catalogNamespace}:{catalogItemId}";

    private static IEnumerable<string> DefaultCatalogFiles(string? configuredDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredDirectory));
            yield return Path.Combine(root, "cache", "prod", "catalog-cache.json");
            yield return Path.Combine(root, "catalog-cache.json");
            yield return Path.Combine(root, "catcache.bin");
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "com.epicgames.eglv2", "cache", "prod", "catalog-cache.json");
        yield return Path.Combine(local, "EpicGamesLauncher", "Saved", "Data", "Catalog", "catcache.bin");
    }

    public sealed record KeyImage(string Type, string Url, int Width, int Height);
}
