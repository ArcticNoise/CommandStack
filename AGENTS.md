# Agents

UniversalCommandStack is a class library for undo and redo. The stack type is `CommandStack` in the `UniversalCommandStack` namespace. Callers write `new CommandStack()` after `using UniversalCommandStack`.

Use `.cursor/skills/universal-command-stack/SKILL.md` when you are adding undo and redo to a consuming project. This file is for changing the library itself.

## Map

- `src/UniversalCommandStack` contains `CommandStack`, `BatchCommand`, and the public contracts.
- `tests/UniversalCommandStack.Tests` contains the behavior tests.
- `samples/UniversalCommandStack.Samples/GettingStarted.cs` contains the examples that the README and the usage tests run.
- `benchmarks/UniversalCommandStack.Benchmarks` contains the bounded throughput harness and the naive baseline stack.
- `coverlet.runsettings` limits coverage to the `UniversalCommandStack` assembly.
- `scripts/coverage-summary.py` prints line rate, branch rate, and uncovered lines from a Cobertura file.

## Commands

```bash
dotnet test UniversalCommandStack.sln -c Release --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory coverage
python3 scripts/coverage-summary.py --min-line-rate 0.99 --min-branch-rate 0.99 coverage
dotnet build benchmarks/UniversalCommandStack.Benchmarks/UniversalCommandStack.Benchmarks.csproj -c Release
dotnet run -c Release --project benchmarks/UniversalCommandStack.Benchmarks
```

Run the test command and the coverage check locally before opening a pull request. There is no GitHub Actions workflow. The coverage command prints both target frameworks and exits nonzero below the floor. The floor is 0.99 lines and 0.99 branches. The measured rates are 1.0 and 1.0. The floor is not a claim that every future edit will stay at 1.0.

Run the benchmarks on a private machine. Do not publish a package from this repository.

## Invariants

- One operation holds the gate. With the default options, a second call throws `CommandStackBusyException` and is not queued.
- `QueueWhenBusy` is opt-in. `ExecuteAsync`, `UndoAsync`, and `RedoAsync` then wait in FIFO order. Synchronous `Execute`, `Undo`, `Redo`, and `Clear` still throw while the stack is busy. When the stack is idle, a synchronous call still runs inline before it returns.
- The library does not call `Task.Run` and does not block on an incomplete task. A queued operation that captured no `SynchronizationContext` is started with `ThreadPool.UnsafeQueueUserWorkItem` only when the completing thread has a different context.
- Synchronous `Do`, `Undo`, and `Redo` run on the caller before the stack method returns when the stack is idle.
- A completed asynchronous command finishes inline. An incomplete one stays inside the gate until its `ValueTask` finishes. If the caller had a `SynchronizationContext`, the stack resumes on it after that suspension, including the next batch child, compensation, the history update, and `CommandExecuted`. A queued call resumes on the context captured when it was queued. If the caller had none, the stack does not install one. A real suspension is not same-frame.
- History changes only after the command method returns successfully. `CommandExecuted` runs after that change. `CommandExecuting` runs before the command method.
- A successful execute clears the redo branch. A failed execute does not.
- `MaximumHistory` is optional. After a successful execute, the oldest undo entries above that maximum are dropped and their `Undo` methods are not called. The trim happens before `CommandExecuted`. Undo and redo do not trim.
- A batch is one history entry. Children run forward for do and redo, and backward for undo. Compensation of a partial batch uses `CancellationToken.None`. The queue does not run another command between batch children.
- `Undo` and `Redo` reject an entry that was recorded by `ExecuteAsync`.
- The library does not merge or coalesce commands.

## Tests

Add a behavior test for a contract change. Drive `CommandStack` through its public methods. Assert values, history counts, event order, and exception types. Use `TaskCompletionSource` to pause an asynchronous command. Do not use sleeps, CPU spin loops, or parallel stress runs. Keep `samples/UniversalCommandStack.Samples/GettingStarted.cs` and the README examples on the same API.
