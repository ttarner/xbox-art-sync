using System.Windows.Input;

namespace XboxArtSync.Gui.ViewModels;

/// <summary>
/// An <see cref="ICommand"/> for synchronous or asynchronous work. An asynchronous command cannot run twice
/// at once. Availability is re-queried through <see cref="CommandManager"/>.
/// </summary>
public sealed class Command : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<bool>? _canExecute;
    private bool _running;

    public Command(Func<Task> execute, Func<bool>? canExecute = null)
    {
        _execute = _ => execute();
        _canExecute = canExecute;
    }

    public Command(Action execute, Func<bool>? canExecute = null)
        : this(() => { execute(); return Task.CompletedTask; }, canExecute)
    {
    }

    public Command(Action<object?> execute)
    {
        _execute = parameter => { execute(parameter); return Task.CompletedTask; };
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => !_running && (_canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _running = true;
        Refresh();
        try
        {
            await _execute(parameter);
        }
        finally
        {
            _running = false;
            Refresh();
        }
    }

    public static void Refresh() => CommandManager.InvalidateRequerySuggested();
}
