using System.Runtime.ExceptionServices;

namespace UniversalCommandStack;

public sealed partial class CommandStack
{
    /// <summary>
    /// Test seam for a null-context queue hop. Production leaves this null and uses the thread pool.
    /// A test sets it so a completion can run on the drain thread while the drain is still active.
    /// The write lives in this assembly so the hop cannot treat the delegate as a constant null.
    /// </summary>
    private static Action<Action<object?>, object?>? _scheduleOffContext;

    internal static void SetScheduleOffContextForTests(Action<Action<object?>, object?>? schedule)
    {
        _scheduleOffContext = schedule;
    }

    /// <summary>
    /// A cancel that loses the race with dequeue finds the call already running and returns.
    /// The window is the lock release before the registration is disposed, so the test calls it directly.
    /// </summary>
    internal static CommandStack IgnoreLateCancelForTests()
    {
        var stack = new CommandStack(new CommandStackOptions { QueueWhenBusy = true });
        var queue = stack._queue!;
        var noop = new NoopAsync();
        noop.DoAsync(CancellationToken.None);
        noop.UndoAsync(CancellationToken.None);
        noop.RedoAsync(CancellationToken.None);
        var pending = new Pending(PendingKind.Execute, noop, CancellationToken.None, null, stack);
        pending.State = PendingState.Running;
        queue.Cancel(pending);
        return stack;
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

    private enum PendingKind
    {
        Execute,
        Undo,
        Redo,
    }

    /// <summary>
    /// FIFO of asynchronous calls that arrived while the gate was held.
    /// Synchronous calls never enter this queue.
    /// The gate owner drains the queue. A posted call keeps the gate until that call finishes.
    /// </summary>
    private sealed class CallerQueue
    {
        private readonly object _mutex = new();
        private readonly List<Completion> _done = new();
        private Pending? _head;
        private Pending? _tail;
        private bool _draining;
        private bool _again;

        public bool TryEnter(ref int gate)
        {
            lock (_mutex)
            {
                if (Volatile.Read(ref gate) != 0 || _draining)
                {
                    return false;
                }

                Volatile.Write(ref gate, 1);
                return true;
            }
        }

        public ValueTask RunOrEnqueue(
            CommandStack stack,
            PendingKind kind,
            ICommand? command,
            CancellationToken cancellationToken)
        {
            var context = SynchronizationContext.Current;
            Pending? queued;
            lock (_mutex)
            {
                if (Volatile.Read(ref stack._gate) == 0 && !_draining)
                {
                    Volatile.Write(ref stack._gate, 1);
                    queued = null;
                }
                else
                {
                    queued = new Pending(kind, command, cancellationToken, context, stack);
                    Append(queued);
                }
            }

            if (queued is null)
            {
                return stack.RunImmediate(kind, command, cancellationToken);
            }

            queued.Arm(this);
            return new ValueTask(queued.Completion.Task);
        }

        internal void Finish(CommandStack stack, Pending? pending, Exception? error)
        {
            var runDrain = false;
            lock (_mutex)
            {
                if (pending is not null || error is not null)
                {
                    _done.Add(new Completion(pending, error));
                }

                if (_draining)
                {
                    _again = true;
                }
                else
                {
                    _draining = true;
                    runDrain = true;
                }
            }

            if (runDrain)
            {
                try
                {
                    Drain(stack);
                }
                finally
                {
                    Signal();
                }
            }

            if (pending is null && error is not null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }
        }

        private void Drain(CommandStack stack)
        {
            while (true)
            {
                Pending? next;
                CancellationTokenRegistration registration;
                lock (_mutex)
                {
                    next = Dequeue(out registration);
                    if (next is null)
                    {
                        _again = false;
                        Volatile.Write(ref stack._gate, 0);
                        _draining = false;
                        return;
                    }
                }

                registration.Dispose();
                if (!Start(stack, next))
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Runs the next call, or hands it to another thread.
        /// Returns true when this drain should take another item.
        /// Returns false when the call is still running and owns the gate.
        /// </summary>
        private bool Start(CommandStack stack, Pending pending)
        {
            if (pending.Context == SynchronizationContext.Current)
            {
                var task = stack.RunQueued(pending);
                if (task.IsCompleted)
                {
                    task.GetAwaiter().GetResult();
                    lock (_mutex)
                    {
                        _again = false;
                    }

                    return true;
                }

                return HandOff();
            }

            try
            {
                if (pending.Context is null)
                {
                    var scheduler = _scheduleOffContext;
                    if (scheduler is null)
                    {
                        ThreadPool.UnsafeQueueUserWorkItem(static state => RunOffContext(state), pending);
                    }
                    else
                    {
                        scheduler(static state => RunOffContext(state), pending);
                    }
                }
                else
                {
                    pending.Context.Post(static state => RunOnContext(state), pending);
                }
            }
            catch (Exception exception)
            {
                // Post or the thread-pool queue threw, so the callback was not queued.
                Finish(stack, pending, exception);
                lock (_mutex)
                {
                    _again = false;
                }

                return true;
            }

            return HandOff();
        }

        private static void RunOffContext(object? state)
        {
            var pending = (Pending)state!;
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                pending.RunScheduled();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        private static void RunOnContext(object? state)
        {
            ((Pending)state!).RunScheduled();
        }

        /// <summary>
        /// The posted call finished on this thread, so keep draining.
        /// Otherwise the call is still running: drop the drain flag under the same lock
        /// that accepts new callers, and let that call's later finish start the next pass.
        /// </summary>
        private bool HandOff()
        {
            lock (_mutex)
            {
                if (_again)
                {
                    _again = false;
                    return true;
                }

                _draining = false;
                return false;
            }
        }

        private Pending? Dequeue(out CancellationTokenRegistration registration)
        {
            if (_head is null)
            {
                registration = default;
                return null;
            }

            var next = _head;
            _head = next.Next;
            if (_head is null)
            {
                _tail = null;
            }
            else
            {
                _head.Previous = null;
            }

            next.Next = null;
            next.Previous = null;
            next.State = PendingState.Running;
            registration = next.Registration;
            next.Registration = default;
            return next;
        }

        private void Append(Pending pending)
        {
            if (_tail is null)
            {
                _head = pending;
                _tail = pending;
                return;
            }

            pending.Previous = _tail;
            _tail.Next = pending;
            _tail = pending;
        }

        internal void Cancel(Pending pending)
        {
            CancellationTokenRegistration registration;
            lock (_mutex)
            {
                if (pending.State != PendingState.Queued)
                {
                    return;
                }

                if (pending.Previous is null)
                {
                    _head = pending.Next;
                }
                else
                {
                    pending.Previous.Next = pending.Next;
                }

                if (pending.Next is null)
                {
                    _tail = pending.Previous;
                }
                else
                {
                    pending.Next.Previous = pending.Previous;
                }

                pending.Next = null;
                pending.Previous = null;
                pending.State = PendingState.Cancelled;
                registration = pending.Registration;
                pending.Registration = default;
            }

            registration.Dispose();
            CompleteCancelled(pending);
        }

        private static void CompleteCancelled(Pending pending)
        {
            var context = pending.Context;
            if (context is not null && context != SynchronizationContext.Current)
            {
                context.Post(static state => ((Pending)state!).Completion.TrySetCanceled(((Pending)state!).Token), pending);
                return;
            }

            pending.Completion.TrySetCanceled(pending.Token);
        }

        private void Signal()
        {
            Completion[] items;
            lock (_mutex)
            {
                if (_done.Count == 0)
                {
                    return;
                }

                items = _done.ToArray();
                _done.Clear();
            }

            foreach (var item in items)
            {
                if (item.Pending is null)
                {
                    continue;
                }

                if (item.Error is null)
                {
                    item.Pending.Completion.TrySetResult(true);
                }
                else
                {
                    item.Pending.Completion.TrySetException(item.Error);
                }
            }
        }

        private readonly struct Completion
        {
            public Completion(Pending? pending, Exception? error)
            {
                Pending = pending;
                Error = error;
            }

            public Pending? Pending { get; }

            public Exception? Error { get; }
        }
    }

    private enum PendingState
    {
        Queued,
        Running,
        Cancelled,
    }

    private sealed class Pending
    {
        public Pending(
            PendingKind kind,
            ICommand? command,
            CancellationToken token,
            SynchronizationContext? context,
            CommandStack stack)
        {
            Kind = kind;
            Command = command;
            Token = token;
            Context = context;
            Stack = stack;
        }

        public PendingKind Kind { get; }

        public ICommand? Command { get; }

        public CancellationToken Token { get; }

        public SynchronizationContext? Context { get; }

        public CommandStack Stack { get; }

        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenRegistration Registration;

        public Pending? Next;

        public Pending? Previous;

        public PendingState State;

        public void Arm(CallerQueue queue)
        {
            Queue = queue;
            if (!Token.CanBeCanceled)
            {
                return;
            }

            Registration = Token.UnsafeRegister(static state =>
            {
                var self = (Pending)state!;
                self.Queue.Cancel(self);
            }, this);
        }

        public CallerQueue Queue { get; private set; } = null!;

        public void RunScheduled()
        {
            var task = Stack.RunQueued(this);
            if (!task.IsCompleted)
            {
                return;
            }

            task.GetAwaiter().GetResult();
        }
    }

    private ValueTask RunImmediate(PendingKind kind, ICommand? command, CancellationToken cancellationToken)
    {
        if (kind == PendingKind.Execute)
        {
            return ExecuteAsyncOwned((IAsyncCommand)command!, cancellationToken, pending: null);
        }

        if (kind == PendingKind.Undo)
        {
            return UndoAsyncOwned(cancellationToken, pending: null);
        }

        return RedoAsyncOwned(cancellationToken, pending: null);
    }

    private ValueTask RunQueued(Pending pending)
    {
        if (pending.Kind == PendingKind.Execute)
        {
            return ExecuteAsyncOwned((IAsyncCommand)pending.Command!, pending.Token, pending);
        }

        if (pending.Kind == PendingKind.Undo)
        {
            return UndoAsyncOwned(pending.Token, pending);
        }

        return RedoAsyncOwned(pending.Token, pending);
    }
}
