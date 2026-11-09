---
name: universal-command-stack
description: Use when application code needs undo and redo with UniversalCommandStack, including CommandStack, ISyncCommand, IAsyncCommand, BatchCommand, CommandExecuting, CommandExecuted, CommandStackBusyException, QueueWhenBusy, MaximumHistory, SynchronizationContext, cancellation, or history after a failed command.
---

# UniversalCommandStack

Use this skill to call the library from another project. The namespace is `UniversalCommandStack`. The stack type is `CommandStack`.

Reference `src/UniversalCommandStack/UniversalCommandStack.csproj`, or a built `UniversalCommandStack` assembly, from a `net8.0` or `net10.0` project. Do not look for a namespace named `CommandStack`. That name is the class.

```csharp
using UniversalCommandStack;

internal static class CreateStack
{
    internal static CommandStack Run()
    {
        return new CommandStack();
    }
}
```

`new CommandStack()` keeps every undo entry. A second call while one operation holds the gate throws `CommandStackBusyException`. Pass `CommandStackOptions` to change either of those.

## Implement a synchronous command

`Do` is the first execution. `Undo` reverses it. `Redo` is the replay after undo. Write `Redo` as the replay itself. Call `Do` from `Redo` only when those two operations are the same work.

`Execute`, `Undo`, and `Redo` run on the calling thread and return after the command method returns. The library does not call `Task.Run`.

```csharp
using UniversalCommandStack;

internal static class SyncCommandExample
{
    internal static int Run()
    {
        var stack = new CommandStack();
        var command = new AddOne();
        stack.Execute(command);
        stack.Undo();
        stack.Redo();
        return command.Value;
    }

    private sealed class AddOne : ISyncCommand
    {
        public int Value { get; private set; }

        public void Do() => Value++;

        public void Undo() => Value--;

        public void Redo() => Value++;
    }
}
```

After `Run`, the value is 1, `UndoCount` is 1, and `RedoCount` is 0. `Execute` cleared any redo branch that existed before it.

`Undo` and `Redo` throw `CommandStackException` before `CommandExecuting` when the newest entry was stored by `ExecuteAsync`. `Kind` is `SynchronousOperationRequiresAsync`. An empty undo stack uses `NothingToUndo`. An empty redo stack uses `NothingToRedo`.

## Implement an asynchronous command

`ExecuteAsync`, `UndoAsync`, and `RedoAsync` await the matching command method and forward the `CancellationToken`. A completed `ValueTask` finishes on the calling thread before the stack method returns, and a failure from that completed task is thrown by the stack method. An incomplete task keeps the gate until it finishes. The library does not block on it.

`UndoAsync` and `RedoAsync` run a synchronous history entry inline. They check the token again after `CommandExecuting` and before the synchronous method.

```csharp
using System.Threading;
using System.Threading.Tasks;
using UniversalCommandStack;

internal static class AsyncCommandExample
{
    internal static async Task<int> Run(CancellationToken cancellationToken)
    {
        var stack = new CommandStack();
        var command = new AddOne();
        await stack.ExecuteAsync(command, cancellationToken);
        await stack.UndoAsync(cancellationToken);
        await stack.RedoAsync(cancellationToken);
        return command.Value;
    }

    private sealed class AddOne : IAsyncCommand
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
```

Pause a command with `TaskCompletionSource` when a test must observe `IsBusy`. Do not sleep.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using UniversalCommandStack;

internal static class PauseExample
{
    internal static async Task Run()
    {
        var stack = new CommandStack();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = stack.ExecuteAsync(new Wait(gate));
        if (pending.IsCompleted || !stack.IsBusy)
        {
            throw new InvalidOperationException("The command should still hold the gate.");
        }

        gate.SetResult(true);
        await pending;
        if (stack.IsBusy || stack.UndoCount != 1)
        {
            throw new InvalidOperationException("The command should be recorded and the gate released.");
        }
    }

    private sealed class Wait : IAsyncCommand
    {
        private readonly TaskCompletionSource<bool> _gate;

        public Wait(TaskCompletionSource<bool> gate) => _gate = gate;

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
```

## Events

`CommandExecuting` runs before the command method. `CommandExecuted` runs after the history update. Handlers are synchronous and run in subscription order. A batch raises one pair for the batch, not one pair per child. `Clear` raises neither event.

```csharp
using System.Collections.Generic;
using UniversalCommandStack;

internal static class EventExample
{
    internal static IReadOnlyList<string> Run()
    {
        var stack = new CommandStack();
        var log = new List<string>();
        stack.CommandExecuting += (_, args) => log.Add("executing:" + args.Operation);
        stack.CommandExecuted += (_, args) => log.Add("executed:" + args.Operation + ":" + stack.UndoCount);
        stack.Execute(new AddOne());
        stack.Undo();
        stack.Redo();
        return log;
    }

