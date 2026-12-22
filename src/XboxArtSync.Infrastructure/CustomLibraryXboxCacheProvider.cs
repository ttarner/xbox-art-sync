using System.Text.Json;
using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

/// <summary>
/// Games added to the Xbox app by hand ("Add a game from your PC"). The Xbox app lists them in
/// <c>ThirdPartyLibraries\CustomLibraryManagement\CustomLibraryManagement.manifest</c> and shows the image each entry's
/// <c>imagePath</c> points to, inside <c>LocalState\CustomLibraryManagement\Images</c>.
/// </summary>
public sealed partial class CustomLibraryXboxCacheProvider : ILibraryArtworkProvider
{
    public const string ManifestFileName = "CustomLibraryManagement.manifest";
    private const long MaximumManifestBytes = 16 * 1024 * 1024;

    public string Name => "Custom";
    public string CacheSubdirectory => "CustomLibraryManagement";

    /// <summary><c>LocalState\CustomLibraryManagement\Images</c>, next to <c>LocalState\ThirdPartyLibraries</c>.</summary>
    public string GetArtworkDirectory(string librariesDirectory) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(librariesDirectory).TrimEnd(Path.DirectorySeparatorChar))!,
            "CustomLibraryManagement", "Images");

    public async Task<IReadOnlyList<CachedGameArtwork>> DiscoverAsync(string cacheDirectory, ToolConfiguration configuration, CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(cacheDirectory, ManifestFileName);
        var manifestInfo = new FileInfo(manifestPath);
        if (!manifestInfo.Exists || manifestInfo.Length == 0 || manifestInfo.Length > MaximumManifestBytes) return [];

        var imagesDirectory = Path.GetFullPath(GetArtworkDirectory(Path.GetDirectoryName(Path.GetFullPath(cacheDirectory))!));
        var entries = new List<(string Path, string? Title)>();
        try
        {
            await using var stream = File.OpenRead(manifestPath);
            using var document = await JsonDocument.ParseAsync(stream, default, cancellationToken);
            if (document.RootElement.TryGetProperty("gameCache", out var games) && games.ValueKind == JsonValueKind.Object)
            {
                foreach (var game in games.EnumerateObject())
                {
                    if (game.Value.ValueKind != JsonValueKind.Object ||
                        !game.Value.TryGetProperty("imagePath", out var imagePath) || imagePath.ValueKind != JsonValueKind.String) continue;
                    var title = game.Value.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()?.Trim() : null;
                    entries.Add((imagePath.GetString()!, string.IsNullOrWhiteSpace(title) ? null : title));
                }
            }
        }
        catch (JsonException) { return []; }

        var result = new List<CachedGameArtwork>();
        foreach (var (rawPath, title) in entries.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path;
            try { path = Path.GetFullPath(rawPath); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            // Only touch images in the Xbox app's own custom-image folder, whatever the manifest says.
            if (!string.Equals(Path.GetDirectoryName(path), imagesDirectory, StringComparison.OrdinalIgnoreCase) ||
                !TryParseIdentity(Path.GetFileName(path), out var identity) || !File.Exists(path)) continue;
            try
            {
                var info = new FileInfo(path);
                var image = await Image.IdentifyAsync(path, cancellationToken) ?? throw new InvalidDataException("Not a supported image.");
                result.Add(new(path, info.Name, identity!, title, await Hashing.Sha256Async(path, cancellationToken),
                    image.Width, image.Height, info.Length, info.LastWriteTimeUtc));
            }
            catch (IOException) { throw new IOException($"Cannot read cached artwork (it may be locked): {path}"); }
            catch (UnknownImageFormatException) { continue; }
        }
        return result;
    }

    public bool TryParseIdentity(string fileName, out GameIdentity? identity)
    {
        var match = CustomImageRegex().Match(fileName);
        identity = match.Success ? new("custom", match.Groups[1].Value) : null;
        return identity is not null;
    }

    [GeneratedRegex(@"^([0-9]{1,20})\.png$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CustomImageRegex();
}
