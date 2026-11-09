# Notes

Date: 2026-11-10 (Asia/Singapore).

## Status

The library is implemented. Release tests pass for `net8.0` and `net10.0`. A package was not published. The GitHub repository stayed `https://github.com/ArcticNoise/CommandStack` and its settings were not changed. The GitHub Actions workflow was removed. Tests and the coverage floor are run locally.

The namespace, assembly, and package id are `UniversalCommandStack`. The stack class remains `CommandStack`. Callers write `new CommandStack()` after `using UniversalCommandStack`.

## Caller usage

```csharp
using UniversalCommandStack;

var stack = new CommandStack();
stack.Execute(syncCommand);
await stack.ExecuteAsync(asyncCommand);
```

Optional limits and queueing use `CommandStackOptions`:

```csharp
var stack = new CommandStack(new CommandStackOptions
{
    MaximumHistory = 100,
    QueueWhenBusy = true,
});
```

`samples/UniversalCommandStack.Samples/GettingStarted.cs` is the compiled getting-started code. `README.md` repeats those calls. `.cursor/skills/universal-command-stack/SKILL.md` tells a consuming project how to call the library.

## Contract and data shape

`CommandStack` owns two stacks of history entries and one gate. An entry is a struct that stores the command and whether `Execute` or `ExecuteAsync` recorded it. `ISyncCommand` has `void Do()`, `void Undo()`, and `void Redo()`. `IAsyncCommand` has the same operations as `ValueTask` methods that take a `CancellationToken`. `BatchCommand` is one history entry whose children keep their own sync or async contract.

A successful execute pushes one undo entry and clears redo. If `MaximumHistory` is set and the undo stack is then larger than that maximum, the newest entries are kept and the oldest undo entries are dropped. Undo moves an entry to the redo stack only after `Undo` returns. Redo moves it back only after `Redo` returns. `CommandExecuting` runs before the command method. `CommandExecuted` runs after the history update, including a trim.

## Ownership

`CommandStack` is the only writer of history and of the gate. `CanUndo`, `CanRedo`, `UndoCount`, and `RedoCount` read counts published with `Volatile.Write`. They do not touch the stacks. `BatchCommand` owns its child array after `Build`. A command owns the model it changes. Dropped history entries are not undone by the stack.

## Synchronization context

A completed `ValueTask` is observed with `GetResult` on the caller and is not scheduled. The library does not call `Task.Run`, `Task.Wait`, or `.Result`. An incomplete operation returns an incomplete `ValueTask` and keeps the gate until the continuation exits.

Stack and batch awaits keep the caller `SynchronizationContext` when one is current. After a real suspension, the next batch child, batch compensation, the history update, and `CommandExecuted` resume on that context. The library does not install a context when the caller has none. A real suspension does not finish in the same frame. The caller pumps the context.

A queued call captures the context that was current when it was queued. The stack starts that call on the captured context. If the captured context is null and the thread finishing the previous operation has a context, the stack starts the queued call with `ThreadPool.UnsafeQueueUserWorkItem` so the call does not run under that context.

## Designs considered

### History limit

Two shapes were compared.

The first shape keeps the two `Stack<T>` collections. On a successful execute that passes `MaximumHistory`, the stack pops the entries it will keep into an array, clears the undo stack, and pushes those entries back. The oldest entries are the ones left behind by the clear. Undo and redo stay push and pop.

The second shape uses two circular buffers. Dropping the oldest entry is an index update, with no temporary array.

The library uses the first shape. The trim allocates only when a limit is set and an execute exceeds it. The default unlimited path does not trim. The allocation reduction on the unlimited path comes from storing entries as structs and from not allocating a delegate on each call, not from the buffer shape.

### Queue mode

Two shapes were compared.

The first shape leaves the idle path as a direct call. When the gate is already held, `ExecuteAsync`, `UndoAsync`, and `RedoAsync` append to a FIFO list and return a `ValueTask`. The operation that holds the gate drains that list before it releases the gate. Synchronous methods still throw when the gate is held, because waiting would block.

