# Testing

Kern has five test layers across six runnable commands covering the lexer, parser/binder/emitter, end-to-end compilation and CLR interop (including `TestAssemblies` inside `HelloWorld.proj`), the packaged CLI, and the packaged MSBuild SDK. All run in [CI](ci-and-releases.md).

## Quick Reference

| Suite | Entry Point | Command |
| --- | --- | --- |
| Lexer unit tests | [`tests/Lexer/Lexer.csproj`](../../tests/Lexer/Lexer.csproj) | `dotnet run --project tests/Lexer/Lexer.csproj --configuration Release` |
| Parser, binder & IL unit tests | [`tests/Parser/Parser.csproj`](../../tests/Parser/Parser.csproj) | `dotnet run --project tests/Parser/Parser.csproj --configuration Release` |
| End-to-end compiler & interop suite | [`tests/HelloWorld/HelloWorld.proj`](../../tests/HelloWorld/HelloWorld.proj) | `dotnet msbuild tests/HelloWorld/HelloWorld.proj` |
| Packaged CLI smoke tests | [`tests/Cli/test_cli.py`](../../tests/Cli/test_cli.py) | `python3 tests/Cli/test_cli.py <kern-exe-or-dll> [ForeignApi.dll]` |
| Packaged SDK tests | [`tests/Sdk/test_sdk.py`](../../tests/Sdk/test_sdk.py) | `python3 tests/Sdk/test_sdk.py <local-nuget-feed>` |
| SDK reference & interop tests | [`tests/Sdk/test_references.py`](../../tests/Sdk/test_references.py) | `python3 tests/Sdk/test_references.py <local-nuget-feed>` |

All Python scripts respect the `KERN_VERSION` environment variable (defaulting to `0.1.5`).

---

## 1. Lexer Tests (`tests/Lexer`)

[`tests/Lexer/Program.cs`](../../tests/Lexer/Program.cs) references `Kern.Compiler` directly and validates:

- `Lexer` base navigation (`Offset`, `Position`, `PeekChar`, `TryReadChar`, `ReadChar`, CR/LF/CRLF handling, null bytes)
- `ITokenStream` contract (`Peek`, `Read`, `IsEnd`, `EOF`)
- `KernLexer` tokenization: whitespace trivia (including `\u00A0`), Unicode identifiers, keywords, operators, punctuation, numeric literals (including scientific notation), string/char literals with escapes, line/block comments, and `TokenKind.BadToken` recovery for invalid/unterminated tokens

Prints `Lexer checks passed.` on exit code `0`.

## 2. Parser, Binder & IL Emission Tests (`tests/Parser`)

[`tests/Parser/Program.cs`](../../tests/Parser/Program.cs) references `Kern.Compiler` directly (with [`tests/HelloWorld/hello.kern`](../../tests/HelloWorld/hello.kern) copied to the output directory) and runs in-memory checks for:

- **Parser**: functions, expressions, precedence, qualified names, chained member calls, classes, fields and visibility, inheritance, constructors with `base(...)`, methods, and exact parse error coordinates/messages
- **Binder**: `BoundCall`, `BoundNew`, `BoundClrCall`, spans, and literal overflow diagnostics
- **Defer unwind**: emits and loads an in-memory assembly verifying LIFO `defer` execution when a CLR exception propagates
- **Value types**: `struct` base type (`ValueType`), `enum` underlying type (`int`) and raw constant values (including `int.MinValue` and `int.MaxValue`)
- **Arrays**: jagged arrays, signatures, `OverflowException` on negative length or oversized `long` index, `IndexOutOfRangeException` on out-of-bounds access
- **Interfaces**: interface metadata, abstract methods, dispatch, and rejection diagnostics for missing/mismatched/private implementations, duplicates, and direct instantiation
- **Virtual overrides**: rejection diagnostics for missing base virtual method, signature/visibility mismatch, non-public/protected `virtual`, and `virtual` on structs
- **CLR properties & indexers**: read-only diagnostics, indexer type errors, external CLR class binding (`System.IO.TextWriter`), and string indexer runtime bounds checks
- **Modules & imports**: mutual imports between `Alpha` and `Beta`, import aliasing (`import Beta as B`), distinct CLR namespaces, ambiguity errors, multiple entry-point rejection, and unknown module errors
- **Checked arithmetic & null checks**: runtime `OverflowException` on `i32` add, `u8` multiply, `i8` negation, and narrowing `as u8`; `NullReferenceException` on `null as string`; `InvalidOperationException` on `null as i32`

