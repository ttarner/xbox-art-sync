using System.Globalization;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

/// <summary>
/// Finds Steam's official library capsule (the 600×900 "cover" shown in the Steam library) on Steam's public CDN.
/// The Steam client's local library cache tells us the exact, current asset path for most games; the classic
/// <c>library_600x900_2x.jpg</c> path is used as a fallback. Only the App ID is sent to the CDN.
/// </summary>
public sealed class SteamOfficialArtworkSource(HttpClient http, string? steamRoot = null) : IOfficialArtworkSource
{
    public const string CdnBase = "https://shared.steamstatic.com/store_item_assets/steam/apps";
    public const int CapsuleWidth = 600, CapsuleHeight = 900;

    public async Task<ArtworkCandidate?> FindAsync(GameIdentity identity, CancellationToken cancellationToken)
    {
        if (identity.Library != "steam" ||
            !long.TryParse(identity.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId <= 0)
            return null;

        foreach (var url in CandidateUrls(appId, steamRoot ?? FindSteamRoot()))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await ExistsAsync(url, cancellationToken))
                return new(0, url, CapsuleWidth, CapsuleHeight, null, false, false, 0, ["official"]);
        }
        return null;
    }

    /// <summary>CDN URLs to try, most specific first.</summary>
    public static IReadOnlyList<string> CandidateUrls(long appId, string? steamRoot)
    {
        var id = appId.ToString(CultureInfo.InvariantCulture);
        var urls = new List<string>();
        // Newer layout: appcache/librarycache/<appid>/<asset-hash>/library_capsule.jpg. The hash is part of the CDN path.
        if (!string.IsNullOrWhiteSpace(steamRoot))
        {
            var appCache = Path.Combine(steamRoot, "appcache", "librarycache", id);
            try
            {
                if (Directory.Exists(appCache))
                {
                    urls.AddRange(Directory.EnumerateFiles(appCache, "library_capsule.jpg", SearchOption.AllDirectories)
                        .Select(path => new FileInfo(path))
                        .Where(file => file.Directory is { } dir && !dir.FullName.Equals(new DirectoryInfo(appCache).FullName, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(file => file.LastWriteTimeUtc)
                        .Select(file => file.Directory!.Name)
                        .Where(IsAssetHash)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Select(hash => $"{CdnBase}/{id}/{hash.ToLowerInvariant()}/library_capsule_2x.jpg"));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        urls.Add($"{CdnBase}/{id}/library_600x900_2x.jpg");
        return urls;
    }

    private async Task<bool> ExistsAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.IsSuccessStatusCode &&
                response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (HttpRequestException) { return false; }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    private static bool IsAssetHash(string name) =>
        name.Length == 40 && name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static string? FindSteamRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
                if (key?.GetValue("SteamPath") is string path && Directory.Exists(path)) return path;
            }
            catch (System.Security.SecurityException) { }
        }
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        return Directory.Exists(fallback) ? fallback : null;
    }
}
