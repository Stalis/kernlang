# Compiler Architecture

> **Snapshot:** Commit `935e98a` · Package `Kern.Compiler` **`0.1.5`** · Target runtime **`net8.0`**

`Kern.Compiler` is a compact, single-assembly, ahead-of-time bytecode compiler written in C# (`8,636` lines across 12 `.cs` files). It parses `.kern` source files, resolves types and members against both Kern modules and .NET assemblies via `MetadataLoadContext`, and writes ECMA-335 PE/IL assemblies directly with `System.Reflection.Metadata`—no Roslyn dependency, no external assembler.

For user-facing documentation, see [CLI (`kern`)](../tooling/cli.md), [SDK and MSBuild (`Kern.Sdk`)](../tooling/sdk-and-msbuild.md), and [Diagnostics, Limitations, and Quirks](../reference/limitations-and-quirks.md).

## End-to-End Compilation Pipeline

`Program.Compile` orchestrates every stage synchronously and fails fast on the first syntax, binding, I/O, or metadata error.

```mermaid
flowchart LR
    Src["Source files (.kern)"] --> Lex["KernLexer : Lexer"]
    Lex --> Wrap{"Multi-file or --source-list?"}
    Wrap -- "Yes" --> FTS["FileTokenStream (adds FilePosition)"]
    Wrap -- "No" --> Parse["KernParser : Parser"]
    FTS --> Parse
    Parse --> AST["CompilationUnitSyntax[]"]

    Refs["--reference / --reference-list"] --> AR{"Any references?"}
    AR -- "Yes" --> MLC["AssemblyReferences (MetadataLoadContext)"]
    AR -- "No" --> Bind["KernBinder.BindUnits"]
    MLC --> Bind
    AST --> Bind

    Bind --> BT["BoundProgram (BoundTree)"]
    BT --> Emit["KernIlEmitter : IlEmitter"]
    Emit --> PE["ManagedPEBuilder (BlobBuilder)"]
    PE --> Stage["Staging dir (.kern-guid)"]
    Stage --> Out[".dll + .runtimeconfig.json? + ref copies"]
```

### Stage-by-Stage Overview

| Stage | Entry point | Input | Output |
| --- | --- | --- | --- |
| 1. CLI & file loading | `Program.cs` (`RootCommand` via `System.CommandLine` `2.0.0`) | CLI args (`build` / `run`), `--source-list`, `--reference-list`, `--reference`, `--assembly-name`, `-o`, `--library` | Validated source path list, assembly name, reference list |
| 2. Lexing | `KernLexer` (`: Lexer`) | `StringReader` over file contents | Pull-based `ITokenStream` of `Token` structs |
| 3. Position wrapping | `FileTokenStream` | `ITokenStream` + file path (only when `paths.Length > 1 \|\| sourceList is not null`) | `ITokenStream` whose tokens carry `FilePosition(Line, Column, Path)` |
| 4. Parsing | `KernParser` (`: Parser`) | `ITokenStream` | `CompilationUnitSyntax` AST per file |
| 5. Reference loading | `AssemblyReferences` | Reference assembly paths (`--reference-list` switches to `targetReferences: true`) | `MetadataLoadContext` and `IReadOnlyList<Assembly>` |
| 6. Binding & type checking | `KernBinder.BindUnits` | `CompilationUnitSyntax[]`, `library`, `assemblies?.Assemblies`, `targetReferences` | `BoundProgram` (modules, declarations, typed bodies, flow-checked CFG) |
| 7. IL & metadata emission | `KernIlEmitter.Emit` | `BoundProgram`, `assemblyName` | `BlobBuilder` holding a complete ECMA-335 PE image |
| 8. Output staging & run | `Program.Compile` | `BlobBuilder`, `outputPath`, reference copies | Atomic moves of `<name>.dll`, `<name>.runtimeconfig.json` (deleted if `--library`), and explicit `--reference` copies; optional `dotnet <dll>` execution |

### Project Dependencies

Defined in [`src/Kern.Compiler/Kern.Compiler.csproj`](../../src/Kern.Compiler/Kern.Compiler.csproj):

| Property / Package | Value | Purpose |
| --- | --- | --- |
| `TargetFramework` | `net8.0` | Compiler host and output runtime |
| `PackAsTool` / `ToolCommandName` | `true` / `kern` | Published as a .NET global tool |
| `PackageId` / `Version` | `Kern.Compiler` / `0.1.5` | NuGet package identity |
| `System.Reflection.MetadataLoadContext` | `8.0.0` | Isolated inspection of referenced .NET assemblies without loading them into the compiler's runtime ALC |
| `System.CommandLine` | `2.0.0` | `build` and `run` subcommand parsing |

`System.Reflection.Metadata`, `System.Reflection.Metadata.Ecma335`, and `System.Reflection.PortableExecutable` come directly from the `net8.0` shared framework.

## Source File Map

All compiler source files live in [`src/Kern.Compiler/`](../../src/Kern.Compiler/):

