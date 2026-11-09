namespace UniversalCommandStack.Tests;

public sealed class EventTests
{
    [Fact]
    public void Executing_handler_exception_skips_the_command_and_releases_the_gate()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        var calls = 0;
        stack.CommandExecuting += (_, _) => throw new InvalidOperationException("handler");
        stack.CommandExecuting += (_, _) => calls++;

        var error = Assert.Throws<InvalidOperationException>(() => stack.Execute(edit));

        Assert.Equal("handler", error.Message);
        Assert.Empty(journal.Entries);
        Assert.Equal(0, calls);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Executed_handler_exception_keeps_the_history_entry()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        stack.CommandExecuted += (_, args) =>
        {
            if (args.Operation != CommandOperation.Execute)
            {
                return;
            }

            Assert.Same(edit, args.Command);
            throw new InvalidOperationException("after");
        };

        Assert.Throws<InvalidOperationException>(() => stack.Execute(edit));

        Assert.Equal(1, edit.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
        stack.Undo();
        Assert.Equal(0, edit.Value);
    }

    [Fact]
    public void Handlers_run_in_subscription_order_and_see_the_same_instance()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        var order = new List<int>();
        stack.CommandExecuting += (_, args) =>
        {
            Assert.Same(edit, args.Command);
            order.Add(1);
        };
        stack.CommandExecuting += (_, _) => order.Add(2);
        stack.CommandExecuted += (_, _) => order.Add(3);

        stack.Execute(edit);

        Assert.Equal(new[] { 1, 2, 3 }, order);
    }

    [Fact]
    public void Executing_handler_cannot_reenter()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var nested = new SyncEdit(journal, "nested");
        stack.CommandExecuting += (_, _) => stack.Execute(nested);

        Assert.Throws<CommandStackBusyException>(() => stack.Execute(new SyncEdit(journal, "event")));

        Assert.Equal(0, nested.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Command_body_cannot_reenter()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var nested = new SyncEdit(journal, "nested");

        Assert.Throws<CommandStackBusyException>(() => stack.Execute(new Reentrant(stack, nested)));

        Assert.Equal(0, nested.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Executed_handler_cannot_start_another_command()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var edit = new SyncEdit(journal, "a");
        var nested = new SyncEdit(journal, "nested");
        stack.CommandExecuted += (_, _) => stack.Execute(nested);

        Assert.Throws<CommandStackBusyException>(() => stack.Execute(edit));

        Assert.Equal(1, edit.Value);
        Assert.Equal(0, nested.Value);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    [Fact]
    public void Command_body_that_catches_busy_still_commits_when_do_returns()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var nested = new SyncEdit(journal, "nested");
        var edit = new CatchingReentrant(stack, nested, journal);

        stack.Execute(edit);

        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, nested.Value);
        Assert.Contains("body:caught", journal.Entries);
        Assert.False(stack.IsBusy);
    }

    private sealed class Reentrant : ISyncCommand
    {
        private readonly CommandStack _stack;
        private readonly SyncEdit _nested;

        public Reentrant(CommandStack stack, SyncEdit nested)
        {
            _stack = stack;
            _nested = nested;
        }

        public void Do()
        {
            _stack.Execute(_nested);
        }

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }

    private sealed class CatchingReentrant : ISyncCommand
    {
        private readonly CommandStack _stack;
        private readonly SyncEdit _nested;
        private readonly Journal _journal;

        public CatchingReentrant(CommandStack stack, SyncEdit nested, Journal journal)
        {
            _stack = stack;
            _nested = nested;
            _journal = journal;
        }

        public void Do()
        {
            try
            {
                _stack.Execute(_nested);
            }
            catch (CommandStackBusyException)
            {
                _journal.Add("body:caught");
            }
        }

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }
}
