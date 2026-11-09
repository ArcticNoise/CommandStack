# Agents

UniversalCommandStack is a class library for undo and redo. The stack type is `CommandStack` in the `UniversalCommandStack` namespace. Callers write `new CommandStack()` after `using UniversalCommandStack`.

Use `.cursor/skills/universal-command-stack/SKILL.md` when you are adding undo and redo to a consuming project. This file is for changing the library itself.

## Map

- `src/UniversalCommandStack` contains `CommandStack`, `BatchCommand`, and the public contracts.
- `tests/UniversalCommandStack.Tests` contains the behavior tests.
- `samples/UniversalCommandStack.Samples/GettingStarted.cs` contains the examples that the README and the usage tests run.
- `benchmarks/UniversalCommandStack.Benchmarks` contains the ShortRun harness.
- `coverlet.runsettings` limits coverage to the `UniversalCommandStack` assembly.
- `scripts/coverage-summary.py` prints line rate, branch rate, and uncovered lines from a Cobertura file.
- `.github/workflows/ci.yml` runs Release tests with coverage and builds the benchmark project.

## Commands

```bash
dotnet test UniversalCommandStack.sln -c Release --settings coverlet.runsettings --collect:"XPlat Code Coverage" --results-directory coverage
python3 scripts/coverage-summary.py --min-line-rate 0.98 --min-branch-rate 0.95 coverage
dotnet build benchmarks/UniversalCommandStack.Benchmarks/UniversalCommandStack.Benchmarks.csproj -c Release
dotnet run -c Release --project benchmarks/UniversalCommandStack.Benchmarks
```

The coverage command prints both target frameworks and exits nonzero below the floor. CI uploads the Cobertura files as the `coverage` artifact. The floor is 0.98 lines and 0.95 branches. The measured rates are higher. The floor is not a claim of full coverage.

Run the benchmarks on a private machine. Do not publish a package from this repository.

## Invariants

- One operation holds the gate. A second call throws `CommandStackBusyException` and is not queued.
- Synchronous `Do`, `Undo`, and `Redo` run on the caller before the stack method returns. The library does not call `Task.Run`.
- A completed asynchronous command finishes inline. An incomplete one stays inside the gate until its `ValueTask` finishes. If the caller had a `SynchronizationContext`, the stack resumes on it after that suspension, including the next batch child, compensation, the history update, and `CommandExecuted`. If the caller had none, the stack does not install one. A real suspension is not same-frame.
- History changes only after the command method returns successfully. `CommandExecuted` runs after that change. `CommandExecuting` runs before the command method.
- A successful execute clears the redo branch. A failed execute does not.
- A batch is one history entry. Children run forward for do and redo, and backward for undo. Compensation of a partial batch uses `CancellationToken.None`.
- `Undo` and `Redo` reject an entry that was recorded by `ExecuteAsync`.

## Tests

Add a behavior test for a contract change. Drive `CommandStack` through its public methods. Assert values, history counts, event order, and exception types. Use `TaskCompletionSource` to pause an asynchronous command. Do not use sleeps, CPU spin loops, or parallel stress runs. Keep `samples/UniversalCommandStack.Samples/GettingStarted.cs` and the README examples on the same API.
