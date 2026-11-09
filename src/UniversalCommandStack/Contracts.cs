namespace UniversalCommandStack;

/// <summary>
/// Marker for a command <see cref="CommandStack"/> can store.
/// The operation methods are on <see cref="ISyncCommand"/> or <see cref="IAsyncCommand"/>.
/// </summary>
public interface ICommand
{
}

/// <summary>
/// Command whose do, undo, and redo methods run on the calling thread and return before the caller continues.
/// <see cref="CommandStack"/> records history only after the method returns.
/// </summary>
public interface ISyncCommand : ICommand
{
    /// <summary>
    /// Applies the command for the first time.
    /// <see cref="CommandStack.Execute"/> and a synchronous <see cref="BatchCommand"/> call this on the calling thread.
    /// An exception leaves the undo and redo stacks unchanged. The stack does not call <see cref="Undo"/> to compensate a single command.
    /// </summary>
    void Do();

    /// <summary>
    /// Reverses a completed do or redo.
    /// The stack moves the history entry only after this method returns.
    /// An exception leaves the entry on the undo stack.
    /// </summary>
    void Undo();

    /// <summary>
    /// Reapplies the command after undo.
    /// The stack moves the history entry only after this method returns.
    /// An exception leaves the entry on the redo stack.
    /// </summary>
    void Redo();
}

/// <summary>
/// Command whose do, undo, and redo methods return a <see cref="ValueTask"/>.
/// The stack awaits one command at a time. It does not call <c>Task.Run</c> and it does not block on an incomplete task.
/// A completed task is observed on the calling thread. After a real suspension, the stack resumes on the
/// <see cref="SynchronizationContext"/> that was current when the operation started waiting, and it does not install a context when none was current.
/// </summary>
public interface IAsyncCommand : ICommand
{
    /// <summary>
    /// Applies the command for the first time.
    /// The stack forwards <paramref name="cancellationToken"/>.
    /// <see cref="OperationCanceledException"/> and any other exception leave the new command unrecorded.
    /// </summary>
    /// <param name="cancellationToken">Token supplied by <see cref="CommandStack.ExecuteAsync"/> or by a batch. <see cref="CancellationToken.None"/> during batch compensation.</param>
    /// <returns>A task that completes when the command has been applied.</returns>
    /// <exception cref="OperationCanceledException">The implementation reports that <paramref name="cancellationToken"/> is cancelled. The stack does not record the command.</exception>
    ValueTask DoAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reverses a completed do or redo.
    /// The stack forwards <paramref name="cancellationToken"/> and moves the history entry only after this task completes successfully.
    /// </summary>
    /// <param name="cancellationToken">Token supplied by <see cref="CommandStack.UndoAsync"/> or by a batch. <see cref="CancellationToken.None"/> during batch compensation.</param>
    /// <returns>A task that completes when the command has been reversed.</returns>
    /// <exception cref="OperationCanceledException">The implementation reports that <paramref name="cancellationToken"/> is cancelled. The entry stays on the undo stack.</exception>
    ValueTask UndoAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reapplies the command after undo.
    /// The stack forwards <paramref name="cancellationToken"/> and moves the history entry only after this task completes successfully.
    /// </summary>
    /// <param name="cancellationToken">Token supplied by <see cref="CommandStack.RedoAsync"/> or by a batch. <see cref="CancellationToken.None"/> during batch compensation.</param>
    /// <returns>A task that completes when the command has been reapplied.</returns>
    /// <exception cref="OperationCanceledException">The implementation reports that <paramref name="cancellationToken"/> is cancelled. The entry stays on the redo stack.</exception>
    ValueTask RedoAsync(CancellationToken cancellationToken);
}

/// <summary>Stack operation that raised <see cref="CommandStack.CommandExecuting"/> or <see cref="CommandStack.CommandExecuted"/>.</summary>
public enum CommandOperation
{
    /// <summary><see cref="CommandStack.Execute"/> or <see cref="CommandStack.ExecuteAsync"/>.</summary>
    Execute,

