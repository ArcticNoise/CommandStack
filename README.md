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

`CanUndo` and `CanRedo` report history. They stay true while the stack is busy. Check `IsBusy` before calling.

If `Do`, `Undo`, or `Redo` throws, the history cursor stays where it was. A failed execute does not clear the redo branch. A failed undo leaves the command on the undo stack. A failed redo leaves it on the redo stack. The stack does not call `Undo` to compensate a single command. The command owns its own partial changes.

A batch compensates children that already finished. A failed `Do` or `Redo` undoes those children from last to first. A failed `Undo` redoes the children it already reversed. Compensation uses `CancellationToken.None`, so a cancelled token does not cancel the rollback. If compensation throws, the batch throws `BatchCompensationException`. `InnerException` is the original failure. `CompensationExceptions` lists the rollback failures. The stack still does not record a batch whose `Do` threw.

A cancelled token throws `OperationCanceledException` before history changes. A cancelled undo leaves that command undoable.

```csharp
using var cts = new CancellationTokenSource();
cts.Cancel();
await stack.ExecuteAsync(new AsyncCounter(_ => { }), cts.Token);
```

That call throws `OperationCanceledException`. `UndoCount` stays 0 and `IsBusy` returns to false.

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
python3 scripts/coverage-summary.py --min-line-rate 0.98 --min-branch-rate 0.95 coverage
dotnet run -c Release --project benchmarks/UniversalCommandStack.Benchmarks
```

`dotnet test` runs the `net8.0` and `net10.0` test assemblies. Coverage is collected for the `UniversalCommandStack` assembly. CI uploads those Cobertura reports and fails the job when a report is below the floor in `.github/workflows/ci.yml`. That floor is under the measured rate. It is not a claim that every line is covered. The benchmark project is a BenchmarkDotNet `ShortRun` with a memory diagnoser. CI builds it and does not run it.

## Limits

The library has no command merging, no branching history beyond dropping redo, and no queue of waiting callers. It does not move work to a background thread and it does not wait synchronously for an asynchronous command.

Agents that call this library from another project should read `.cursor/skills/universal-command-stack/SKILL.md`. Repository notes for maintainers are in `NOTES.md`. `AGENTS.md` maps the repository.