| File | Lines | Primary types | Responsibility |
| --- | ---: | --- | --- |
| [`Program.cs`](../../src/Kern.Compiler/Program.cs) | 130 | Top-level `CreateCommand`, `Compile` | CLI wiring, multi-file loop, staging/atomic move, `runtimeconfig.json` generation, `run` host launch, top-level exception-to-stderr handler |
| [`SourceLocations.cs`](../../src/Kern.Compiler/SourceLocations.cs) | 24 | `FilePosition`, `SourceLocations`, `FileTokenStream` | File-aware source positions and `KERN0001` diagnostic prefix formatting |
| [`Lexer.cs`](../../src/Kern.Compiler/Lexer.cs) | 153 | `TokenKind`, `SourcePosition`, `Token`, `ITokenStream`, `StringReaderExtensions`, abstract `Lexer` | Reusable pull-based lexer engine: lookahead buffer, UTF-16 offset/line/column tracking (`\r`, `\n`, `\r\n`), single-token peek cache |
| [`KernLexer.cs`](../../src/Kern.Compiler/KernLexer.cs) | 162 | `KernLexer` | Kern lexical grammar: whitespace, `//` and `/* */` comments, identifiers, 31 keywords, integer/float/scientific numbers, string/char literals with escape validation, punctuation, and 1–2 char operators |
| [`Parser.cs`](../../src/Kern.Compiler/Parser.cs) | 105 | abstract `Parser`, `ParseException` | Reusable parser base: whitespace/comment skipping, `Mark`/`Rewind`/`Commit` replay buffer for speculative lookahead, `Peek`/`Read`/`TryRead`/`Expect`/`Unexpected` |
| [`KernParser.cs`](../../src/Kern.Compiler/KernParser.cs) | 739 | `KernParser`, AST record hierarchy (`CompilationUnitSyntax`, `StatementSyntax`, `ExpressionSyntax`, `TypeSyntax`, `QualifiedName`, ...) | Recursive-descent + precedence-climbing parser with depth limits (`MaxBlockDepth = 256`, `MaxArrayDepth = 32`, `ExpressionSyntax.MaxDepth = 256`) |
| [`AssemblyReferences.cs`](../../src/Kern.Compiler/AssemblyReferences.cs) | 66 | `AssemblyReferences` | `MetadataLoadContext` setup, trusted platform assembly conflict detection, friendly `DescribeLoadError` translation |
| [`NullableMetadata.cs`](../../src/Kern.Compiler/NullableMetadata.cs) | 121 | `NullableMetadata` | Reader for `NullableAttribute` and `NullableContextAttribute` flags on imported CLR parameters, return types, fields, properties, and arrays |
| [`BoundTree.cs`](../../src/Kern.Compiler/BoundTree.cs) | 517 | `BoundSpan`, `BoundTypeParameter`, `KernType`, `BoundProgram`, `BoundModule`, `BoundAggregate`, `BoundEnum`, `BoundInterface`, `BoundField`, `BoundRoutine`, `BoundVariable`, `FlowExit`, `BoundStatement` hierarchy, `BoundExpression` / `BoundPlace` hierarchy, `ConversionKind` | Semantic model shared between binder and IL emitter, including generic substitution and struct writability checks |
| [`KernBinder.cs`](../../src/Kern.Compiler/KernBinder.cs) | 4,156 | `KernBinder`, `CompilationException` (+ private `ModuleScope`, `AggregateScope`, `RoutineScope`, `NameScope`, `FileContext`, `ClrSetter`) | Multi-phase semantic analysis, type checking, overload resolution, generics, nullability narrowing, `const`/`ref` checking, and CLR member importing |
| [`IlEmitter.cs`](../../src/Kern.Compiler/IlEmitter.cs) | 969 | abstract `IlEmitter`, `SlotType`, `ParameterSlot` | Reusable ECMA-335 builder: `MetadataBuilder` wrappers, assembly/type/member/typespec/methodspec reference caches, signature encoders, `GenericParam` & `CustomAttribute` finalizers, synthetic attribute definitions, `ManagedPEBuilder` serialization |
| [`KernIlEmitter.cs`](../../src/Kern.Compiler/KernIlEmitter.cs) | 1,494 | `KernIlEmitter` | Kern-specific metadata layout, forward-reference handle reservation, opcode emission, checked arithmetic, nullable helpers, delegate creation/invocation, `defer` → `try`/`finally` lowering |
| **Total** | **8,636** | | |

## Base and Subclass Hierarchies

> **Important:** `Lexer`, `Parser`, and `IlEmitter` are **active abstract base classes**—they are **not** legacy or dead code. Each encapsulates format-independent mechanics and is subclassed directly by its concrete Kern implementation.

```mermaid
flowchart TB
    subgraph FrontEnd["Lexing and Parsing"]
        ITokenStream["ITokenStream (interface)"]
        Lexer["abstract Lexer (Lexer.cs)"]
        KernLexer["KernLexer (KernLexer.cs)"]
        FTS["FileTokenStream (SourceLocations.cs)"]
        Parser["abstract Parser (Parser.cs)"]
        KernParser["KernParser (KernParser.cs)"]

        Lexer -. "implements" .-> ITokenStream
        FTS -. "implements / wraps" .-> ITokenStream
        KernLexer --> Lexer
        KernParser --> Parser
        KernParser -. "consumes" .-> ITokenStream
    end

    subgraph BackEnd["IL Emission"]
        IlEmitter["abstract IlEmitter (IlEmitter.cs)"]
        KernIlEmitter["sealed KernIlEmitter (KernIlEmitter.cs)"]
        KernIlEmitter --> IlEmitter
    end
```

