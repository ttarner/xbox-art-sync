namespace XboxArtSync.Gui.ViewModels;

/// <summary>An in-window message or confirmation. Completes with true for the primary button.</summary>
public sealed class DialogViewModel
{
    private readonly TaskCompletionSource<bool> _result = new();

    public DialogViewModel(string title, string message, string primary, string? secondary, bool isError = false)
    {
        Title = title;
        Message = message;
        PrimaryText = primary;
        SecondaryText = secondary;
        IsError = isError;
        PrimaryCommand = new Command(() => _result.TrySetResult(true));
        SecondaryCommand = new Command(() => _result.TrySetResult(false));
    }

    public string Title { get; }
    public string Message { get; }
    public string PrimaryText { get; }
    public string? SecondaryText { get; }
    public bool IsError { get; }
    public Command PrimaryCommand { get; }
    public Command SecondaryCommand { get; }
    public Task<bool> Result => _result.Task;

    public void Dismiss() => _result.TrySetResult(false);
}
