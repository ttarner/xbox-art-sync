using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

/// <summary>Tries several official artwork sources in order and returns the first match.</summary>
public sealed class CompositeOfficialArtworkSource(params IOfficialArtworkSource[] sources) : IOfficialArtworkSource
{
    public async Task<ArtworkCandidate?> FindAsync(GameIdentity identity, string? title, CancellationToken cancellationToken)
    {
        foreach (var source in sources)
            if (await source.FindAsync(identity, title, cancellationToken) is { } found)
                return found;
        return null;
    }

    /// <summary>The official sources for every supported library.</summary>
    public static CompositeOfficialArtworkSource CreateDefault(HttpClient http, ToolConfiguration configuration) =>
        new(new SteamOfficialArtworkSource(http), new EpicOfficialArtworkSource(http, configuration.EpicManifestDirectory));
}

internal static class OfficialArtwork
{
    /// <summary>Checks with a HEAD request that the URL currently serves an image.</summary>
    public static async Task<bool> ExistsAsync(HttpClient http, string url, CancellationToken cancellationToken)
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
}
