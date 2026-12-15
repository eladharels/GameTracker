using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Input;

namespace GameTracker.Agent.Window;

internal abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A command whose work is asynchronous. A second click while it runs is IGNORED,
/// so the same work cannot start twice; the command is NOT disabled meanwhile, because
/// disabling the focused button threw keyboard focus away (UI/UX, AG-3 part 2). What is
/// running is shown in words instead (the activity line, "Pairing…").</summary>
internal sealed class AsyncCommand : ObservableObject, ICommand
{
    private readonly Func<object?, Task> _run;
    private readonly Func<object?, bool>? _canRun;
    private bool _running;

    public AsyncCommand(Func<object?, Task> run, Func<object?, bool>? canRun = null)
    {
        _run = run;
        _canRun = canRun;
    }

    public event EventHandler? CanExecuteChanged;

    /// <summary>True while the work runs.</summary>
    public bool IsRunning
    {
        get => _running;
        private set => Set(ref _running, value);
    }

    public bool CanExecute(object? parameter) => _canRun?.Invoke(parameter) ?? true;

    public async void Execute(object? parameter)
    {
        if (_running || !CanExecute(parameter)) return;
        IsRunning = true;
        try
        {
            // The view model catches what it can show; anything else reaches the
            // application's unhandled-exception handler, which logs it.
            await _run(parameter).ConfigureAwait(true);
        }
        finally
        {
            IsRunning = false;
            Refresh();
        }
    }

    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
