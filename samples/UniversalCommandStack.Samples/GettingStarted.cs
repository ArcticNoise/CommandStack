using UniversalCommandStack;

namespace Samples;

public static class GettingStarted
{
    public static int SyncUndoRedo()
    {
        var stack = new CommandStack();
        var log = new List<string>();
        var value = 0;
        stack.CommandExecuting += (_, args) => log.Add("executing:" + args.Operation);
        stack.CommandExecuted += (_, args) => log.Add("executed:" + args.Operation);
        stack.Execute(new Counter(change => value += change));
        stack.Undo();
        stack.Redo();
        if (value != 1 || log.Count != 6)
        {
            throw new InvalidOperationException("Sync undo/redo did not restore the value and emit six events.");
        }

        return value;
    }

    public static async Task<int> AsyncUndoRedo()
    {
        var stack = new CommandStack();
        var value = 0;
        await stack.ExecuteAsync(new AsyncCounter(change => value += change));
        await stack.UndoAsync();
        await stack.RedoAsync();
        if (value != 1)
        {
            throw new InvalidOperationException("Async undo/redo left the wrong value.");
        }

        return value;
    }

    public static async Task<int> MixedBatch()
    {
        var stack = new CommandStack();
        var value = 0;
        var batch = new BatchCommand.Builder()
            .AddSync(new Counter(change => value += change))
            .AddAsync(new AsyncCounter(change => value += change * 10))
            .AddSync(new Counter(change => value += change * 100))
            .Build();
        await stack.ExecuteAsync(batch);
        if (stack.UndoCount != 1 || value != 111)
        {
            throw new InvalidOperationException("Mixed batch did not apply as one entry.");
        }

        await stack.UndoAsync();
        if (value != 0)
        {
            throw new InvalidOperationException("Mixed batch undo did not reverse the children.");
        }

        await stack.RedoAsync();
        if (value != 111)
        {
            throw new InvalidOperationException("Mixed batch redo did not reapply the children.");
        }

        return value;
    }

    public static async Task<int> NestedBatch()
    {
        var stack = new CommandStack();
        var value = 0;
        var inner = new BatchCommand.Builder()
            .AddSync(new Counter(change => value += change))
            .AddSync(new Counter(change => value += change * 10))
            .Build();
        var outer = new BatchCommand.Builder()
            .AddSync(inner)
            .AddAsync(new AsyncCounter(change => value += change * 100))
            .Build();
        await stack.ExecuteAsync(outer);
        await stack.UndoAsync();
        if (value != 0 || stack.UndoCount != 0 || stack.RedoCount != 1)
        {
            throw new InvalidOperationException("Nested batch undo did not reverse the children as one entry.");
        }

        await stack.RedoAsync();
        if (value != 111)
        {
            throw new InvalidOperationException("Nested batch redo did not reapply the children.");
        }

        return value;
    }

    public static async Task BusyRejection()
    {
        var stack = new CommandStack();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = stack.ExecuteAsync(new WaitingCommand(gate));
        try
        {
            stack.Execute(new Counter(_ => { }));
            throw new InvalidOperationException("A busy stack accepted another command.");
        }
        catch (CommandStackBusyException)
        {
        }

        gate.SetResult(true);
        await pending;
        if (stack.IsBusy || stack.UndoCount != 1)
        {
            throw new InvalidOperationException("The stack did not finish the command that held the gate.");
        }
    }

    public static void FailedExecuteIsNotRecorded()
    {
        var stack = new CommandStack();
        try
        {
            stack.Execute(new Counter(_ => throw new InvalidOperationException("do")));
        }
        catch (InvalidOperationException)
        {
        }

        if (stack.UndoCount != 0 || stack.IsBusy)
        {
            throw new InvalidOperationException("A failed execute changed history or left the stack busy.");
        }
    }

    public static async Task CancelledExecuteIsNotRecorded()
    {
        var stack = new CommandStack();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            await stack.ExecuteAsync(new AsyncCounter(_ => { }), cts.Token);
            throw new InvalidOperationException("A cancelled execute ran.");
        }
        catch (OperationCanceledException)
        {
        }

        if (stack.UndoCount != 0 || stack.IsBusy)
        {
            throw new InvalidOperationException("A cancelled execute changed history or left the stack busy.");
        }
    }

    public static void HistoryLimitDropsTheOldestUndo()
    {
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 2 });
        var value = 0;
        stack.Execute(new Counter(change => value += change));
        stack.Execute(new Counter(change => value += change));
        stack.Execute(new Counter(change => value += change));
        stack.Undo();
        stack.Undo();
        if (value != 1 || stack.UndoCount != 0 || stack.CanUndo)
        {
            throw new InvalidOperationException("The history limit did not drop the oldest undo entry.");
        }
    }

    public static async Task QueueWaitsForTheBusyCommand()
    {
        var stack = new CommandStack(new CommandStackOptions { QueueWhenBusy = true });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var value = 0;
        var pending = stack.ExecuteAsync(new WaitingCommand(gate));
        var queued = stack.ExecuteAsync(new AsyncCounter(change => value += change));
        try
        {
            stack.Execute(new Counter(_ => { }));
            throw new InvalidOperationException("A busy queueing stack accepted a synchronous command.");
        }
        catch (CommandStackBusyException)
        {
        }

        if (queued.IsCompleted || value != 0)
        {
            throw new InvalidOperationException("The queued command ran before the busy command finished.");
        }

        gate.SetResult(true);
        await pending;
        await queued;
        if (value != 1 || stack.UndoCount != 2 || stack.IsBusy)
        {
            throw new InvalidOperationException("The queued command did not run after the busy command.");
        }
    }

    public static void NewExecuteDropsRedo()
    {
        var stack = new CommandStack();
        var value = 0;
        stack.Execute(new Counter(change => value += change));
        stack.Undo();
        stack.Execute(new Counter(change => value += change * 2));
        if (stack.RedoCount != 0 || value != 2 || stack.CanRedo)
        {
            throw new InvalidOperationException("A new execute kept the redo branch.");
        }
    }

    private sealed class Counter : ISyncCommand
    {
        private readonly Action<int> _apply;

        public Counter(Action<int> apply)
        {
            _apply = apply;
        }

        public void Do()
        {
            _apply(1);
        }

        public void Undo()
        {
            _apply(-1);
        }

        public void Redo()
        {
            _apply(1);
        }
    }

    private sealed class AsyncCounter : IAsyncCommand
    {
        private readonly Action<int> _apply;

        public AsyncCounter(Action<int> apply)
        {
            _apply = apply;
        }

        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _apply(1);
            return default;
        }

        public ValueTask UndoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _apply(-1);
            return default;
        }

        public ValueTask RedoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _apply(1);
            return default;
        }
    }

    private sealed class WaitingCommand : IAsyncCommand
    {
        private readonly TaskCompletionSource<bool> _gate;

        public WaitingCommand(TaskCompletionSource<bool> gate)
        {
            _gate = gate;
        }

        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            return new ValueTask(_gate.Task.WaitAsync(cancellationToken));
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
