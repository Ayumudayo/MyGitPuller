using System.Windows.Input;

namespace GitPuller_WinUI.ViewModels;

public interface IViewModelDispatcher
{
    /// <summary>
    /// Queues an action and returns false when the dispatcher can no longer accept it.
    /// A true result guarantees that the action will execute.
    /// </summary>
    bool TryEnqueue(Action action);

    Task EnqueueAsync(Action action);
}

public sealed class ImmediateViewModelDispatcher : IViewModelDispatcher
{
    public static ImmediateViewModelDispatcher Instance { get; } = new();

    private ImmediateViewModelDispatcher()
    {
    }

    public bool TryEnqueue(Action action)
    {
        action();
        return true;
    }

    public Task EnqueueAsync(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}

public sealed class RelayCommand : ICommand
{
    private readonly Action execute;
    private readonly Func<bool> canExecute;

    public RelayCommand(Action execute, Func<bool> canExecute)
    {
        this.execute = execute;
        this.canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute();

    public void Execute(object? parameter)
    {
        if (CanExecute(parameter))
        {
            execute();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> execute;
    private readonly Func<bool> canExecute;

    public AsyncRelayCommand(Func<Task> execute, Func<bool> canExecute)
    {
        this.execute = execute;
        this.canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute();

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        await execute();
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