The second shape is a mailbox. Every call, including an idle synchronous call, becomes a message processed by one consumer loop. A synchronous caller would have to wait behind any asynchronous command already in the mailbox, or the idle call would stop being a direct call.

The library uses the first shape. The mailbox was not built.

## Chosen behavior

Busy calls throw `CommandStackBusyException` unless the stack was constructed with `QueueWhenBusy`. The default check is an `Interlocked.CompareExchange` on the gate, so two threads cannot both enter. The gate is not a lock held across an await. In queue mode the decision to enter or append uses one lock, and that lock is not held while a command runs.

In queue mode, synchronous `Execute`, `Undo`, `Redo`, and `Clear` still throw when the stack is busy. They are not queued. When the stack is idle they run inline. After a synchronous operation finishes, queued asynchronous calls that can start on the same thread run before the synchronous method returns. A queued call that must start on another context is posted, the synchronous method returns, and `IsBusy` stays true until that call finishes.

A queued call that is cancelled before it starts completes with `OperationCanceledException`, does not run, and does not block later calls. A token that is already cancelled throws from the asynchronous method before the call is queued. A failure faults only that call's `ValueTask`. Later queued calls still run. A queued `UndoAsync` or `RedoAsync` sees the history left by the calls ahead of it. If an earlier execute cleared redo, the queued redo fails with `NothingToRedo`.

`CommandExecuted` runs before the queue drains. An asynchronous call made from that handler is queued and runs after the handler returns. A synchronous call from that handler still throws.

A failed `Do`, `Undo`, or `Redo` leaves the history cursor where it was. A failed execute does not clear redo and does not trim. The stack does not compensate a single command. A batch undoes children that already finished a `Do` or `Redo`, and redoes children that already finished an `Undo`. Compensation passes `CancellationToken.None`. If compensation throws, the batch throws `BatchCompensationException`. `InnerException` is the original failure. Another command does not run between the children of a batch.

A successful execute drops the redo branch. There is no tree of abandoned branches. There is no command merging. Merging is out of scope for this general-purpose stack.

If `CommandExecuting` throws, the command does not run. If `CommandExecuted` throws, the history update remains. Handlers are ordinary synchronous multicast delegates.

`Undo` and `Redo` on an entry recorded by `ExecuteAsync` throw `CommandStackException` with `SynchronousOperationRequiresAsync` before the event and before the command method. `UndoAsync` and `RedoAsync` run a synchronous entry inline.

`MaximumHistory` below 1 throws `ArgumentOutOfRangeException`. Null means unlimited.

## Deliberately not provided

No merged or coalesced commands, no branching history, no UI types, no background worker, and no synchronous wait for asynchronous work. `netstandard2.0` and .NET Framework are not targets. The completed-task path uses `ValueTask`. The installed SDKs used for this run were .NET SDK 8.0.427 and 10.0.403. `net9.0` was left out because that support window had already ended by this date. `net8.0` is included because projects still target it. Its support end date is 2026-11-10.

## Copyright

`gh repo view` reported owner login `ArcticNoise`, `licenseInfo` null, and visibility private. `gh api user` returned HTTP 403, so no legal name was available. `LICENSE` uses `Copyright (c) 2026 ArcticNoise`, the repository owner handle. That handle is not a namespace. No earlier license was present, so nothing was overwritten.

## Files

- `src/UniversalCommandStack/CommandStack.cs` owns the gate and history.
- `src/UniversalCommandStack/CommandStack.Queue.cs` owns the opt-in FIFO queue.
- `src/UniversalCommandStack/BatchCommand.cs` owns ordered children and compensation.
- `src/UniversalCommandStack/Contracts.cs` owns the public command, event, option, and exception types.
- `tests/UniversalCommandStack.Tests` holds the behavior tests.
- `samples/UniversalCommandStack.Samples/GettingStarted.cs` holds the README examples.
- `benchmarks/UniversalCommandStack.Benchmarks` holds the bounded harness and `NaiveCommandStack`.
- `scripts/coverage-summary.py` checks a local Cobertura report against the floor.

## Allocation change

