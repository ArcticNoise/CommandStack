namespace UniversalCommandStack.Tests;

public sealed class BatchTests
{
    [Fact]
    public void Sync_batch_is_one_entry_and_undo_reverses_child_order()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new SyncEdit(journal, "a");
        var second = new SyncEdit(journal, "b");
        var batch = new BatchCommand.Builder().AddSync(first).AddSync(second).Build();
        Watch.Events(stack, journal, Watch.Name);

        stack.Execute(batch);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(1, first.Value);
        Assert.Equal(1, second.Value);

        stack.Undo();
        Assert.Equal(0, first.Value);
        Assert.Equal(0, second.Value);
        stack.Redo();
        Assert.Equal(1, first.Value);
        Assert.Equal(1, second.Value);
        Assert.Equal(
            new[]
            {
                "executing:Execute:batch",
                "a:do",
                "b:do",
                "executed:Execute:batch",
                "executing:Undo:batch",
                "b:undo",
                "a:undo",
                "executed:Undo:batch",
                "executing:Redo:batch",
                "a:redo",
                "b:redo",
                "executed:Redo:batch",
            },
            journal.Entries);
    }

    [Fact]
    public async Task Mixed_batch_runs_children_in_order_and_blocks_the_later_sibling()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new SyncEdit(journal, "a");
        var second = new AsyncEdit(journal, "b") { DoGate = NewGate() };
        var third = new SyncEdit(journal, "c");
        var batch = new BatchCommand.Builder()
            .AddSync(first)
            .AddAsync(second)
            .AddSync(third)
            .Build();
        Assert.True(batch.IsAsynchronous);

        var pending = stack.ExecuteAsync(batch);
        Assert.False(pending.IsCompleted);
        Assert.Equal(new[] { "a:do", "b:do-start" }, journal.Entries);
        Assert.Equal(0, third.Value);
        Assert.Throws<CommandStackBusyException>(() => stack.Undo());

        second.DoGate!.SetResult(true);
        await pending;
        Assert.Equal(1, first.Value);
        Assert.Equal(1, second.Value);
        Assert.Equal(1, third.Value);
        Assert.Equal(1, stack.UndoCount);

        await stack.UndoAsync();
        await stack.RedoAsync();
        Assert.Equal(
            new[]
            {
                "a:do",
                "b:do-start",
                "b:do-end",
                "c:do",
                "c:undo",
                "b:undo-start",
                "b:undo-end",
                "a:undo",
                "a:redo",
                "b:redo-start",
                "b:redo-end",
                "c:redo",
            },
            journal.Entries);
    }

    [Fact]
    public async Task Nested_batches_keep_forward_do_reverse_undo_and_forward_redo()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var a = new SyncEdit(journal, "a");
        var b = new SyncEdit(journal, "b");
        var c = new InlineAsyncEdit(journal, "c");
        var d = new SyncEdit(journal, "d");
        var inner = new BatchCommand.Builder().AddSync(b).AddSync(new SyncEdit(journal, "b2")).Build();
        var middle = new BatchCommand.Builder().AddSync(inner).AddAsync(c).Build();
        var outer = new BatchCommand.Builder().AddSync(a).AddAsync(middle).AddSync(d).Build();

        await stack.ExecuteAsync(outer);
        Assert.Equal(1, stack.UndoCount);
        await stack.UndoAsync();
        await stack.RedoAsync();

        Assert.Equal(
            new[]
            {
                "a:do",
                "b:do",
                "b2:do",
                "c:do",
                "d:do",
                "d:undo",
                "c:undo",
                "b2:undo",
                "b:undo",
                "a:undo",
                "a:redo",
                "b:redo",
                "b2:redo",
                "c:redo",
                "d:redo",
            },
            journal.Entries);
    }

    [Fact]
    public async Task Sync_batch_undo_and_redo_async_finish_inline()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var batch = new BatchCommand.Builder()
            .AddSync(new SyncEdit(journal, "a"))
            .AddSync(new SyncEdit(journal, "b"))
            .Build();
        stack.Execute(batch);

        var undo = stack.UndoAsync();
        Assert.True(undo.IsCompletedSuccessfully);
        await undo;
        var redo = stack.RedoAsync();
        Assert.True(redo.IsCompletedSuccessfully);
        await redo;

        Assert.Equal(new[] { "a:do", "b:do", "b:undo", "a:undo", "a:redo", "b:redo" }, journal.Entries);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Async_batch_do_reports_compensation_failure()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new AsyncEdit(journal, "a") { UndoError = new InvalidOperationException("undo a") };
        var second = new AsyncEdit(journal, "b") { DoError = new InvalidOperationException("do b") };
        var batch = new BatchCommand.Builder().AddAsync(first).AddAsync(second).Build();

        var error = await Assert.ThrowsAsync<BatchCompensationException>(async () => await stack.ExecuteAsync(batch));

        Assert.Equal("do b", error.InnerException!.Message);
        Assert.Equal("undo a", Assert.Single(error.CompensationExceptions).Message);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Async_batch_undo_restores_children_when_a_later_undo_fails()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new AsyncEdit(journal, "a") { UndoError = new InvalidOperationException("undo a") };
        var second = new AsyncEdit(journal, "b");
        var batch = new BatchCommand.Builder().AddAsync(first).AddAsync(second).Build();
        await stack.ExecuteAsync(batch);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await stack.UndoAsync());

        Assert.Equal(1, first.Value);
        Assert.Equal(1, second.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.Contains("b:redo-end", journal.Entries);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Async_batch_undo_reports_compensation_failure()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new AsyncEdit(journal, "a") { UndoError = new InvalidOperationException("undo a") };
        var second = new AsyncEdit(journal, "b") { RedoError = new InvalidOperationException("redo b") };
        var batch = new BatchCommand.Builder().AddAsync(first).AddAsync(second).Build();
        await stack.ExecuteAsync(batch);

        var error = await Assert.ThrowsAsync<BatchCompensationException>(async () => await stack.UndoAsync());

        Assert.Equal("undo a", error.InnerException!.Message);
        Assert.Equal("redo b", Assert.Single(error.CompensationExceptions).Message);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Sync_only_batch_added_as_async_runs_inline_inside_the_outer_batch()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var inner = new BatchCommand.Builder()
            .AddSync(new SyncEdit(journal, "a"))
            .AddSync(new SyncEdit(journal, "b"))
            .Build();
        Assert.False(inner.IsAsynchronous);
        var outer = new BatchCommand.Builder()
            .AddAsync(inner)
            .AddSync(new SyncEdit(journal, "c"))
            .Build();

        var task = stack.ExecuteAsync(outer);
        Assert.True(task.IsCompletedSuccessfully);
        await task;
        var undo = stack.UndoAsync();
        Assert.True(undo.IsCompletedSuccessfully);
        await undo;
        var redo = stack.RedoAsync();
        Assert.True(redo.IsCompletedSuccessfully);
        await redo;
        Assert.Equal(
            new[] { "a:do", "b:do", "c:do", "c:undo", "b:undo", "a:undo", "a:redo", "b:redo", "c:redo" },
            journal.Entries);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Sync_execute_of_an_async_batch_records_nothing()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var child = new InlineAsyncEdit(journal, "a");
        var batch = new BatchCommand.Builder().AddAsync(child).Build();
        Watch.Events(stack, journal, Watch.Name);

        var error = Assert.Throws<CommandStackException>(() => stack.Execute(batch));

        Assert.Equal(CommandStackExceptionKind.SynchronousOperationRequiresAsync, error.Kind);
        Assert.Equal(new[] { "executing:Execute:batch" }, journal.Entries);
        Assert.Equal(0, child.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Failed_child_rolls_back_completed_siblings()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new SyncEdit(journal, "a");
        var second = new SyncEdit(journal, "b") { DoError = new InvalidOperationException("do b") };
        var batch = new BatchCommand.Builder().AddSync(first).AddSync(second).Build();

        Assert.Throws<InvalidOperationException>(() => stack.Execute(batch));

        Assert.Equal(0, first.Value);
        Assert.Equal(0, second.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
        Assert.Equal(new[] { "a:do", "b:do", "a:undo" }, journal.Entries);
    }

    [Fact]
    public void Failed_batch_undo_restores_children_and_stays_undoable()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new SyncEdit(journal, "a") { UndoError = new InvalidOperationException("undo a") };
        var second = new SyncEdit(journal, "b");
        var batch = new BatchCommand.Builder().AddSync(first).AddSync(second).Build();
        stack.Execute(batch);

        Assert.Throws<InvalidOperationException>(() => stack.Undo());

        Assert.Equal(1, first.Value);
        Assert.Equal(1, second.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.False(stack.IsBusy);
        Assert.Contains("b:redo", journal.Entries);
    }

    [Fact]
    public void Failed_batch_redo_restores_children_and_stays_redoable()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new SyncEdit(journal, "a");
        var second = new SyncEdit(journal, "b") { RedoError = new InvalidOperationException("redo b") };
        var batch = new BatchCommand.Builder().AddSync(first).AddSync(second).Build();
        stack.Execute(batch);
        stack.Undo();

        Assert.Throws<InvalidOperationException>(() => stack.Redo());

        Assert.Equal(0, first.Value);
        Assert.Equal(0, second.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(1, stack.RedoCount);
        Assert.False(stack.IsBusy);
        Assert.Contains("a:undo", journal.Entries);
    }

    [Fact]
    public void Compensation_failure_is_reported_and_history_stays_unchanged()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new SyncEdit(journal, "a") { UndoError = new InvalidOperationException("undo a") };
        var second = new SyncEdit(journal, "b") { DoError = new InvalidOperationException("do b") };
        var batch = new BatchCommand.Builder().AddSync(first).AddSync(second).Build();

        var error = Assert.Throws<BatchCompensationException>(() => stack.Execute(batch));

        Assert.IsType<InvalidOperationException>(error.InnerException);
        Assert.Equal("do b", error.InnerException.Message);
        var compensation = Assert.Single(error.CompensationExceptions);
        Assert.Equal("undo a", compensation.Message);
        Assert.Equal(1, first.Value);
        Assert.Equal(0, second.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Cancelling_a_mixed_batch_rolls_back_finished_children_with_a_fresh_token()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new AsyncEdit(journal, "a");
        var second = new AsyncEdit(journal, "b") { DoGate = NewGate() };
        var batch = new BatchCommand.Builder().AddAsync(first).AddAsync(second).Build();
        using var cts = new CancellationTokenSource();

        var pending = stack.ExecuteAsync(batch, cts.Token);
        Assert.Contains("b:do-start", journal.Entries);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);

        Assert.Equal(new[] { false }, first.UndoTokenCanBeCanceled);
        Assert.Equal(0, first.Value);
        Assert.Equal(0, second.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Child_reentrancy_rolls_back_the_prefix_and_does_not_record_the_batch()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new SyncEdit(journal, "a");
        var batch = new BatchCommand.Builder()
            .AddSync(first)
            .AddSync(new BodyReentrant(stack))
            .Build();

        Assert.Throws<CommandStackBusyException>(() => stack.Execute(batch));

        Assert.Equal(0, first.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
        Assert.Equal(new[] { "a:do", "a:undo" }, journal.Entries);
    }

    [Fact]
    public void Builder_rejects_an_empty_batch_a_null_child_and_an_async_batch_added_as_sync()
    {
        var builder = new BatchCommand.Builder();
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Throws<ArgumentNullException>(() => builder.AddSync(null!));
        Assert.Throws<ArgumentNullException>(() => builder.AddAsync(null!));

        var asyncBatch = new BatchCommand.Builder().AddAsync(new InlineAsyncEdit(new Journal(), "a")).Build();
        Assert.Throws<ArgumentException>(() => builder.AddSync(asyncBatch));
    }

    [Fact]
    public void Build_copies_children_so_later_adds_do_not_change_the_batch()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var builder = new BatchCommand.Builder();
        builder.AddSync(new SyncEdit(journal, "a"));
        var first = builder.Build();
        builder.AddSync(new SyncEdit(journal, "b"));
        var second = builder.Build();

        stack.Execute(first);
        Assert.Equal(new[] { "a:do" }, journal.Entries);
        stack.Undo();
        stack.Execute(second);
        Assert.Equal(new[] { "a:do", "a:undo", "a:do", "b:do" }, journal.Entries);
    }

    private static TaskCompletionSource<bool> NewGate()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BodyReentrant : ISyncCommand
    {
        private readonly CommandStack _stack;

        public BodyReentrant(CommandStack stack)
        {
            _stack = stack;
        }

        public void Do()
        {
            _stack.Execute(new SyncEdit(new Journal(), "nested"));
        }

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }
}
