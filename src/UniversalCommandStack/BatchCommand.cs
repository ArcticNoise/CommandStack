namespace UniversalCommandStack;

/// <summary>
/// One history entry that runs child commands in order.
/// <see cref="Do"/> and <see cref="Redo"/> walk from first to last. <see cref="Undo"/> walks from last to first.
/// <see cref="CommandStack"/> stores the batch as one entry and raises one pair of command events for the batch.
/// A child that throws stops the walk. Children that already finished a do or redo are undone from last to first.
/// Children that already finished an undo are redone from the earliest undone child toward the last, so a failed undo leaves the batch applied.
/// Compensation uses <see cref="CancellationToken.None"/>. If compensation throws, the caller receives <see cref="BatchCompensationException"/> and the original failure is <see cref="Exception.InnerException"/>.
/// A batch that contains an asynchronous child reports <see cref="IsAsynchronous"/>, and its synchronous methods throw <see cref="CommandStackException"/>.
/// </summary>
public sealed class BatchCommand : ISyncCommand, IAsyncCommand
{
    private readonly Child[] _children;

    private BatchCommand(Child[] children, bool isAsynchronous)
    {
        _children = children;
        IsAsynchronous = isAsynchronous;
    }

    /// <summary>
    /// True when <see cref="Builder.AddAsync"/> stored at least one child.
    /// When this is true, <see cref="Do"/>, <see cref="Undo"/>, and <see cref="Redo"/> throw <see cref="CommandStackException"/>.
    /// </summary>
    public bool IsAsynchronous { get; }

    /// <summary>
    /// Applies every child from first to last on the calling thread.
    /// A later child's exception undoes the children that already returned, from last to first, and then propagates.
    /// </summary>
    /// <exception cref="CommandStackException"><see cref="IsAsynchronous"/> is true. <see cref="CommandStackException.Kind"/> is <see cref="CommandStackExceptionKind.SynchronousOperationRequiresAsync"/>.</exception>
    /// <exception cref="BatchCompensationException">A child threw, and undoing a child that had finished also threw.</exception>
    public void Do()
    {
        Run(forward: true, Step.Do);
    }

    /// <summary>
    /// Reverses every child from last to first on the calling thread.
    /// A later child's exception redoes the children that were already undone and then propagates.
    /// </summary>
    /// <exception cref="CommandStackException"><see cref="IsAsynchronous"/> is true. <see cref="CommandStackException.Kind"/> is <see cref="CommandStackExceptionKind.SynchronousOperationRequiresAsync"/>.</exception>
    /// <exception cref="BatchCompensationException">A child threw, and redoing a child that had been undone also threw.</exception>
    public void Undo()
    {
        Run(forward: false, Step.Undo);
    }

    /// <summary>
    /// Reapplies every child from first to last on the calling thread.
    /// A later child's exception undoes the children that already returned, from last to first, and then propagates.
    /// </summary>
    /// <exception cref="CommandStackException"><see cref="IsAsynchronous"/> is true. <see cref="CommandStackException.Kind"/> is <see cref="CommandStackExceptionKind.SynchronousOperationRequiresAsync"/>.</exception>
    /// <exception cref="BatchCompensationException">A child threw, and undoing a child that had finished also threw.</exception>
    public void Redo()
    {
        Run(forward: true, Step.Redo);
    }

    /// <summary>
    /// Applies every child from first to last.
    /// When <see cref="IsAsynchronous"/> is false, checks <paramref name="cancellationToken"/> and then calls <see cref="Do"/> on the calling thread.
    /// Otherwise awaits each child. A synchronous child runs inline. After a child suspends, the next child, compensation, and the rest of this task resume on the caller <see cref="SynchronizationContext"/> when one was current.
    /// The stack does not install a context. Compensation of children that already finished passes <see cref="CancellationToken.None"/>.
    /// </summary>
    /// <param name="cancellationToken">Forwarded to asynchronous children. Checked before a synchronous batch or a synchronous child runs.</param>
    /// <returns>A completed task when every child finished inline. An incomplete task when an asynchronous child suspended.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled, or an asynchronous child reports cancellation. Children that had already finished are compensated before the exception propagates.</exception>
    /// <exception cref="BatchCompensationException">A child threw, and undoing a child that had finished also threw.</exception>
    public ValueTask DoAsync(CancellationToken cancellationToken)
    {
        if (!IsAsynchronous)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Do();
            return default;
        }