The before-fix profile, with `DOTNET_TieredCompilation=0`, measured 96 bytes for one steady-state synchronous execute plus undo and 3072 bytes for 32 of those pairs. With tiered compilation left on, the same probe measured 480 bytes and 15360 bytes. The 15360 byte figure is 32 times 480. The bytes were the per-call closures and delegates passed through the old `RunSync` helpers, plus one class object per history entry. The after-fix code calls the command methods directly and stores history entries as structs in `Stack<T>`. The same probe then measured 0 bytes for the 32-command history path. The BenchmarkDotNet tables below are the before-fix and after-fix comparison on one harness.

## Tests

Command:

```bash
dotnet test UniversalCommandStack.sln -c Release --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory coverage
python3 scripts/coverage-summary.py --min-line-rate 0.99 --min-branch-rate 0.99 coverage
```

Result on 2026-11-10 (Asia/Singapore), SDK 10.0.403, both target frameworks. The test process printed:

```text
Passed!  - Failed:     0, Passed:    95, Skipped:     0, Total:    95, Duration: 453 ms - UniversalCommandStack.Tests.dll (net8.0)
Passed!  - Failed:     0, Passed:    95, Skipped:     0, Total:    95, Duration: 358 ms - UniversalCommandStack.Tests.dll (net10.0)
```

Both Cobertura reports matched.

- line-rate 1
- lines-covered 542
- lines-valid 542
- branch-rate 1
- branches-covered 186
- branches-valid 186

The coverage script printed no gaps. The floor checked by the command above is 0.99 lines and 0.99 branches. That is under the measured rate. The three `BatchCommand` branches that used to throw for an impossible child step or an asynchronous child reached through the synchronous path were removed. The public paths call `Do`, `Undo`, and `Redo` directly, and those paths are covered.

## Benchmarks

Both runs used the same harness and the same machine. BenchmarkDotNet 0.15.8, Ubuntu 24.04.5 LTS, Intel Xeon Processor 2.40GHz, 1 CPU, 4 logical and 4 physical cores, .NET SDK 10.0.403, runtime .NET 10.0.14, X64 RyuJIT x86-64-v4, GC Concurrent Workstation. Job `Normal`, IterationCount 12, LaunchCount 1, WarmupCount 5. MemoryDiagnoser is on. A dash in the Allocated column is what BenchmarkDotNet prints for zero bytes. Each library method throws if the history counts are wrong. Both processes exited 0. `History32ExecuteThenUndoAll` calls `Clear` after the 32 undos. That `Clear` is inside the measured method. The suspending methods await `Task.Yield` inside the command, so the command actually suspends. Completed asynchronous methods observe an already completed `ValueTask` with `GetResult` and do not block. `NaiveCommandStack` is the baseline in the benchmark project. It awaits every asynchronous call and stores commands on `Stack<ICommand>`. It has no gate, no events, and no context handling.

BenchmarkDotNet printed `Failed to set up high priority (Permission denied)` and continued at normal priority on both runs. The iteration count is fixed, so the confidence interval is the one printed for N = 12. This is one machine. It is not a claim that the library is as fast as a specialized editor stack.

Before-fix run, started 2026-11-09T17:52:57Z, finished 2026-11-09T17:55:57Z. Load average before the run was 0.10, 0.17, 0.09. Load average after the run was 3.51, 1.19, 0.47. No other user was logged in. `nproc` was 4.

