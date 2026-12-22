using System.Text.Json.Serialization;

namespace XboxArtSync.Core;

/// <summary>
/// How artwork is fitted to the target size. <see cref="Blur"/> keeps the whole image (no cropping) and fills any
/// leftover space with a blurred, enlarged copy of the same image instead of empty bars.
/// </summary>
public enum FitMode { Contain, Cover, Crop, None, Blur }
public enum SelectionPolicy { Missing, LowResolution, Unmanaged, Always }
public enum ArtworkProfile { XboxSquare, Poster, Custom }

public sealed record GameIdentity(string Library, string Id)
{
    public string Library { get; init; } = NormalizeLibrary(Library);
    public string Id { get; init; } = string.IsNullOrWhiteSpace(Id) ? throw new ArgumentException("Game ID is required.", nameof(Id)) : Id.Trim();
    public string Key => $"{Library}:{Id}";
    public override string ToString() => Key;
    private static string NormalizeLibrary(string value) =>
        string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Library is required.", nameof(value)) : value.Trim().ToLowerInvariant();
}

public sealed record CachedGameArtwork(
    string SourcePath, string FileName, GameIdentity Identity, string? DiscoveredTitle,
    string Sha256, int Width, int Height, long Length, DateTimeOffset LastWriteUtc);

public sealed record ResolvedGame(GameIdentity Identity, long SteamGridDbGameId, string Title);

public sealed record ArtworkCandidate(
    long Id, string Url, int Width, int Height, string? Language,
    bool Animated, bool Nsfw, double Score, IReadOnlyList<string> Styles);

public sealed record ArtworkSelection(
    ResolvedGame Game, ArtworkCandidate Candidate, double RankingScore,
    IReadOnlyList<string> Reasons);

public sealed record PlanIssue(
    GameIdentity Identity, long? SteamGridDbGameId, string GameTitle,
    string Code, string Message);

public sealed record SyncPlanEntry(
    string SourcePath, string SourceSha256, GameIdentity Identity,
    long SteamGridDbGameId, long SteamGridDbImageId, string GameTitle,
    string ImageUrl, double RankingScore, IReadOnlyList<string> RankingReasons,
    int TargetWidth, int TargetHeight, FitMode FitMode);

public sealed record SyncPlan(
    int SchemaVersion, string PlanId, DateTimeOffset CreatedUtc,
    IReadOnlyList<SyncPlanEntry> Entries)
{
    public IReadOnlyList<PlanIssue> Issues { get; init; } = Array.Empty<PlanIssue>();

    public static SyncPlan Create(IReadOnlyList<SyncPlanEntry> entries, IReadOnlyList<PlanIssue>? issues = null) =>
        new(2, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, entries)
        {
            Issues = issues ?? Array.Empty<PlanIssue>()
        };
}

public sealed record SyncResult(string SourcePath, GameIdentity Identity, string Status, string? Message, string? OperationId);

public sealed record BackupManifest(
    int SchemaVersion, string OperationId, DateTimeOffset TimestampUtc,
    string ToolVersion, string SourcePath, string BackupPath,
    string OriginalSha256, string ReplacementSha256, GameIdentity Identity,
    long SteamGridDbGameId, long SteamGridDbImageId, string GameTitle,
    string Status)
{
    public int? TargetWidth { get; init; }
    public int? TargetHeight { get; init; }
    [JsonConverter(typeof(JsonStringEnumConverter<FitMode>))]
    public FitMode? FitMode { get; init; }
}