        return RunAsync(forward: true, Step.Do, cancellationToken);
    }

    /// <summary>
    /// Reverses every child from last to first. Synchronous children run inline.
    /// When <see cref="IsAsynchronous"/> is false, checks <paramref name="cancellationToken"/> and then calls <see cref="Undo"/> on the calling thread.
    /// After a child suspends, resumption follows <see cref="DoAsync"/>. A failed undo redoes the children that were already undone.
    /// </summary>
    /// <param name="cancellationToken">Forwarded to asynchronous children. Checked before a synchronous batch or a synchronous child runs. Ignored by compensation.</param>
    /// <returns>A completed task when every child finished inline. An incomplete task when an asynchronous child suspended.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled, or an asynchronous child reports cancellation. Children that had already been undone are redone before the exception propagates.</exception>
    /// <exception cref="BatchCompensationException">A child threw, and redoing a child that had been undone also threw.</exception>
    public ValueTask UndoAsync(CancellationToken cancellationToken)
    {
        if (!IsAsynchronous)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Undo();
            return default;
        }

        return RunAsync(forward: false, Step.Undo, cancellationToken);
    }

    /// <summary>
    /// Reapplies every child from first to last. Synchronous children run inline.
    /// When <see cref="IsAsynchronous"/> is false, checks <paramref name="cancellationToken"/> and then calls <see cref="Redo"/> on the calling thread.
    /// After a child suspends, resumption follows <see cref="DoAsync"/>.
    /// </summary>
    /// <param name="cancellationToken">Forwarded to asynchronous children. Checked before a synchronous batch or a synchronous child runs. Ignored by compensation.</param>
    /// <returns>A completed task when every child finished inline. An incomplete task when an asynchronous child suspended.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is cancelled, or an asynchronous child reports cancellation. Children that had already finished are compensated before the exception propagates.</exception>
    /// <exception cref="BatchCompensationException">A child threw, and undoing a child that had finished also threw.</exception>
    public ValueTask RedoAsync(CancellationToken cancellationToken)
    {
        if (!IsAsynchronous)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Redo();
            return default;
        }

        return RunAsync(forward: true, Step.Redo, cancellationToken);
    }

    private void Run(bool forward, Step step)
    {
        EnsureSynchronous();
        var completed = 0;
        try
        {
            if (forward)
            {
                for (; completed < _children.Length; completed++)
                {
                    _children[completed].Invoke(step);
                }
            }
            else
            {
                for (var index = _children.Length - 1; index >= 0; index--)
                {
                    _children[index].Invoke(step);
                    completed++;
                }
            }
        }
        catch (Exception exception)
        {
            Compensate(forward, completed, Compensation(step), exception);
            throw;
        }
    }

    private async ValueTask RunAsync(bool forward, Step step, CancellationToken cancellationToken)
    {
        var completed = 0;
        try
        {
            if (forward)
            {
                for (; completed < _children.Length; completed++)
                {
                    await _children[completed].InvokeAsync(step, cancellationToken);
                }
            }
            else
            {
                for (var index = _children.Length - 1; index >= 0; index--)
                {
                    await _children[index].InvokeAsync(step, cancellationToken);
                    completed++;
                }
            }
        }
        catch (Exception exception)
        {
            await CompensateAsync(forward, completed, Compensation(step), exception);
            throw;
        }
    }

    private void EnsureSynchronous()
    {
        if (IsAsynchronous)
        {
            throw new CommandStackException(
                CommandStackExceptionKind.SynchronousOperationRequiresAsync,
                "This batch contains an asynchronous command. Call the asynchronous method.");
        }
    }

    /// <summary>
    /// Undo of a partially undone batch redoes those children, so a failed undo leaves the batch applied.
    /// Do and redo roll backward with undo.
    /// </summary>
    private static Step Compensation(Step step)
    {
        return step == Step.Undo ? Step.Redo : Step.Undo;
    }

    private void Compensate(bool forward, int completed, Step step, Exception operationException)
    {
        List<Exception>? failures = null;
        if (forward)
        {
            for (var index = completed - 1; index >= 0; index--)
            {
                Try(() => _children[index].Invoke(step), ref failures);
            }
        }
        else
        {
            var start = _children.Length - completed;
            for (var index = start; index < _children.Length; index++)
            {
                Try(() => _children[index].Invoke(step), ref failures);
            }
        }

        ThrowIfCompensationFailed(operationException, failures);
    }

    private async ValueTask CompensateAsync(bool forward, int completed, Step step, Exception operationException)
    {
        List<Exception>? failures = null;
        if (forward)
        {
            for (var index = completed - 1; index >= 0; index--)
            {
                try
                {
                    await _children[index].InvokeAsync(step, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    failures ??= new List<Exception>();
                    failures.Add(exception);
                }
            }
        }
        else
        {
            var start = _children.Length - completed;
            for (var index = start; index < _children.Length; index++)
            {
                try
                {
                    await _children[index].InvokeAsync(step, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    failures ??= new List<Exception>();
                    failures.Add(exception);
                }
            }
        }

        ThrowIfCompensationFailed(operationException, failures);
    }

    private static void Try(Action action, ref List<Exception>? failures)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            failures ??= new List<Exception>();
            failures.Add(exception);
        }
    }

    private static void ThrowIfCompensationFailed(Exception operationException, List<Exception>? failures)
    {
        if (failures is not null)
        {
            throw new BatchCompensationException(operationException, failures);
        }
    }

    private readonly struct Child
    {
        private readonly ICommand _command;

        private Child(ICommand command, bool asynchronous)
        {
            _command = command;
            Asynchronous = asynchronous;
        }

        public bool Asynchronous { get; }

        public static Child Sync(ISyncCommand command)
        {
            return new Child(command, asynchronous: false);
        }

        public static Child Async(IAsyncCommand command)
        {
            return new Child(command, asynchronous: true);
        }

        public void Invoke(Step step)
        {
            var command = (ISyncCommand)_command;
            switch (step)
            {
                case Step.Do:
                    command.Do();
                    return;
                case Step.Undo:
                    command.Undo();
                    return;
                case Step.Redo:
                    command.Redo();
                    return;
            }

            throw new ArgumentOutOfRangeException(nameof(step), step, "The batch step is not do, undo, or redo.");
        }

        public ValueTask InvokeAsync(Step step, CancellationToken cancellationToken)
        {
            if (!Asynchronous)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Invoke(step);
                return default;
            }

            var command = (IAsyncCommand)_command;
            switch (step)
            {
                case Step.Do:
                    return command.DoAsync(cancellationToken);
                case Step.Undo:
                    return command.UndoAsync(cancellationToken);
                case Step.Redo:
                    return command.RedoAsync(cancellationToken);
            }

            throw new ArgumentOutOfRangeException(nameof(step), step, "The batch step is not do, undo, or redo.");
        }
    }

    private enum Step
    {
        Do,
        Undo,
        Redo,
    }

    /// <summary>Calls the synchronous child switch. Tests use a step value the batch itself never produces.</summary>
    internal static void InvokeSyncStepForTests(ISyncCommand command, int step)
    {
        Child.Sync(command).Invoke((Step)step);
    }

    /// <summary>Calls the asynchronous child switch. Tests use a step value the batch itself never produces.</summary>
    internal static void InvokeAsyncStepForTests(IAsyncCommand command, int step)
    {
        Child.Async(command).InvokeAsync((Step)step, CancellationToken.None);
    }

    /// <summary>Collects child commands and copies them into one <see cref="BatchCommand"/>.</summary>
    public sealed class Builder
    {
        private readonly List<Child> _children = new();

        /// <summary>Creates an empty builder. <see cref="Build"/> throws until a child is added.</summary>
        public Builder()
        {
        }

        /// <summary>
        /// Appends a synchronous child and returns this builder.
        /// A synchronous nested <see cref="BatchCommand"/> is accepted. An asynchronous nested batch is rejected.
        /// </summary>
        /// <param name="command">Child invoked through <see cref="ISyncCommand"/>.</param>
        /// <returns>This builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="command"/> is a <see cref="BatchCommand"/> whose <see cref="IsAsynchronous"/> property is true.</exception>
        public Builder AddSync(ISyncCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command is BatchCommand batch && batch.IsAsynchronous)
            {
                throw new ArgumentException(
                    "An asynchronous batch cannot be added as a synchronous child.",
                    nameof(command));
            }

            _children.Add(Child.Sync(command));
            return this;
        }

        /// <summary>
        /// Appends an asynchronous child and returns this builder.
        /// The built batch has <see cref="IsAsynchronous"/> true and must run through <see cref="DoAsync"/>, <see cref="UndoAsync"/>, and <see cref="RedoAsync"/>.
        /// </summary>
        /// <param name="command">Child invoked through <see cref="IAsyncCommand"/>. A nested asynchronous <see cref="BatchCommand"/> belongs here.</param>
        /// <returns>This builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="command"/> is null.</exception>
        public Builder AddAsync(IAsyncCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);
            _children.Add(Child.Async(command));
            return this;
        }

        /// <summary>
        /// Copies the current children into a new <see cref="BatchCommand"/>.
        /// Later <see cref="AddSync"/> or <see cref="AddAsync"/> calls do not change the returned batch.
        /// </summary>
        /// <returns>A batch with at least one child.</returns>
        /// <exception cref="InvalidOperationException">No child has been added.</exception>
        public BatchCommand Build()
        {
            if (_children.Count == 0)
            {
                throw new InvalidOperationException("A batch requires at least one child.");
            }

            var asynchronous = false;
            foreach (var child in _children)
            {
                if (child.Asynchronous)
                {
                    asynchronous = true;
                    break;
                }
            }

            return new BatchCommand(_children.ToArray(), asynchronous);
        }
    }
}
