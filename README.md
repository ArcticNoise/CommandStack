# UniversalCommandStack

UniversalCommandStack is a C# library for undo and redo. The namespace and assembly are `UniversalCommandStack`. The stack type is `CommandStack`.

The library targets `net8.0` and `net10.0`. It does not reference a UI framework. This repository does not publish a NuGet package. Reference the project from an application that uses one of those target frameworks.

```xml
<ProjectReference Include="src/UniversalCommandStack/UniversalCommandStack.csproj" />
```

```csharp
using UniversalCommandStack;

var stack = new CommandStack();
```

The compiled samples live in `samples/UniversalCommandStack.Samples/GettingStarted.cs`. The test project runs them.

## Run a synchronous command

A synchronous command implements `ISyncCommand`. `Execute`, `Undo`, and `Redo` call `Do`, `Undo`, and `Redo` on the calling thread before they return. The stack does not schedule that work with `Task.Run`.

`CommandExecuting` runs before the command method. `CommandExecuted` runs after the history update.

```csharp
var stack = new CommandStack();
var log = new List<string>();
var value = 0;
stack.CommandExecuting += (_, args) => log.Add("executing:" + args.Operation);
stack.CommandExecuted += (_, args) => log.Add("executed:" + args.Operation);
stack.Execute(new Counter(change => value += change));
stack.Undo();
stack.Redo();
```

`Counter` is an `ISyncCommand` in the sample. `Do` adds 1, `Undo` subtracts 1, and `Redo` adds 1. After redo, `value` is 1 and `log` has six entries.

## Run an asynchronous command

An asynchronous command implements `IAsyncCommand`. `ExecuteAsync`, `UndoAsync`, and `RedoAsync` await `DoAsync`, `UndoAsync`, and `RedoAsync`. A completed `ValueTask` finishes before the stack method returns. An incomplete task keeps the stack busy until it finishes. The stack does not block the caller while that task is incomplete, and it does not move the work with `Task.Run`.

When the caller has a `SynchronizationContext`, the stack resumes on that context after a real suspension. The next batch child, batch compensation, the history update, and `CommandExecuted` run there. When the caller has no context, the stack does not create one. A real suspension does not finish in the same frame. The caller pumps the context.

```csharp
var stack = new CommandStack();
var value = 0;
await stack.ExecuteAsync(new AsyncCounter(change => value += change));
await stack.UndoAsync();
await stack.RedoAsync();
```

Pass a `CancellationToken` when the caller needs to cancel the operation. `ExecuteAsync`, `UndoAsync`, and `RedoAsync` forward that token to the command.

## Put several commands in one history entry

`BatchCommand` stores child commands in the order you add them. `Do` and `Redo` walk forward. `Undo` walks backward. The stack records the batch as one entry and raises one pair of events for the batch, not one pair per child.

A batch may mix `AddSync` and `AddAsync`. Synchronous children run inline. Asynchronous children are awaited. If any child was added with `AddAsync`, `IsAsynchronous` is true and `Execute`, `Undo`, and `Redo` throw `CommandStackException`. Call `ExecuteAsync`, `UndoAsync`, and `RedoAsync` instead.

```csharp
var batch = new BatchCommand.Builder()
    .AddSync(new Counter(change => value += change))
    .AddAsync(new AsyncCounter(change => value += change * 10))
    .AddSync(new Counter(change => value += change * 100))
    .Build();
await stack.ExecuteAsync(batch);
```

After that call, `stack.UndoCount` is 1 and `value` is 111. `UndoAsync` returns `value` to 0. `RedoAsync` sets it to 111 again.

A batch can contain another batch. `AddSync` rejects an asynchronous batch. Add that batch with `AddAsync`.

```csharp
var inner = new BatchCommand.Builder()
    .AddSync(new Counter(change => value += change))
    .AddSync(new Counter(change => value += change * 10))
    .Build();
var outer = new BatchCommand.Builder()
    .AddSync(inner)
    .AddAsync(new AsyncCounter(change => value += change * 100))
    .Build();
await stack.ExecuteAsync(outer);
```

## Busy calls, failures, cancellation, and redo

The stack allows one operation at a time. `Execute`, `ExecuteAsync`, `Undo`, `UndoAsync`, `Redo`, `RedoAsync`, and `Clear` throw `CommandStackBusyException` when another operation is already inside the stack. The stack does not queue the rejected call. The same rejection applies to a command body, a batch child, and a `CommandExecuting` or `CommandExecuted` handler that calls back into the same stack.

```csharp
try
{
    stack.Execute(new Counter(_ => { }));
    throw new InvalidOperationException("A busy stack accepted another command.");
}
catch (CommandStackBusyException)
{
}
```

`CanUndo` and `CanRedo` reflect the current history counts. A busy stack does not by itself clear them. During the first in-flight execute both are false because the count is still zero. Check `IsBusy` before calling.

If `Do`, `Undo`, or `Redo` throws, the history cursor stays where it was. A failed execute does not clear the redo branch. A failed undo leaves the command on the undo stack. A failed redo leaves it on the redo stack. The stack does not call `Undo` to compensate a single command. The command owns its own partial changes.

A batch compensates children that already finished. A failed `Do` or `Redo` undoes those children from last to first. A failed `Undo` redoes the children it already reversed. Compensation uses `CancellationToken.None`, so a cancelled token does not cancel the rollback. If compensation throws, the batch throws `BatchCompensationException`. `InnerException` is the original failure. `CompensationExceptions` lists the rollback failures. The stack still does not record a batch whose `Do` threw.

