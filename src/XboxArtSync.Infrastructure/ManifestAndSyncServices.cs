using System.Reflection;
using System.Text.Json;
using XboxArtSync.Core;

namespace XboxArtSync.Infrastructure;

public sealed class ManifestStore : IManifestStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public async Task WriteAsync(BackupManifest manifest, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(AppPaths.Manifests);
        var path = Path.Combine(AppPaths.Manifests, manifest.OperationId + ".json");
        await using var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 4096, true);
        await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, cancellationToken); await stream.FlushAsync(cancellationToken); stream.Close();
        File.Move(path + ".tmp", path, true);
    }

    public async Task<IReadOnlyList<BackupManifest>> ReadAllAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(AppPaths.Manifests)) return [];
        var result = new List<BackupManifest>();
        foreach (var path in Directory.EnumerateFiles(AppPaths.Manifests, "*.json"))
        {
            try
            {
                await using var stream = File.OpenRead(path);
                using var document = await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }, cancellationToken);
                var root = document.RootElement;
                BackupManifest? item;
                if (root.TryGetProperty("schemaVersion", out var schema) && schema.GetInt32() == 1 && root.TryGetProperty("steamAppId", out var steamAppId))
                {
                    item = new(2, root.GetProperty("operationId").GetString()!, root.GetProperty("timestampUtc").GetDateTimeOffset(),
                        root.GetProperty("toolVersion").GetString()!, root.GetProperty("sourcePath").GetString()!, root.GetProperty("backupPath").GetString()!,
                        root.GetProperty("originalSha256").GetString()!, root.GetProperty("replacementSha256").GetString()!,
                        new("steam", steamAppId.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        root.GetProperty("steamGridDbGameId").GetInt64(), root.GetProperty("steamGridDbImageId").GetInt64(),
                        root.GetProperty("gameTitle").GetString()!, root.GetProperty("status").GetString()!);
                }
                else item = root.Deserialize<BackupManifest>(JsonOptions);
                if (item is not null) result.Add(item);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    $"Backup manifest contains invalid JSON at line {(ex.LineNumber ?? 0) + 1}, byte {(ex.BytePositionInLine ?? 0) + 1}: {path}", ex);
            }
        }
        return result.OrderByDescending(x => x.TimestampUtc).ToArray();
    }
}

public sealed class SyncPlanner(ISteamGridDbClient api, ArtworkRankingService ranking, PolicyEvaluator policy, IManifestStore manifests,
    IOfficialArtworkSource? official = null)
{
    public const double OfficialArtworkScore = 100;

    public async Task<SyncPlan> CreateAsync(IEnumerable<CachedGameArtwork> artwork, ToolConfiguration config, CancellationToken ct)
    {
        var history = await manifests.ReadAllAsync(ct);
        var entries = new List<SyncPlanEntry>();
        var issues = new List<PlanIssue>();
        foreach (var item in artwork)
        {
            var latest = history.FirstOrDefault(x => x.Identity == item.Identity && x.Status == "success");
            if (!policy.ShouldReplace(item, config, latest)) continue;
            if (official is not null && config.PreferOfficialArtwork &&
                await official.FindAsync(item.Identity, item.DiscoveredTitle, ct) is { } officialArt)
            {
                // SteamGridDB is only needed for the display title here; official artwork must not depend on it.
                long gameId = 0;
                var title = item.DiscoveredTitle ?? item.Identity.ToString();
                try
                {
                    var resolved = await api.ResolveGameAsync(item.Identity, item.DiscoveredTitle, ct);
                    (gameId, title) = (resolved.SteamGridDbGameId, resolved.Title);
                }
                catch (Exception ex) when (ex is GameResolutionException or SteamGridDbException) { }
                entries.Add(new(item.SourcePath, item.Sha256, item.Identity, gameId, officialArt.Id, title, officialArt.Url,
                    OfficialArtworkScore, ["official store artwork"], config.TargetWidth, config.TargetHeight, config.FitMode));
                continue;
            }
            ResolvedGame game;
            try { game = await api.ResolveGameAsync(item.Identity, item.DiscoveredTitle, ct); }
            catch (GameResolutionException ex)
            {
                issues.Add(new(item.Identity, null, item.DiscoveredTitle ?? item.Identity.Id, "unresolved-game", ex.Message));
                continue;
            }
            catch (SteamGridDbException ex) when (ex.StatusCode == 404)
            {
                issues.Add(new(item.Identity, null, item.DiscoveredTitle ?? item.Identity.Id, "unresolved-game", ex.Message));
                continue;
            }
            ArtworkSelection selected;
            try
            {
                selected = ranking.Select(game, await api.GetGridsAsync(game.SteamGridDbGameId, ct), config);
            }
            catch (ArtworkSelectionException ex)
            {
                issues.Add(new(item.Identity, game.SteamGridDbGameId, game.Title, "no-suitable-artwork", ex.Message));
                continue;
            }
            entries.Add(new(item.SourcePath, item.Sha256, item.Identity, game.SteamGridDbGameId,
                selected.Candidate.Id, game.Title, selected.Candidate.Url, selected.RankingScore,
                selected.Reasons, config.TargetWidth, config.TargetHeight, config.FitMode));
        }
        return SyncPlan.Create(entries, issues);
    }
}

