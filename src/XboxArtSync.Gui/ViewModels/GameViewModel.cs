using System.Windows.Media.Imaging;
using XboxArtSync.Core;
using XboxArtSync.Gui.Infrastructure;

namespace XboxArtSync.Gui.ViewModels;

public enum TileBadge { None, LowRes, Planned, Synced, Skipped, Failed }

/// <summary>One game tile.</summary>
public sealed class GameViewModel : ObservableObject
{
    private string _title;
    private BitmapSource? _cover;
    private SyncPlanEntry? _plan;
    private string? _note;
    private bool _isIncluded;
    private bool _isManaged;
    private bool _hasBackup;
    private bool _failed;

    public GameViewModel(CachedGameArtwork artwork, bool isLowRes)
    {
        Artwork = artwork;
        IsLowRes = isLowRes;
        _title = artwork.DiscoveredTitle ?? artwork.Identity.Id;
    }

    public CachedGameArtwork Artwork { get; }
    public GameIdentity Identity => Artwork.Identity;
    public bool IsLowRes { get; }
    public string Resolution => $"{Artwork.Width}×{Artwork.Height}";

    public string LibraryName => Identity.Library switch
    {
        "steam" => "Steam",
        "epic" => "Epic Games",
        "custom" => "Added by hand",
        var other => other
    };

    public string Title { get => _title; set => Set(ref _title, value); }
    public BitmapSource? Cover { get => _cover; private set => Set(ref _cover, value); }

    /// <summary>The proposed replacement, set after "Find covers".</summary>
    public SyncPlanEntry? Plan
    {
        get => _plan;
        set
        {
            if (!Set(ref _plan, value)) return;
            OnPropertyChanged(nameof(IsPlanned));
            OnPropertyChanged(nameof(TargetResolution));
            NotifyBadge();
        }
    }

    public bool IsPlanned => Plan is not null;
    public string? TargetResolution => Plan is null ? null : $"{Plan.TargetWidth}×{Plan.TargetHeight}";

    /// <summary>Why the game was skipped, or the outcome of the last action.</summary>
    public string? Note { get => _note; set { if (Set(ref _note, value)) NotifyBadge(); } }

    public bool IsIncluded { get => _isIncluded; set => Set(ref _isIncluded, value); }
    public bool IsManaged { get => _isManaged; set { if (Set(ref _isManaged, value)) NotifyBadge(); } }
    public bool HasBackup { get => _hasBackup; set => Set(ref _hasBackup, value); }
    public bool Failed { get => _failed; set { if (Set(ref _failed, value)) NotifyBadge(); } }

    public TileBadge Badge =>
        Failed ? TileBadge.Failed :
        IsPlanned ? TileBadge.Planned :
        IsManaged ? TileBadge.Synced :
        Note is not null ? TileBadge.Skipped :
        IsLowRes ? TileBadge.LowRes : TileBadge.None;

    public string? BadgeText => Badge switch
    {
        TileBadge.LowRes => "Low-res",
        TileBadge.Planned => "New cover",
        TileBadge.Synced => "Synced",
        TileBadge.Skipped => "Skipped",
        TileBadge.Failed => "Failed",
        _ => null
    };

    public async Task LoadCoverAsync(CancellationToken ct)
    {
        try
        {
            Cover = await ImageLoader.FromFileAsync(Artwork.SourcePath, 280, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Cover = null;
        }
    }

    private void NotifyBadge()
    {
        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(BadgeText));
    }
}
