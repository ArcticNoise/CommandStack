namespace UniversalCommandStack.Tests;

internal sealed class Journal
{
    public List<string> Entries { get; } = new();

    public void Add(string entry)
    {
        Entries.Add(entry);
    }
}

internal sealed class SyncEdit : ISyncCommand
{
    public SyncEdit(Journal journal, string name)
    {
        Journal = journal;
        Name = name;
    }

    public Journal Journal { get; }

    public string Name { get; }

    public int Value { get; private set; }

    public Exception? DoError { get; set; }

    public Exception? UndoError { get; set; }

    public Exception? RedoError { get; set; }

    public void Do()
    {
        Step("do", 1, DoError);
    }

    public void Undo()
    {
        Step("undo", -1, UndoError);
    }

    public void Redo()
    {
        Step("redo", 1, RedoError);
    }

    private void Step(string step, int delta, Exception? error)
    {
        Journal.Add($"{Name}:{step}");
        if (error is not null)
        {
            throw error;
        }

        Value += delta;
    }
}

internal sealed class AsyncEdit : IAsyncCommand
{
    public AsyncEdit(Journal journal, string name)
    {
        Journal = journal;
        Name = name;
    }

    public Journal Journal { get; }

    public string Name { get; }

    public int Value { get; private set; }

    public Exception? DoError { get; set; }

    public Exception? UndoError { get; set; }

    public Exception? RedoError { get; set; }

    public TaskCompletionSource<bool>? DoGate { get; set; }

    public TaskCompletionSource<bool>? UndoGate { get; set; }

    public TaskCompletionSource<bool>? RedoGate { get; set; }

    public List<bool> UndoTokenCanBeCanceled { get; } = new();

    public ValueTask DoAsync(CancellationToken cancellationToken)
    {
        return RunAsync("do", 1, DoError, DoGate, cancellationToken);
    }

    public ValueTask UndoAsync(CancellationToken cancellationToken)
    {
        UndoTokenCanBeCanceled.Add(cancellationToken.CanBeCanceled);
        return RunAsync("undo", -1, UndoError, UndoGate, cancellationToken);
    }

    public ValueTask RedoAsync(CancellationToken cancellationToken)
    {
        return RunAsync("redo", 1, RedoError, RedoGate, cancellationToken);
    }

    private async ValueTask RunAsync(
        string step,
        int delta,
        Exception? error,
        TaskCompletionSource<bool>? gate,
        CancellationToken cancellationToken)
    {
        Journal.Add($"{Name}:{step}-start");
        if (gate is not null)
        {
            await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (error is not null)
        {
            throw error;
        }

        Value += delta;
        Journal.Add($"{Name}:{step}-end");
    }
}

internal sealed class InlineAsyncEdit : IAsyncCommand
{
    public InlineAsyncEdit(Journal journal, string name)
    {
        Journal = journal;
        Name = name;
    }

    public Journal Journal { get; }

    public string Name { get; }

    public int Value { get; private set; }

    public int ThreadId { get; private set; }

    public ValueTask DoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThreadId = Environment.CurrentManagedThreadId;
        Value++;
        Journal.Add($"{Name}:do");
        return default;
    }

    public ValueTask UndoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThreadId = Environment.CurrentManagedThreadId;
        Value--;
        Journal.Add($"{Name}:undo");
        return default;
    }

    public ValueTask RedoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThreadId = Environment.CurrentManagedThreadId;
        Value++;
        Journal.Add($"{Name}:redo");
        return default;
    }
}

internal sealed class BothEdit : ISyncCommand, IAsyncCommand
{
    public BothEdit(Journal journal, string name)
    {
        Journal = journal;
        Name = name;
    }

    public Journal Journal { get; }

    public string Name { get; }

    public void Do()
    {
        Journal.Add($"{Name}:sync-do");
    }

    public void Undo()
    {
        Journal.Add($"{Name}:sync-undo");
    }

    public void Redo()
    {
        Journal.Add($"{Name}:sync-redo");
    }

    public ValueTask DoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Journal.Add($"{Name}:async-do");
        return default;
    }

    public ValueTask UndoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Journal.Add($"{Name}:async-undo");
        return default;
    }

    public ValueTask RedoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Journal.Add($"{Name}:async-redo");
        return default;
    }
}

internal sealed class GateCommand : IAsyncCommand
{
    private readonly TaskCompletionSource<bool> _gate;

    public GateCommand(TaskCompletionSource<bool> gate)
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

internal sealed class FaultCommand : IAsyncCommand
{
    public ValueTask DoAsync(CancellationToken cancellationToken)
    {
        return ValueTask.FromException(new InvalidOperationException("do failed"));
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

internal sealed class RecordingContext : SynchronizationContext
{
    public int Posts;

    public override void Post(SendOrPostCallback d, object? state)
    {
        Interlocked.Increment(ref Posts);
        ThreadPool.QueueUserWorkItem(_ => d(state));
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        Interlocked.Increment(ref Posts);
        d(state);
    }
}

internal static class Watch
{
    public static void Events(CommandStack stack, Journal journal, Func<ICommand, string> name)
    {
        stack.CommandExecuting += (_, args) => journal.Add($"executing:{args.Operation}:{name(args.Command)}");
        stack.CommandExecuted += (_, args) => journal.Add($"executed:{args.Operation}:{name(args.Command)}");
    }

    public static string Name(ICommand command)
    {
        return command switch
        {
            SyncEdit sync => sync.Name,
            AsyncEdit asyncEdit => asyncEdit.Name,
            InlineAsyncEdit inline => inline.Name,
            BothEdit both => both.Name,
            BatchCommand => "batch",
            _ => command.GetType().Name,
        };
    }
}
