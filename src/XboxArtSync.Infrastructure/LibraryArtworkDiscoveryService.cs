using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

public sealed class LibraryArtworkDiscoveryService(IEnumerable<ILibraryArtworkProvider> providers)
{
    private readonly IReadOnlyList<ILibraryArtworkProvider> _providers = providers.ToArray();
    public IReadOnlyList<ILibraryArtworkProvider> Providers => _providers;

    public async Task<IReadOnlyList<CachedGameArtwork>> DiscoverAsync(
        string librariesDirectory, ToolConfiguration configuration, string? library, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(librariesDirectory))
            throw new DirectoryNotFoundException($"Xbox third-party libraries directory was not found: {librariesDirectory}");
        var selected = string.IsNullOrWhiteSpace(library) || library.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? _providers
            : _providers.Where(provider => provider.Name.Equals(library, StringComparison.OrdinalIgnoreCase) ||
                provider.CacheSubdirectory.Equals(library, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (selected.Count == 0) throw new InvalidDataException($"Unsupported library '{library}'. Available: {string.Join(", ", _providers.Select(x => x.CacheSubdirectory))}.");
        var result = new List<CachedGameArtwork>();
        foreach (var provider in selected)
        {
            var directory = Path.Combine(librariesDirectory, provider.CacheSubdirectory);
            result.AddRange(await provider.DiscoverAsync(directory, configuration, cancellationToken));
        }
        return result.OrderBy(x => x.Identity.Library, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public bool ValidateSource(string librariesDirectory, string sourcePath, GameIdentity identity)
    {
        var provider = _providers.FirstOrDefault(x => x.Name.Equals(identity.Library, StringComparison.OrdinalIgnoreCase) ||
            x.CacheSubdirectory.Equals(identity.Library, StringComparison.OrdinalIgnoreCase));
        if (provider is null || !provider.TryParseIdentity(Path.GetFileName(sourcePath), out var parsed) || parsed != identity) return false;
        var expectedDirectory = Path.GetFullPath(provider.GetArtworkDirectory(librariesDirectory));
        return Path.GetFullPath(Path.GetDirectoryName(sourcePath)!).Equals(expectedDirectory, StringComparison.OrdinalIgnoreCase);
    }
}
