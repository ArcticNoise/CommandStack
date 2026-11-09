namespace UniversalCommandStack;

/// <summary>
/// Marker for a command the stack can store.
/// Execution methods live on <see cref="ISyncCommand"/> or <see cref="IAsyncCommand"/>.
/// </summary>
public interface ICommand
{
}

/// <summary>
/// Command whose do, undo, and redo methods run inline on the caller.
/// </summary>
public interface ISyncCommand : ICommand
{
    /// <summary>Applies the command for the first time.</summary>
    void Do();

    /// <summary>Reverses a completed do or redo.</summary>
    void Undo();

    /// <summary>Reapplies the command after undo.</summary>
    void Redo();
}

/// <summary>
/// Command whose do, undo, and redo methods return a <see cref="ValueTask"/>.
/// The stack awaits those tasks one at a time and does not schedule them with <c>Task.Run</c>.
/// </summary>
public interface IAsyncCommand : ICommand
{
    /// <summary>Applies the command for the first time.</summary>
    ValueTask DoAsync(CancellationToken cancellationToken);

    /// <summary>Reverses a completed do or redo.</summary>
    ValueTask UndoAsync(CancellationToken cancellationToken);

    /// <summary>Reapplies the command after undo.</summary>
    ValueTask RedoAsync(CancellationToken cancellationToken);
}

/// <summary>Stack operation that raised <see cref="CommandStack.CommandExecuting"/> or <see cref="CommandStack.CommandExecuted"/>.</summary>
public enum CommandOperation
{
    /// <summary>The first execution of a command.</summary>
    Execute,

    /// <summary>Undoing the latest applied command.</summary>
    Undo,

    /// <summary>Redoing the latest undone command.</summary>
    Redo,
}

/// <summary>Why <see cref="CommandStack"/> or <see cref="BatchCommand"/> rejected a call before changing history.</summary>
public enum CommandStackExceptionKind
{
    /// <summary>Undo was requested and the undo history is empty.</summary>
    NothingToUndo,

    /// <summary>Redo was requested and the redo history is empty.</summary>
    NothingToRedo,

    /// <summary>A synchronous method was called for an asynchronous command.</summary>
    SynchronousOperationRequiresAsync,
}

/// <summary>The call does not match the current history or the command contract.</summary>
public sealed class CommandStackException : InvalidOperationException
{
    /// <summary>Creates an exception callers can branch on with <see cref="Kind"/>.</summary>
    public CommandStackException(CommandStackExceptionKind kind, string message)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        Kind = kind;
    }

    /// <summary>The reason the call was rejected.</summary>
    public CommandStackExceptionKind Kind { get; }
}

/// <summary>
/// Construction options for <see cref="CommandStack"/>.
/// The default value keeps every undo entry and rejects a call that arrives while an operation is running.
/// </summary>
public readonly struct CommandStackOptions
{
    /// <summary>
    /// Maximum number of undo entries retained after a successful execute.
    /// Null keeps every undo entry. A value below 1 is rejected.
    /// </summary>
    public int? MaximumHistory { get; init; }

    /// <summary>
    /// When true, asynchronous calls that arrive while the stack is busy wait in FIFO order.
    /// Synchronous calls still throw <see cref="CommandStackBusyException"/> when the stack is busy.
    /// </summary>
    public bool QueueWhenBusy { get; init; }
}

/// <summary>Another stack operation is already running.</summary>
public sealed class CommandStackBusyException : InvalidOperationException
{
    /// <summary>Creates the busy exception.</summary>
    public CommandStackBusyException()
        : base("The command stack is busy.")
    {
    }
}

/// <summary>
/// A batch operation failed, and undoing or redoing children that had already finished also failed.
/// <see cref="Exception.InnerException"/> is the original failure.
/// </summary>
public sealed class BatchCompensationException : Exception
{
    /// <summary>Creates the exception from the original failure and at least one compensation failure.</summary>
    public BatchCompensationException(Exception operationException, IReadOnlyList<Exception> compensationExceptions)
        : base("A batch command failed, and rolling back completed children also failed.", operationException)
    {
        ArgumentNullException.ThrowIfNull(operationException);
        ArgumentNullException.ThrowIfNull(compensationExceptions);
        if (compensationExceptions.Count == 0)
        {
            throw new ArgumentException("At least one compensation exception is required.", nameof(compensationExceptions));
        }

        CompensationExceptions = compensationExceptions.ToArray();
    }

    /// <summary>Failures from children that had already finished the forward or reverse step.</summary>
    public IReadOnlyList<Exception> CompensationExceptions { get; }
}

/// <summary>Arguments for <see cref="CommandStack.CommandExecuting"/> and <see cref="CommandStack.CommandExecuted"/>.</summary>
public sealed class CommandEventArgs : EventArgs
{
    /// <summary>Creates event arguments for one stack operation.</summary>
    public CommandEventArgs(ICommand command, CommandOperation operation)
    {
        ArgumentNullException.ThrowIfNull(command);
        Command = command;
        Operation = operation;
    }

    /// <summary>The command the stack is running or has just stored.</summary>
    public ICommand Command { get; }

    /// <summary>Which stack method raised the event.</summary>
    public CommandOperation Operation { get; }
}
