using System.Runtime.ExceptionServices;

namespace UniversalCommandStack;

public sealed partial class CommandStack
{
    private enum PendingKind
    {
        Execute,
        Undo,
        Redo,
    }

    /// <summary>
    /// FIFO of asynchronous calls that arrived while the gate was held.
    /// Synchronous calls never enter this queue.
    /// The gate owner drains the queue before releasing the gate.
    /// </summary>
    private sealed class CallerQueue
    {
        private readonly object _mutex = new();
        private readonly List<Completion> _done = new();
        private Pending? _head;
        private Pending? _tail;
        private bool _draining;

        public bool TryEnter(ref int gate)
        {
            lock (_mutex)
            {
                if (Volatile.Read(ref gate) != 0)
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
                if (Volatile.Read(ref stack._gate) == 0)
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
            if (pending is not null)
            {
                pending.Registration.Dispose();
                pending.Registration = default;
            }

            if (pending is not null || error is not null)
            {
                _done.Add(new Completion(pending, error));
            }

            if (_draining)
            {
                return;
            }

            _draining = true;
            try
            {
                while (true)
                {
                    var next = Take(ref stack._gate, out _);
                    if (next is null)
                    {
                        break;
                    }

                    var start = Start(stack, next);
                    if (start != StartResult.Completed)
                    {
                        break;
                    }
                }
            }
            finally
            {
                _draining = false;
                Signal();
            }

            if (pending is null && error is not null)
            {
                ExceptionDispatchInfo.Capture(error).Throw();
            }
        }

        private Pending? Take(ref int gate, out CancellationTokenRegistration registration)
        {
            lock (_mutex)
            {
                while (_head is not null)
                {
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
                    if (next.State != PendingState.Queued)
                    {
                        continue;
                    }

                    next.State = PendingState.Running;
                    registration = next.Registration;
                    next.Registration = default;
                    return next;
                }

                Volatile.Write(ref gate, 0);
                registration = default;
                return null;
            }
        }

        private StartResult Start(CommandStack stack, Pending pending)
        {
            var context = pending.Context;
            var current = SynchronizationContext.Current;
            if (context == current)
            {
                return RunHere(stack, pending);
            }

            pending.Scheduled = false;
            if (context is null)
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state => ((Pending)state!).RunScheduled(),
                    pending);
            }
            else
            {
                context.Post(
                    static state =>
                    {
                        var item = (Pending)state!;
                        item.Scheduled = true;
                        item.RunScheduled();
                    },
                    pending);
            }

            if (!pending.Scheduled)
            {
                return StartResult.Posted;
            }

            return pending.Suspended ? StartResult.Suspended : StartResult.Completed;
        }

        private static StartResult RunHere(CommandStack stack, Pending pending)
        {
            var task = stack.RunQueued(pending);
            if (!task.IsCompleted)
            {
                pending.Suspended = true;
                return StartResult.Suspended;
            }

            task.GetAwaiter().GetResult();
            return StartResult.Completed;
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
            if (_done.Count == 0)
            {
                return;
            }

            var items = _done.ToArray();
            _done.Clear();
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

        private enum StartResult
        {
            Completed,
            Suspended,
            Posted,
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

        public TaskCompletionSource<bool> Completion { get; } = new();

        public CancellationTokenRegistration Registration;

        public Pending? Next;

        public Pending? Previous;

        public PendingState State;

        public volatile bool Scheduled;

        public bool Suspended;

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
                Suspended = true;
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
