using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace FloatingMediaController.Infrastructure;

// Same API as the main repository's ObservableObject and RelayCommand (Infrastructure.cs), so the view models
// port with few changes. WPF's CommandManager has no Avalonia counterpart: InvalidateAll stands in for
// CommandManager.InvalidateRequerySuggested.

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

public sealed class RelayCommand : ICommand
{
    private static event EventHandler? RequerySuggested;

    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public RelayCommand(Action execute)
        : this(_ => execute())
    {
    }

    /// <summary>Asks every command with a condition to be checked again (the UI thread only).</summary>
    public static void InvalidateAll() => RequerySuggested?.Invoke(null, EventArgs.Empty);

    // Only commands with a condition subscribe: rows come and go, and a command without one never changes.
    public event EventHandler? CanExecuteChanged
    {
        add
        {
            if (_canExecute is not null)
                RequerySuggested += value;
        }
        remove
        {
            if (_canExecute is not null)
                RequerySuggested -= value;
        }
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
            _execute(parameter);
    }
}