    private sealed class AddOne : ISyncCommand
    {
        public void Do()
        {
        }

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }
}
```

`Run` returns six entries. The execute entry in `CommandExecuted` sees `UndoCount` 1. If `CommandExecuting` throws, the command does not run and history stays unchanged. If `CommandExecuted` throws, the history update remains. Later handlers in the same event do not run.

`CanUndo`, `CanRedo`, `UndoCount`, and `RedoCount` reflect the published counts. A busy stack does not by itself clear them. During the first in-flight execute they are false because the count is still zero.

## BatchCommand

Children run in add order for do and redo, and from last to first for undo. The stack stores the batch as one history entry. `AddSync` throws `ArgumentException` when the child is an asynchronous `BatchCommand`. Put that child in `AddAsync`. `Build` throws `InvalidOperationException` when the builder is empty. A later `AddSync` or `AddAsync` does not change a batch that was already built.

A batch with any `AddAsync` child has `IsAsynchronous == true`. Its `Do`, `Undo`, and `Redo` methods throw `CommandStackException`. Call `ExecuteAsync`, `UndoAsync`, and `RedoAsync`. A batch with only synchronous children can be passed to `Execute`. Synchronous children of a mixed batch run inline.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using UniversalCommandStack;

internal static class MixedBatchExample
{
    internal static async Task<int> Run()
    {
        var stack = new CommandStack();
        var value = 0;
        var batch = new BatchCommand.Builder()
            .AddSync(new Add(change => value += change))
            .AddAsync(new AddAsync(change => value += change * 10))
            .AddSync(new Add(change => value += change * 100))
            .Build();
        await stack.ExecuteAsync(batch);
        if (stack.UndoCount != 1 || value != 111)
        {
            throw new InvalidOperationException("The batch should be one history entry.");
        }

        await stack.UndoAsync();
        await stack.RedoAsync();
        return value;
    }

    private sealed class Add : ISyncCommand
    {
        private readonly System.Action<int> _apply;

        public Add(System.Action<int> apply) => _apply = apply;

        public void Do() => _apply(1);

        public void Undo() => _apply(-1);

        public void Redo() => _apply(1);
    }

    private sealed class AddAsync : IAsyncCommand
    {
        private readonly System.Action<int> _apply;

        public AddAsync(System.Action<int> apply) => _apply = apply;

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
}
```

`Run` returns 111.

## MaximumHistory

Null `MaximumHistory` keeps every undo entry. A value below 1 throws `ArgumentOutOfRangeException`. The parameter name is `MaximumHistory`. After a successful execute, undo entries beyond the maximum are dropped from the oldest end. Their `Undo` methods are not called, so their changes stay. Redo entries are not counted toward the trim, and undo and redo never push the redo count above the limit. A successful execute still clears the redo branch before the trim. `CommandExecuted` sees the trimmed `UndoCount`. A failed execute does not trim and does not clear redo. Undo and redo do not trim. `Clear` drops both branches and does not call the commands.

```csharp
using System;
using UniversalCommandStack;

internal static class HistoryLimitExample
{
    internal static int Run()
    {
        var stack = new CommandStack(new CommandStackOptions { MaximumHistory = 2 });
        var value = 0;
        stack.Execute(new Add(change => value += change));
        stack.Execute(new Add(change => value += change));
        stack.Execute(new Add(change => value += change));
        stack.Undo();
        stack.Undo();
        if (stack.UndoCount != 0 || stack.RedoCount != 2)
        {
            throw new InvalidOperationException("Only the two newest entries should remain.");
        }

        return value;
    }

    private sealed class Add : ISyncCommand
    {
        private readonly System.Action<int> _apply;

        public Add(System.Action<int> apply) => _apply = apply;

        public void Do() => _apply(1);

        public void Undo() => _apply(-1);

        public void Redo() => _apply(1);
    }
}
```

`Run` returns 1. The oldest increment is still applied.

## QueueWhenBusy

Leave `QueueWhenBusy` false when the caller must notice overlap, and when a command, a batch child, or an event handler might call back into the same stack. The exception is immediate. Catch it inside a command only when that command should still complete. If `CommandStackBusyException` escapes `Do`, the stack does not record the command.

Set `QueueWhenBusy` when independent asynchronous callers should run one after another. `ExecuteAsync`, `UndoAsync`, and `RedoAsync` then wait in FIFO order instead of throwing. `Execute`, `Undo`, `Redo`, and `Clear` still throw while the gate is held, because a synchronous wait would block the caller. When the stack is idle, a synchronous call still runs inline and returns after the command method returns.

A queued call runs after the operation ahead of it, including that operation's `CommandExecuted` handlers. It sees the history those earlier calls left. An execute ahead of a queued redo clears the redo branch, and the queued redo then fails with `NothingToRedo`. A failure or a `CommandExecuted` exception faults only that call. Later queued calls still run.

Do not await a call back into the same stack from inside the command or handler that holds the gate. With the default options that call throws. With `QueueWhenBusy` the asynchronous call cannot start until the current operation finishes, so awaiting it waits forever. Queue the nested call and let it run after the handler returns.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using UniversalCommandStack;

internal static class QueueExample
{
    internal static async Task<int> Run()
    {
        var stack = new CommandStack(new CommandStackOptions { QueueWhenBusy = true });
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var value = 0;
        var pending = stack.ExecuteAsync(new Wait(gate));
        var queued = stack.ExecuteAsync(new AddAsync(change => value += change));
        try
        {
            stack.Execute(new Add(_ => { }));
            throw new InvalidOperationException("A synchronous call should still be rejected.");
        }
        catch (CommandStackBusyException)
        {
        }

        if (queued.IsCompleted || value != 0)
        {
            throw new InvalidOperationException("The queued command should still be waiting.");
        }

        gate.SetResult(true);
        await pending;
        await queued;
        return value;
    }

