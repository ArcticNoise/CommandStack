---
name: universal-command-stack
description: Use when application code needs undo and redo with UniversalCommandStack, including CommandStack, ISyncCommand, IAsyncCommand, BatchCommand, CommandExecuting, CommandExecuted, busy rejection, cancellation, or history after a failed command.
---

# UniversalCommandStack

Use this skill to call the library from another project. The namespace is `UniversalCommandStack`. The stack type is `CommandStack`.

```csharp
using UniversalCommandStack;

var stack = new CommandStack();
```

Reference `src/UniversalCommandStack/UniversalCommandStack.csproj`, or a built `UniversalCommandStack` assembly, from a `net8.0` or `net10.0` project. Do not look for a namespace named `CommandStack`. That name is the class.

## Commands

```csharp
public interface ISyncCommand : ICommand
{
    void Do();
    void Undo();
    void Redo();
}

public interface IAsyncCommand : ICommand
{
    ValueTask DoAsync(CancellationToken cancellationToken);
    ValueTask UndoAsync(CancellationToken cancellationToken);
    ValueTask RedoAsync(CancellationToken cancellationToken);
}
```

`Do` is the first execution. `Redo` is the replay after undo. Do not implement `Redo` by calling `Do` unless those operations are actually the same work.

```csharp
stack.Execute(syncCommand);
stack.Undo();
stack.Redo();

await stack.ExecuteAsync(asyncCommand, cancellationToken);
await stack.UndoAsync(cancellationToken);
await stack.RedoAsync(cancellationToken);
```

`Execute` calls `Do` on the calling thread and returns after `Do` returns. `ExecuteAsync` awaits `DoAsync`. If that `ValueTask` is already complete, `ExecuteAsync` finishes before it returns. If it is incomplete, `ExecuteAsync` returns an incomplete `ValueTask` and the stack stays busy until the command finishes. The library does not call `Task.Run` and it does not block on the incomplete task.

If the caller has a `SynchronizationContext`, the stack resumes on it after a real suspension. That includes the next batch child, batch compensation, the history update, and `CommandExecuted`. If the caller has no context, the stack does not create one. Work after a real suspension is not in the same frame. Pump the context.

`UndoAsync` and `RedoAsync` run a synchronous history entry inline. `Undo` and `Redo` throw `CommandStackException` with `Kind` `SynchronousOperationRequiresAsync` when the next entry was stored by `ExecuteAsync`.

## Batch

```csharp
var batch = new BatchCommand.Builder()
    .AddSync(syncCommand)
    .AddAsync(asyncCommand)
    .Build();
await stack.ExecuteAsync(batch);
```

Children run in add order for `Do` and `Redo`. `Undo` runs them from last to first. The stack stores the batch as one history entry. `AddSync` throws `ArgumentException` if the child is an asynchronous `BatchCommand`. Put that child in `AddAsync`. An empty `Build` throws `InvalidOperationException`.

A synchronous batch can be passed to `Execute`. A batch with any `AddAsync` child has `IsAsynchronous == true`. Its `Do`, `Undo`, and `Redo` methods throw `CommandStackException`.

## One operation at a time

`IsBusy` is true while a call is inside the stack. By default, another `Execute`, `ExecuteAsync`, `Undo`, `UndoAsync`, `Redo`, `RedoAsync`, or `Clear` throws `CommandStackBusyException`. This includes calls made from `Do`, from a batch child, and from `CommandExecuting` or `CommandExecuted`. Catch that exception inside the command only when the command should still complete. If the exception escapes `Do`, the stack does not record the command. `QueueWhenBusy` changes only the asynchronous methods; see Queue below.

`CanUndo` and `CanRedo` report history counts. They do not become false just because the stack is busy.

## Events

```csharp
stack.CommandExecuting += (_, args) => { /* args.Command, args.Operation */ };
stack.CommandExecuted += (_, args) => { /* history already updated */ };
```

`CommandOperation` is `Execute`, `Undo`, or `Redo`. Handlers are synchronous. A throw from `CommandExecuting` skips the command and leaves history unchanged. A throw from `CommandExecuted` leaves the history update in place. A batch raises one pair of events, not one pair per child.

## History and failures

A successful execute appends one undo entry and clears redo. A thrown `Do` does not append and does not clear redo. A thrown `Undo` leaves the entry on the undo stack. A thrown `Redo` leaves it on the redo stack.

The stack does not compensate a single command. A `BatchCommand` undoes children whose `Do` or `Redo` already returned, and redoes children whose `Undo` already returned. That compensation passes `CancellationToken.None`. If compensation throws, the caller receives `BatchCompensationException`. `InnerException` is the original command failure. `CompensationExceptions` lists the rollback failures.

`OperationCanceledException` means the history cursor did not move. A cancelled undo leaves the command undoable. After the exception, `IsBusy` is false.

`Clear` drops both branches. It throws `CommandStackBusyException` when the stack is busy. `Clear` is never queued.

## History limit

```csharp
var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 2 });
```

Null `MaximumHistory` keeps every undo entry. A value below 1 throws `ArgumentOutOfRangeException`. After a successful execute, undo entries beyond the maximum are dropped from the oldest end. Their `Undo` methods are not called. Redo entries are not counted, and a successful execute still clears the redo branch before the trim. `CommandExecuted` sees the trimmed count. A failed execute does not trim.

## Queue

```csharp
var stack = new CommandStack(new CommandStackOptions { QueueWhenBusy = true });
```

The default remains the busy exception. With `QueueWhenBusy`, `ExecuteAsync`, `UndoAsync`, and `RedoAsync` wait in FIFO order instead of throwing. Synchronous `Execute`, `Undo`, `Redo`, and `Clear` still throw while the stack is busy. When the stack is idle, synchronous calls still run inline and return after the command method returns.

A queued call uses the `SynchronizationContext` captured at the call. The stack does not install a context when the caller had none. Cancel the token before the queued call starts and that call throws `OperationCanceledException` without running the command. Later queued calls still run. A failure faults only that call.

Do not merge commands. The stack stores each successful execute as its own history entry, or as one entry when the caller builds a `BatchCommand`.

## Tests in a consuming project

Assert the value your command changes, `UndoCount`, `RedoCount`, and `IsBusy`. Pause an asynchronous command with `TaskCompletionSource` so a second call can observe `CommandStackBusyException` before the first call finishes. Do not sleep.

```csharp
var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var pending = stack.ExecuteAsync(waitingCommand);
Assert.False(pending.IsCompleted);
Assert.Throws<CommandStackBusyException>(() => stack.Execute(otherCommand));
gate.SetResult(true);
await pending;
Assert.False(stack.IsBusy);
```

For library maintenance, build and test instructions are in `AGENTS.md`.
