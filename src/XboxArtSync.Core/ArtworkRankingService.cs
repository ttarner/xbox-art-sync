namespace XboxArtSync.Core;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Instance service is injected and replaceable at the composition boundary.")]
public sealed class ArtworkRankingService
{
    private const double PreferredAspectTolerance = 0.08;

    public ArtworkSelection Select(ResolvedGame game, IEnumerable<ArtworkCandidate> candidates, ToolConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var inspected = candidates.Take(Math.Clamp(config.MaximumCandidates, 1, 200)).ToArray();
        var requiredWidth = config.AllowUpscale ? config.MinimumWidth : Math.Max(config.MinimumWidth, config.TargetWidth);
        var requiredHeight = config.AllowUpscale ? config.MinimumHeight : Math.Max(config.MinimumHeight, config.TargetHeight);
        var suitable = inspected
            .Where(c => !c.Animated && !c.Nsfw && c.Width >= requiredWidth && c.Height >= requiredHeight)
            .Where(c => !c.Styles.Any(style => config.ExcludedStyles.Contains(style, StringComparer.OrdinalIgnoreCase)))
            .ToArray();
        var preferredAspect = suitable.Where(candidate => AspectError(candidate, config) <= PreferredAspectTolerance).ToArray();
        var usesAspectFallback = preferredAspect.Length == 0;
        var ranked = (usesAspectFallback ? suitable : preferredAspect)
            .Select(c => Rank(c, config, usesAspectFallback))
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Candidate.Score).ThenBy(x => x.Candidate.Id)
            .ToArray();
        if (ranked.Length == 0)
            throw new ArtworkSelectionException(
                $"No suitable artwork found among {inspected.Length} candidate(s). " +
                $"Required at least {requiredWidth}x{requiredHeight}, static, non-NSFW artwork. " +
                "Lower the target/minimum dimensions, enable allowUpscale, or review excludedStyles, then run plan again.");
        return new(game, ranked[0].Candidate, ranked[0].Score, ranked[0].Reasons);
    }

    private static (ArtworkCandidate Candidate, double Score, IReadOnlyList<string> Reasons) Rank(
        ArtworkCandidate c, ToolConfiguration config, bool usesAspectFallback)
    {
        var reasons = new List<string>();
        var ratioError = AspectError(c, config);
        var ratioScore = Math.Max(0, 40 * (1 - ratioError));
        reasons.Add($"aspect ratio +{ratioScore:F1}");
        reasons.Add(!usesAspectFallback ? "preferred aspect match"
            : config.FitMode == FitMode.Blur ? "aspect fallback with blurred backdrop" : "aspect fallback with center crop");
        var resolutionScore = Math.Min(25, 25d * Math.Min((double)c.Width / config.TargetWidth, (double)c.Height / config.TargetHeight));
        reasons.Add($"resolution +{resolutionScore:F1}");
        var languageScore = string.Equals(c.Language, config.PreferredLanguage, StringComparison.OrdinalIgnoreCase) ? 15 :
            string.IsNullOrWhiteSpace(c.Language) ? 7 : 0;
        reasons.Add(languageScore > 0 ? $"language +{languageScore}" : "language +0");
        var communityScore = Math.Clamp(c.Score, 0, 10) * 2;
        reasons.Add($"community +{communityScore:F1}");
        var styleScore = c.Styles.Any(style => config.PreferredStyles.Contains(style, StringComparer.OrdinalIgnoreCase)) ? 5 : 0;
        if (styleScore > 0) reasons.Add("preferred style +5");
        return (c, ratioScore + resolutionScore + languageScore + communityScore + styleScore, reasons);
    }

    private static double AspectError(ArtworkCandidate candidate, ToolConfiguration configuration)
    {
        var targetRatio = (double)configuration.TargetWidth / configuration.TargetHeight;
        return Math.Abs((double)candidate.Width / candidate.Height - targetRatio) / targetRatio;
    }
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Instance service is injected and replaceable at the composition boundary.")]
public sealed class PolicyEvaluator
{
    public bool ShouldReplace(CachedGameArtwork artwork, ToolConfiguration config, BackupManifest? latestManifest)
    {
        if (latestManifest is not null && string.Equals(artwork.Sha256, latestManifest.ReplacementSha256, StringComparison.OrdinalIgnoreCase))
            return latestManifest.TargetWidth != config.TargetWidth || latestManifest.TargetHeight != config.TargetHeight ||
                latestManifest.FitMode != config.FitMode;
        return config.SelectionPolicy switch
        {
            SelectionPolicy.Always => true,
            SelectionPolicy.Missing => artwork.Length == 0,
            SelectionPolicy.Unmanaged => latestManifest is null,
            _ => artwork.Width < config.MinimumWidth || artwork.Height < config.MinimumHeight
        };
    }
}
