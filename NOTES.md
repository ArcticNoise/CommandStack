# Notes

Date: 2026-11-08 (Asia/Singapore).

## Status

The library is implemented. Release tests pass for `net8.0` and `net10.0`. A package was not published. The GitHub repository stayed `https://github.com/ArcticNoise/CommandStack` and its settings were not changed.

The namespace, assembly, and package id are `UniversalCommandStack`. The stack class remains `CommandStack`. Callers write `new CommandStack()` after `using UniversalCommandStack`.

## Caller usage

```csharp
using UniversalCommandStack;

var stack = new CommandStack();
stack.Execute(syncCommand);
await stack.ExecuteAsync(asyncCommand);
```

`samples/UniversalCommandStack.Samples/GettingStarted.cs` is the compiled getting-started code. `README.md` repeats those calls. `.cursor/skills/universal-command-stack/SKILL.md` tells a consuming project how to call the library.

## Contract and data shape

`CommandStack` owns two stacks of history entries and one gate. An entry stores the command and whether `Execute` or `ExecuteAsync` recorded it. `ISyncCommand` has `void Do()`, `void Undo()`, and `void Redo()`. `IAsyncCommand` has the same operations as `ValueTask` methods that take a `CancellationToken`. `BatchCommand` is one history entry whose children keep their own sync or async contract.

A successful execute pushes one undo entry and clears redo. Undo moves that entry to the redo stack only after `Undo` returns. Redo moves it back only after `Redo` returns. `CommandExecuting` runs before the command method. `CommandExecuted` runs after the history update.

## Ownership

`CommandStack` is the only writer of history and of the gate. `CanUndo`, `CanRedo`, `UndoCount`, and `RedoCount` read counts published with `Volatile.Write`. They do not touch the stacks. `BatchCommand` owns its child array after `Build`. A command owns the model it changes.

## Synchronization context

A completed `ValueTask` is observed with `GetResult` on the caller and is not scheduled. The library does not call `Task.Run`, `Task.Wait`, or `.Result`. An incomplete operation returns an incomplete `ValueTask` and keeps the gate until the continuation exits.

Stack and batch awaits keep the caller `SynchronizationContext` when one is current. After a real suspension, the next batch child, batch compensation, the history update, and `CommandExecuted` resume on that context. The library does not install a context when the caller has none. A real suspension does not finish in the same frame. The caller pumps the context. This replaced the earlier `ConfigureAwait(false)` continuations, which ran a later synchronous child and `CommandExecuted` off a UI or game context.

## Designs considered

Two shapes were compared before the code was filled in.

The first shape uses separate `ISyncCommand` and `IAsyncCommand` contracts, a gate that rejects other calls, and two history stacks. `BatchCommand` is a composite command. Synchronous work stays a direct call. Asynchronous work is awaited one command at a time.

The second shape uses one command interface whose methods return `ValueTask`, plus a mailbox that runs every call in order. A synchronous caller would have to wait behind any asynchronous command already in the mailbox. That either blocks the caller or stops being a same-call execution. One `ValueTask` interface also drops the separate synchronous signatures.

The library uses the first shape. The mailbox was not built.

## Chosen behavior

Busy calls throw `CommandStackBusyException`. They are not queued. The check is an `Interlocked.CompareExchange` on the gate, so two threads cannot both enter. The gate is not a lock held across an await.

A failed `Do`, `Undo`, or `Redo` leaves the history cursor where it was. A failed execute does not clear redo. The stack does not compensate a single command. A batch undoes children that already finished a `Do` or `Redo`, and redoes children that already finished an `Undo`. Compensation passes `CancellationToken.None`. If compensation throws, the batch throws `BatchCompensationException`. `InnerException` is the original failure.

Cancellation throws `OperationCanceledException` and does not move the cursor. The token is checked before the gate is taken. A command that is already running receives the same token. A cancelled undo leaves the command undoable.

A successful execute drops the redo branch. There is no tree of abandoned branches.

If `CommandExecuting` throws, the command does not run. If `CommandExecuted` throws, the history update remains. Handlers are ordinary synchronous multicast delegates. A handler or command body that reenters the same stack receives `CommandStackBusyException`.

`Undo` and `Redo` on an entry recorded by `ExecuteAsync` throw `CommandStackException` with `SynchronousOperationRequiresAsync` before the event and before the command method. `UndoAsync` and `RedoAsync` run a synchronous entry inline.

## Deliberately not provided

No caller queue, no merged commands, no branching history, no UI types, no background worker, and no synchronous wait for asynchronous work. `netstandard2.0` and .NET Framework are not targets. The completed-task path uses `ValueTask`. The installed SDKs used for the build were .NET SDK 8.0.427 and 10.0.403. `net9.0` was left out because that support window had already ended by this date. `net8.0` is included because projects still target it. Its support end date is 2026-11-10.

