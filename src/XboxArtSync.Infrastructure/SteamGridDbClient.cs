using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The concurrency gate has process lifetime with its typed client.")]
public sealed partial class SteamGridDbClient : ISteamGridDbClient
{
    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly TimeSpan _ttl;
    private readonly ILogger<SteamGridDbClient> _logger;
    private readonly SemaphoreSlim _gate;
    private readonly bool _cacheWrites;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public SteamGridDbClient(HttpClient http, string apiKey, ToolConfiguration config, ILogger<SteamGridDbClient> logger, bool cacheWrites = true)
    {
        _http = http; _apiKey = apiKey; _logger = logger;
        _ttl = TimeSpan.FromHours(config.MetadataCacheTtlHours);
        _gate = new(Math.Clamp(config.MaxConcurrency, 1, 32));
        _cacheWrites = cacheWrites;
        _http.BaseAddress ??= new Uri("https://www.steamgriddb.com/api/v2/");
        _http.Timeout = TimeSpan.FromSeconds(config.HttpTimeoutSeconds);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("XboxArtSync/1.0 (+https://github.com/)");
    }

    public async Task<ResolvedGame> ResolveGameAsync(GameIdentity identity, string? discoveredTitle, CancellationToken cancellationToken)
    {
        if (identity.Library == "steam")
        {
            if (!long.TryParse(identity.Id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var appId))
                throw new GameResolutionException($"Invalid Steam App ID '{identity.Id}'.");
            using var json = await GetJsonAsync($"games/steam/{appId}", $"game-steam-{appId}.json", cancellationToken);
            var data = json.RootElement.GetProperty("data");
            return new(identity, data.GetProperty("id").GetInt64(), data.GetProperty("name").GetString() ?? $"Steam {appId}");
        }

        if (identity.Library is "epic" or "custom")
        {
            if (string.IsNullOrWhiteSpace(discoveredTitle))
                throw new GameResolutionException(identity.Library == "epic"
                    ? "Epic title could not be read from the local Epic Games Launcher manifests. Set epicManifestDirectory or repair the Epic installation."
                    : "The Xbox app has no title for this manually added game.");
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(discoveredTitle))).ToLowerInvariant();
            using var json = await GetJsonAsync($"search/autocomplete/{Uri.EscapeDataString(discoveredTitle)}", $"search-{key}.json", cancellationToken);
            var matches = json.RootElement.GetProperty("data").EnumerateArray().Select(item => new
            {
                Id = item.GetProperty("id").GetInt64(),
                Name = item.GetProperty("name").GetString() ?? string.Empty,
                Verified = item.TryGetProperty("verified", out var verified) && verified.ValueKind == JsonValueKind.True
            }).ToArray();
            var normalized = NormalizeTitle(discoveredTitle);
            var match = matches.Where(x => NormalizeTitle(x.Name) == normalized)
                .OrderByDescending(x => x.Verified).ThenBy(x => x.Id).FirstOrDefault();
            if (match is null)
                throw new GameResolutionException($"SteamGridDB returned no exact title match for {(identity.Library == "epic" ? "Epic" : "manually added")} game '{discoveredTitle}'.");
            return new(identity, match.Id, match.Name);
        }

        throw new GameResolutionException($"SteamGridDB resolution is not implemented for library '{identity.Library}'.");
    }

    public async Task<IReadOnlyList<ArtworkCandidate>> GetGridsAsync(long gameId, CancellationToken cancellationToken)
    {
        using var json = await GetJsonAsync($"grids/game/{gameId}?types=static", $"grids-{gameId}.json", cancellationToken);
        var list = new List<ArtworkCandidate>();
        foreach (var item in json.RootElement.GetProperty("data").EnumerateArray())
        {
            var styles = item.TryGetProperty("style", out var style) && style.ValueKind == JsonValueKind.String
                ? new[] { style.GetString()! } : Array.Empty<string>();
            list.Add(new(item.GetProperty("id").GetInt64(), item.GetProperty("url").GetString()!,
                item.GetProperty("width").GetInt32(), item.GetProperty("height").GetInt32(),
                item.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String ? lang.GetString() : null,
                item.TryGetProperty("mime", out var mime) && mime.GetString()?.Contains("gif", StringComparison.OrdinalIgnoreCase) == true,
                item.TryGetProperty("nsfw", out var nsfw) && nsfw.ValueKind == JsonValueKind.True,
                item.TryGetProperty("score", out var score) && score.TryGetDouble(out var s) ? s : 0, styles));
        }
        return list;
    }

    private async Task<JsonDocument> GetJsonAsync(string endpoint, string cacheName, CancellationToken ct)
    {
        var cachePath = Path.Combine(AppPaths.MetadataCache, cacheName);
        if (File.Exists(cachePath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath) < _ttl)
            return JsonDocument.Parse(await File.ReadAllTextAsync(cachePath, ct));
        await _gate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                HttpResponseMessage response;
                try { response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    if (attempt == 3) throw new SteamGridDbException("SteamGridDB could not be reached.", null, ex);
                    await Task.Delay(Backoff(attempt, null), ct); continue;
                }
                using (response)
                {
                    if (response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadAsStringAsync(ct);
                        var document = JsonDocument.Parse(body);
                        if (_cacheWrites)
                        {
                            Directory.CreateDirectory(AppPaths.MetadataCache);
                            await File.WriteAllTextAsync(cachePath + ".tmp", body, ct);
                            File.Move(cachePath + ".tmp", cachePath, true);
                        }
                        return document;
                    }
                    var code = (int)response.StatusCode;
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        throw new SteamGridDbException("SteamGridDB rejected the API key.", code);
                    if (response.StatusCode != HttpStatusCode.TooManyRequests && code < 500)
                        throw new SteamGridDbException($"SteamGridDB request failed with HTTP {code}.", code);
                    if (attempt == 3) throw new SteamGridDbException($"SteamGridDB remained unavailable after retries (HTTP {code}).", code);
                    LogTransientResponse(_logger, code, null);
                    await Task.Delay(Backoff(attempt, response.Headers.RetryAfter), ct);
                }
            }
            throw new UnreachableException();
        }
        finally { _gate.Release(); }
    }

    private static TimeSpan Backoff(int attempt, RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter?.Delta is { } delta) return delta > TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2) : delta;
        if (retryAfter?.Date is { } date && date > DateTimeOffset.UtcNow) return date - DateTimeOffset.UtcNow;
        return TimeSpan.FromMilliseconds(Math.Pow(2, attempt) * 500 + Random.Shared.Next(50, 300));
    }

    internal static string NormalizeTitle(string value) =>
        string.Join(' ', new string(value.Normalize().Where(character => char.IsLetterOrDigit(character) || char.IsWhiteSpace(character))
            .Select(char.ToLowerInvariant).ToArray()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    [LoggerMessage(1, LogLevel.Warning, "Transient SteamGridDB response HTTP {Status}; retrying.")]
    private static partial void LogTransientResponse(ILogger logger, int status, Exception? exception);
}
