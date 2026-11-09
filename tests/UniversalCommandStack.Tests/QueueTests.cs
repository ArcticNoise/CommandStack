namespace UniversalCommandStack.Tests;

public sealed class QueueTests
{
    [Fact(Timeout = 5000)]
    public async Task Queued_calls_run_in_fifo_order_after_the_busy_command()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var firstGate = Gate();
        var secondGate = Gate();
        var first = new AsyncEdit(journal, "a") { DoGate = firstGate };
        var second = new AsyncEdit(journal, "b") { DoGate = secondGate };
        var third = new InlineAsyncEdit(journal, "c");

        var pendingFirst = stack.ExecuteAsync(first);
        var pendingSecond = stack.ExecuteAsync(second);
        var pendingThird = stack.ExecuteAsync(third);

        Assert.False(pendingFirst.IsCompleted);
        Assert.False(pendingSecond.IsCompleted);
        Assert.False(pendingThird.IsCompleted);
        Assert.Equal(new[] { "a:do-start" }, journal.Entries);
        Assert.True(stack.IsBusy);

        firstGate.SetResult(true);
        await pendingFirst;
        Assert.Contains("b:do-start", journal.Entries);
        Assert.DoesNotContain("c:do", journal.Entries);
        Assert.True(stack.IsBusy);

        secondGate.SetResult(true);
        await pendingSecond;
        await pendingThird;