### How Each Pair Splits Responsibility

- **`Lexer` → `KernLexer`**
  - `Lexer` maintains the `StringReader` lookahead queue, tracks UTF-16 code-unit `Offset` / `Line` / `Column` (handling `\r`, `\n`, and `\r\n`), and caches one peeked token for `ITokenStream.Peek()`.
  - `KernLexer` implements `ReadToken()` and recognizes Kern's 31 keywords, literals, comments, and operators. See [Lexical Structure](../reference/lexical-structure.md).
  - `FileTokenStream` decorates any `ITokenStream` to replace `SourcePosition` with `FilePosition` when compiling multiple files or via `--source-list`.
- **`Parser` → `KernParser`**
  - `Parser` filters out `TokenKind.Whitespace` and `TokenKind.Comment`, provides `Mark()` / `Rewind()` / `Commit()` backed by a `replay` list and `marks` stack, and throws `ParseException` with `SourceLocations.Format` prefixes.
  - `KernParser` implements top-level declarations, statements, types, and precedence-climbing expressions. It uses `Mark`/`Rewind`/`Commit` inside `TryParseExpressionTypeArguments` to disambiguate `<T>` generic calls/names from the `<` comparison operator. See [Grammar](../reference/grammar.md).
- **`IlEmitter` → `KernIlEmitter`**
  - `IlEmitter` owns `MetadataBuilder`, `BlobBuilder`, `MethodBodyStreamEncoder`, reference-deduplication dictionaries, `EncodeSlot` / `EncodeClrType`, contract assembly remapping (`ResolveExportAssembly`), `FinalizeGenericParameters()`, `FinalizeCustomAttributes()`, synthetic attribute type emission, and `BuildAssembly()` (`ManagedPEBuilder`).
  - `KernIlEmitter` passes `customDefaultModule: true` to `base(...)` so it can lay out one static class per Kern module instead of the base class's single default `<KernProgram>` / `Kern.<assemblyName>` type, pre-reserves `TypeDef` and `MethodDef` handles for forward references, and lowers every `BoundStatement` and `BoundExpression` to IL instructions.

## Error Model & Diagnostics

The compiler uses a strict fail-fast exception model (no error recovery, no warnings, no PDB emission):

- `ParseException` (in `Parser.cs`) carries an optional `SourcePosition?` and is formatted with `SourceLocations.Format`.
- `CompilationException` (in `KernBinder.cs`) is thrown by `KernBinder` and `AssemblyReferences`.
- `SourceLocations.Format(SourcePosition)` produces:
  - `<path>(<line>,<column>): error KERN0001: ` for `FilePosition` (multi-file builds and `--source-list`, including SDK builds).
  - `<line>:<column>: ` for plain `SourcePosition` (single-file CLI invocation without `--source-list`).
- `Program.Compile` catches `IOException`, `UnauthorizedAccessException`, `ArgumentException`, `BadImageFormatException`, `ParseException`, `CompilationException`, and `Win32Exception`, writes `error.Message` to `stderr`, and returns exit code `1`.

See [Diagnostics, Limitations, and Quirks](../reference/limitations-and-quirks.md) for the full diagnostic contract and known bugs.

## Output Staging Strategy

`Program.Compile` avoids leaving half-written artifacts in the output directory:

1. Creates a temporary staging directory `.kern-<guid>` inside `outputPath`.
2. Writes `<name>.dll` into the staging directory from `BlobBuilder.WriteContentTo`.
3. For executables (`!library`), writes `<name>.runtimeconfig.json` targeting `Microsoft.NETCore.App` `8.0.0` (`tfm`: `"net8.0"`).
4. Copies each explicit `--reference` file into staging unless its resolved path is already directly inside `outputPath` or collides case-insensitively with `<name>.dll` or `<name>.runtimeconfig.json`.
5. Moves reference copies and `<name>.dll` into `outputPath` with `overwrite: true`; deletes `<name>.runtimeconfig.json` if building a library, otherwise moves it in.
6. Removes the staging directory in `finally` (ignoring `IOException` and `UnauthorizedAccessException`).
7. When invoked via `kern run`, launches `Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet"` with `<outputPath>/<name>.dll` and forwards its exit code.

## Where to Go Next

- [Binder and Type Checking](binder-and-type-checking.md) — `KernBinder.BindProgram` phases, `BoundTree` model, `AssemblyReferences`, and `NullableMetadata`.
- [IL Emission](il-emission.md) — Metadata reservation order, opcodes, checked arithmetic, `defer` lowering, and synthesized attributes.
- [Language Reference: Semantics and Interop](../reference/semantics-and-interop.md) — Normative type and interop rules enforced by the binder.
