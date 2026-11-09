namespace UniversalCommandStack;

/// <summary>
/// Undo and redo history for synchronous and asynchronous commands.
/// A successful call records one history entry. Undo walks backward. Redo walks forward.
/// A successful execute drops the redo branch.
/// Calls made while an operation is in progress throw <see cref="CommandStackBusyException"/>.
/// The stack does not queue them, run them on a worker, or block on asynchronous work.
/// </summary>
public sealed class CommandStack
{
    private readonly Stack<HistoryEntry> _undo = new();
    private readonly Stack<HistoryEntry> _redo = new();
    private int _gate;
    private int _undoCount;
    private int _redoCount;

    /// <summary>Raised after the stack accepts a call and before the command method runs.</summary>
    public event EventHandler<CommandEventArgs>? CommandExecuting;

    /// <summary>Raised after the command method succeeds and the history entry has been updated.</summary>
    public event EventHandler<CommandEventArgs>? CommandExecuted;

    /// <summary>True when at least one command can be undone.</summary>
    public bool CanUndo => Volatile.Read(ref _undoCount) > 0;

    /// <summary>True when at least one command can be redone.</summary>
    public bool CanRedo => Volatile.Read(ref _redoCount) > 0;

    /// <summary>True while a stack operation is inside the gate.</summary>
    public bool IsBusy => Volatile.Read(ref _gate) != 0;

    /// <summary>Number of commands that can be undone.</summary>
    public int UndoCount => Volatile.Read(ref _undoCount);

    /// <summary>Number of commands that can be redone.</summary>
    public int RedoCount => Volatile.Read(ref _redoCount);

    /// <summary>Runs a synchronous command inline and records it when <see cref="ISyncCommand.Do"/> returns.</summary>
    public void Execute(ISyncCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        RunSync(
            () => command,
            command.Do,
            () => Commit(command, asynchronous: false),
            CommandOperation.Execute);
    }

    /// <summary>
    /// Runs an asynchronous command. A completed <see cref="ValueTask"/> finishes inline.
    /// An incomplete task keeps the gate until it finishes.
    /// After that suspension, work resumes on the caller <see cref="SynchronizationContext"/> when one was current.
    /// The stack does not install a context when the caller has none.
    /// </summary>
    public ValueTask ExecuteAsync(IAsyncCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunAsync(
            cancellationToken,
            () => (command, () => command.DoAsync(cancellationToken)),
            () => Commit(command, asynchronous: true),
            CommandOperation.Execute);
    }

    /// <summary>Undoes the latest synchronous command inline.</summary>
    public void Undo()
    {
        HistoryEntry? entry = null;
        RunSync(
            () =>
            {
                entry = PeekUndo();
                if (entry.Asynchronous)
                {
                    throw SynchronousCallRejected();
                }

                return entry.Command;
            },
            () => entry!.Undo(),
            () => MoveUndoToRedo(entry!),
            CommandOperation.Undo);
    }

    /// <summary>Undoes the latest command. A synchronous entry runs inline.</summary>
    public ValueTask UndoAsync(CancellationToken cancellationToken = default)
    {
        HistoryEntry? entry = null;
        return RunAsync(
            cancellationToken,
            () =>
            {
                entry = PeekUndo();
                return (entry.Command, () => entry.UndoAsync(cancellationToken));
            },
            () => MoveUndoToRedo(entry!),
            CommandOperation.Undo);
    }

    /// <summary>Redoes the latest undone synchronous command inline.</summary>
    public void Redo()
    {
        HistoryEntry? entry = null;
        RunSync(
            () =>
            {
                entry = PeekRedo();
                if (entry.Asynchronous)
                {
                    throw SynchronousCallRejected();
                }

                return entry.Command;
            },
            () => entry!.Redo(),
            () => MoveRedoToUndo(entry!),
            CommandOperation.Redo);
    }

    /// <summary>Redoes the latest undone command. A synchronous entry runs inline.</summary>
    public ValueTask RedoAsync(CancellationToken cancellationToken = default)
    {
        HistoryEntry? entry = null;
        return RunAsync(
            cancellationToken,
            () =>
            {
                entry = PeekRedo();
                return (entry.Command, () => entry.RedoAsync(cancellationToken));
            },
            () => MoveRedoToUndo(entry!),
            CommandOperation.Redo);
    }

