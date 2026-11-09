using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Order;
using BenchmarkDotNet.Running;
using UniversalCommandStack;
using UniversalCommandStack.Benchmarks;

BenchmarkRunner.Run(
[
    typeof(SyncExecuteUndoBenchmarks),
    typeof(CompletedAsyncExecuteUndoBenchmarks),
    typeof(MixedBatchExecuteUndoBenchmarks),
    typeof(History32Benchmarks),
    typeof(SuspensionBenchmarks),
]);

/// <summary>
/// Bounded throughput job: five warmups and twelve measured iterations, one launch.
/// Counts are fixed so the run cannot grow through the pilot. This is not ShortRun.
/// </summary>
[MemoryDiagnoser(displayGenColumns: false)]
[SimpleJob(RuntimeMoniker.Net10_0, launchCount: 1, warmupCount: 5, iterationCount: 12, id: "Normal")]
[Orderer(SummaryOrderPolicy.Declared)]
[MinColumn]
[MaxColumn]
[MedianColumn]
public abstract class NormalBenchmark
{
}

public class SyncExecuteUndoBenchmarks : NormalBenchmark
{
    private readonly CommandStack _stack = new();
    private readonly NaiveCommandStack _naive = new();
    private readonly SyncCounter _sync = new();
    private readonly SyncCounter _naiveSync = new();

    [Benchmark(Baseline = true)]
    public int NaiveSyncExecuteUndo()
    {
        _naive.Execute(_naiveSync);
        _naive.Undo();
        if (_naiveSync.Value != 0 || _naive.UndoCount != 0)
        {
            throw new InvalidOperationException("Naive sync benchmark did not undo.");
        }

        return _naiveSync.Value;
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
}

public class CompletedAsyncExecuteUndoBenchmarks : NormalBenchmark
{
    private readonly CommandStack _stack = new();
    private readonly NaiveCommandStack _naive = new();
    private readonly AsyncCounter _async = new();
    private readonly AsyncCounter _naiveAsync = new();

    [Benchmark(Baseline = true)]
    public int NaiveCompletedAsyncExecuteUndo()
    {
        _naive.ExecuteAsync(_naiveAsync).GetAwaiter().GetResult();
        _naive.UndoAsync().GetAwaiter().GetResult();
        if (_naiveAsync.Value != 0 || _naive.UndoCount != 0)
        {
            throw new InvalidOperationException("Naive completed async benchmark did not undo.");
        }

        return _naiveAsync.Value;
    }

    [Benchmark]
    public int CompletedAsyncExecuteUndo()
    {
        _stack.ExecuteAsync(_async).GetAwaiter().GetResult();
        _stack.UndoAsync().GetAwaiter().GetResult();
        if (_async.Value != 0 || _stack.UndoCount != 0)
        {
            throw new InvalidOperationException("Completed async benchmark did not undo.");
        }

        return _async.Value;
    }
}

public class MixedBatchExecuteUndoBenchmarks : NormalBenchmark
{
    private readonly CommandStack _stack = new();
    private readonly NaiveCommandStack _naive = new();
    private BatchCommand _batch = null!;
    private BatchCommand _naiveBatch = null!;

    [GlobalSetup]
    public void Setup()
    {
        _batch = BatchFactory.Create();
        _naiveBatch = BatchFactory.Create();
    }

    [Benchmark(Baseline = true)]
    public int NaiveMixedBatchExecuteUndo()
    {
        _naive.ExecuteAsync(_naiveBatch).GetAwaiter().GetResult();
        if (_naive.UndoCount != 1)
        {
            throw new InvalidOperationException("Naive batch benchmark did not record one entry.");
        }

        _naive.UndoAsync().GetAwaiter().GetResult();
        if (_naive.UndoCount != 0 || _naive.RedoCount != 1)
        {
            throw new InvalidOperationException("Naive batch benchmark did not undo.");
        }

        return _naive.UndoCount;
    }

    [Benchmark]
    public int MixedBatchExecuteUndo()
    {
        _stack.ExecuteAsync(_batch).GetAwaiter().GetResult();
        if (_stack.UndoCount != 1)
        {
            throw new InvalidOperationException("Batch benchmark did not record one entry.");
        }

        _stack.UndoAsync().GetAwaiter().GetResult();
        if (_stack.UndoCount != 0 || _stack.RedoCount != 1)
        {
            throw new InvalidOperationException("Batch benchmark did not undo.");
        }

        return _stack.UndoCount;
    }
}

public class History32Benchmarks : NormalBenchmark
{
    private readonly CommandStack _stack = new();
    private readonly NaiveCommandStack _naive = new();
    private readonly SyncCounter[] _history = Enumerable.Range(0, 32).Select(_ => new SyncCounter()).ToArray();
    private readonly SyncCounter[] _naiveHistory = Enumerable.Range(0, 32).Select(_ => new SyncCounter()).ToArray();

    [Benchmark(Baseline = true)]
    public int NaiveHistory32ExecuteThenUndoAll()
    {
        foreach (var command in _naiveHistory)
        {
            _naive.Execute(command);
        }

        var undone = 0;
        while (_naive.UndoCount > 0)
        {
            _naive.Undo();
            undone++;
        }

        if (undone != 32 || _naive.UndoCount != 0 || _naive.RedoCount != 32)
        {
            throw new InvalidOperationException("Naive history benchmark undid " + undone + " commands.");
        }

        _naive.Clear();
        return undone;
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
}

public class SuspensionBenchmarks : NormalBenchmark
{
    private readonly CommandStack _stack = new();
    private readonly NaiveCommandStack _naive = new();
    private readonly SuspendingCounter _command = new();
    private readonly SuspendingCounter _naiveCommand = new();

    [Benchmark(Baseline = true)]
    public async Task<int> NaiveSuspendingExecuteUndo()
    {
        await _naive.ExecuteAsync(_naiveCommand);
        await _naive.UndoAsync();
        if (_naiveCommand.Value != 0 || _naive.UndoCount != 0)
        {
            throw new InvalidOperationException("Naive suspending benchmark did not undo.");
        }

        return _naiveCommand.Value;
    }

    [Benchmark]
    public async Task<int> SuspendingExecuteUndo()
    {
        await _stack.ExecuteAsync(_command);
        await _stack.UndoAsync();
        if (_command.Value != 0 || _stack.UndoCount != 0)
        {
            throw new InvalidOperationException("Suspending benchmark did not undo.");
        }

        return _command.Value;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_stack.IsBusy)
        {
            throw new InvalidOperationException("Suspending benchmark left the stack busy.");
        }
    }
}

internal static class BatchFactory
{
    public static BatchCommand Create()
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

        return builder.Build();
    }
}

internal sealed class SyncCounter : ISyncCommand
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

internal sealed class AsyncCounter : IAsyncCommand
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

internal sealed class SuspendingCounter : IAsyncCommand
{
    public int Value { get; private set; }

    public async ValueTask DoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        Value++;
    }

    public async ValueTask UndoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        Value--;
    }

    public async ValueTask RedoAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        Value++;
    }
}
