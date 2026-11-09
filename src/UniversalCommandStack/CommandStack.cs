using System.Runtime.ExceptionServices;

namespace UniversalCommandStack;

/// <summary>
/// Undo and redo history for synchronous and asynchronous commands.
/// One operation holds the gate. A successful execute stores one undo entry and clears the redo branch.
/// When <see cref="MaximumHistory"/> has a value, that execute then drops the oldest undo entries above the limit and does not undo them.
/// Undo moves the newest undo entry to the redo stack after the command returns. Redo moves it back after the command returns.
/// By default, a second call throws <see cref="CommandStackBusyException"/> and is not queued.
/// <see cref="QueueWhenBusy"/> makes <see cref="ExecuteAsync"/>, <see cref="UndoAsync"/>, and <see cref="RedoAsync"/> wait in FIFO order.
/// Synchronous calls are never queued. The stack does not call <c>Task.Run</c> and does not block on an incomplete task.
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

    /// <summary>
    /// Creates a stack from <paramref name="options"/>.
    /// The default value matches <see cref="CommandStack()"/>.
    /// </summary>
    /// <param name="options">Undo limit and busy behavior.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="CommandStackOptions.MaximumHistory"/> is below 1. The parameter name is <c>MaximumHistory</c>.</exception>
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

    /// <summary>
    /// Raised on the thread running the operation, after the call is accepted and before the command method runs.
    /// Handlers are a synchronous multicast delegate and run in subscription order. <see cref="IsBusy"/> is true.
    /// An exception skips the command and later handlers, and history stays unchanged.
    /// <see cref="Undo"/> and <see cref="Redo"/> raise this only after the newest entry exists and was recorded by <see cref="Execute"/>.
    /// A synchronous call back into this stack throws <see cref="CommandStackBusyException"/>.
    /// With <see cref="QueueWhenBusy"/>, an asynchronous call back into this stack is queued and starts after this operation finishes.
    /// </summary>
    public event EventHandler<CommandEventArgs>? CommandExecuting;

    /// <summary>
    /// Raised on the thread running the operation, after the command method returns and the history update is visible.
    /// Execute has already cleared redo, pushed one undo entry, and applied <see cref="MaximumHistory"/>.
    /// Undo has already moved the entry to the redo stack. Redo has already moved it back.
    /// Handlers run in subscription order while <see cref="IsBusy"/> is true. <see cref="UndoCount"/> and <see cref="RedoCount"/> include the update.
    /// An exception leaves that update in place, and later handlers do not run.
    /// Queued asynchronous calls start after the handlers return. A synchronous call from a handler throws <see cref="CommandStackBusyException"/>.
    /// </summary>
    public event EventHandler<CommandEventArgs>? CommandExecuted;

    /// <summary>
    /// True when <see cref="UndoCount"/> is greater than zero.
    /// The read does not take the gate. A busy stack does not by itself clear this value; it reflects the current undo count.
    /// </summary>
    public bool CanUndo => Volatile.Read(ref _undoCount) > 0;

    /// <summary>
    /// True when <see cref="RedoCount"/> is greater than zero.
    /// The read does not take the gate. A busy stack does not by itself clear this value; it reflects the current redo count.
    /// </summary>
    public bool CanRedo => Volatile.Read(ref _redoCount) > 0;

    /// <summary>
    /// True while an operation holds the gate.
    /// It stays true until the current operation and every accepted queued call have finished, including when <see cref="QueueWhenBusy"/> is false.
    /// Reading it does not take the gate.
    /// </summary>
    public bool IsBusy => Volatile.Read(ref _gate) != 0;

    /// <summary>Number of commands that can be undone. The read does not take the gate. <see cref="CommandExecuted"/> sees the count after trimming.</summary>
    public int UndoCount => Volatile.Read(ref _undoCount);

    /// <summary>
    /// Number of commands that can be redone. The read does not take the gate.
    /// Redo entries are not counted toward the <see cref="MaximumHistory"/> trim, and undo and redo never push this count above that limit.
    /// </summary>
    public int RedoCount => Volatile.Read(ref _redoCount);

    /// <summary>
    /// Undo entries kept after a successful execute, or null when every undo entry is kept.
    /// Redo entries are not counted toward the trim. Undo and redo do not drop entries, and they never push the redo count above this limit.
    /// </summary>
    public int? MaximumHistory => _maximumHistory;

    /// <summary>
    /// True when this stack was constructed with <see cref="CommandStackOptions.QueueWhenBusy"/>.
    /// Asynchronous calls then wait in FIFO order. <see cref="Execute"/>, <see cref="Undo"/>, <see cref="Redo"/>, and <see cref="Clear"/> still throw while the gate is held.
    /// </summary>
    public bool QueueWhenBusy => _queue is not null;

    /// <summary>
    /// Runs <see cref="ISyncCommand.Do"/> on the calling thread and returns after that call and both command events have finished.
    /// <see cref="CommandExecuting"/> runs first. On success the redo branch is cleared, one undo entry is stored, <see cref="MaximumHistory"/> drops the oldest extra undo entries without calling <see cref="ISyncCommand.Undo"/>, and <see cref="CommandExecuted"/> runs.
    /// An exception from the command or from <see cref="CommandExecuting"/> leaves both stacks unchanged. An exception from <see cref="CommandExecuted"/> leaves the new undo entry in place.
    /// This call is never queued. When it finishes, queued asynchronous calls whose captured <see cref="SynchronizationContext"/> is the current one start before this method returns.
    /// A queued call that then suspends leaves <see cref="IsBusy"/> true after this method returns.
    /// </summary>
    /// <param name="command">Command to apply and store.</param>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null. The gate is not taken.</exception>
    /// <exception cref="CommandStackBusyException">The gate is already held, including when <see cref="QueueWhenBusy"/> is true.</exception>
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
    /// Runs <see cref="IAsyncCommand.DoAsync"/> and records the command when that task completes successfully.
    /// A completed task finishes on the calling thread, and a failure from it is thrown by this method before it returns.
    /// An incomplete task keeps the gate until it finishes. The continuation resumes on the caller <see cref="SynchronizationContext"/> when one was current, including the history update and <see cref="CommandExecuted"/>. The stack does not install a context.
    /// When <see cref="QueueWhenBusy"/> is true and the gate is held, the call is appended in FIFO order and this method returns an incomplete <see cref="ValueTask"/>.
    /// The queued call captures the current context and starts on it after earlier work, including that work's <see cref="CommandExecuted"/> handlers. It sees the history those earlier calls left.
    /// A captured null context stays null. If the thread that finishes the previous operation has a different context, the stack starts the call with <c>ThreadPool.UnsafeQueueUserWorkItem</c>.
    /// If that post throws, this call's task faults with that exception and later queued calls still run.
    /// Cancelling a queued call before it starts completes its task with <see cref="OperationCanceledException"/> and does not run the command.
    /// </summary>
    /// <param name="command">Command to apply and store.</param>
    /// <param name="cancellationToken">Forwarded to <see cref="IAsyncCommand.DoAsync"/>. Checked before the gate is taken or the call is queued.</param>
    /// <returns>A completed task when the command finished inline. An incomplete task when the command suspended or the call is waiting in the queue.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null. The gate is not taken.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is already cancelled. The call is not queued and history does not change.</exception>
    /// <exception cref="CommandStackBusyException">The gate is held and <see cref="QueueWhenBusy"/> is false.</exception>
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

    /// <summary>
    /// Undoes the newest synchronous undo entry on the calling thread.
    /// <see cref="CommandExecuting"/> runs after the entry is accepted and before <see cref="ISyncCommand.Undo"/>.
    /// The entry moves to the redo stack only after that method returns, and <see cref="CommandExecuted"/> runs after the move.
    /// An exception from the command or from <see cref="CommandExecuting"/> leaves the entry on the undo stack.
    /// An exception from <see cref="CommandExecuted"/> leaves it on the redo stack.
    /// This call is never queued and does not trim history.
    /// </summary>
    /// <exception cref="CommandStackBusyException">The gate is already held, including when <see cref="QueueWhenBusy"/> is true.</exception>
    /// <exception cref="CommandStackException">
    /// <see cref="CommandStackExceptionKind.NothingToUndo"/> when the undo stack is empty.
    /// <see cref="CommandStackExceptionKind.SynchronousOperationRequiresAsync"/> when the newest entry was recorded by <see cref="ExecuteAsync"/>.
    /// Both are thrown before <see cref="CommandExecuting"/>.
    /// </exception>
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
    /// Undoes the newest undo entry.
    /// A synchronous entry runs on the calling thread after <see cref="CommandExecuting"/> and after a second cancellation check.
    /// An asynchronous entry receives <paramref name="cancellationToken"/>. Resumption follows <see cref="ExecuteAsync"/>.
    /// The entry moves to the redo stack only after the undo task completes successfully.
    /// When <see cref="QueueWhenBusy"/> is true and the gate is held, the call waits in FIFO order and observes the history left by the calls ahead of it.
    /// </summary>
    /// <param name="cancellationToken">Checked before the gate is taken or the call is queued, and again before a synchronous entry is undone. Forwarded to an asynchronous entry.</param>
    /// <returns>A completed task when the undo finished inline. An incomplete task when the command suspended or the call is waiting in the queue.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is already cancelled. The call is not queued and the entry stays on the undo stack.</exception>
    /// <exception cref="CommandStackBusyException">The gate is held and <see cref="QueueWhenBusy"/> is false.</exception>
    /// <exception cref="CommandStackException"><see cref="CommandStackExceptionKind.NothingToUndo"/> when the undo stack is empty at the moment this call starts running. Thrown before <see cref="CommandExecuting"/>.</exception>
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

    /// <summary>
    /// Redoes the newest synchronous redo entry on the calling thread.
    /// <see cref="CommandExecuting"/> runs after the entry is accepted and before <see cref="ISyncCommand.Redo"/>.
    /// The entry moves to the undo stack only after that method returns, and <see cref="CommandExecuted"/> runs after the move.
    /// An exception from the command or from <see cref="CommandExecuting"/> leaves the entry on the redo stack.
    /// An exception from <see cref="CommandExecuted"/> leaves it on the undo stack.
    /// This call is never queued and does not trim history.
    /// </summary>
    /// <exception cref="CommandStackBusyException">The gate is already held, including when <see cref="QueueWhenBusy"/> is true.</exception>
    /// <exception cref="CommandStackException">
    /// <see cref="CommandStackExceptionKind.NothingToRedo"/> when the redo stack is empty.
    /// <see cref="CommandStackExceptionKind.SynchronousOperationRequiresAsync"/> when the newest entry was recorded by <see cref="ExecuteAsync"/>.
    /// Both are thrown before <see cref="CommandExecuting"/>.
    /// </exception>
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
    /// Redoes the newest redo entry.
    /// A synchronous entry runs on the calling thread after <see cref="CommandExecuting"/> and after a second cancellation check.
    /// An asynchronous entry receives <paramref name="cancellationToken"/>. Resumption follows <see cref="ExecuteAsync"/>.
    /// The entry moves to the undo stack only after the redo task completes successfully.
    /// When <see cref="QueueWhenBusy"/> is true and the gate is held, the call waits in FIFO order and observes the history left by the calls ahead of it.
    /// A queued redo whose branch an earlier execute cleared fails with <see cref="CommandStackExceptionKind.NothingToRedo"/>.
    /// </summary>
    /// <param name="cancellationToken">Checked before the gate is taken or the call is queued, and again before a synchronous entry is redone. Forwarded to an asynchronous entry.</param>
    /// <returns>A completed task when the redo finished inline. An incomplete task when the command suspended or the call is waiting in the queue.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is already cancelled. The call is not queued and the entry stays on the redo stack.</exception>
    /// <exception cref="CommandStackBusyException">The gate is held and <see cref="QueueWhenBusy"/> is false.</exception>
    /// <exception cref="CommandStackException"><see cref="CommandStackExceptionKind.NothingToRedo"/> when the redo stack is empty at the moment this call starts running. Thrown before <see cref="CommandExecuting"/>.</exception>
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

    /// <summary>
    /// Drops every undo entry and every redo entry. Does not call undo or redo on them and raises no command events.
    /// This call is never queued.
    /// </summary>
    /// <exception cref="CommandStackBusyException">The gate is already held, including when <see cref="QueueWhenBusy"/> is true.</exception>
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