public sealed record ToolConfiguration
{
    public int SchemaVersion { get; init; } = 1;
    public string? LibrariesDirectory { get; init; }
    public string? CacheDirectory { get; init; }
    public string? EpicManifestDirectory { get; init; }
    public string PreferredLanguage { get; init; } = "en";
    [JsonConverter(typeof(JsonStringEnumConverter<ArtworkProfile>))]
    public ArtworkProfile ArtworkProfile { get; init; } = ArtworkProfile.XboxSquare;
    public int TargetWidth { get; init; } = 600;
    public int TargetHeight { get; init; } = 600;
    public int MinimumWidth { get; init; } = 400;
    public int MinimumHeight { get; init; } = 400;
    [JsonConverter(typeof(JsonStringEnumConverter<FitMode>))]
    public FitMode FitMode { get; init; } = FitMode.Blur;
    /// <summary>Use the game's official store artwork (e.g. Steam's library capsule) when available, before community artwork.</summary>
    public bool PreferOfficialArtwork { get; init; } = true;
    [JsonConverter(typeof(JsonStringEnumConverter<SelectionPolicy>))]
    public SelectionPolicy SelectionPolicy { get; init; } = SelectionPolicy.LowResolution;
    public int MaxConcurrency { get; init; } = 4;
    public int HttpTimeoutSeconds { get; init; } = 30;
    public int MetadataCacheTtlHours { get; init; } = 168;
    public int WatchReconciliationMinutes { get; init; } = 15;
    public bool AutoCloseXbox { get; init; }
    public bool AllowUpscale { get; init; }
    public int MaximumCandidates { get; init; } = 50;
    public IReadOnlyList<string> PreferredStyles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExcludedStyles { get; init; } = Array.Empty<string>();
    public long MaximumDownloadBytes { get; init; } = 25 * 1024 * 1024;
    public long MaximumPixelCount { get; init; } = 40_000_000;
    public string? ApiKey { get; init; }
}

public static class ArtworkProfileSettings
{
    public static ToolConfiguration Apply(ToolConfiguration configuration, ArtworkProfile profile) => profile switch
    {
        ArtworkProfile.XboxSquare => configuration with
        {
            ArtworkProfile = profile,
            TargetWidth = 600,
            TargetHeight = 600,
            MinimumWidth = 400,
            MinimumHeight = 400,
            FitMode = FitMode.Blur
        },
        ArtworkProfile.Poster => configuration with
        {
            ArtworkProfile = profile,
            TargetWidth = 600,
            TargetHeight = 900,
            MinimumWidth = 400,
            MinimumHeight = 600,
            FitMode = FitMode.Crop
        },
        _ => configuration with { ArtworkProfile = ArtworkProfile.Custom }
    };

    public static ArtworkProfile Infer(ToolConfiguration configuration)
    {
        // Crop is the square profile's pre-Blur fit mode; still recognize it so existing configs keep their profile.
        if (Matches(configuration, 600, 600, 400, 400, FitMode.Blur) ||
            Matches(configuration, 600, 600, 400, 400, FitMode.Crop)) return ArtworkProfile.XboxSquare;
        if (Matches(configuration, 600, 900, 400, 600, FitMode.Crop) ||
            Matches(configuration, 600, 900, 400, 600, FitMode.Cover)) return ArtworkProfile.Poster;
        return ArtworkProfile.Custom;
    }

    private static bool Matches(ToolConfiguration configuration, int targetWidth, int targetHeight,
        int minimumWidth, int minimumHeight, FitMode fitMode) =>
        configuration.TargetWidth == targetWidth && configuration.TargetHeight == targetHeight &&
        configuration.MinimumWidth == minimumWidth && configuration.MinimumHeight == minimumHeight &&
        configuration.FitMode == fitMode;
}

public static class ExitCodes
{
    public const int Success = 0, PartialFailure = 1, InvalidInput = 2, Authentication = 3,
        CacheUnavailable = 4, Network = 5, FileOperation = 6, ConfirmationRequired = 7;
}

public static class ApiKeyResolver
{
    public static string? Resolve(string? commandLine, string? environment, string? configuration) =>
        First(commandLine, environment, configuration);

    private static string? First(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}

public static class ExitCodeSelector
{
    public static int ForSyncResults(IReadOnlyCollection<SyncResult> results) =>
        results.All(x => x.Status is "success" or "unchanged" or "restored") ? ExitCodes.Success : ExitCodes.PartialFailure;
}
