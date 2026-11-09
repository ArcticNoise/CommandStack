namespace UniversalCommandStack.Tests;

public sealed class HistoryLimitTests
{
    [Fact]
    public void Default_stack_keeps_an_unlimited_undo_history()
    {
        var stack = new CommandStack();
        Assert.Null(stack.MaximumHistory);
        Assert.False(stack.QueueWhenBusy);

        for (var index = 0; index < 64; index++)
        {
            stack.Execute(new SyncEdit(new Journal(), "n" + index));
        }

        Assert.Equal(64, stack.UndoCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Maximum_below_one_is_rejected(int maximum)
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            new CommandStack(new CommandStackOptions { MaximumHistory = maximum }));
        Assert.Equal("MaximumHistory", error.ParamName);
    }

    [Fact]
    public void Execute_drops_the_oldest_undo_entry_without_undoing_it()
    {
        var journal = new Journal();
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 2 });
        var first = new SyncEdit(journal, "a");
        var second = new SyncEdit(journal, "b");
        var third = new SyncEdit(journal, "c");
        var executingCount = -1;
        var executedCount = -1;
        var executingBusy = false;
        var executedBusy = false;
        stack.CommandExecuting += (_, _) =>
        {
            executingCount = stack.UndoCount;
            executingBusy = stack.IsBusy;
        };
        stack.CommandExecuted += (_, _) =>
        {
            executedCount = stack.UndoCount;
            executedBusy = stack.IsBusy;
        };

        stack.Execute(first);
        stack.Execute(second);
        stack.Execute(third);

        Assert.Equal(2, executingCount);
        Assert.Equal(2, executedCount);
        Assert.True(executingBusy);
        Assert.True(executedBusy);
        Assert.Equal(2, stack.UndoCount);
        Assert.Equal(1, first.Value);
        Assert.Equal(1, second.Value);
        Assert.Equal(1, third.Value);
        Assert.DoesNotContain("a:undo", journal.Entries);

        stack.Undo();
        stack.Undo();

        Assert.Equal(0, third.Value);
        Assert.Equal(0, second.Value);
        Assert.Equal(1, first.Value);
        Assert.False(stack.CanUndo);
        Assert.Equal(2, stack.RedoCount);
        Assert.DoesNotContain("a:undo", journal.Entries);
    }

    [Fact]
    public void Failed_execute_does_not_trim_or_clear_redo()
    {
        var journal = new Journal();
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 1 });
        var kept = new SyncEdit(journal, "a");
        stack.Execute(kept);
        stack.Undo();
        Assert.Equal(1, stack.RedoCount);

        var failed = new SyncEdit(journal, "b") { DoError = new InvalidOperationException("do") };
        Assert.Throws<InvalidOperationException>(() => stack.Execute(failed));

        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(1, stack.RedoCount);
        Assert.False(stack.IsBusy);
        stack.Redo();
        Assert.Equal(1, kept.Value);
        Assert.Equal(0, failed.Value);
    }

    [Fact]
    public void Undo_and_redo_do_not_drop_entries_and_a_new_execute_trims_after_clearing_redo()
    {
        var journal = new Journal();
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 2 });
        var first = new SyncEdit(journal, "a");
        var second = new SyncEdit(journal, "b");
        var third = new SyncEdit(journal, "c");
        var fourth = new SyncEdit(journal, "d");
        stack.Execute(first);
        stack.Execute(second);
        stack.Undo();
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(1, stack.RedoCount);

        stack.Execute(third);
        Assert.Equal(2, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.Equal(0, second.Value);

        stack.Execute(fourth);
        Assert.Equal(2, stack.UndoCount);
        Assert.Equal(1, first.Value);
        Assert.DoesNotContain("a:undo", journal.Entries);

        stack.Undo();
        stack.Undo();
        Assert.Equal(0, fourth.Value);
        Assert.Equal(0, third.Value);
        Assert.Equal(1, first.Value);
        Assert.False(stack.CanUndo);
    }

    [Fact]
    public async Task Async_execute_trims_to_the_maximum()
    {
        var journal = new Journal();
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 1 });
        var first = new InlineAsyncEdit(journal, "a");
        var second = new InlineAsyncEdit(journal, "b");

        await stack.ExecuteAsync(first);
        await stack.ExecuteAsync(second);

        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(1, first.Value);
        await stack.UndoAsync();
        Assert.Equal(0, second.Value);
        Assert.Equal(1, first.Value);
        Assert.False(stack.CanUndo);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void A_batch_counts_as_one_history_entry()
    {
        var journal = new Journal();
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 1 });
        var first = new BatchCommand.Builder()
            .AddSync(new SyncEdit(journal, "a"))
            .AddSync(new SyncEdit(journal, "b"))
            .Build();
        var second = new BatchCommand.Builder()
            .AddSync(new SyncEdit(journal, "c"))
            .Build();

        stack.Execute(first);
        stack.Execute(second);

        Assert.Equal(1, stack.UndoCount);
        stack.Undo();
        Assert.Equal(new[] { "a:do", "b:do", "c:do", "c:undo" }, journal.Entries);
        Assert.False(stack.CanUndo);
    }

    [Fact]
    public void Clear_drops_a_trimmed_history()
    {
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 1 });
        stack.Execute(new SyncEdit(new Journal(), "a"));
        stack.Execute(new SyncEdit(new Journal(), "b"));
        stack.Undo();

        stack.Clear();

        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.False(stack.IsBusy);
    }
}
