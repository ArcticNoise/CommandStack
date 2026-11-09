using UniversalCommandStack;

namespace UniversalCommandStack.Benchmarks;

/// <summary>
/// Straight-line undo stack used only as a benchmark baseline.
/// Every asynchronous call awaits, including a <see cref="ValueTask"/> that has already completed.
/// History entries are reference objects on two <see cref="Stack{T}"/> collections.
/// There is no busy gate, no caller queue, and no synchronization-context handling.
/// </summary>
internal sealed class NaiveCommandStack
{
    private readonly Stack<ICommand> _undo = new();
    private readonly Stack<ICommand> _redo = new();

    public int UndoCount => _undo.Count;

    public int RedoCount => _redo.Count;

    public void Execute(ISyncCommand command)
    {
        command.Do();
        _redo.Clear();
        _undo.Push(command);
    }

    public void Undo()
    {
        var command = (ISyncCommand)_undo.Pop();
        command.Undo();
        _redo.Push(command);
    }

    public async ValueTask ExecuteAsync(IAsyncCommand command)
    {
        await command.DoAsync(CancellationToken.None);
        _redo.Clear();
        _undo.Push(command);
    }

    public async ValueTask UndoAsync()
    {
        var command = _undo.Pop();
        if (command is IAsyncCommand asynchronous)
        {
            await asynchronous.UndoAsync(CancellationToken.None);
        }
        else
        {
            ((ISyncCommand)command).Undo();
        }

        _redo.Push(command);
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}
