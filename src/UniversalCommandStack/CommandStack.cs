using System.Runtime.ExceptionServices;

namespace UniversalCommandStack;

/// <summary>
/// Undo and redo history for synchronous and asynchronous commands.
/// A successful call records one history entry. Undo walks backward. Redo walks forward.
/// A successful execute drops the redo branch.
/// By default, a call made while an operation is in progress throws <see cref="CommandStackBusyException"/>.
/// <see cref="CommandStackOptions.QueueWhenBusy"/> waits for asynchronous calls instead.
/// The stack does not run commands on a worker and does not block on an incomplete task.
/// </summary>
public sealed partial class CommandStack
{
    private readonly Stack<HistoryEntry> _undo = new();
    private readonly Stack<HistoryEntry> _redo = new();
    private readonly int? _maximumHistory;
    private readonly CallerQueue? _queue;
    private int _gate;
    private int _undoCount;
    private int _redoCount;

    /// <summary>Creates a stack with unlimited history that rejects calls while it is busy.</summary>
    public CommandStack()
        : this(default)
    {
    }

    /// <summary>Creates a stack from <paramref name="options"/>.</summary>
    public CommandStack(CommandStackOptions options)
    {
        if (options.MaximumHistory is int maximum)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maximum, 1, nameof(options.MaximumHistory));
        }

        _maximumHistory = options.MaximumHistory;
        if (options.QueueWhenBusy)
        {
            _queue = new CallerQueue();
        }
    }

    /// <summary>Raised after the stack accepts a call and before the command method runs.</summary>
    public event EventHandler<CommandEventArgs>? CommandExecuting;

    /// <summary>Raised after the command method succeeds and the history entry has been updated.</summary>
    public event EventHandler<CommandEventArgs>? CommandExecuted;

    /// <summary>True when at least one command can be undone.</summary>
    public bool CanUndo => Volatile.Read(ref _undoCount) > 0;

    /// <summary>True when at least one command can be redone.</summary>
    public bool CanRedo => Volatile.Read(ref _redoCount) > 0;

    /// <summary>True while a stack operation is inside the gate, including a queued operation that has not finished.</summary>
    public bool IsBusy => Volatile.Read(ref _gate) != 0;

    /// <summary>Number of commands that can be undone.</summary>
    public int UndoCount => Volatile.Read(ref _undoCount);

    /// <summary>Number of commands that can be redone.</summary>
    public int RedoCount => Volatile.Read(ref _redoCount);

    /// <summary>
    /// Maximum undo entries retained after a successful execute.
    /// Null when history is unlimited.
    /// </summary>
    public int? MaximumHistory => _maximumHistory;

    /// <summary>True when asynchronous calls wait instead of throwing <see cref="CommandStackBusyException"/>.</summary>
    public bool QueueWhenBusy => _queue is not null;

    /// <summary>Runs a synchronous command inline and records it when <see cref="ISyncCommand.Do"/> returns.</summary>
    public void Execute(ISyncCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Enter();
        try
        {
            Raise(CommandExecuting, command, CommandOperation.Execute);
            command.Do();
            Commit(command, asynchronous: false);
            Raise(CommandExecuted, command, CommandOperation.Execute);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>
    /// Runs an asynchronous command. A completed <see cref="ValueTask"/> finishes inline.
    /// An incomplete task keeps the gate until it finishes.
    /// After that suspension, work resumes on the caller <see cref="SynchronizationContext"/> when one was current.
    /// The stack does not install a context when the caller has none.
    /// When <see cref="QueueWhenBusy"/> is set and the stack is busy, the call waits in FIFO order.
    /// </summary>
    public ValueTask ExecuteAsync(IAsyncCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        if (_queue is null)
        {
            Enter();
            return ExecuteAsyncOwned(command, cancellationToken, pending: null);
        }

        return _queue.RunOrEnqueue(this, PendingKind.Execute, command, cancellationToken);
    }

    /// <summary>Undoes the latest synchronous command inline.</summary>
    public void Undo()
    {
        Enter();
        try
        {
            var entry = PeekUndo();
            if (entry.Asynchronous)
            {
                throw SynchronousCallRejected();
            }

            var command = entry.Command;
            Raise(CommandExecuting, command, CommandOperation.Undo);
            entry.Undo();
            MoveUndoToRedo();
            Raise(CommandExecuted, command, CommandOperation.Undo);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>
    /// Undoes the latest command. A synchronous entry runs inline.
    /// When <see cref="QueueWhenBusy"/> is set and the stack is busy, the call waits in FIFO order.
    /// </summary>
    public ValueTask UndoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_queue is null)
        {
            Enter();
            return UndoAsyncOwned(cancellationToken, pending: null);
        }

        return _queue.RunOrEnqueue(this, PendingKind.Undo, command: null, cancellationToken);
    }

    /// <summary>Redoes the latest undone synchronous command inline.</summary>
    public void Redo()
    {
        Enter();
        try
        {
            var entry = PeekRedo();
            if (entry.Asynchronous)
            {
                throw SynchronousCallRejected();
            }

            var command = entry.Command;
            Raise(CommandExecuting, command, CommandOperation.Redo);
            entry.Redo();
            MoveRedoToUndo();
            Raise(CommandExecuted, command, CommandOperation.Redo);
        }
        finally
        {
            Release();
        }
    }

    /// <summary>
    /// Redoes the latest undone command. A synchronous entry runs inline.
    /// When <see cref="QueueWhenBusy"/> is set and the stack is busy, the call waits in FIFO order.
    /// </summary>
    public ValueTask RedoAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_queue is null)
        {
            Enter();
            return RedoAsyncOwned(cancellationToken, pending: null);
        }

        return _queue.RunOrEnqueue(this, PendingKind.Redo, command: null, cancellationToken);
    }

    /// <summary>Drops undo and redo history. Throws when the stack is busy. This call is never queued.</summary>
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
            Release();
        }
    }

    private ValueTask ExecuteAsyncOwned(IAsyncCommand command, CancellationToken cancellationToken, Pending? pending)
    {
        try
        {
            Raise(CommandExecuting, command, CommandOperation.Execute);
            var task = command.DoAsync(cancellationToken);
            if (!task.IsCompleted)
            {
                return FinishAsync(task, command, CommandOperation.Execute, asynchronous: true, pending);
            }

            task.GetAwaiter().GetResult();
            Commit(command, asynchronous: true);
            Raise(CommandExecuted, command, CommandOperation.Execute);
        }
        catch (Exception exception)
        {
            Finish(pending, exception);
            return default;
        }

        Finish(pending, null);
        return default;
    }

    private ValueTask UndoAsyncOwned(CancellationToken cancellationToken, Pending? pending)
    {
        try
        {
            var entry = PeekUndo();
            var command = entry.Command;
            Raise(CommandExecuting, command, CommandOperation.Undo);
            var task = entry.UndoAsync(cancellationToken);
            if (!task.IsCompleted)
            {
                return FinishAsync(task, command, CommandOperation.Undo, entry.Asynchronous, pending);
            }

            task.GetAwaiter().GetResult();
            MoveUndoToRedo();
            Raise(CommandExecuted, command, CommandOperation.Undo);
        }
        catch (Exception exception)
        {
            Finish(pending, exception);
            return default;
        }

        Finish(pending, null);
        return default;
    }

    private ValueTask RedoAsyncOwned(CancellationToken cancellationToken, Pending? pending)
    {
        try
        {
            var entry = PeekRedo();
            var command = entry.Command;
            Raise(CommandExecuting, command, CommandOperation.Redo);
            var task = entry.RedoAsync(cancellationToken);
            if (!task.IsCompleted)
            {
                return FinishAsync(task, command, CommandOperation.Redo, entry.Asynchronous, pending);
            }

            task.GetAwaiter().GetResult();
            MoveRedoToUndo();
            Raise(CommandExecuted, command, CommandOperation.Redo);
        }
        catch (Exception exception)
        {
            Finish(pending, exception);
            return default;
        }

        Finish(pending, null);
        return default;
    }

    private async ValueTask FinishAsync(
        ValueTask task,
        ICommand command,
        CommandOperation operation,
        bool asynchronous,
        Pending? pending)
    {
        Exception? error = null;
        try
        {
            await task;
            if (operation == CommandOperation.Execute)
            {
                Commit(command, asynchronous);
            }
            else if (operation == CommandOperation.Undo)
            {
                MoveUndoToRedo();
            }
            else
            {
                MoveRedoToUndo();
            }

            Raise(CommandExecuted, command, operation);
        }
        catch (Exception exception)
        {
            error = exception;
        }

        Finish(pending, error);
    }

    private void Finish(Pending? pending, Exception? error)
    {
        if (_queue is null)
        {
            Volatile.Write(ref _gate, 0);
            if (error is not null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }

            return;
        }

        _queue.Finish(this, pending, error);
    }

    private void Release()
    {
        Finish(pending: null, error: null);
    }

    private void Enter()
    {
        if (_queue is null)
        {
            if (Interlocked.CompareExchange(ref _gate, 1, 0) != 0)
            {
                throw new CommandStackBusyException();
            }

            return;
        }

        if (!_queue.TryEnter(ref _gate))
        {
            throw new CommandStackBusyException();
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
        _redo.Clear();
        _undo.Push(new HistoryEntry(command, asynchronous));
        if (_maximumHistory is int maximum && _undo.Count > maximum)
        {
            TrimUndo(maximum);
        }

        PublishCounts();
    }

    /// <summary>
    /// Keeps the newest <paramref name="maximum"/> undo entries.
    /// The stack enumerates from the newest entry, so the array is filled from the end.
    /// </summary>
    private void TrimUndo(int maximum)
    {
        var kept = new HistoryEntry[maximum];
        for (var index = maximum - 1; index >= 0; index--)
        {
            kept[index] = _undo.Pop();
        }

        _undo.Clear();
        for (var index = 0; index < kept.Length; index++)
        {
            _undo.Push(kept[index]);
        }
    }

    private void MoveUndoToRedo()
    {
        _redo.Push(_undo.Pop());
        PublishCounts();
    }

    private void MoveRedoToUndo()
    {
        _undo.Push(_redo.Pop());
        PublishCounts();
    }

    private void PublishCounts()
    {
        Volatile.Write(ref _undoCount, _undo.Count);
        Volatile.Write(ref _redoCount, _redo.Count);
    }

    private static CommandStackException SynchronousCallRejected()
    {
        return new CommandStackException(
            CommandStackExceptionKind.SynchronousOperationRequiresAsync,
            "The next command is asynchronous. Call the asynchronous method.");
    }

    private readonly struct HistoryEntry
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
