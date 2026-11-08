using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using UniversalCommandStack;

BenchmarkRunner.Run<StackBenchmarks>();

[MemoryDiagnoser]
[ShortRunJob]
public class StackBenchmarks
{
    private readonly CommandStack _stack = new();
    private readonly SyncCounter _sync = new();
    private readonly AsyncCounter _async = new();
    private readonly SyncCounter[] _history = Enumerable.Range(0, 32).Select(_ => new SyncCounter()).ToArray();
    private BatchCommand _batch = null!;

    [GlobalSetup]
    public void Setup()
    {
        var builder = new BatchCommand.Builder();
        for (var index = 0; index < 4; index++)
        {
            builder.AddSync(new SyncCounter());
        }

        for (var index = 0; index < 4; index++)
        {
            builder.AddAsync(new AsyncCounter());
        }

        _batch = builder.Build();
    }

    [Benchmark]
    public int SyncExecuteUndo()
    {
        _stack.Execute(_sync);
        _stack.Undo();
        if (_sync.Value != 0 || _stack.UndoCount != 0)
        {
            throw new InvalidOperationException("Sync benchmark did not undo.");
        }

        return _sync.Value;
    }

    [Benchmark]
    public async Task<int> CompletedAsyncExecuteUndo()
    {
        await _stack.ExecuteAsync(_async);
        await _stack.UndoAsync();
        if (_async.Value != 0 || _stack.UndoCount != 0)
        {
            throw new InvalidOperationException("Async benchmark did not undo.");
        }

        return _async.Value;
    }

    [Benchmark]
    public async Task<int> MixedBatchExecuteUndo()
    {
        await _stack.ExecuteAsync(_batch);
        if (_stack.UndoCount != 1)
        {
            throw new InvalidOperationException("Batch benchmark did not record one entry.");
        }

        await _stack.UndoAsync();
        if (_stack.UndoCount != 0 || _stack.RedoCount != 1)
        {
            throw new InvalidOperationException("Batch benchmark did not undo.");
        }

        return _stack.UndoCount;
    }

    [Benchmark]
    public int History32ExecuteThenUndoAll()
    {
        foreach (var command in _history)
        {
            _stack.Execute(command);
        }

        var undone = 0;
        while (_stack.CanUndo)
        {
            _stack.Undo();
            undone++;
        }

        if (undone != 32 || _stack.UndoCount != 0 || _stack.RedoCount != 32)
        {
            throw new InvalidOperationException("History benchmark undid " + undone + " commands.");
        }

        _stack.Clear();
        return undone;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_stack.IsBusy)
        {
            throw new InvalidOperationException("Benchmark left the stack busy.");
        }

        _stack.Clear();
    }

    private sealed class SyncCounter : ISyncCommand
    {
        public int Value { get; private set; }

        public void Do()
        {
            Value++;
        }

        public void Undo()
        {
            Value--;
        }

        public void Redo()
        {
            Value++;
        }
    }

    private sealed class AsyncCounter : IAsyncCommand
    {
        public int Value { get; private set; }

        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Value++;
            return default;
        }

        public ValueTask UndoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Value--;
            return default;
        }

        public ValueTask RedoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Value++;
            return default;
        }
    }
}
