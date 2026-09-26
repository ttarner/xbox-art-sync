using System.IO;
using System.Windows.Media.Imaging;
using XboxArtSync.Core;

namespace XboxArtSync.Gui.ViewModels;

public sealed class GameRowViewModel(CachedGameArtwork artwork) : ViewModelBase
{
    private string _title = artwork.DiscoveredTitle ?? artwork.Identity.Id;
    private string _status = "Discovered";
    private bool _isIncluded;
    private bool _isManaged;
    private SyncPlanEntry? _planEntry;
    private BitmapImage? _thumbnail;
    private bool _thumbnailLoading;

    public CachedGameArtwork Artwork { get; } = artwork;
    public string Library => Artwork.Identity.Library;
    public string Resolution => $"{Artwork.Width}×{Artwork.Height}";
    public bool IsLowResolution => Artwork.Width < 600 || Artwork.Height < 600;

    public string Title
    {
        get => _title;
        set => SetField(ref _title, value);
    }

    public string Status
    {
        get => _status;
        set => SetField(ref _status, value);
    }

    public bool IsIncluded
    {
        get => _isIncluded;
        set => SetField(ref _isIncluded, value);
    }

    public bool IsManaged
    {
        get => _isManaged;
        set => SetField(ref _isManaged, value);
    }

    private bool _hasBackup;
    public bool HasBackup
    {
        get => _hasBackup;
        set => SetField(ref _hasBackup, value);
    }

    public SyncPlanEntry? PlanEntry
    {
        get => _planEntry;
        set => SetField(ref _planEntry, value);
    }

    public BitmapImage? Thumbnail
    {
        get
        {
            if (_thumbnail is null && !_thumbnailLoading)
            {
                _ = LoadThumbnailAsync();
            }
            return _thumbnail;
        }
        private set => SetField(ref _thumbnail, value);
    }

    public async Task LoadThumbnailAsync()
    {
        if (_thumbnail is not null || _thumbnailLoading) return;
        _thumbnailLoading = true;
        try
        {
            if (File.Exists(Artwork.SourcePath))
            {
                var bytes = await File.ReadAllBytesAsync(Artwork.SourcePath);
                await App.Current.Dispatcher.InvokeAsync(() =>
                {
                    using var stream = new MemoryStream(bytes);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.DecodePixelWidth = 80;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = stream;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    Thumbnail = bitmap;
                });
            }
        }
        catch
        {
            // Fallback gracefully without thumbnail if unreadable
        }
        finally
        {
            _thumbnailLoading = false;
        }
    }
}
