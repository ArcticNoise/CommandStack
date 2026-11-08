namespace UniversalCommandStack.Tests;

public sealed class AsyncTests
{
    [Fact]
    public void Completed_async_execute_finishes_inline_on_the_caller_thread()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new InlineAsyncEdit(journal, "a");
        var context = new RecordingContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var thread = Environment.CurrentManagedThreadId;
            var task = stack.ExecuteAsync(edit);
            Assert.True(task.IsCompletedSuccessfully);
            Assert.Equal(thread, edit.ThreadId);
            Assert.Equal(1, edit.Value);
            Assert.Equal(1, stack.UndoCount);
            Assert.False(stack.IsBusy);
            Assert.Equal(0, context.Posts);

            var undo = stack.UndoAsync();
            Assert.True(undo.IsCompletedSuccessfully);
            Assert.Equal(thread, edit.ThreadId);
            var redo = stack.RedoAsync();
            Assert.True(redo.IsCompletedSuccessfully);
            Assert.Equal(1, edit.Value);
            Assert.Equal(0, context.Posts);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void Sync_execute_finishes_before_the_call_returns_and_does_not_post()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        var context = new RecordingContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        var thread = Environment.CurrentManagedThreadId;
        edit.DoError = null;
        try
        {
            stack.Execute(new ThreadProbe(journal, thread));
            Assert.Equal(0, context.Posts);
            Assert.False(stack.IsBusy);
            Assert.Equal(1, stack.UndoCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task In_progress_async_command_rejects_other_stack_calls()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var started = NewGate();
        var edit = new AsyncEdit(journal, "a")
        {
            DoGate = started,
        };
        var pending = stack.ExecuteAsync(edit);
        Assert.False(pending.IsCompleted);
        Assert.Contains("a:do-start", journal.Entries);

        Assert.Throws<CommandStackBusyException>(() => stack.Execute(new SyncEdit(journal, "sync")));
        Assert.Throws<CommandStackBusyException>(() => stack.ExecuteAsync(new InlineAsyncEdit(journal, "async")));
        Assert.Throws<CommandStackBusyException>(() => stack.Undo());
        Assert.Throws<CommandStackBusyException>(() => stack.UndoAsync());
        Assert.Throws<CommandStackBusyException>(() => stack.Redo());
        Assert.Throws<CommandStackBusyException>(() => stack.RedoAsync());
        Assert.True(stack.IsBusy);

        started.SetResult(true);
        await pending;
        Assert.False(stack.IsBusy);
        Assert.Equal(1, stack.UndoCount);
        Assert.DoesNotContain(journal.Entries, entry => entry.StartsWith("sync:", StringComparison.Ordinal));
    }

    [Fact(Timeout = 5000)]
    public async Task Async_commands_run_one_after_another()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var release = NewGate();
        var first = new AsyncEdit(journal, "a") { DoGate = release };
        var second = new InlineAsyncEdit(journal, "b");
        var pending = stack.ExecuteAsync(first);
        Assert.Contains("a:do-start", journal.Entries);
        Assert.Throws<CommandStackBusyException>(() => stack.ExecuteAsync(second));
        Assert.DoesNotContain("b:do", journal.Entries);

        release.SetResult(true);
        await pending;
        await stack.ExecuteAsync(second);

        Assert.Equal(
            new[] { "a:do-start", "a:do-end", "b:do" },
            journal.Entries);
        Assert.Equal(2, stack.UndoCount);
    }

