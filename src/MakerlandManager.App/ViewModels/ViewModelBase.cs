using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace MakerlandManager.App.ViewModels;

public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private string? commandError;

    /// <summary>What the last of this model's commands to fail threw, unexpectedly; null once cleared.</summary>
    public string? CommandError
    {
        get => commandError;
        protected set
        {
            if (Set(ref commandError, value))
            {
                OnPropertyChanged(nameof(HasCommandError));
                OnCommandErrorChanged();
            }
        }
    }

    public bool HasCommandError => commandError is not null;

    protected virtual void OnCommandErrorChanged()
    {
    }

    /// <summary>A command whose failures show on this model, in the window that shows it.</summary>
    protected RelayCommand Command(Func<object?, Task> execute, Func<object?, bool>? canExecute = null) =>
        new(execute, e => CommandError = e.Message, canExecute);

    protected RelayCommand Command(Action execute) => Command(_ =>
    {
        execute();
        return Task.CompletedTask;
    });
}

/// <summary>
/// A command whose work may be asynchronous. Whatever the work throws goes to <paramref name="failed"/> rather than
/// escaping, since an exception out of an async void handler ends the process.
/// </summary>
public sealed class RelayCommand(Func<object?, Task> execute, Action<Exception> failed, Func<object?, bool>? canExecute = null) : ICommand
{
    private bool running;

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !running && (canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        running = true;
        RaiseCanExecuteChanged();
        try
        {
            await execute(parameter);
        }
        catch (Exception e)
        {
            failed(e);
        }
        finally
        {
            running = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