public sealed class SyncExecutor(IImageProcessingService images, IManifestStore manifests)
{
    public async Task<SyncResult> ExecuteAsync(SyncPlanEntry entry, ToolConfiguration config, bool force, CancellationToken ct)
    {
        if (!File.Exists(entry.SourcePath)) return new(entry.SourcePath, entry.Identity, "failed", "Source no longer exists.", null);
        var operationId = Guid.NewGuid().ToString("N");
        var originalHash = await Hashing.Sha256Async(entry.SourcePath, ct);
        if (!force && !string.Equals(originalHash, entry.SourceSha256, StringComparison.OrdinalIgnoreCase))
            return new(entry.SourcePath, entry.Identity, "stale", "Source hash changed since planning.", null);
        var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(entry.SourcePath))!;
        var temp = Path.Combine(sourceDirectory, $".{Path.GetFileName(entry.SourcePath)}.{operationId}.tmp");
        var backupDirectory = Path.GetFullPath(Path.Combine(AppPaths.Backups, operationId));
        var backup = Path.Combine(backupDirectory, Path.GetFileName(entry.SourcePath));
        try
        {
            await images.ProcessDownloadAsync(entry.ImageUrl, temp, config with
            {
                TargetWidth = entry.TargetWidth,
                TargetHeight = entry.TargetHeight,
                FitMode = entry.FitMode
            }, ct);
            var replacementHash = await Hashing.Sha256Async(temp, ct);
            if (string.Equals(replacementHash, originalHash, StringComparison.OrdinalIgnoreCase))
                return new(entry.SourcePath, entry.Identity, "unchanged", "Selected artwork is already installed.", null);
            Directory.CreateDirectory(backupDirectory);
            File.Copy(entry.SourcePath, backup, false);
            if (!string.Equals(await Hashing.Sha256Async(backup, ct), originalHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Backup verification failed.");
            File.Move(temp, entry.SourcePath, true);
            if (!string.Equals(await Hashing.Sha256Async(entry.SourcePath, ct), replacementHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Replacement verification failed.");
            var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0";
            await manifests.WriteAsync(new(2, operationId, DateTimeOffset.UtcNow, version, Path.GetFullPath(entry.SourcePath),
                backup, originalHash, replacementHash, entry.Identity, entry.SteamGridDbGameId,
                entry.SteamGridDbImageId, entry.GameTitle, "success")
            {
                TargetWidth = entry.TargetWidth,
                TargetHeight = entry.TargetHeight,
                FitMode = entry.FitMode
            }, ct);
            return new(entry.SourcePath, entry.Identity, "success", null, operationId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or HttpRequestException)
        {
            if (File.Exists(backup) && (!File.Exists(entry.SourcePath) || !string.Equals(await Hashing.Sha256Async(entry.SourcePath, ct), originalHash, StringComparison.OrdinalIgnoreCase)))
                File.Copy(backup, entry.SourcePath, true);
            return new(entry.SourcePath, entry.Identity, "failed", ex.Message, null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Instance application service is resolved through dependency injection.")]
public sealed class RestoreService(IEnumerable<ILibraryArtworkProvider> providers)
{
    public async Task<SyncResult> RestoreAsync(BackupManifest manifest, bool force, CancellationToken ct)
    {
        var backupRoot = Path.GetFullPath(AppPaths.Backups) + Path.DirectorySeparatorChar;
        var backupFullPath = Path.GetFullPath(manifest.BackupPath);
        if (!backupFullPath.StartsWith(backupRoot, StringComparison.OrdinalIgnoreCase) ||
            !providers.Any(provider => provider.TryParseIdentity(Path.GetFileName(manifest.SourcePath), out var parsed) && parsed == manifest.Identity))
            return new(manifest.SourcePath, manifest.Identity, "failed", "Manifest contains an unsafe path.", manifest.OperationId);
        if (!File.Exists(manifest.BackupPath)) return new(manifest.SourcePath, manifest.Identity, "failed", "Backup is missing.", manifest.OperationId);
        if (File.Exists(manifest.SourcePath))
        {
            var current = await Hashing.Sha256Async(manifest.SourcePath, ct);
            if (!force && !string.Equals(current, manifest.ReplacementSha256, StringComparison.OrdinalIgnoreCase))
                return new(manifest.SourcePath, manifest.Identity, "refused", "Destination was modified after synchronization.", manifest.OperationId);
        }
        if (!string.Equals(await Hashing.Sha256Async(manifest.BackupPath, ct), manifest.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            return new(manifest.SourcePath, manifest.Identity, "failed", "Backup hash is invalid.", manifest.OperationId);
        var temp = manifest.SourcePath + ".restore.tmp";
        File.Copy(manifest.BackupPath, temp, true);
        File.Move(temp, manifest.SourcePath, true);
        return new(manifest.SourcePath, manifest.Identity, "restored", null, manifest.OperationId);
    }
}