        Assert.Equal(
            new[] { "a:do-start", "a:do-end", "b:do-start", "b:do-end", "c:do" },
            journal.Entries);
        Assert.Equal(3, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task Synchronous_calls_still_throw_when_a_queueing_stack_is_busy()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        stack.Execute(new SyncEdit(journal, "prior"));
        stack.Undo();
        var gate = Gate();
        var pending = stack.ExecuteAsync(new GateCommand(gate));
        var rejected = new SyncEdit(journal, "rejected");

        Assert.Throws<CommandStackBusyException>(() => stack.Execute(rejected));
        Assert.Throws<CommandStackBusyException>(() => stack.Undo());
        Assert.Throws<CommandStackBusyException>(() => stack.Redo());
        Assert.Throws<CommandStackBusyException>(stack.Clear);
        Assert.DoesNotContain(journal.Entries, entry => entry.StartsWith("rejected", StringComparison.Ordinal));

        gate.SetResult(true);
        await pending;
        Assert.Equal(0, rejected.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Synchronous_execute_runs_inline_when_a_queueing_stack_is_idle()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var edit = new SyncEdit(journal, "a");

        stack.Execute(edit);

        Assert.Equal(1, edit.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
        Assert.Equal(new[] { "a:do" }, journal.Entries);
    }

    [Fact]
    public async Task Completed_async_execute_stays_inline_when_the_queueing_stack_is_idle()
    {
        var stack = QueuedStack();
        var edit = new InlineAsyncEdit(new Journal(), "a");

        var pending = stack.ExecuteAsync(edit);

        Assert.True(pending.IsCompletedSuccessfully);
        await pending;
        Assert.Equal(1, edit.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task A_queued_command_does_not_run_between_batch_children()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var gate = Gate();
        var batch = new BatchCommand.Builder()
            .AddSync(new SyncEdit(journal, "a"))
            .AddAsync(new AsyncEdit(journal, "b") { DoGate = gate })
            .AddSync(new SyncEdit(journal, "c"))
            .Build();
        var queued = new InlineAsyncEdit(journal, "d");

        var pendingBatch = stack.ExecuteAsync(batch);
        var pendingQueued = stack.ExecuteAsync(queued);
        Assert.Equal(new[] { "a:do", "b:do-start" }, journal.Entries);

        gate.SetResult(true);
        await pendingBatch;
        await pendingQueued;
        Assert.Equal(new[] { "a:do", "b:do-start", "b:do-end", "c:do", "d:do" }, journal.Entries);
        Assert.Equal(2, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task Cancelling_a_queued_call_skips_it_and_runs_the_later_call()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var gate = Gate();
        var first = new AsyncEdit(journal, "a") { DoGate = gate };
        var skipped = new InlineAsyncEdit(journal, "b");
        var later = new InlineAsyncEdit(journal, "c");
        using var cts = new CancellationTokenSource();

        var pendingFirst = stack.ExecuteAsync(first);
        var pendingSkipped = stack.ExecuteAsync(skipped, cts.Token);
        var pendingLater = stack.ExecuteAsync(later);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pendingSkipped);
        Assert.DoesNotContain("b:do", journal.Entries);

        gate.SetResult(true);
        await pendingFirst;
        await pendingLater;
        Assert.Equal(new[] { "a:do-start", "a:do-end", "c:do" }, journal.Entries);
        Assert.Equal(2, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task An_already_cancelled_token_throws_before_the_call_is_queued()
    {
        var stack = QueuedStack();
        var gate = Gate();
        var pending = stack.ExecuteAsync(new GateCommand(gate));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => stack.ExecuteAsync(new InlineAsyncEdit(new Journal(), "b"), cts.Token));
        Assert.True(stack.IsBusy);

        gate.SetResult(true);
        await pending;
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task A_failed_queued_command_faults_only_its_own_call_and_the_queue_continues()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var gate = Gate();
        var first = new AsyncEdit(journal, "a") { DoGate = gate };
        var failed = new AsyncEdit(journal, "b") { DoError = new InvalidOperationException("do b") };
        var later = new InlineAsyncEdit(journal, "c");
        stack.CommandExecuted += (_, args) =>
        {
            if (args.Command == later)
            {
                journal.Add("executed:c");
            }
        };

        var pendingFirst = stack.ExecuteAsync(first);
        var pendingFailed = stack.ExecuteAsync(failed);
        var pendingLater = stack.ExecuteAsync(later);
        gate.SetResult(true);
        await pendingFirst;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await pendingFailed);
        Assert.Equal("do b", error.Message);
        await pendingLater;
        Assert.Equal(2, stack.UndoCount);
        Assert.Contains("executed:c", journal.Entries);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task A_queued_executed_handler_failure_keeps_history_and_the_next_call_runs()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var gate = Gate();
        var first = new GateCommand(gate);
        var second = new InlineAsyncEdit(journal, "b");
        var third = new InlineAsyncEdit(journal, "c");
        stack.CommandExecuted += (_, args) =>
        {
            if (args.Command == second)
            {
                throw new InvalidOperationException("after b");
            }
        };

        var pendingFirst = stack.ExecuteAsync(first);
        var pendingSecond = stack.ExecuteAsync(second);
        var pendingThird = stack.ExecuteAsync(third);
        gate.SetResult(true);
        await pendingFirst;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await pendingSecond);
        await pendingThird;
        Assert.Equal(3, stack.UndoCount);
        Assert.Equal(1, third.Value);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task Queued_undo_and_redo_observe_history_after_earlier_calls_finish()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var original = new SyncEdit(journal, "a");
        stack.Execute(original);
        var undoGate = Gate();
        var pendingUndo = stack.ExecuteAsync(new GateCommand(undoGate));
        var undo = stack.UndoAsync();
        undoGate.SetResult(true);
        await pendingUndo;
        await undo;
        Assert.Equal(1, original.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(1, stack.RedoCount);

        stack.Undo();
        Assert.Equal(0, original.Value);
        var redoGate = Gate();
        var pendingRedo = stack.ExecuteAsync(new GateCommand(redoGate));
        var redo = stack.RedoAsync();
        Assert.False(redo.IsCompleted);
        redoGate.SetResult(true);
        await pendingRedo;
        var redoError = await Assert.ThrowsAsync<CommandStackException>(async () => await redo);

        Assert.Equal(CommandStackExceptionKind.NothingToRedo, redoError.Kind);
        Assert.Equal(0, original.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task An_executed_handler_can_queue_another_command()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var nested = new InlineAsyncEdit(journal, "b");
        ValueTask queued = default;
        var queuedCall = false;
        stack.CommandExecuted += (_, args) =>
        {
            if (args.Operation == CommandOperation.Execute && args.Command is InlineAsyncEdit edit && edit.Name == "a")
            {
                queued = Start(stack, nested);
                queuedCall = true;
            }
        };

        await stack.ExecuteAsync(new InlineAsyncEdit(journal, "a"));
        Assert.True(queuedCall);
        await queued;

        Assert.Equal(new[] { "a:do", "b:do" }, journal.Entries);
        Assert.Equal(2, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task Many_completed_commands_drain_without_losing_a_call()
    {
        var stack = QueuedStack();
        var gate = Gate();
        var pending = stack.ExecuteAsync(new GateCommand(gate));
        var queued = new ValueTask[48];
        var edits = new InlineAsyncEdit[queued.Length];
        for (var index = 0; index < queued.Length; index++)
        {
            edits[index] = new InlineAsyncEdit(new Journal(), "n" + index);
            queued[index] = stack.ExecuteAsync(edits[index]);
        }

        gate.SetResult(true);
        await pending;
        foreach (var item in queued)
        {
            await item;
        }

        Assert.Equal(49, stack.UndoCount);
        Assert.All(edits, edit => Assert.Equal(1, edit.Value));
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task Queued_executes_honor_the_history_limit()
    {
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 1, QueueWhenBusy = true });
        var gate = Gate();
        var held = new AsyncEdit(new Journal(), "held") { DoGate = gate };
        var first = new InlineAsyncEdit(new Journal(), "a");
        var second = new InlineAsyncEdit(new Journal(), "b");

        var pendingHeld = stack.ExecuteAsync(held);
        var pendingFirst = stack.ExecuteAsync(first);
        var pendingSecond = stack.ExecuteAsync(second);
        gate.SetResult(true);
        await pendingHeld;
        await pendingFirst;
        await pendingSecond;

        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(1, held.Value);
        Assert.Equal(1, first.Value);
        await stack.UndoAsync();
        Assert.Equal(0, second.Value);
        Assert.Equal(1, first.Value);
        Assert.False(stack.CanUndo);
    }

    [Fact(Timeout = 5000)]
    public async Task Sync_execute_drains_a_queued_async_command_before_it_returns()
    {
        var stack = QueuedStack();
        using var inside = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var marker = new InlineAsyncEdit(new Journal(), "queued");
        var execute = Task.Run(() => stack.Execute(new BlockingEdit(inside, release)));
        inside.Wait();

        var queued = stack.ExecuteAsync(marker);
        Assert.False(queued.IsCompleted);
        release.Set();
        await execute;

        Assert.Equal(1, marker.Value);
        Assert.True(queued.IsCompletedSuccessfully);
        await queued;
        Assert.Equal(2, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task A_queued_call_with_no_context_does_not_run_on_another_callers_message_loop()
    {
        using var loop = new MessageLoop();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var stack = QueuedStack();
            var gate = Gate();
            ValueTask pendingHeld = default;
            loop.Invoke(() => pendingHeld = stack.ExecuteAsync(new GateCommand(gate)));
            Assert.False(pendingHeld.IsCompleted);

            var marker = new ContextEdit();
            var pendingMarker = stack.ExecuteAsync(marker);
            gate.SetResult(true);
            await pendingHeld;
            await pendingMarker;

            Assert.NotEqual(loop.ThreadId, marker.ThreadId);
            Assert.Null(marker.Context);
            Assert.Equal(2, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task A_queued_call_resumes_on_the_context_captured_when_it_was_queued()
    {
        using var loop = new MessageLoop();
        using var other = new MessageLoop();
        var stack = QueuedStack();
        var gate = Gate();
        ValueTask pendingHeld = default;
        loop.Invoke(() => pendingHeld = stack.ExecuteAsync(new GateCommand(gate)));

        var marker = new ContextEdit();
        ValueTask pendingMarker = default;
        other.Invoke(() => pendingMarker = stack.ExecuteAsync(marker));
        Assert.False(pendingMarker.IsCompleted);

        gate.SetResult(true);
        await pendingHeld;
        await pendingMarker;

        Assert.Equal(other.ThreadId, marker.ThreadId);
        Assert.Same(other, marker.Context);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task An_inline_post_context_runs_the_queued_command_before_the_drain_moves_on()
    {
        var stack = QueuedStack();
        var gate = Gate();
        var pendingHeld = stack.ExecuteAsync(new GateCommand(gate));
        var inline = new InlinePostContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(inline);
        ValueTask pendingMarker;
        try
        {
            pendingMarker = stack.ExecuteAsync(new ContextEdit());
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.False(pendingMarker.IsCompleted);
        gate.SetResult(true);
        await pendingHeld;
        await pendingMarker;

        Assert.True(inline.Posts > 0);
        Assert.Equal(2, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task Cancelling_a_running_queued_command_leaves_history_unchanged()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var outer = Gate();
        var inner = Gate();
        using var cts = new CancellationTokenSource();
        var running = new AsyncEdit(journal, "b") { DoGate = inner };

        var pendingOuter = stack.ExecuteAsync(new GateCommand(outer));
        var pendingRunning = stack.ExecuteAsync(running, cts.Token);
        outer.SetResult(true);
        await pendingOuter;
        Assert.Contains("b:do-start", journal.Entries);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pendingRunning);
        Assert.Equal(1, stack.UndoCount);
        Assert.DoesNotContain("b:do-end", journal.Entries);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Idle_undo_and_redo_run_inline_and_a_failure_propagates()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var edit = new SyncEdit(journal, "a");
        stack.Execute(edit);

        var undo = stack.UndoAsync();
        Assert.True(undo.IsCompletedSuccessfully);
        await undo;
        var redo = stack.RedoAsync();
        Assert.True(redo.IsCompletedSuccessfully);
        await redo;
        Assert.Equal(1, edit.Value);

        var failed = new AsyncEdit(journal, "b") { DoError = new InvalidOperationException("do b") };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await stack.ExecuteAsync(failed));
        Assert.Equal("do b", error.Message);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);

        var empty = await Assert.ThrowsAsync<CommandStackException>(async () => await new CommandStack(new CommandStackOptions { QueueWhenBusy = true }).UndoAsync());
        Assert.Equal(CommandStackExceptionKind.NothingToUndo, empty.Kind);
    }

    [Fact(Timeout = 5000)]
    public async Task Suspended_undo_and_redo_resume_after_the_command()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new AsyncEdit(journal, "a");
        await stack.ExecuteAsync(edit);
        edit.UndoGate = Gate();
        var undo = stack.UndoAsync();
        Assert.False(undo.IsCompleted);
        edit.UndoGate.SetResult(true);
        await undo;

        edit.RedoGate = Gate();
        var redo = stack.RedoAsync();
        Assert.False(redo.IsCompleted);
        edit.RedoGate.SetResult(true);
        await redo;
        Assert.Equal(1, edit.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task A_queued_undo_of_an_empty_stack_faults_and_the_next_call_runs()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var gate = Gate();
        var failing = new AsyncEdit(journal, "a") { DoGate = gate, DoError = new InvalidOperationException("do a") };
        var pending = stack.ExecuteAsync(failing);
        var undo = stack.UndoAsync();
        var later = stack.ExecuteAsync(new InlineAsyncEdit(journal, "c"));

        gate.SetResult(true);
        var executeError = await Assert.ThrowsAsync<InvalidOperationException>(async () => await pending);
        Assert.Equal("do a", executeError.Message);
        var undoError = await Assert.ThrowsAsync<CommandStackException>(async () => await undo);
        Assert.Equal(CommandStackExceptionKind.NothingToUndo, undoError.Kind);
        await later;
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(new[] { "a:do-start", "c:do" }, journal.Entries);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task Cancelling_the_head_middle_and_tail_removes_each_queued_call()
    {
        var journal = new Journal();
        var stack = QueuedStack();
        var gate = Gate();
        var pendingHeld = stack.ExecuteAsync(new GateCommand(gate));
        using var head = new CancellationTokenSource();
        using var middle = new CancellationTokenSource();
        using var tail = new CancellationTokenSource();
        using var only = new CancellationTokenSource();
        var headEdit = new InlineAsyncEdit(journal, "head");
        var middleEdit = new InlineAsyncEdit(journal, "middle");
        var tailEdit = new InlineAsyncEdit(journal, "tail");
        var kept = new InlineAsyncEdit(journal, "kept");

        var pendingHead = stack.ExecuteAsync(headEdit, head.Token);
        var pendingMiddle = stack.ExecuteAsync(middleEdit, middle.Token);
        var pendingTail = stack.ExecuteAsync(tailEdit, tail.Token);
        var pendingKept = stack.ExecuteAsync(kept);
        middle.Cancel();
        tail.Cancel();
        head.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pendingHead);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pendingMiddle);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pendingTail);
        gate.SetResult(true);
        await pendingHeld;
        await pendingKept;
        Assert.Equal(new[] { "kept:do" }, journal.Entries);

        var onlyGate = Gate();
        var pendingOnlyHeld = stack.ExecuteAsync(new GateCommand(onlyGate));
        var pendingOnly = stack.ExecuteAsync(new InlineAsyncEdit(journal, "only"), only.Token);
        only.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pendingOnly);
        onlyGate.SetResult(true);
        await pendingOnlyHeld;
        Assert.DoesNotContain("only:do", journal.Entries);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task Cancelling_a_queued_call_completes_on_the_captured_context()
    {
        using var loop = new MessageLoop();
        var stack = QueuedStack();
        var gate = Gate();
        var pendingHeld = stack.ExecuteAsync(new GateCommand(gate));
        using var cts = new CancellationTokenSource();
        ValueTask pendingQueued = default;
        loop.Invoke(() => pendingQueued = stack.ExecuteAsync(new InlineAsyncEdit(new Journal(), "queued"), cts.Token));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pendingQueued);
        gate.SetResult(true);
        await pendingHeld;
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task A_same_context_queued_command_can_suspend_before_the_drain_continues()
    {
        using var loop = new MessageLoop();
        var stack = QueuedStack();
        var first = Gate();
        var second = Gate();
        ValueTask pendingFirst = default;
        ValueTask pendingSecond = default;
        loop.Invoke(() =>
        {
            pendingFirst = stack.ExecuteAsync(new GateCommand(first));
            pendingSecond = stack.ExecuteAsync(new GateCommand(second));
        });
        Assert.False(pendingSecond.IsCompleted);

        first.SetResult(true);
        await pendingFirst;
        Assert.False(pendingSecond.IsCompleted);
        Assert.True(stack.IsBusy);
        second.SetResult(true);
        await pendingSecond;
        Assert.Equal(2, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task An_inline_post_can_start_a_command_that_still_suspends()
    {
        var stack = QueuedStack();
        var held = Gate();
        var queuedGate = Gate();
        var pendingHeld = stack.ExecuteAsync(new GateCommand(held));
        var inline = new InlinePostContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(inline);
        ValueTask pendingQueued;
        try
        {
            pendingQueued = stack.ExecuteAsync(new GateCommand(queuedGate));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        held.SetResult(true);
        await pendingHeld;
        Assert.False(pendingQueued.IsCompleted);
        Assert.True(stack.IsBusy);
        queuedGate.SetResult(true);
        await pendingQueued;
        Assert.Equal(2, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact(Timeout = 5000)]
    public async Task A_posted_callback_does_not_run_the_next_command_before_do_returns()
    {
        var stack = QueuedStack();
        var hold = Gate();
        var releaseA = Gate();
        var releaseB = Gate();
        var current = 0;
        var max = 0;
        var overlap = new EntryBarrierContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var pendingHold = stack.ExecuteAsync(new GateCommand(hold));
            SynchronizationContext.SetSynchronizationContext(overlap);
            var pendingA = stack.ExecuteAsync(new HoldingWork(releaseA, overlap, () => Enter(ref current, ref max), () => Leave(ref current)));
            var pendingB = stack.ExecuteAsync(new HoldingWork(releaseB, overlap, () => Enter(ref current, ref max), () => Leave(ref current)));
            SynchronizationContext.SetSynchronizationContext(null);

            hold.SetResult(true);
            await overlap.WaitForEntries(1);
            Assert.Equal(1, Volatile.Read(ref current));
            Assert.Equal(1, Volatile.Read(ref max));

            releaseA.SetResult(true);
            await overlap.WaitForEntries(2);
            Assert.Equal(1, Volatile.Read(ref max));
            releaseB.SetResult(true);
            await pendingHold;
            await pendingA;
            await pendingB;
            Assert.Equal(1, max);
            Assert.Equal(0, current);
            Assert.Equal(3, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task A_null_context_completion_during_the_drain_does_not_drop_later_work()
    {
        var hops = 0;
        CommandStack.SetScheduleOffContextForTests((callback, state) =>
        {
            Interlocked.Increment(ref hops);
            callback(state);
        });
        var previous = SynchronizationContext.Current;
        var inline = new InlinePostContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(inline);
            var stack = QueuedStack();
            var hold = Gate();
            var pendingHold = stack.ExecuteAsync(new GateCommand(hold));
            SynchronizationContext.SetSynchronizationContext(null);
            var first = new ContextEdit();
            var second = new ContextEdit();
            var pendingFirst = stack.ExecuteAsync(first);
            var pendingSecond = stack.ExecuteAsync(second);

            hold.SetResult(true);
            await pendingHold;
            await pendingFirst;
            await pendingSecond;

            Assert.Null(first.Context);
            Assert.Null(second.Context);
            Assert.Equal(2, hops);
            Assert.Equal(3, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            CommandStack.SetScheduleOffContextForTests(null);
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact(Timeout = 5000)]
    public async Task A_synchronous_continuation_can_wait_for_the_next_queued_call()
    {
        var stack = QueuedStack();
        var hold = Gate();
        var pendingHold = stack.ExecuteAsync(new GateCommand(hold));
        var first = stack.ExecuteAsync(new InlineAsyncEdit(new Journal(), "first"));
        var second = stack.ExecuteAsync(new InlineAsyncEdit(new Journal(), "second"));
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuation = first.AsTask().ContinueWith(
            task =>
            {
                try
                {
                    task.GetAwaiter().GetResult();
                    second.AsTask().GetAwaiter().GetResult();
                    done.TrySetResult(true);
                }
                catch (Exception exception)
                {
                    done.TrySetException(exception);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        hold.SetResult(true);
        await pendingHold;
        Assert.True(await done.Task);
        await second;
        Assert.False(stack.IsBusy);
        Assert.Equal(3, stack.UndoCount);
        GC.KeepAlive(continuation);
    }

    [Fact]
    public void An_invalid_batch_step_throws_and_does_not_redo()
    {
        var recorder = new StepRecorder();

        var syncError = Assert.Throws<ArgumentOutOfRangeException>(() => BatchCommand.InvokeSyncStepForTests(recorder, 7));
        var asyncError = Assert.Throws<ArgumentOutOfRangeException>(() => BatchCommand.InvokeAsyncStepForTests(recorder, 7));

        Assert.Equal("step", syncError.ParamName);
        Assert.Equal("step", asyncError.ParamName);
        Assert.Equal(0, recorder.RedoCalls);
        Assert.Equal(0, recorder.RedoAsyncCalls);
    }

    [Fact]
    public void A_late_cancel_leaves_the_stack_idle()
    {
        var stack = CommandStack.IgnoreLateCancelForTests();

        Assert.False(stack.IsBusy);
        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
    }

    [Fact(Timeout = 5000)]
    public async Task A_throwing_post_faults_that_call_and_later_calls_still_run()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var journal = new Journal();
            var stack = QueuedStack();
            var hold = Gate();
            var pendingHold = stack.ExecuteAsync(new GateCommand(hold));
            var throwing = new ThrowingPostContext();
            SynchronizationContext.SetSynchronizationContext(throwing);
            var pendingThrown = stack.ExecuteAsync(new InlineAsyncEdit(journal, "thrown"));
            SynchronizationContext.SetSynchronizationContext(null);
            var pendingLater = stack.ExecuteAsync(new InlineAsyncEdit(journal, "later"));

            hold.SetResult(true);
            await pendingHold;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await pendingThrown);
            await pendingLater;

            Assert.Equal("post failed", error.Message);
            Assert.Equal(new[] { "later:do" }, journal.Entries);
            Assert.Equal(2, stack.UndoCount);
            Assert.False(stack.IsBusy);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task A_completed_queued_command_can_be_collected_while_its_source_lives()
    {
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 1, QueueWhenBusy = true });
        var source = new CancellationTokenSource();
        var weak = await QueueDroppedCommand(stack, source);

        Collect();
        Assert.False(weak.IsAlive);
        GC.KeepAlive(source);
        GC.KeepAlive(stack);
    }

    private static async Task<WeakReference> QueueDroppedCommand(CommandStack stack, CancellationTokenSource source)
    {
        var hold = Gate();
        var pendingHold = stack.ExecuteAsync(new GateCommand(hold));
        var dropped = new InlineAsyncEdit(new Journal(), "dropped");
        var weak = new WeakReference(dropped);
        var pendingDropped = stack.ExecuteAsync(dropped, source.Token);
        var pendingKept = stack.ExecuteAsync(new InlineAsyncEdit(new Journal(), "kept"));
        dropped = null;
        hold.SetResult(true);
        await pendingHold;
        await pendingDropped;
        await pendingKept;
        return weak;
    }

    private static void Collect()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static void Enter(ref int current, ref int max)
    {
        var now = Interlocked.Increment(ref current);
        int seen;
        do
        {
            seen = Volatile.Read(ref max);
            if (now <= seen)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref max, now, seen) != seen);
    }

    private static void Leave(ref int current)
    {
        Interlocked.Decrement(ref current);
    }

    private static ValueTask Start(CommandStack stack, IAsyncCommand command)
    {
        return stack.ExecuteAsync(command);
    }

    private static CommandStack QueuedStack()
    {
        return new CommandStack(new CommandStackOptions { QueueWhenBusy = true });
    }

    private static TaskCompletionSource<bool> Gate()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class BlockingEdit : ISyncCommand
    {
        private readonly ManualResetEventSlim _inside;
        private readonly ManualResetEventSlim _release;

        public BlockingEdit(ManualResetEventSlim inside, ManualResetEventSlim release)
        {
            _inside = inside;
            _release = release;
        }

        public void Do()
        {
            _inside.Set();
            _release.Wait();
        }

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }

    private sealed class ContextEdit : IAsyncCommand
    {
        public int ThreadId { get; private set; }

        public SynchronizationContext? Context { get; private set; }

        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThreadId = Environment.CurrentManagedThreadId;
            Context = SynchronizationContext.Current;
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

    private sealed class HoldingWork : IAsyncCommand
    {
        private readonly TaskCompletionSource<bool> _gate;
        private readonly EntryBarrierContext _barrier;
        private readonly Action _enter;
        private readonly Action _leave;

        public HoldingWork(TaskCompletionSource<bool> gate, EntryBarrierContext barrier, Action enter, Action leave)
        {
            _gate = gate;
            _barrier = barrier;
            _enter = enter;
            _leave = leave;
        }

        public async ValueTask DoAsync(CancellationToken cancellationToken)
        {
            _enter();
            _barrier.Entered();
            try
            {
                await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
            }
            finally
            {
                _leave();
            }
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

    private sealed class EntryBarrierContext : SynchronizationContext
    {
        private readonly object _lock = new();
        private int _entered;
        private TaskCompletionSource<int> _wait = NewWait();

        public void Entered()
        {
            TaskCompletionSource<int> wait;
            int count;
            lock (_lock)
            {
                count = ++_entered;
                wait = _wait;
                _wait = NewWait();
            }

            wait.TrySetResult(count);
        }

        public async Task WaitForEntries(int count)
        {
            while (true)
            {
                Task<int> task;
                lock (_lock)
                {
                    if (_entered >= count)
                    {
                        return;
                    }

                    task = _wait.Task;
                }

                var seen = await task;
                if (seen >= count)
                {
                    return;
                }
            }
        }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            int seen;
            lock (_lock)
            {
                seen = _entered;
            }

            var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    SetSynchronizationContext(this);
                    callback(state);
                }
                finally
                {
                    finished.TrySetResult(true);
                }
            })
            {
                IsBackground = true,
                Name = "queued-post",
            };
            thread.Start();
            WaitForEntryOrFinish(seen, finished.Task);
        }

        private void WaitForEntryOrFinish(int seen, Task finished)
        {
            while (true)
            {
                Task<int> enteredTask;
                lock (_lock)
                {
                    if (_entered > seen || finished.IsCompleted)
                    {
                        return;
                    }

                    enteredTask = _wait.Task;
                }

                Task.WhenAny(enteredTask, finished).GetAwaiter().GetResult();
            }
        }

        private static TaskCompletionSource<int> NewWait()
        {
            return new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class StepRecorder : ISyncCommand, IAsyncCommand
    {
        public int RedoCalls { get; private set; }

        public int RedoAsyncCalls { get; private set; }

        public void Do()
        {
        }

        public void Undo()
        {
        }

        public void Redo()
        {
            RedoCalls++;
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
            cancellationToken.ThrowIfCancellationRequested();
            RedoAsyncCalls++;
            return default;
        }
    }

    private sealed class ThrowingPostContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            throw new InvalidOperationException("post failed");
        }
    }

    private sealed class InlinePostContext : SynchronizationContext
    {
        public int Posts { get; private set; }

        public override void Post(SendOrPostCallback callback, object? state)
        {
            Posts++;
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                callback(state);
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }
}