## Copyright

`gh repo view` reported owner login `ArcticNoise`, `licenseInfo` null, and visibility private. `gh api user` returned HTTP 403, so no legal name was available. `LICENSE` uses `Copyright (c) 2026 ArcticNoise`, the repository owner handle. That handle is not a namespace. No earlier license was present, so nothing was overwritten.

## Files

- `src/UniversalCommandStack/CommandStack.cs` owns the gate and history.
- `src/UniversalCommandStack/BatchCommand.cs` owns ordered children and compensation.
- `src/UniversalCommandStack/Contracts.cs` owns the public command, event, and exception types.
- `tests/UniversalCommandStack.Tests` holds the behavior tests.
- `samples/UniversalCommandStack.Samples/GettingStarted.cs` holds the README examples.
- `benchmarks/UniversalCommandStack.Benchmarks/Program.cs` holds the ShortRun harness.
- `.github/workflows/ci.yml` runs Release tests with coverage and builds the benchmark project.

## Remaining issues

`BatchCommand.Invoke` still has three defensive branches that the public tests do not reach. Line 264 throws if a synchronous invoke is attempted on an asynchronous child. Lines 280 and 299 throw if a `Step` value is outside `Do`, `Undo`, and `Redo`. Coverlet reports those lines at 0 hits. The `if (Asynchronous)` check on line 262 and the two switches on lines 267 and 294 are partial for the same reason. Removing them would turn an internal mistake into a wrong sync call or a silent skip. They stay, and they keep the coverage below 100 percent.

CI uploads the Cobertura files and fails when line-rate is below 0.98 or branch-rate is below 0.95. Those floors sit under the measurement above. They are not a 100 percent claim.

The benchmark is one ShortRun launch with three measured iterations. The history result has a 99.9 percent confidence interval whose half-width is about 35 percent of the mean. No profile was captured, so this note does not name a limiter and does not rank the library against another implementation. BenchmarkDotNet printed `Failed to set up high priority (Permission denied)` and continued at normal priority.

CI has not been observed on GitHub from this session. The local commands below are the verification.

## Tests

Command:

```bash
dotnet test tests/UniversalCommandStack.Tests/UniversalCommandStack.Tests.csproj -c Release --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory coverage
```

Result on 2026-11-08, SDK 10.0.403, both target frameworks, after the synchronization-context change. 60 passed, 0 failed, 0 skipped.

Both Cobertura reports matched.

- line-rate 0.9908, 326 of 329 lines
- branch-rate 0.9673, 89 of 92 branches

Uncovered lines in `BatchCommand.cs` are 261, 277, and 296. Partial branches are the checks and switches on lines 259, 264, and 291.

## Benchmarks

The claim recorded before the run was a baseline only. A thrown benchmark or a dirty stack would mean the harness was wrong. The numbers are not a choice between two implementations.

Command:

```bash
dotnet run -c Release --project benchmarks/UniversalCommandStack.Benchmarks
```

One run, started 2026-11-08T15:35:09Z and finished 2026-11-08T15:35:51Z. Load average before the run was 0.45, 0.36, 0.20 on 4 cores. Load average after the run was 0.79, 0.47, 0.24. No other user was logged in.

BenchmarkDotNet 0.15.8, Ubuntu 24.04.5, Intel Xeon Processor 2.40GHz, 4 logical cores, .NET SDK 10.0.403, runtime .NET 10.0.14, X64 RyuJIT, GC Concurrent Workstation. Job ShortRun, IterationCount 3, LaunchCount 1, WarmupCount 3. Each method throws if the history counts are wrong. The process exited 0, so those checks passed. `History32ExecuteThenUndoAll` calls `Clear` after the 32 undos so the next iteration starts from an empty stack. That `Clear` is inside the measured method.

| Method | Mean | StdDev | Min | Median | Max | Allocated |
| --- | --- | --- | --- | --- | --- | --- |
| SyncExecuteUndo | 42.388 ns | 0.257 ns | 42.167 ns | 42.328 ns | 42.670 ns | 96 B |
| CompletedAsyncExecuteUndo | 88.480 ns | 0.469 ns | 88.024 ns | 88.457 ns | 88.960 ns | 384 B |
| MixedBatchExecuteUndo | 220.516 ns | 1.187 ns | 219.691 ns | 219.979 ns | 221.876 ns | 384 B |
| History32ExecuteThenUndoAll | 3.358 us | 0.064 us | 3.287 us | 3.376 us | 3.411 us | 15360 B |

The summary table printed by BenchmarkDotNet rounds the history mean to 3,357.60 ns and prints a 99.9 percent error of 1,165.559 ns for that row. N is 3. This is not evidence that the library is as fast as it can be.
