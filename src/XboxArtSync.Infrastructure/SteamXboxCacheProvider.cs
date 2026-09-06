using System.Text.RegularExpressions;
using SixLabors.ImageSharp;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

public sealed partial class SteamXboxCacheProvider : ILibraryArtworkProvider
{
    public string Name => "Steam";
    public string CacheSubdirectory => "steam";

    public async Task<IReadOnlyList<CachedGameArtwork>> DiscoverAsync(string cacheDirectory, ToolConfiguration configuration, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(cacheDirectory)) return [];
        var result = new List<CachedGameArtwork>();
        foreach (var path in Directory.EnumerateFiles(cacheDirectory, "*.png", SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryParseIdentity(Path.GetFileName(path), out var identity)) continue;
            try
            {
                var info = new FileInfo(path);
                var image = await Image.IdentifyAsync(path, cancellationToken) ?? throw new InvalidDataException("Not a supported image.");
                result.Add(new(path, info.Name, identity!, null, await Hashing.Sha256Async(path, cancellationToken), image.Width, image.Height, info.Length, info.LastWriteTimeUtc));
            }
            catch (IOException) { throw new IOException($"Cannot read cached artwork (it may be locked): {path}"); }
            catch (UnknownImageFormatException) { continue; }
        }
        return result;
    }

    public static bool TryParseAppId(string fileName, out long appId)
    {
        appId = 0;
        var match = SteamFileRegex().Match(fileName);
        return match.Success && long.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out appId) && appId > 0;
    }

    public bool TryParseIdentity(string fileName, out GameIdentity? identity)
    {
        identity = TryParseAppId(fileName, out var appId) ? new("steam", appId.ToString(System.Globalization.CultureInfo.InvariantCulture)) : null;
        return identity is not null;
    }

    [GeneratedRegex(@"^steam[-_]([0-9]+)\.png$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SteamFileRegex();
}