    /// <summary><see cref="CommandStack.Undo"/> or <see cref="CommandStack.UndoAsync"/>.</summary>
    Undo,

    /// <summary><see cref="CommandStack.Redo"/> or <see cref="CommandStack.RedoAsync"/>.</summary>
    Redo,
}

/// <summary>Why <see cref="CommandStack"/> or <see cref="BatchCommand"/> rejected a call before changing history.</summary>
public enum CommandStackExceptionKind
{
    /// <summary>Undo was requested and the undo history is empty.</summary>
    NothingToUndo,

    /// <summary>Redo was requested and the redo history is empty.</summary>
    NothingToRedo,

    /// <summary>A synchronous method was called for a command that was recorded by <see cref="CommandStack.ExecuteAsync"/>, or for a batch that contains an asynchronous child.</summary>
    SynchronousOperationRequiresAsync,
}

/// <summary>The call does not match the current history or the command contract. History is unchanged.</summary>
public sealed class CommandStackException : InvalidOperationException
{
    /// <summary>Creates an exception callers can branch on with <see cref="Kind"/>.</summary>
    /// <param name="kind">The reason the call was rejected.</param>
    /// <param name="message">Text stored as <see cref="Exception.Message"/>. It must contain at least one character.</param>
    /// <exception cref="ArgumentNullException"><paramref name="message"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="message"/> is empty.</exception>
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
    /// Creates options that keep every undo entry and reject calls that arrive while an operation is running.
    /// </summary>
    public CommandStackOptions()
    {
    }

    /// <summary>
    /// Maximum number of undo entries retained after a successful execute.
    /// Null keeps every undo entry. Redo entries are not counted toward the trim, and undo and redo never push the redo count above this limit.
    /// <see cref="CommandStack"/> rejects a value below 1.
    /// </summary>
    public int? MaximumHistory { get; init; }

    /// <summary>
    /// When true, <see cref="CommandStack.ExecuteAsync"/>, <see cref="CommandStack.UndoAsync"/>, and <see cref="CommandStack.RedoAsync"/> wait in FIFO order while the stack is busy.
    /// <see cref="CommandStack.Execute"/>, <see cref="CommandStack.Undo"/>, <see cref="CommandStack.Redo"/>, and <see cref="CommandStack.Clear"/> still throw <see cref="CommandStackBusyException"/> when the stack is busy.
    /// </summary>
    public bool QueueWhenBusy { get; init; }
}

/// <summary>
/// Another stack operation already holds the gate.
/// The default <see cref="CommandStack"/> throws this for every overlapping call.
/// With <see cref="CommandStackOptions.QueueWhenBusy"/>, asynchronous calls wait instead, and synchronous calls still throw.
/// </summary>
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
/// The stack does not record a batch whose do failed.
/// </summary>
public sealed class BatchCompensationException : Exception
{
    /// <summary>Creates the exception from the original failure and at least one compensation failure.</summary>
    /// <param name="operationException">The failure from the child that stopped the batch. Stored as <see cref="Exception.InnerException"/>.</param>
    /// <param name="compensationExceptions">Failures from children that had already finished. The list must contain at least one exception. The constructor copies it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="operationException"/> or <paramref name="compensationExceptions"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="compensationExceptions"/> is empty.</exception>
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

    /// <summary>Failures from children that had already finished the forward or reverse step. The list is a copy.</summary>
    public IReadOnlyList<Exception> CompensationExceptions { get; }
}

/// <summary>Arguments for <see cref="CommandStack.CommandExecuting"/> and <see cref="CommandStack.CommandExecuted"/>.</summary>
public sealed class CommandEventArgs : EventArgs
{
    /// <summary>Creates event arguments for one stack operation.</summary>
    /// <param name="command">The command the stack is running or has just stored. A batch is passed as one command.</param>
    /// <param name="operation">Which stack method raised the event.</param>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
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