## 3. End-to-End Compiler Suite (`tests/HelloWorld/HelloWorld.proj`)

[`tests/HelloWorld/HelloWorld.proj`](../../tests/HelloWorld/HelloWorld.proj) builds `Kern.Compiler.csproj` into a GUID-scoped scratch directory (`tests/HelloWorld/obj/<guid>`), runs three MSBuild targets (`RunCase`, `RejectSource`, `TestAssemblies`), and removes the scratch directory when finished.

It contains **27 `TestCase` items** (all 27 `.kern` files in `tests/HelloWorld/`) and **103 `RejectCase` items**, plus the `TestAssemblies` interop harness.

### `TestCase` Programs (27)

Every program is compiled with `Kern.Compiler.dll build` and executed with `dotnet <name>.dll`; stdout must match `<Expected>` exactly.

| # | File | Expected Output |
| --- | --- | --- |
| 1 | [`hello.kern`](../../tests/HelloWorld/hello.kern) | `Hello, World!` |
| 2 | [`changed.kern`](../../tests/HelloWorld/changed.kern) | `Different "output";!;2147483648;25` |
| 3 | [`variables.kern`](../../tests/HelloWorld/variables.kern) | `14;1;12;-2;-9223372036854775808;from local;!;5;55` |
| 4 | [`interop.kern`](../../tests/HelloWorld/interop.kern) | `Hello, CLR!;42;42;-2147483648;True;2147483648` |
| 5 | [`instances.kern`](../../tests/HelloWorld/instances.kern) | `LANG;True;2A;42;True;shadow` |
| 6 | [`chains.kern`](../../tests/HelloWorld/chains.kern) | `KERN;2a;False;7;3;left-right` |
| 7 | [`classes.kern`](../../tests/HelloWorld/classes.kern) | `before;ctor;Empty;Greeter;ctor;Empty;Empty;user Program` |
| 8 | [`fields.kern`](../../tests/HelloWorld/fields.kern) | `22;63;22;KERN;changed;kern;0` |
| 9 | [`protected.kern`](../../tests/HelloWorld/protected.kern) | `base;child;grandchild;43;41;88` |
| 10 | [`constructors.kern`](../../tests/HelloWorld/constructors.kern) | `base;kern:6!;7` |
| 11 | [`methods.kern`](../../tests/HelloWorld/methods.kern) | `42;42;48;7;3` |
| 12 | [`functions.kern`](../../tests/HelloWorld/functions.kern) | `left;right;43;discarded;2A;42;42` |
| 13 | [`operators.kern`](../../tests/HelloWorld/operators.kern) | `True;False;True;True;True;True;False;True;True;left;False;True;and;True;or;True;False;False;True;True` |
| 14 | [`control-flow.kern`](../../tests/HelloWorld/control-flow.kern) | `120;1;negative;zero;positive;12;22;4;7;8;9` |
| 15 | [`defer.kern`](../../tests/HelloWorld/defer.kern) | `inner;changed;returned;10;tick;1;2;4;done` |
| 16 | [`value-types.kern`](../../tests/HelloWorld/value-types.kern) | `3;11;11;12;11;23;3;0;32;32;32;51;True;True;True` |
| 17 | [`arrays.kern`](../../tests/HelloWorld/arrays.kern) | `0;3;0;index;value;42;7;7;9;Kern;True;True;13;True;6;3;7` |
| 18 | [`interfaces.kern`](../../tests/HelloWorld/interfaces.kern) | `2;3;12;7;10;5;7;5;5;40` |
| 19 | [`virtual-methods.kern`](../../tests/HelloWorld/virtual-methods.kern) | `31;32;90;43;24;65;26;27` |
| 20 | [`clr-properties.kern`](../../tests/HelloWorld/clr-properties.kern) | `6;K;r;n;True;True;42;2A;True;17` |
| 21 | [`nullability.kern`](../../tests/HelloWorld/nullability.kern) | `True;False;empty;0;False;Kern;4;True;4;True;False;0;99;True;7;True;7;42;ok;123` |
| 22 | [`numbers.kern`](../../tests/HelloWorld/numbers.kern) | `-128;255;-32768;65535;42;4294967295;-9223372036854775808;18446744073709551615;1.5;2.25;42;42;5;True;True;5;True` |
| 23 | [`generics.kern`](../../tests/HelloWorld/generics.kern) | `3;42;42;42;kern;7;ok;77;9;hi;ref;11;55` |
| 24 | [`overloads.kern`](../../tests/HelloWorld/overloads.kern) | `i32;i64;string;instance;int;str;KERN;abab` |
| 25 | [`delegates.kern`](../../tests/HelloWorld/delegates.kern) | `42;10;42;12;notified` |
| 26 | [`refs.kern`](../../tests/HelloWorld/refs.kern) | `20;10;99;42;77;1;2` |
| 27 | [`constness.kern`](../../tests/HelloWorld/constness.kern) | `42;5;42` |

