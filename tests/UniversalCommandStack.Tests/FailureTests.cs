namespace UniversalCommandStack.Tests;

public sealed class FailureTests
{
    [Fact]
    public void Failed_sync_do_does_not_record_history()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a") { DoError = new InvalidOperationException("do") };
        Watch.Events(stack, journal, Watch.Name);

        Assert.Throws<InvalidOperationException>(() => stack.Execute(edit));

        Assert.Equal(0, edit.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
        Assert.DoesNotContain(journal.Entries, entry => entry.StartsWith("executed:", StringComparison.Ordinal));
    }

    [Fact]
    public void Failed_undo_leaves_the_command_on_the_undo_stack()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        stack.Execute(edit);
        edit.UndoError = new InvalidOperationException("undo");

        Assert.Throws<InvalidOperationException>(() => stack.Undo());

        Assert.Equal(1, edit.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
        Assert.False(stack.IsBusy);
        Assert.DoesNotContain("a:redo", journal.Entries);
    }

    [Fact]
    public void Failed_redo_leaves_the_command_on_the_redo_stack()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        stack.Execute(edit);
        stack.Undo();
        edit.RedoError = new InvalidOperationException("redo");

        Assert.Throws<InvalidOperationException>(() => stack.Redo());

        Assert.Equal(0, edit.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(1, stack.RedoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public async Task Failed_async_redo_leaves_the_command_on_the_redo_stack()
    {
        var stack = new CommandStack();
        await stack.ExecuteAsync(new RedoFault());
        await stack.UndoAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await stack.RedoAsync());

        Assert.Equal(0, stack.UndoCount);
        Assert.Equal(1, stack.RedoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Single_command_failure_does_not_call_undo_for_the_caller()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a") { DoError = new InvalidOperationException("do") };

        Assert.Throws<InvalidOperationException>(() => stack.Execute(edit));

        Assert.Equal(new[] { "a:do" }, journal.Entries);
    }

    private sealed class RedoFault : IAsyncCommand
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
            return ValueTask.FromException(new InvalidOperationException("redo failed"));
        }
    }
}