| Method | Mean | Error | StdDev | Min | Median | Max | Allocated |
| --- | --- | --- | --- | --- | --- | --- | --- |
| NaiveSyncExecuteUndo | 12.32 ns | 0.309 ns | 0.223 ns | 11.94 ns | 12.31 ns | 12.70 ns | 0 B |
| SyncExecuteUndo | 36.97 ns | 1.083 ns | 0.846 ns | 35.82 ns | 36.90 ns | 38.68 ns | 96 B |
| NaiveCompletedAsyncExecuteUndo | 25.78 ns | 0.278 ns | 0.201 ns | 25.43 ns | 25.83 ns | 26.06 ns | 0 B |
| CompletedAsyncExecuteUndo | 70.90 ns | 1.899 ns | 1.483 ns | 68.35 ns | 70.81 ns | 73.36 ns | 384 B |
| NaiveMixedBatchExecuteUndo | 170.4 ns | 0.91 ns | 0.66 ns | 169.5 ns | 170.1 ns | 171.5 ns | 0 B |
| MixedBatchExecuteUndo | 220.8 ns | 2.56 ns | 1.85 ns | 218.7 ns | 220.6 ns | 225.0 ns | 384 B |
| NaiveHistory32ExecuteThenUndoAll | 412.1 ns | 2.53 ns | 1.83 ns | 410.5 ns | 411.7 ns | 415.9 ns | 0 B |
| History32ExecuteThenUndoAll | 2,636.3 ns | 41.55 ns | 30.04 ns | 2,578.5 ns | 2,630.9 ns | 2,680.1 ns | 15360 B |
| NaiveSuspendingExecuteUndo | 2.790 us | 0.0752 us | 0.0544 us | 2.719 us | 2.778 us | 2.906 us | 572 B |
| SuspendingExecuteUndo | 3.240 us | 0.0553 us | 0.0366 us | 3.182 us | 3.239 us | 3.299 us | 1008 B |

After-fix run, same harness, started 2026-11-09T18:14:09Z, finished 2026-11-09T18:16:58Z. Load average before the run was 0.19, 0.12, 0.17. Load average after the run was 3.46, 1.18, 0.55.

| Method | Mean | Error | StdDev | Min | Median | Max | Allocated |
| --- | --- | --- | --- | --- | --- | --- | --- |
| NaiveSyncExecuteUndo | 12.96 ns | 0.360 ns | 0.281 ns | 12.42 ns | 12.91 ns | 13.37 ns | 0 B |
| SyncExecuteUndo | 19.16 ns | 0.663 ns | 0.517 ns | 18.52 ns | 19.12 ns | 20.18 ns | 0 B |
| NaiveCompletedAsyncExecuteUndo | 25.13 ns | 0.805 ns | 0.628 ns | 24.19 ns | 24.99 ns | 26.53 ns | 0 B |
| CompletedAsyncExecuteUndo | 22.32 ns | 0.154 ns | 0.102 ns | 22.13 ns | 22.33 ns | 22.48 ns | 0 B |
| NaiveMixedBatchExecuteUndo | 153.7 ns | 1.80 ns | 1.19 ns | 152.6 ns | 153.5 ns | 156.2 ns | 0 B |
| MixedBatchExecuteUndo | 161.6 ns | 1.47 ns | 1.15 ns | 160.2 ns | 161.4 ns | 164.1 ns | 0 B |
| NaiveHistory32ExecuteThenUndoAll | 421.1 ns | 5.59 ns | 4.37 ns | 415.7 ns | 420.0 ns | 430.2 ns | 0 B |
| History32ExecuteThenUndoAll | 769.7 ns | 3.48 ns | 2.52 ns | 766.2 ns | 769.3 ns | 775.1 ns | 0 B |
| NaiveSuspendingExecuteUndo | 2.920 us | 0.0543 us | 0.0424 us | 2.854 us | 2.915 us | 2.984 us | 571 B |
| SuspendingExecuteUndo | 2.995 us | 0.0233 us | 0.0182 us | 2.972 us | 2.998 us | 3.033 us | 651 B |

`History32ExecuteThenUndoAll` went from 15360 B before fix to 0 B after fix. `SyncExecuteUndo` went from 96 B to 0 B. `CompletedAsyncExecuteUndo` and `MixedBatchExecuteUndo` went from 384 B to 0 B. `SuspendingExecuteUndo` went from 1008 B to 651 B. The naive suspending baseline was 572 B before fix and 571 B after fix, so most of the remaining bytes are the real suspension. The naive rows are not a before-fix and after-fix pair. The naive code did not change. Its means differ between the two runs.

Error in these tables is the half-width of the 99.9 percent confidence interval printed by BenchmarkDotNet. N is 12.