    [Fact(Timeout = 5000)]
    public async Task Library_continuation_does_not_post_to_the_caller_context()
    {
        var stack = new CommandStack();
        var gate = NewGate();
        var context = new RecordingContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var pending = stack.ExecuteAsync(new GateCommand(gate));
            Assert.False(pending.IsCompleted);
            var done = NewGate();
            var postsWhenCommandFinished = -1;
            SynchronizationContext.SetSynchronizationContext(null);
            pending.GetAwaiter().OnCompleted(() =>
            {
                postsWhenCommandFinished = context.Posts;
                done.TrySetResult(true);
            });
            SynchronizationContext.SetSynchronizationContext(context);
            gate.SetResult(true);
            await WaitWithoutCapturing(done.Task);
            Assert.True(pending.IsCompletedSuccessfully);
            Assert.Equal(0, postsWhenCommandFinished);
            Assert.Equal(1, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task Cancellation_before_start_and_during_do_leaves_history_unchanged()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var kept = new SyncEdit(journal, "kept");
        stack.Execute(kept);
        stack.Undo();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await stack.ExecuteAsync(new InlineAsyncEdit(journal, "early"), cancelled.Token));
        Assert.Equal(1, stack.RedoCount);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);

        var gate = NewGate();
        using var during = new CancellationTokenSource();
        var edit = new AsyncEdit(journal, "late") { DoGate = gate };
        var pending = stack.ExecuteAsync(edit, during.Token);
        Assert.Contains("late:do-start", journal.Entries);
        during.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(1, stack.RedoCount);
        Assert.False(stack.IsBusy);
        Assert.DoesNotContain("late:do-end", journal.Entries);
        stack.Redo();
        Assert.Equal(1, kept.Value);
    }

    [Fact(Timeout = 5000)]
    public async Task Cancellation_during_undo_keeps_the_command_undoable()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new AsyncEdit(journal, "a") { UndoGate = NewGate() };
        await stack.ExecuteAsync(edit);
        using var cts = new CancellationTokenSource();
        var pending = stack.UndoAsync(cts.Token);
        Assert.Contains("a:undo-start", journal.Entries);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);

        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.Equal(1, edit.Value);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Faulted_tasks_are_not_recorded()
    {
        var stack = new CommandStack();
        Assert.Throws<InvalidOperationException>(() => stack.ExecuteAsync(new FaultCommand()));
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);

        await stack.ExecuteAsync(new UndoFault());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await stack.UndoAsync());
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Two_async_commands_undo_and_redo_in_history_order()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new AsyncEdit(journal, "a");
        var second = new AsyncEdit(journal, "b");
        await stack.ExecuteAsync(first);
        await stack.ExecuteAsync(second);
        await stack.UndoAsync();
        await stack.UndoAsync();
        Assert.Equal(0, first.Value);
        Assert.Equal(0, second.Value);
        await stack.RedoAsync();
        await stack.RedoAsync();
        Assert.Equal(1, first.Value);
        Assert.Equal(1, second.Value);
        Assert.Equal(
            new[]
            {
                "a:do-start", "a:do-end",
                "b:do-start", "b:do-end",
                "b:undo-start", "b:undo-end",
                "a:undo-start", "a:undo-end",
                "a:redo-start", "a:redo-end",
                "b:redo-start", "b:redo-end",
            },
            journal.Entries);
    }

    private static TaskCompletionSource<bool> NewGate()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task WaitWithoutCapturing(Task task)
    {
        await task.ConfigureAwait(false);
    }

    private sealed class ThreadProbe : ISyncCommand
    {
        private readonly Journal _journal;
        private readonly int _callerThread;

        public ThreadProbe(Journal journal, int callerThread)
        {
            _journal = journal;
            _callerThread = callerThread;
        }

        public void Do()
        {
            Assert.Equal(_callerThread, Environment.CurrentManagedThreadId);
            _journal.Add("probe:do");
        }

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }

    private sealed class UndoFault : IAsyncCommand
    {
        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return default;
        }

        public ValueTask UndoAsync(CancellationToken cancellationToken)
        {
            return ValueTask.FromException(new InvalidOperationException("undo failed"));
        }

        public ValueTask RedoAsync(CancellationToken cancellationToken)
        {
            return ValueTask.FromException(new InvalidOperationException("redo failed"));
        }
    }
}