### `RejectCase` Programs (103)

Each `RejectCase` writes an inline `.kern` snippet, compiles it, and asserts:

- Exit code is `1`
- Output matches `<Expected>` verbatim (including line and column)
- Neither `<id>.dll` nor `<id>.runtimeconfig.json` is written

The 103 cases cover syntax errors, unbound/duplicate symbols, type mismatches, mixed arithmetic, literal overflows, unsigned negation, CLR type/overload/void errors, class/constructor/`base`/`self` errors, visibility (`private`/`protected`), inheritance cycles, method/function arity and return checks, `main` signature rules, operators, control-flow conditions, `break`/`continue`, block scoping, partial returns, unreachable code, `defer` jump restrictions, struct recursion/inheritance/mutability, enum overflow/member/type rules, arrays, nullability, casts, generics and `class`/`struct` constraints, delegate signature mismatches, `ref` escape and `ref struct` rules, and `const` mutability/contract enforcement.

### `TestAssemblies` (C# -> Kern -> C# Round-Trip)

Tests cross-language compilation and execution using [`tests/Assemblies/`](../../tests/Assemblies/Exports.kern):

| File | Role |
| --- | --- |
| [`Reference/Reference.csproj`](../../tests/Assemblies/Reference/Reference.csproj) | Builds `ForeignApi.dll` (`net8.0`). |
| [`Reference/Arithmetic.cs`](../../tests/Assemblies/Reference/Arithmetic.cs) | Defines `Foreign.Arithmetic` (including a static constructor that writes `KERN_CTOR_MARKER` if ever executed during compilation), `Foreign.IGreeter`, `Foreign.WidgetBase`, `Foreign.CounterBox`, `Foreign.ForeignPoint`, `Foreign.ForeignMode`, and `#nullable disable` `Foreign.LegacyApi.Unannotated`. |
| [`Exports.kern`](../../tests/Assemblies/Exports.kern) | Compiled as `--library --reference ForeignApi.dll` with `KERN_CTOR_MARKER` set. Exports functions, `enum State`, `struct Box`, `class Counter`, `KernGreeter: Foreign.IGreeter`, `KernWidget: Foreign.WidgetBase`, `GenericBox<T>`, delegate helpers, `takeRefRoundtrip`, and `ReadOnlyCounter` (`const fn read()`). |
| [`Consumer/Consumer.csproj`](../../tests/Assemblies/Consumer/Consumer.csproj) | Console app referencing `Exports.dll` (`$(KernAssembly)`) and `ForeignApi.dll` (`$(ForeignAssembly)`). |
| [`Consumer/Program.cs`](../../tests/Assemblies/Consumer/Program.cs) | Verifies no `EntryPoint` on `Exports.dll`, round-trip values (`42`), interface & abstract subclass dispatch, nullable value/reference handling, `NullableAttribute` flags (`1` vs `2`), `GenericBox<int>`, delegates in both directions, `ref` parameter call, and `ConstAttribute` + `IsReadOnlyAttribute` on `ReadOnlyCounter.read`. Prints `C# → Kern → C# passed.`. |

`TestAssemblies` also verifies:

