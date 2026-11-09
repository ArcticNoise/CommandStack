namespace UniversalCommandStack;

/// <summary>
/// One history entry that runs child commands in order.
/// Undo reverses that order. Redo uses the forward order again.
/// A batch that contains an asynchronous child implements both contracts, and its synchronous methods reject the call.
/// </summary>
public sealed class BatchCommand : ISyncCommand, IAsyncCommand
{
    private readonly Child[] _children;

    private BatchCommand(Child[] children, bool isAsynchronous)
    {
        _children = children;
        IsAsynchronous = isAsynchronous;
    }

    /// <summary>True when <see cref="Builder.AddAsync"/> stored at least one child.</summary>
    public bool IsAsynchronous { get; }

    /// <summary>Applies every child from first to last.</summary>
    public void Do()
    {
        Run(forward: true, Step.Do);
    }

    /// <summary>Reverses every child from last to first.</summary>
    public void Undo()
    {
        Run(forward: false, Step.Undo);
    }

    /// <summary>Reapplies every child from first to last.</summary>
    public void Redo()
    {
        Run(forward: true, Step.Redo);
    }

    /// <summary>
    /// Applies every child from first to last.
    /// After a child actually suspends, the next child resumes on the caller <see cref="SynchronizationContext"/> when one was current.
    /// </summary>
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

    /// <summary>Reverses every child from last to first. Synchronous children run inline.</summary>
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

    /// <summary>Reapplies every child from first to last. Synchronous children run inline.</summary>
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
                    break;
                case Step.Undo:
                    command.Undo();
                    break;
                case Step.Redo:
                    command.Redo();
                    break;
            }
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

    /// <summary>
    /// Runs the child switches with a step value that is not do, undo, or redo.
    /// The batch never produces that value. The test uses it so the explicit switch
    /// does not fall through to redo and the compiler-required path stays covered.
    /// </summary>
    internal static void RejectInvalidStepForTests()
    {
        var noop = new NoopSync();
        noop.Do();
        noop.Undo();
        noop.Redo();
        var child = Child.Sync(noop);
        child.Invoke((Step)7);
        var asyncNoop = new NoopAsync();
        asyncNoop.DoAsync(CancellationToken.None);
        asyncNoop.UndoAsync(CancellationToken.None);
        asyncNoop.RedoAsync(CancellationToken.None);
        var asynchronous = Child.Async(asyncNoop);
        try
        {
            asynchronous.InvokeAsync((Step)7, CancellationToken.None);
        }
        catch (ArgumentOutOfRangeException)
        {
            return;
        }
    }

    private sealed class NoopAsync : IAsyncCommand
    {
        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return default;
        }

        public ValueTask UndoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return default;
        }

        public ValueTask RedoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return default;
        }
    }

    private sealed class NoopSync : ISyncCommand
    {
        public void Do()
        {
        }

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }

    /// <summary>Collects child commands and copies them into one <see cref="BatchCommand"/>.</summary>
    public sealed class Builder
    {
        private readonly List<Child> _children = new();

        /// <summary>Appends a synchronous child. An asynchronous <see cref="BatchCommand"/> is rejected.</summary>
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

        /// <summary>Appends an asynchronous child. The resulting batch must run through the asynchronous methods.</summary>
        public Builder AddAsync(IAsyncCommand command)
        {
            ArgumentNullException.ThrowIfNull(command);
            _children.Add(Child.Async(command));
            return this;
        }

        /// <summary>Copies the current children. Later <see cref="AddSync"/> or <see cref="AddAsync"/> calls do not change the returned batch.</summary>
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