    /// <summary>Drops undo and redo history. Throws when the stack is busy.</summary>
    public void Clear()
    {
        Enter();
        try
        {
            _undo.Clear();
            _redo.Clear();
            PublishCounts();
        }
        finally
        {
            Exit();
        }
    }

    private void RunSync(Func<ICommand> prepare, Action invoke, Action commit, CommandOperation operation)
    {
        Enter();
        try
        {
            var command = prepare();
            Raise(CommandExecuting, command, operation);
            invoke();
            commit();
            Raise(CommandExecuted, command, operation);
        }
        finally
        {
            Exit();
        }
    }

    private ValueTask RunAsync(
        CancellationToken cancellationToken,
        Func<(ICommand Command, Func<ValueTask> Invoke)> prepare,
        Action commit,
        CommandOperation operation)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Enter();
        var release = true;
        try
        {
            var (command, invoke) = prepare();
            Raise(CommandExecuting, command, operation);
            var task = invoke();
            if (!task.IsCompleted)
            {
                // FinishAsync exits the gate after the command finishes.
                release = false;
                return FinishAsync(task, commit, command, operation);
            }

            task.GetAwaiter().GetResult();
            commit();
            Raise(CommandExecuted, command, operation);
            return default;
        }
        finally
        {
            if (release)
            {
                Exit();
            }
        }
    }

    private async ValueTask FinishAsync(ValueTask task, Action commit, ICommand command, CommandOperation operation)
    {
        try
        {
            await task;
            commit();
            Raise(CommandExecuted, command, operation);
        }
        finally
        {
            Exit();
        }
    }

    private void Raise(EventHandler<CommandEventArgs>? handler, ICommand command, CommandOperation operation)
    {
        handler?.Invoke(this, new CommandEventArgs(command, operation));
    }

    private HistoryEntry PeekUndo()
    {
        if (_undo.Count == 0)
        {
            throw new CommandStackException(CommandStackExceptionKind.NothingToUndo, "Nothing to undo.");
        }

        return _undo.Peek();
    }

    private HistoryEntry PeekRedo()
    {
        if (_redo.Count == 0)
        {
            throw new CommandStackException(CommandStackExceptionKind.NothingToRedo, "Nothing to redo.");
        }

        return _redo.Peek();
    }

    private void Commit(ICommand command, bool asynchronous)
    {
        var entry = new HistoryEntry(command, asynchronous);
        _redo.Clear();
        _undo.Push(entry);
        PublishCounts();
    }

    private void MoveUndoToRedo(HistoryEntry entry)
    {
        _undo.Pop();
        _redo.Push(entry);
        PublishCounts();
    }

    private void MoveRedoToUndo(HistoryEntry entry)
    {
        _redo.Pop();
        _undo.Push(entry);
        PublishCounts();
    }

    private void PublishCounts()
    {
        Volatile.Write(ref _undoCount, _undo.Count);
        Volatile.Write(ref _redoCount, _redo.Count);
    }

    private void Enter()
    {
        if (Interlocked.CompareExchange(ref _gate, 1, 0) != 0)
        {
            throw new CommandStackBusyException();
        }
    }

    private void Exit()
    {
        Volatile.Write(ref _gate, 0);
    }

    private static CommandStackException SynchronousCallRejected()
    {
        return new CommandStackException(
            CommandStackExceptionKind.SynchronousOperationRequiresAsync,
            "The next command is asynchronous. Call the asynchronous method.");
    }

    private sealed class HistoryEntry
    {
        public HistoryEntry(ICommand command, bool asynchronous)
        {
            Command = command;
            Asynchronous = asynchronous;
        }

        public ICommand Command { get; }

        public bool Asynchronous { get; }

        public void Undo()
        {
            ((ISyncCommand)Command).Undo();
        }

        public void Redo()
        {
            ((ISyncCommand)Command).Redo();
        }

        public ValueTask UndoAsync(CancellationToken cancellationToken)
        {
            if (Asynchronous)
            {
                return ((IAsyncCommand)Command).UndoAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Undo();
            return default;
        }

        public ValueTask RedoAsync(CancellationToken cancellationToken)
        {
            if (Asynchronous)
            {
                return ((IAsyncCommand)Command).RedoAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Redo();
            return default;
        }
    }
}