A cancelled token throws `OperationCanceledException` before history changes. A cancelled undo leaves that command undoable.

```csharp
using var cts = new CancellationTokenSource();
cts.Cancel();
await stack.ExecuteAsync(new AsyncCounter(_ => { }), cts.Token);
```

That call throws `OperationCanceledException`. `UndoCount` stays 0 and `IsBusy` returns to false.

## Limit the undo history

`MaximumHistory` is the number of undo entries kept after a successful execute. The default is unlimited. A value below 1 is rejected.

When a successful execute would pass that maximum, the stack drops the oldest undo entries. It does not call `Undo` on them, so their changes stay in the model. Redo entries are not counted toward the trim. A successful execute still clears the redo branch before the new entry is pushed and the undo list is trimmed. Undo and redo only move an entry between the two branches, so they never push the redo count above the limit. The trim runs inside the gate, after the command succeeds and before `CommandExecuted`. There is no separate event. A failed execute does not trim and does not clear redo.

```csharp
var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 2 });
var value = 0;
stack.Execute(new Counter(change => value += change));
stack.Execute(new Counter(change => value += change));
stack.Execute(new Counter(change => value += change));
stack.Undo();
stack.Undo();
```

After the two undos, `value` is 1. The oldest increment is still applied, and `UndoCount` is 0.

## Wait instead of rejecting a busy call

`QueueWhenBusy` is off by default, so a second call still throws `CommandStackBusyException`. Turn it on when asynchronous calls should wait for their turn:

```csharp
var stack = new CommandStack(new CommandStackOptions { QueueWhenBusy = true });
```

`ExecuteAsync`, `UndoAsync`, and `RedoAsync` join a FIFO queue when the stack is busy. They run only after the current operation has finished, including its history update and `CommandExecuted`. Nothing runs between the children of a batch. Synchronous `Execute`, `Undo`, `Redo`, and `Clear` still throw `CommandStackBusyException` while the stack is busy, because waiting would block the caller. When the stack is idle, a synchronous call still runs inline before it returns.

A queued call records the `SynchronizationContext` that was current when it was queued. The stack starts that call on the same context. If the caller had no context, the stack does not install one. If the thread that finishes the previous operation has a different context, the stack queues the start on the thread pool instead of running it there. The library does not call `Task.Run` and does not block.

Cancel the token passed to a queued call before that call starts and the returned task throws `OperationCanceledException`. The command does not run, and later queued calls still run. A token that is already cancelled throws before the call is queued. A failure faults only that call. Later queued calls still run, and the history rules for the failed call are unchanged.

```csharp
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

gate.SetResult(true);
await pending;
await queued;
```

`queued` does not run until `pending` finishes. After both complete, `value` is 1 and `UndoCount` is 2. The synchronous `Execute` throws while `pending` is incomplete.

A successful execute drops the redo branch.

```csharp
stack.Execute(new Counter(change => value += change));
stack.Undo();
stack.Execute(new Counter(change => value += change * 2));
```

After the second execute, `RedoCount` is 0 and `value` is 2.

`Undo` and `Redo` throw `CommandStackException` when the next entry was recorded by `ExecuteAsync`. The `Kind` is `SynchronousOperationRequiresAsync`. Call `UndoAsync` or `RedoAsync`. An empty undo stack uses `NothingToUndo`. An empty redo stack uses `NothingToRedo`.

`CommandExecuting` handlers run before the command method. If a handler throws, the command does not run and history does not change. `CommandExecuted` handlers run after the history update. If one of those handlers throws, the update remains.

## Build, test, coverage, and benchmarks

Use the .NET 10 SDK. `global.json` rolls forward to the latest 10.x SDK installed on the machine. That SDK builds both `net8.0` and `net10.0`.

```bash
dotnet test UniversalCommandStack.sln -c Release --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory coverage
python3 scripts/coverage-summary.py --min-line-rate 0.99 --min-branch-rate 0.99 coverage
dotnet run -c Release --project benchmarks/UniversalCommandStack.Benchmarks
```

`dotnet test` runs the `net8.0` and `net10.0` test assemblies. Coverage is collected for the `UniversalCommandStack` assembly. `scripts/coverage-summary.py` prints both reports and exits nonzero when a report is below the floor. The floor is 0.99 lines and 0.99 branches. The measured rate on 2026-11-10 (Asia/Singapore) was 0.9965 lines (586 of 588) and 1.0 branches (188 of 188). The floor is not a claim that every future edit will stay at 1.0. Run the tests and the coverage check locally before opening a pull request. This repository has no GitHub Actions workflow. The benchmark project is a bounded BenchmarkDotNet throughput job, with a fixed warmup and iteration count, a memory diagnoser, and a naive stack beside the library. Run it on a private machine.

## Limits

The library does not merge or coalesce commands. That is out of scope: the stack is a general-purpose undo and redo history, and merging would depend on the caller's domain. It has no branching history beyond dropping redo. Queueing is off unless `QueueWhenBusy` is set. It does not call `Task.Run`, and a synchronous method does not wait for an asynchronous command.

Agents that call this library from another project should read `.cursor/skills/universal-command-stack/SKILL.md`. Repository notes for maintainers are in `NOTES.md`. `AGENTS.md` maps the repository.
