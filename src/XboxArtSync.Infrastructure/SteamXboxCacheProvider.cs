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
        // The Xbox app may leave an older revision next to the current one (e.g. steam_42.png and steam_42_v2.png);
        // only the highest revision is the one it displays.
        var currentFiles = Directory.EnumerateFiles(cacheDirectory, "*.png", SearchOption.TopDirectoryOnly)
            .Select(path => (Path: path, Ok: TryParseFileName(Path.GetFileName(path), out var appId, out var revision), AppId: appId, Revision: revision))
            .Where(x => x.Ok)
            .GroupBy(x => x.AppId)
            .Select(g => g.OrderByDescending(x => x.Revision).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).First().Path)
            .Order(StringComparer.OrdinalIgnoreCase);
        foreach (var path in currentFiles)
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

    public static bool TryParseAppId(string fileName, out long appId) => TryParseFileName(fileName, out appId, out _);

    /// <summary>
    /// Parses <c>steam_&lt;appid&gt;.png</c> (revision 1) and the newer Xbox app format
    /// <c>steam_&lt;appid&gt;_v&lt;n&gt;.png</c> (revision n).
    /// </summary>
    public static bool TryParseFileName(string fileName, out long appId, out int revision)
    {
        appId = 0;
        revision = 0;
        var match = SteamFileRegex().Match(fileName);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out appId) || appId <= 0)
        {
            appId = 0;
            return false;
        }
        if (!match.Groups[2].Success)
        {
            revision = 1;
            return true;
        }
        return int.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out revision) && revision > 0;
    }

    public bool TryParseIdentity(string fileName, out GameIdentity? identity)
    {
        identity = TryParseAppId(fileName, out var appId) ? new("steam", appId.ToString(System.Globalization.CultureInfo.InvariantCulture)) : null;
        return identity is not null;
    }

    [GeneratedRegex(@"^steam[-_]([0-9]+)(?:_v([0-9]+))?\.png$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SteamFileRegex();
}
