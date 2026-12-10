# Microsoft.Dynamic.Interpreter.Test

Runs the dotnet/runtime `System.Linq.Expressions` tests against the DLR interpreter: every `Compile(useInterpreter: true)` goes to `CompilerHelpers.LightCompile` instead.
Only the interpreter counts: `useInterpreter: false` cases are skipped, and on .NET Framework and Mono an upstream test that fails without reaching the interpreter is reported as skipped (BCL differences, including lambdas `LightCompile` hands to the BCL compiler, e.g. calls with ref arguments).
Set `DLR_THRESHOLD` to let lambdas switch to compiled code after that many calls (default: never). `ExpectedFailures.txt` assumes the default, so a low threshold gives unexpected passes.

```
dotnet test --project tests/Microsoft.Dynamic.Interpreter.Test -c Release -f net10.0
dotnet test --project tests/Microsoft.Dynamic.Interpreter.Test -c Release -f net10.0 --filter-method "*SwitchTests.DefaultOnlySwitch*"
```

Use `dotnet test` (or `make.ps1`): running the test executable directly reports each expected failure as skipped, but its totals still count them as failed.

## Expected failures

`ExpectedFailures.txt` lists the tests that fail on the DLR interpreter, grouped by cause. They still run: a failure is reported as skipped, a pass fails the run with "Unexpected pass: remove '...' from ExpectedFailures.txt".
So after fixing an interpreter bug, run the tests and delete the entries they name; a new failure shows up as a `failed ...` line to fix or add.

- Entries are display names without the `System.Linq.Expressions.Tests.` prefix.
- `*` matches any text (a theory whose rows all fail).
- A `?` prefix allows a pass, for theory cases that share a display name with passing ones.
- A `-` prefix skips the test instead of running it, for tests that can't run safely (e.g. huge allocations on Mono).
- `[netfx]`, `[mono]`, `[coreclr]`, `[debug]` or `[release]` limits an entry to that runtime or configuration; `[!mono]` excludes one.

Check net472 (.NET Framework) as well as a .NET target; CI also runs it under Mono.

## Updating upstream

`DotNet/` is an unmodified copy of [dotnet/runtime](https://github.com/dotnet/runtime) `src/libraries/System.Linq.Expressions/tests` at commit `145807f53251a716459278d9481304bb98378956` (`release/10.0`), MIT licensed ([LICENSE.TXT](DotNet/LICENSE.TXT)).

1. Check out the new commit in a dotnet/runtime clone. Use a release branch matching a target here: `main` tests compiler fixes the current .NET doesn't have.
2. Copy whole folders over as-is and check they're byte-identical (`diff -r`); never edit them. `DotNet/.editorconfig` (formatting and analyzers off) is the only addition.
3. Update the commit above, build, run, and update `ExpectedFailures.txt`.

Not ported, since none of their tests reach the interpreter: `DebugInfo/`, `DebuggerTypeProxy/`, `DelegateType/`, `Dynamic/` (its one interpreter test is `InterpreterTest.DynamicExpressionTest` in Microsoft.Dynamic.Test), `DynamicExpression/`, `TrimmingTests/`, `Visitor/`, `CompilerTests.cs`, `DebugViewTests.cs`, `ReadOnlyCollectionBuilderTests.cs`, `TrimCompatibilityTests.cs`, `ILReader/` (apart from `PrivateReflectionHelpers.cs`), and the build files (csproj, `AssemblyInfo.cs`, `default.rd.xml`, `TestExtensions/` apart from `TestOrderAttribute.cs`).

If new upstream code doesn't build, fix it outside `DotNet/`:

- `Shims.cs`: the dotnet/runtime test utilities (`PlatformDetection`, `ActiveIssue` (a no-op: its issues are .NET's, not the DLR's), `ConditionalFact`, ...) and APIs missing from the reference assemblies. APIs missing from .NET Framework go in Meziantou.Polyfill's list in the csproj, or `Shims.cs` if it doesn't have them.
- `TestExtensions/`: xunit v3 versions of upstream's `PerCompilationType`, `InlinePerCompilationType` and `TestOrderer`.
- `Generator/`: intercepts the `Compile(bool)` calls (C# interceptors). A call it can't intercept is error `DLRTEST001`.
