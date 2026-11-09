namespace UniversalCommandStack.Tests;

public sealed class ConcurrencyTests
{
    [Fact(Timeout = 5000)]
    public async Task Contenders_are_rejected_until_the_async_command_finishes()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var gate = NewGate();
        var pending = stack.ExecuteAsync(new GateCommand(gate));
        Assert.False(pending.IsCompleted);
        Assert.True(stack.IsBusy);

        var attempts = Enumerable.Range(0, 4).Select(index => Task.Run(() =>
        {
            try
            {
                if (index % 2 == 0)
                {
                    stack.Execute(new SyncEdit(journal, "sync" + index));
                }
                else
                {
                    stack.ExecuteAsync(new InlineAsyncEdit(journal, "async" + index));
                }

                return (Exception?)null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        })).ToArray();

        var errors = await Task.WhenAll(attempts);
        Assert.All(errors, error => Assert.IsType<CommandStackBusyException>(error));
        Assert.Empty(journal.Entries);
        Assert.Equal(0, stack.UndoCount);

        gate.SetResult(true);
        await pending;
        Assert.False(stack.IsBusy);
        Assert.Equal(1, stack.UndoCount);
        Assert.False(stack.CanRedo);
    }

    [Fact(Timeout = 5000)]
    public async Task Undo_clear_and_redo_from_another_thread_are_rejected_while_busy()
    {
        var stack = new CommandStack();
        stack.Execute(new SyncEdit(new Journal(), "prior"));
        stack.Undo();
        var gate = NewGate();
        var pending = stack.ExecuteAsync(new GateCommand(gate));

        var undo = Task.Run(() => Catch(() => stack.Undo()));
        var redo = Task.Run(() => Catch(() => stack.Redo()));
        var clear = Task.Run(() => Catch(stack.Clear));
        var undoAsync = Task.Run(() => Catch(() => stack.UndoAsync()));

        Assert.IsType<CommandStackBusyException>(await undo);
        Assert.IsType<CommandStackBusyException>(await redo);
        Assert.IsType<CommandStackBusyException>(await clear);
        Assert.IsType<CommandStackBusyException>(await undoAsync);

        gate.SetResult(true);
        await pending;
        Assert.False(stack.IsBusy);
        Assert.Equal(1, stack.UndoCount);
        Assert.Equal(0, stack.RedoCount);
    }

    [Fact(Timeout = 5000)]
    public async Task Command_that_reenters_after_an_await_is_rejected_and_not_recorded()
    {
        var journal = new Journal();
        var stack = new CommandStack();
        var gate = NewGate();
        var nested = new SyncEdit(journal, "nested");
        var pending = stack.ExecuteAsync(new ReenterAfter(stack, nested, gate));
        Assert.False(pending.IsCompleted);

        gate.SetResult(true);
        await Assert.ThrowsAsync<CommandStackBusyException>(async () => await pending);

        Assert.Equal(0, nested.Value);
        Assert.Equal(0, stack.UndoCount);
        Assert.False(stack.IsBusy);
    }

    private static TaskCompletionSource<bool> NewGate()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static Exception? Catch(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private sealed class ReenterAfter : IAsyncCommand
    {
        private readonly CommandStack _stack;
        private readonly SyncEdit _nested;
        private readonly TaskCompletionSource<bool> _gate;

        public ReenterAfter(CommandStack stack, SyncEdit nested, TaskCompletionSource<bool> gate)
        {
            _stack = stack;
            _nested = nested;
            _gate = gate;
        }

        public async ValueTask DoAsync(CancellationToken cancellationToken)
        {
            await _gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            _stack.Execute(_nested);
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
}
