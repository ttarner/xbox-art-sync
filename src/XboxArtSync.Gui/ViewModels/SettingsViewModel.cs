using System.Globalization;
using System.IO;
using XboxArtSync.Core;
using XboxArtSync.Infrastructure;

namespace XboxArtSync.Gui.ViewModels;

public sealed class SettingsViewModel : ViewModelBase
{
    private string _librariesDirectory = string.Empty;
    private string _apiKey = string.Empty;
    private bool _saveApiKey;
    private ArtworkProfile _artworkProfile = ArtworkProfile.XboxSquare;
    private int _targetWidth = 600;
    private int _targetHeight = 600;
    private int _minimumWidth = 400;
    private int _minimumHeight = 400;
    private SelectionPolicy _selectionPolicy = SelectionPolicy.LowResolution;
    private bool _allowUpscale;
    private bool _updatingProfile;

    public IReadOnlyList<SelectionPolicy> AvailablePolicies { get; } = Enum.GetValues<SelectionPolicy>();
    public IReadOnlyList<ArtworkProfile> AvailableProfiles { get; } = Enum.GetValues<ArtworkProfile>();

    public string LibrariesDirectory
    {
        get => _librariesDirectory;
        set => SetField(ref _librariesDirectory, value);
    }

    public string ApiKey
    {
        get => _apiKey;
        set => SetField(ref _apiKey, value);
    }

    public bool SaveApiKey
    {
        get => _saveApiKey;
        set => SetField(ref _saveApiKey, value);
    }

    public ArtworkProfile ArtworkProfile
    {
        get => _artworkProfile;
        set
        {
            if (SetField(ref _artworkProfile, value) && !_updatingProfile)
            {
                OnProfileChanged(value);
            }
        }
    }

    public int TargetWidth
    {
        get => _targetWidth;
        set => SetField(ref _targetWidth, value);
    }

    public int TargetHeight
    {
        get => _targetHeight;
        set => SetField(ref _targetHeight, value);
    }

    public int MinimumWidth
    {
        get => _minimumWidth;
        set => SetField(ref _minimumWidth, value);
    }

    public int MinimumHeight
    {
        get => _minimumHeight;
        set => SetField(ref _minimumHeight, value);
    }

    public SelectionPolicy SelectionPolicy
    {
        get => _selectionPolicy;
        set => SetField(ref _selectionPolicy, value);
    }

    public bool AllowUpscale
    {
        get => _allowUpscale;
        set => SetField(ref _allowUpscale, value);
    }

    public void LoadFrom(ToolConfiguration config)
    {
        _updatingProfile = true;
        try
        {
            LibrariesDirectory = config.LibrariesDirectory ?? config.CacheDirectory ?? AppPaths.DefaultLibrariesDirectory;
            ApiKey = config.ApiKey ?? string.Empty;
            SaveApiKey = !string.IsNullOrWhiteSpace(config.ApiKey);
            ArtworkProfile = ArtworkProfileSettings.Infer(config);
            TargetWidth = config.TargetWidth;
            TargetHeight = config.TargetHeight;
            MinimumWidth = config.MinimumWidth;
            MinimumHeight = config.MinimumHeight;
            SelectionPolicy = config.SelectionPolicy;
            AllowUpscale = config.AllowUpscale;
        }
        finally
        {
            _updatingProfile = false;
        }
    }

    public ToolConfiguration ToConfiguration(ToolConfiguration original)
    {
        var config = original with
        {
            LibrariesDirectory = string.IsNullOrWhiteSpace(LibrariesDirectory) ? null : LibrariesDirectory.Trim(),
            TargetWidth = TargetWidth,
            TargetHeight = TargetHeight,
            MinimumWidth = MinimumWidth,
            MinimumHeight = MinimumHeight,
            SelectionPolicy = SelectionPolicy,
            AllowUpscale = AllowUpscale,
            ApiKey = SaveApiKey && !string.IsNullOrWhiteSpace(ApiKey) ? ApiKey : original.ApiKey
        };

        // The GUI has no fit-mode control, so a named profile also decides the fit mode
        // (this moves older square configs from Crop to Blur).
        if (ArtworkProfile != ArtworkProfile.Custom)
            config = config with { FitMode = ArtworkProfileSettings.Apply(config, ArtworkProfile).FitMode };
        config = config with { ArtworkProfile = ArtworkProfileSettings.Infer(config) };
        ConfigurationService.Validate(config);
        return config;
    }

    private void OnProfileChanged(ArtworkProfile profile)
    {
        if (profile == ArtworkProfile.Custom) return;

        var dummy = new ToolConfiguration();
        dummy = ArtworkProfileSettings.Apply(dummy, profile);
        TargetWidth = dummy.TargetWidth;
        TargetHeight = dummy.TargetHeight;
        MinimumWidth = dummy.MinimumWidth;
        MinimumHeight = dummy.MinimumHeight;
    }
}
