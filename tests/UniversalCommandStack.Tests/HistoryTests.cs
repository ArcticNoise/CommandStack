namespace UniversalCommandStack.Tests;

public sealed class HistoryTests
{
    [Fact]
    public void Sync_do_undo_redo_restores_the_value_and_calls_redo()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        Watch.Events(stack, journal, Watch.Name);

        stack.Execute(edit);
        Assert.Equal(1, edit.Value);
        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.Equal(1, stack.UndoCount);

        stack.Undo();
        Assert.Equal(0, edit.Value);
        Assert.False(stack.CanUndo);
        Assert.True(stack.CanRedo);

        stack.Redo();
        Assert.Equal(1, edit.Value);
        Assert.True(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.Equal(
            new[]
            {
                "executing:Execute:a",
                "a:do",
                "executed:Execute:a",
                "executing:Undo:a",
                "a:undo",
                "executed:Undo:a",
                "executing:Redo:a",
                "a:redo",
                "executed:Redo:a",
            },
            journal.Entries);
    }

    [Fact]
    public void Empty_history_rejects_undo_and_redo()
    {
        var stack = new CommandStack();

        var undo = Assert.Throws<CommandStackException>(() => stack.Undo());
        var redo = Assert.Throws<CommandStackException>(() => stack.Redo());
        var undoAsync = Assert.Throws<CommandStackException>(() => stack.UndoAsync());
        var redoAsync = Assert.Throws<CommandStackException>(() => stack.RedoAsync());

        Assert.Equal(CommandStackExceptionKind.NothingToUndo, undo.Kind);
        Assert.Equal(CommandStackExceptionKind.NothingToRedo, redo.Kind);
        Assert.Equal(CommandStackExceptionKind.NothingToUndo, undoAsync.Kind);
        Assert.Equal(CommandStackExceptionKind.NothingToRedo, redoAsync.Kind);
        Assert.False(stack.CanUndo);
        Assert.False(stack.CanRedo);
        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Execute_after_undo_drops_the_redo_branch()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var first = new SyncEdit(journal, "a");
        var second = new SyncEdit(journal, "b");
        stack.Execute(first);
        stack.Execute(second);
        stack.Undo();
        stack.Undo();
        Assert.Equal(2, stack.RedoCount);

        stack.Execute(new SyncEdit(journal, "c"));

        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.DoesNotContain("a:redo", journal.Entries);
        Assert.DoesNotContain("b:redo", journal.Entries);
        var redo = Assert.Throws<CommandStackException>(() => stack.Redo());
        Assert.Equal(CommandStackExceptionKind.NothingToRedo, redo.Kind);
    }

    [Fact]
    public void Undo_is_lifo_and_a_fixed_sequence_round_trips()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edits = Enumerable.Range(0, 20).Select(index => new SyncEdit(journal, $"n{index}")).ToArray();
        foreach (var edit in edits)
        {
            stack.Execute(edit);
        }

        Assert.Equal(20, stack.UndoCount);
        for (var index = edits.Length - 1; index >= 0; index--)
        {
            stack.Undo();
            Assert.Equal(0, edits[index].Value);
        }

        Assert.Equal(20, stack.RedoCount);
        foreach (var edit in edits)
        {
            stack.Redo();
            Assert.Equal(1, edit.Value);
        }

        Assert.Equal(0, stack.RedoCount);
        Assert.Equal(20, stack.UndoCount);
    }

    [Fact]
    public void Failed_execute_keeps_the_existing_redo_branch()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var kept = new SyncEdit(journal, "kept");
        stack.Execute(kept);
        stack.Undo();
        var failing = new SyncEdit(journal, "fail")
        {
            DoError = new InvalidOperationException("do"),
        };

        Assert.Throws<InvalidOperationException>(() => stack.Execute(failing));

        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(1, stack.RedoCount);
        Assert.False(stack.IsBusy);
        stack.Redo();
        Assert.Equal(1, kept.Value);
        Assert.DoesNotContain("fail:undo", journal.Entries);
    }

    [Fact]
    public async Task Clear_drops_both_branches_and_rejects_when_busy()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        stack.Execute(new SyncEdit(journal, "a"));
        stack.Undo();
        stack.Clear();
        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);

        var gate = NewGate();
        var pending = stack.ExecuteAsync(new GateCommand(gate));
        Assert.Throws<CommandStackBusyException>(() => stack.Clear());
        gate.SetResult(true);
        await pending;
        stack.Clear();
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Null_commands_are_rejected()
    {
        var stack = new CommandStack();
        Assert.Throws<ArgumentNullException>(() => stack.Execute(null!));
        Assert.Throws<ArgumentNullException>(() => stack.ExecuteAsync(null!));
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Sync_call_on_an_async_entry_does_not_run_the_command()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new InlineAsyncEdit(journal, "a");
        await stack.ExecuteAsync(edit);

        var undo = Assert.Throws<CommandStackException>(() => stack.Undo());
        Assert.DoesNotContain("a:undo", journal.Entries);
        var redoJournal = new Journal();
        var redoEdit = new InlineAsyncEdit(redoJournal, "b");
        var redoStack = new CommandStack();
        await redoStack.ExecuteAsync(redoEdit);
        await redoStack.UndoAsync();
        var redo = Assert.Throws<CommandStackException>(() => redoStack.Redo());

        Assert.Equal(CommandStackExceptionKind.SynchronousOperationRequiresAsync, undo.Kind);
        Assert.Equal(CommandStackExceptionKind.SynchronousOperationRequiresAsync, redo.Kind);
        Assert.DoesNotContain("b:redo", redoJournal.Entries);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(1, redoStack.RedoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void UndoAsync_and_RedoAsync_run_a_sync_entry_inline()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        var context = new RecordingContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            stack.Execute(edit);
            var thread = Environment.CurrentManagedThreadId;
            var undo = stack.UndoAsync();
            Assert.True(undo.IsCompletedSuccessfully);
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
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
    public async Task Both_contracts_follow_the_method_that_was_called()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new BothEdit(journal, "both");

        stack.Execute(edit);
        stack.Undo();
        stack.Redo();
        Assert.Equal(new[] { "both:sync-do", "both:sync-undo", "both:sync-redo" }, journal.Entries);

        journal.Entries.Clear();
        var asyncStack = new CommandStack();
        await asyncStack.ExecuteAsync(edit);
        await asyncStack.UndoAsync();
        await asyncStack.RedoAsync();
        Assert.Equal(new[] { "both:async-do", "both:async-undo", "both:async-redo" }, journal.Entries);
    }

    private static TaskCompletionSource<bool> NewGate()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
