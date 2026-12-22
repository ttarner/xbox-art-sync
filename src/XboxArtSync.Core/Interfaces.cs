namespace XboxArtSync.Core;

public interface ILibraryArtworkProvider
{
    string Name { get; }
    string CacheSubdirectory { get; }
    Task<IReadOnlyList<CachedGameArtwork>> DiscoverAsync(string cacheDirectory, ToolConfiguration configuration, CancellationToken cancellationToken);
    bool TryParseIdentity(string fileName, out GameIdentity? identity);

    /// <summary>The only directory this provider's artwork files may live in (used to validate plans and restores).</summary>
    string GetArtworkDirectory(string librariesDirectory) => Path.Combine(librariesDirectory, CacheSubdirectory);
}

public interface ISteamGridDbClient
{
    Task<ResolvedGame> ResolveGameAsync(GameIdentity identity, string? discoveredTitle, CancellationToken cancellationToken);
    Task<IReadOnlyList<ArtworkCandidate>> GetGridsAsync(long gameId, CancellationToken cancellationToken);
}

/// <summary>Finds a game's official store artwork, independent of SteamGridDB.</summary>
public interface IOfficialArtworkSource
{
    /// <param name="title">The title the Xbox app shows, used when the identity alone cannot be looked up (custom games).</param>
    /// <returns>The official artwork, or <c>null</c> when none is available for this game.</returns>
    Task<ArtworkCandidate?> FindAsync(GameIdentity identity, string? title, CancellationToken cancellationToken);
}

public interface IImageProcessingService
{
    Task ProcessDownloadAsync(string url, string destination, ToolConfiguration configuration, CancellationToken cancellationToken);
    Task<(int Width, int Height)> IdentifyAsync(string path, CancellationToken cancellationToken);
}

public interface IManifestStore
{
    Task WriteAsync(BackupManifest manifest, CancellationToken cancellationToken);
    Task<IReadOnlyList<BackupManifest>> ReadAllAsync(CancellationToken cancellationToken);
}

public interface IConfigurationService
{
    string ConfigurationPath { get; }
    Task<ToolConfiguration> LoadAsync(CancellationToken cancellationToken);
    Task SaveAsync(ToolConfiguration configuration, CancellationToken cancellationToken);
}

public interface IClock { DateTimeOffset UtcNow { get; } }
public sealed class SystemClock : IClock { public DateTimeOffset UtcNow => DateTimeOffset.UtcNow; }

public sealed class SteamGridDbException(string message, int? statusCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public int? StatusCode { get; } = statusCode;
    public bool IsAuthenticationFailure => StatusCode is 401 or 403;
}

public sealed class ArtworkSelectionException(string message) : Exception(message);
public sealed class GameResolutionException(string message) : Exception(message);