- `Foreign.Arithmetic`'s static constructor never runs during compilation (no marker file created)
- `--library` does not emit `Exports.runtimeconfig.json`
- 7 rejection checks: calling `ref int` without `ref`, calling generic `Identity<T>`, assigning unannotated legacy CLR return to non-nullable `string`, passing `u8[]` to `Span<byte>`, omitting `fn main()` in executable mode, compiling `Exports.kern` without `--reference ForeignApi.dll`, and passing duplicate `--reference ForeignApi.dll` flags (no output DLL written)

## 4. CLI Tests (`tests/Cli/test_cli.py`)

[`tests/Cli/test_cli.py`](../../tests/Cli/test_cli.py) accepts either an installed `kern` executable or a path to `Kern.Compiler.dll` (invoked via `dotnet`), plus an optional second argument specifying a reference DLL (such as `ForeignApi.dll`). It uses a temporary directory with spaces in both directory and source names (`hello world.kern`) and checks:

- Empty invocation, `--help`, `build --help`, `run --help`, and `--version` (matching `KERN_VERSION` or `0.1.5`)
- Exit code `1` for unknown subcommand, missing source, `--library` with `run`, and missing file
- `build` writes `bin/hello world.dll` and `bin/hello world.runtimeconfig.json`
- `run` executes compiled code and reflects subsequent edits
- Failed `run` leaves the previously built DLL byte-for-byte intact
- `build --library` removes any pre-existing `.runtimeconfig.json`
- `-o "custom output"` writes to a custom directory with spaces
- *(When a reference DLL argument is supplied)* `--reference` copies the DLL to `bin/`, runs against it, rejects duplicate `--reference`, and propagates runtime exceptions (`ArgumentOutOfRangeException`)

## 5. SDK Tests (`tests/Sdk/test_sdk.py` and `tests/Sdk/test_references.py`)

Both scripts take a local NuGet feed directory (e.g. `artifacts/packages`, which is gitignored build output and not committed to the repository) and run inside an isolated temporary directory with a private `NUGET_PACKAGES` cache and `NuGet.Config`.

- **[`test_sdk.py`](../../tests/Sdk/test_sdk.py)**: pins the latest installed .NET 8 SDK in `global.json` if present, builds and runs an `Exe` `.kernproj` with custom `AssemblyName`, verifies `bin/ignored.kern` is excluded, checks MSBuild-formatted `other.kern(1,...)` diagnostics for bind/parse/duplicate-`main` errors, verifies incremental rebuild, `dotnet clean`, and `Library` output without `.runtimeconfig.json`.
- **[`test_references.py`](../../tests/Sdk/test_references.py)**: requires a .NET 8 SDK and adds its `FSharp/library-packs` folder to `NuGet.Config`. Tests C#/F# consuming Kern via `ProjectReference`, Kern consuming C#/F#/Kern/framework assemblies via `ProjectReference` (plus rebuild on C# change), Kern `Exe` and `Library` consuming a synthetic NuGet package (`Test.Package` with separate `ref/net8.0/Pkg.dll` and `lib/net8.0/Pkg.dll` and transitive dependency `Test.Leaf`), C#/F# consuming that Kern library, missing package/project reference errors, and unsupported generic CLR call diagnostics.

### Running the Packaged Tool & SDK Locally

```sh
# 1. Pack into artifacts/packages (gitignored build output)
dotnet pack src/Kern.Compiler/Kern.Compiler.csproj --configuration Release --output artifacts/packages
dotnet pack src/Kern.Sdk/Kern.Sdk.csproj --configuration Release --output artifacts/packages

# 2. Test the CLI from the built compiler DLL (or install the tool into a temp path)
python3 tests/Cli/test_cli.py src/Kern.Compiler/bin/Release/net8.0/Kern.Compiler.dll

# 3. Test the packed SDK and reference/interop flows
python3 tests/Sdk/test_sdk.py artifacts/packages
python3 tests/Sdk/test_references.py artifacts/packages
```

## See Also

- [Kern CLI](cli.md)
- [SDK and MSBuild Integration](sdk-and-msbuild.md)
- [CI and Releases](ci-and-releases.md)
- [Documentation Index](../README.md)