    private sealed class Add : ISyncCommand
    {
        private readonly System.Action<int> _apply;

        public Add(System.Action<int> apply) => _apply = apply;

        public void Do() => _apply(1);

        public void Undo() => _apply(-1);

        public void Redo() => _apply(1);
    }

    private sealed class AddAsync : IAsyncCommand
    {
        private readonly System.Action<int> _apply;

        public AddAsync(System.Action<int> apply) => _apply = apply;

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

    private sealed class Wait : IAsyncCommand
    {
        private readonly TaskCompletionSource<bool> _gate;

        public Wait(TaskCompletionSource<bool> gate) => _gate = gate;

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
```

`Run` returns 1 and leaves `UndoCount` at 2. `IsBusy` is true from the start of `pending` until `queued` finishes.

## SynchronizationContext

If the caller has a `SynchronizationContext`, an incomplete command resumes on it. That includes the next batch child, batch compensation, the history update, and `CommandExecuted`. If the caller has no context, the stack does not create one. A real suspension does not finish in the same turn. Pump the context. The library does not call `Task.Run`, `Task.Wait`, or `.Result`.

A queued call captures the context that is current when it is queued and starts on that context. A null captured context stays null. If the thread that finishes the previous operation has a different context, the stack starts the queued call with `ThreadPool.UnsafeQueueUserWorkItem` so the call does not run under that context. If `Post` or that thread-pool queue throws, the queued task faults with the exception and later queued calls still run.

```csharp
using System.Threading;
using System.Threading.Tasks;
using UniversalCommandStack;

internal static class ContextExample
{
    internal static async Task Run(SynchronizationContext context, IAsyncCommand command)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var stack = new CommandStack();
            await stack.ExecuteAsync(command);
            await stack.UndoAsync();
            await stack.RedoAsync();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
}
```

The caller owns the context. The stack uses `SynchronizationContext.Current` at the call and at each await.

## Cancellation

The asynchronous stack methods check the token before they take the gate. An already cancelled token throws `OperationCanceledException` immediately. The call is not queued, history does not change, and an operation that already holds the gate stays busy.

A token cancelled while a call is waiting in the queue completes that call with `OperationCanceledException`. The command does not run. Later queued calls still run.

A token cancelled while the command is running is the command's token. `OperationCanceledException` means the history cursor did not move. A cancelled undo leaves the command undoable. After the exception, `IsBusy` is false unless another queued call is still running. Batch compensation passes `CancellationToken.None`, so a cancelled token does not cancel the rollback.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using UniversalCommandStack;

internal static class CancellationExample
{
    internal static async Task Run()
    {
        var stack = new CommandStack();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            await stack.ExecuteAsync(new AddAsync(), cts.Token);
            throw new InvalidOperationException("A cancelled execute should throw.");
        }
        catch (OperationCanceledException)
        {
        }

        if (stack.UndoCount != 0 || stack.IsBusy)
        {
            throw new InvalidOperationException("Cancellation should leave history empty.");
        }
    }

    private sealed class AddAsync : IAsyncCommand
    {
        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return default;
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
```

## Failure and compensation

A thrown `Do` does not append and does not clear redo. A thrown `Undo` leaves the entry on the undo stack. A thrown `Redo` leaves it on the redo stack. The stack does not compensate a single command. The command owns its partial changes.

A `BatchCommand` compensates children that already finished. A failed `Do` or `Redo` undoes those children from last to first. A failed `Undo` redoes the children it already reversed. If compensation throws, the caller receives `BatchCompensationException`. `InnerException` is the original command failure. `CompensationExceptions` lists the rollback failures. The stack does not record a batch whose `Do` threw.

```csharp
using System;
using UniversalCommandStack;

internal static class CompensationExample
{
    internal static int Run()
    {
        var stack = new CommandStack();
        var first = new Add();
        var batch = new BatchCommand.Builder()
            .AddSync(first)
            .AddSync(new FailDo())
            .Build();
        try
        {
            stack.Execute(batch);
        }
        catch (InvalidOperationException)
        {
        }

        if (first.Value != 0 || stack.UndoCount != 0)
        {
            throw new InvalidOperationException("The finished child should be undone and the batch should be unrecorded.");
        }

        return first.Value;
    }

    private sealed class Add : ISyncCommand
    {
        public int Value { get; private set; }

        public void Do() => Value++;

        public void Undo() => Value--;

        public void Redo() => Value++;
    }

    private sealed class FailDo : ISyncCommand
    {
        public void Do() => throw new InvalidOperationException("do");

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }
}
```

This records a compensation failure:

```csharp
using System;
using UniversalCommandStack;

internal static class CompensationFailureExample
{
    internal static void Run()
    {
        var stack = new CommandStack();
        var batch = new BatchCommand.Builder()
            .AddSync(new FailUndo())
            .AddSync(new FailDo())
            .Build();
        try
        {
            stack.Execute(batch);
            throw new InvalidOperationException("The batch should fail.");
        }
        catch (BatchCompensationException error)
        {
            if (error.InnerException is null || error.CompensationExceptions.Count != 1 || stack.UndoCount != 0)
            {
                throw new InvalidOperationException("Compensation should keep the original failure and leave history unchanged.");
            }
        }
    }

    private sealed class FailDo : ISyncCommand
    {
        public void Do() => throw new InvalidOperationException("do");

        public void Undo()
        {
        }

        public void Redo()
        {
        }
    }

    private sealed class FailUndo : ISyncCommand
    {
        public void Do()
        {
        }

        public void Undo() => throw new InvalidOperationException("undo");

        public void Redo()
        {
        }
    }
}
```

## Common mistakes

- Calling `Undo` or `Redo` for an entry stored by `ExecuteAsync`. Call `UndoAsync` or `RedoAsync`.
- Treating `Redo` as a second name for `Do` when the replay is different work.
- Calling `Execute`, `Undo`, `Redo`, or `Clear` while `IsBusy` is true, including from `Do` or from a command event. The default result is `CommandStackBusyException`. `QueueWhenBusy` does not queue those four methods.
- Awaiting `ExecuteAsync` on the same stack from inside the running command. Default mode throws. Queue mode cannot start that call until the running command returns.
- Blocking on the returned task with `.Result`, `.Wait`, or `.GetAwaiter().GetResult()` while a `SynchronizationContext` must still pump. Await the `ValueTask`.
- Expecting `MaximumHistory` of 0 to mean unlimited. Null means unlimited. A value below 1 throws. Dropped entries are not undone.
- Expecting a failed execute to clear redo, or a failed undo to move the entry.
- Expecting the stack to roll back a single command. Only `BatchCommand` compensates, and only the children that already finished.
- Putting an asynchronous batch in `AddSync`, or calling `Build` with no children.
- Assuming a queued `UndoAsync` or `RedoAsync` sees the history from the moment it was queued. It sees the history after the calls ahead of it.
- Merging or coalescing commands. The library has no merge API. Each successful execute is one history entry, or one entry when the caller builds a `BatchCommand`.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using UniversalCommandStack;

internal static class AsyncEntryNeedsAsyncUndo
{
    internal static async Task Run()
    {
        var stack = new CommandStack();
        await stack.ExecuteAsync(new AddAsync());
        try
        {
            stack.Undo();
            throw new InvalidOperationException("Synchronous undo should reject an asynchronous entry.");
        }
        catch (CommandStackException error) when (error.Kind == CommandStackExceptionKind.SynchronousOperationRequiresAsync)
        {
            await stack.UndoAsync();
        }
    }

    private sealed class AddAsync : IAsyncCommand
    {
        public ValueTask DoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return default;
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
```

For library maintenance, build and test instructions are in `AGENTS.md`.
