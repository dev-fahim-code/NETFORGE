using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;

namespace NETFORGE;

/// <summary>Base class for the view models: raises PropertyChanged so the XAML bindings update.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Stores a new value and raises PropertyChanged. Returns false when the value did not change.</summary>
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// A button command. While an async command is running it disables itself, so a double click cannot start it twice.
/// An unexpected error is logged and shown instead of closing the app.
/// </summary>
public sealed class RelayCommand : ICommand
{
    private readonly Func<Task> _run;
    private readonly Func<bool>? _canRun;
    private bool _running;

    public RelayCommand(Func<Task> run, Func<bool>? canRun = null)
    {
        _run = run;
        _canRun = canRun;
    }

    public RelayCommand(Action run, Func<bool>? canRun = null)
        : this(() => { run(); return Task.CompletedTask; }, canRun)
    {
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => !_running && (_canRun?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _running = true;
        CommandManager.InvalidateRequerySuggested();
        try { await _run(); }
        catch (Exception ex)
        {
            AppLog.Error("Command failed: " + ex);
            MessageBox.Show("Something went wrong:\n\n" + ex.Message, "NETFORGE", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _running = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
