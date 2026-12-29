using XboxArtSync.Core;
using XboxArtSync.Infrastructure;

namespace XboxArtSync.Gui.ViewModels;

public sealed record Choice<T>(T Value, string Label, string? Hint = null);

/// <summary>The settings form. Edits stay local until <see cref="ToConfiguration"/> is called on save.</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private string _librariesDirectory = string.Empty;
    private string _apiKey = string.Empty;
    private bool _rememberKey;
    private Choice<ArtworkProfile>? _profile;
    private Choice<SelectionPolicy>? _policy;
    private bool _allowUpscale;
    private bool _preferOfficial = true;
    private IReadOnlyList<Choice<ArtworkProfile>> _profiles = [];

    public IReadOnlyList<Choice<ArtworkProfile>> Profiles { get => _profiles; private set => Set(ref _profiles, value); }

    public IReadOnlyList<Choice<SelectionPolicy>> Policies { get; } =
    [
        new(SelectionPolicy.LowResolution, "Low-resolution covers", "Recommended"),
        new(SelectionPolicy.Missing, "Only games without a cover"),
        new(SelectionPolicy.Unmanaged, "Every cover not set by XboxArtSync"),
        new(SelectionPolicy.Always, "Every cover, every time"),
    ];

    public string LibrariesDirectory { get => _librariesDirectory; set => Set(ref _librariesDirectory, value); }
    public string ApiKey { get => _apiKey; set => Set(ref _apiKey, value); }
    public bool RememberKey { get => _rememberKey; set => Set(ref _rememberKey, value); }
    public Choice<ArtworkProfile>? Profile { get => _profile; set => Set(ref _profile, value); }
    public Choice<SelectionPolicy>? Policy { get => _policy; set => Set(ref _policy, value); }
    public bool AllowUpscale { get => _allowUpscale; set => Set(ref _allowUpscale, value); }
    public bool PreferOfficial { get => _preferOfficial; set => Set(ref _preferOfficial, value); }

    public void Load(ToolConfiguration config, string? sessionApiKey)
    {
        var profiles = new List<Choice<ArtworkProfile>>
        {
            new(ArtworkProfile.XboxSquare, "Square", "600 × 600"),
            new(ArtworkProfile.Poster, "Poster", "600 × 900"),
        };
        var current = ArtworkProfileSettings.Infer(config);
        if (current == ArtworkProfile.Custom)
            profiles.Add(new(ArtworkProfile.Custom, "Custom", $"{config.TargetWidth} × {config.TargetHeight} from config.json"));
        Profiles = profiles;
        Profile = profiles.First(p => p.Value == current);

        LibrariesDirectory = config.LibrariesDirectory ?? config.CacheDirectory ?? AppPaths.DefaultLibrariesDirectory;
        ApiKey = sessionApiKey ?? config.ApiKey ?? string.Empty;
        RememberKey = !string.IsNullOrWhiteSpace(config.ApiKey);
        Policy = Policies.FirstOrDefault(p => p.Value == config.SelectionPolicy) ?? Policies[0];
        AllowUpscale = config.AllowUpscale;
        PreferOfficial = config.PreferOfficialArtwork;
    }

    /// <summary>Builds and validates the configuration to save. Throws <see cref="ArgumentException"/>-style errors when invalid.</summary>
    public ToolConfiguration ToConfiguration(ToolConfiguration original)
    {
        var config = original with
        {
            LibrariesDirectory = string.IsNullOrWhiteSpace(LibrariesDirectory) ? null : LibrariesDirectory.Trim(),
            SelectionPolicy = Policy?.Value ?? original.SelectionPolicy,
            AllowUpscale = AllowUpscale,
            PreferOfficialArtwork = PreferOfficial,
            ApiKey = RememberKey && !string.IsNullOrWhiteSpace(ApiKey) ? ApiKey.Trim() : null,
        };
        var profile = Profile?.Value ?? ArtworkProfile.XboxSquare;
        if (profile != ArtworkProfile.Custom)
            config = ArtworkProfileSettings.Apply(config, profile);
        config = config with { ArtworkProfile = ArtworkProfileSettings.Infer(config) };
        ConfigurationService.Validate(config);
        return config;
    }
}
