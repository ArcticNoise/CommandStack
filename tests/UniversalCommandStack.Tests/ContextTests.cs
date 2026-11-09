namespace UniversalCommandStack.Tests;

public sealed class ContextTests
{
    [Fact]
    public async Task Suspended_batch_resumes_the_sync_child_and_executed_event_on_the_caller_context()
    {
        var context = new PumpContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var stack = new CommandStack();
            var log = new List<string>();
            var gate = NewGate();
            var first = new Mark("a", log);
            var third = new Mark("c", log);
            var batch = new BatchCommand.Builder()
                .AddSync(first)
                .AddAsync(new Hold(gate))
                .AddSync(third)
                .Build();
            var executedOnContext = false;
            stack.CommandExecuted += (_, _) =>
            {
                executedOnContext = SynchronizationContext.Current == context;
                Assert.True(stack.IsBusy);
                log.Add("executed");
            };

            var pending = stack.ExecuteAsync(batch);
            Assert.False(pending.IsCompleted);
            Assert.True(stack.IsBusy);
            Assert.Equal(context, first.DoContext);
            Assert.Equal(new[] { "a:do" }, log);
            Assert.Equal(0, context.Posts);

            RunOffCaller(static gate => gate.SetResult(true), gate);
            Assert.False(pending.IsCompleted);
            Assert.True(stack.IsBusy);
            Assert.DoesNotContain("c:do", log);
            Assert.True(context.Posts > 0);

            context.PumpAll();
            Assert.True(pending.IsCompletedSuccessfully);
            await pending;
            Assert.Equal(new[] { "a:do", "c:do", "executed" }, log);
            Assert.Equal(context, third.DoContext);
            Assert.True(executedOnContext);
            Assert.Equal(1, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task Missing_caller_context_is_not_installed()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var stack = new CommandStack();
            var sentinel = new PumpContext();
            var gate = NewGate();
            var pending = stack.ExecuteAsync(new Hold(gate));
            Assert.False(pending.IsCompleted);
            Assert.True(stack.IsBusy);

            gate.SetResult(true);

            Assert.True(pending.IsCompletedSuccessfully);
            Assert.Equal(0, sentinel.Posts);
            await pending;
            Assert.Equal(1, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task Nested_batch_failure_compensates_on_the_caller_context()
    {
        var context = new PumpContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var stack = new CommandStack();
            var log = new List<string>();
            var gate = NewGate();
            var outerChild = new Mark("a", log);
            var innerChild = new Mark("b", log);
            var inner = new BatchCommand.Builder()
                .AddSync(innerChild)
                .AddAsync(new Hold(gate))
                .Build();
            var outer = new BatchCommand.Builder()
                .AddSync(outerChild)
                .AddAsync(inner)
                .Build();

            var pending = stack.ExecuteAsync(outer);
            Assert.Equal(new[] { "a:do", "b:do" }, log);
            Assert.True(stack.IsBusy);
            Assert.Equal(0, context.Posts);

            RunOffCaller(static gate => gate.SetException(new InvalidOperationException("do c")), gate);
            Assert.False(pending.IsCompleted);
            Assert.True(stack.IsBusy);
            Assert.Equal(new[] { "a:do", "b:do" }, log);

            context.PumpAll();
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await pending);
            Assert.Equal(new[] { "a:do", "b:do", "b:undo", "a:undo" }, log);
            Assert.Equal(context, innerChild.UndoContext);
            Assert.Equal(context, outerChild.UndoContext);
            Assert.Equal(0, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task Executed_handler_failure_after_suspension_keeps_history_and_clears_the_gate()
    {
        var context = new PumpContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var stack = new CommandStack();
            var gate = NewGate();
            var ranOnContext = false;
            stack.CommandExecuted += (_, _) =>
            {
                ranOnContext = SynchronizationContext.Current == context;
                throw new InvalidOperationException("after");
            };

            var pending = stack.ExecuteAsync(new Hold(gate));
            Assert.True(stack.IsBusy);
            RunOffCaller(static gate => gate.SetResult(true), gate);
            Assert.False(pending.IsCompleted);
            Assert.True(stack.IsBusy);

            context.PumpAll();
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await pending);
            Assert.True(ranOnContext);
            Assert.Equal(1, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task Suspended_redo_failure_leaves_the_command_redoable()
    {
        var context = new PumpContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var stack = new CommandStack();
            var gate = NewGate();
            var command = new RedoHold(gate);
            await stack.ExecuteAsync(command);
            await stack.UndoAsync();

            var pending = stack.RedoAsync();
            Assert.False(pending.IsCompleted);
            Assert.True(stack.IsBusy);
            Assert.Equal(1, stack.RedoCount);

            RunOffCaller(static gate => gate.SetException(new InvalidOperationException("redo")), gate);
            Assert.False(pending.IsCompleted);
            context.PumpAll();
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await pending);
            Assert.Equal(0, stack.UndoCount);
            Assert.Equal(1, stack.RedoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task Suspended_redo_cancellation_leaves_the_command_redoable()
    {
        var context = new PumpContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var stack = new CommandStack();
            var gate = NewGate();
            var command = new RedoHold(gate);
            await stack.ExecuteAsync(command);
            await stack.UndoAsync();
            using var cts = new CancellationTokenSource();

            var pending = stack.RedoAsync(cts.Token);
            Assert.False(pending.IsCompleted);
            Assert.True(stack.IsBusy);

            RunOffCaller(static source => source.Cancel(), cts);
            Assert.False(pending.IsCompleted);
            Assert.True(context.Posts > 0);
            context.PumpAll();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            Assert.Equal(0, stack.UndoCount);
            Assert.Equal(1, stack.RedoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task Sync_child_after_a_real_suspension_runs_on_the_message_loop_thread()
    {
        using var loop = new MessageLoop();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            CommandStack? stack = null;
            ValueTask pending = default;
            var childThread = -1;
            SynchronizationContext? childContext = null;
            var executedThread = -1;
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var childRan = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            loop.Post(_ =>
            {
                stack = new CommandStack();
                stack.CommandExecuted += (_, _) => executedThread = Environment.CurrentManagedThreadId;
                var batch = new BatchCommand.Builder()
                    .AddAsync(new Hold(gate))
                    .AddSync(new LoopMark(thread =>
                    {
                        childThread = thread;
                        childContext = SynchronizationContext.Current;
                        childRan.TrySetResult(true);
                    }))
                    .Build();
                pending = stack.ExecuteAsync(batch);
                started.TrySetResult(true);
            }, null);

            await started.Task;
            Assert.False(pending.IsCompleted);
            Assert.True(stack!.IsBusy);
            Assert.NotEqual(loop.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Equal(-1, childThread);
            var postsBeforeRelease = loop.Posts;

            gate.SetResult(true);

            await childRan.Task;
            await pending;
            Assert.Equal(loop.ThreadId, childThread);
            Assert.Same(loop, childContext);
            Assert.Equal(loop.ThreadId, executedThread);
            Assert.True(loop.Posts > postsBeforeRelease);
            Assert.Equal(1, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static TaskCompletionSource<bool> NewGate()
    {
        return new TaskCompletionSource<bool>();
    }

    private static void RunOffCaller<T>(Action<T> action, T argument)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action(argument);
            }
            catch (Exception exception)
            {
                error = exception;
            }
        });
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw error;
        }
    }

    private sealed class PumpContext : SynchronizationContext
    {
        private readonly Queue<Work> _queue = new();

        public int Posts { get; private set; }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Posts++;
            _queue.Enqueue(new Work(callback, state));
        }

        public void PumpAll()
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                while (_queue.Count > 0)
                {
                    var work = _queue.Dequeue();
                    work.Callback(work.State);
                }
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }

        private readonly record struct Work(SendOrPostCallback Callback, object? State);
    }

    private sealed class Mark : ISyncCommand
    {
        private readonly string _name;
        private readonly List<string> _log;

        public Mark(string name, List<string> log)
        {
            _name = name;
            _log = log;
        }

        public SynchronizationContext? DoContext { get; private set; }

        public SynchronizationContext? UndoContext { get; private set; }

        public void Do()
        {
            DoContext = SynchronizationContext.Current;
            _log.Add(_name + ":do");
        }

        public void Undo()
        {
            UndoContext = SynchronizationContext.Current;
            _log.Add(_name + ":undo");
        }

        public void Redo()
        {
            _log.Add(_name + ":redo");
        }
    }

    private sealed class Hold : IAsyncCommand
    {
        private readonly TaskCompletionSource<bool> _gate;
        public Hold(TaskCompletionSource<bool> gate)
        {
            _gate = gate;
        }

        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            return new ValueTask(_gate.Task);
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

    private sealed class LoopMark : ISyncCommand
    {
        private readonly Action<int> _record;

        public LoopMark(Action<int> record)
        {
            _record = record;
        }

        public void Do()
        {
            _record(Environment.CurrentManagedThreadId);
        }

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }

    private sealed class RedoHold : IAsyncCommand
    {
        private readonly TaskCompletionSource<bool> _gate;

        public RedoHold(TaskCompletionSource<bool> gate)
        {
            _gate = gate;
        }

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
            return new ValueTask(_gate.Task.WaitAsync(cancellationToken));
        }
    }
}
