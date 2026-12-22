# Kern

Kern is a statically typed programming language that compiles directly to .NET 8 assemblies (ECMA-335 IL) with checked integer arithmetic, explicit nullability, `defer`, value/reference types, `ref struct`, `const` methods, generics, and direct CLR interoperability.

> **Current state:** Version **`0.1.5`** · Target runtime **`net8.0`** · Documentation snapshot at commit `935e98a` (2026-12-22)

## Documentation

Full documentation lives in [`docs/`](docs/README.md):

- **Guides:** [Getting Started](docs/guide/getting-started.md) · [Language Tour](docs/guide/language-tour.md) · [CLR Interop](docs/guide/clr-interop.md)
- **Language Reference:** [Lexical Structure](docs/reference/lexical-structure.md) · [Grammar](docs/reference/grammar.md) · [Types](docs/reference/types.md) · [Declarations & Modules](docs/reference/declarations-and-modules.md) · [Expressions & Operators](docs/reference/expressions-and-operators.md) · [Statements & Control Flow](docs/reference/statements-and-control-flow.md) · [Semantics & Interop](docs/reference/semantics-and-interop.md) · [Limitations & Quirks](docs/reference/limitations-and-quirks.md)
- **Tooling:** [CLI (`kern`)](docs/tooling/cli.md) · [SDK & MSBuild (`Kern.Sdk`)](docs/tooling/sdk-and-msbuild.md) · [Testing](docs/tooling/testing.md) · [CI & Releases](docs/tooling/ci-and-releases.md)
- **Compiler Internals:** [Architecture](docs/internals/architecture.md) · [Binder & Type Checking](docs/internals/binder-and-type-checking.md) · [IL Emission](docs/internals/il-emission.md)

## Quick Start

### With the `kern` CLI

```kern
fn main() {
    print("Hello, World!")
}
```

Run directly from source or compile to a library:

```bash
kern run hello.kern
kern build hello.kern --output out
kern build exports.kern --library --assembly-name MyLib --output out
```

See [CLI Reference](docs/tooling/cli.md) for all commands, flags, reference copying behavior, and exit codes.

### With `Kern.Sdk` (MSBuild / `dotnet`)

```xml
<Project Sdk="Kern.Sdk/0.1.5">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
</Project>
```

```bash
dotnet build
dotnet run
```

`Kern.Sdk` bundles `Kern.Compiler` inside its `tools/` directory, includes `**/*.kern` by default, and supports standard `ProjectReference` and `PackageReference` items for interop with C#, F#, and NuGet libraries. See [SDK and MSBuild](docs/tooling/sdk-and-msbuild.md).

## Key Features (v0.1.5)

- **Types & memory:** `i8`–`i64`, `u8`–`u64`, `f32`, `f64`, `bool`, `char`, `string`, `object`, `Int32`-backed `enum`, `class`, `struct`, `ref struct`, `interface`, SZ-arrays (`T[]`, jagged `T[][]`), and function types `(T...) -> R` (`System.Action`/`System.Func`).
- **Safety:** Checked integer arithmetic (`add.ovf`/`sub.ovf`/`mul.ovf`/`conv.ovf`), no implicit numeric widening, explicit `T?` nullability with flow-sensitive narrowing, `ref` lifetime checking (`Local` vs `Caller`), and `const fn` / `const` receivers.
- **Abstraction:** Modules (`module` / `import [as]`), overloaded free functions, methods, and constructors, extension methods (`fn (self: T) ...`), single class inheritance, `virtual`/`override`, multiple interface implementation, and generics with `class`, `struct`, `new`/`new()`, and type constraints.
- **Control flow:** `if`/`else`, `while`, `break`, `continue`, `return`, and LIFO `defer` lowered to CLR `try`/`finally`.
- **CLR interop:** Direct calls to .NET static/instance methods, properties, single-parameter indexers, constructors, external classes/structs/enums/interfaces, generic types (e.g., `List<Int32>`), SZ-arrays, delegates, `Nullable<T>`, and metadata-driven nullability (`NullableAttribute` / `NullableContextAttribute`).

## Current Boundaries

Notable features not yet implemented at v0.1.5 include `comptime` (reserved keyword only), bitwise/shift operators (lexed but not parsed), `for`/`foreach`/`switch`/`try`/`catch`/`throw`, lambdas, user-defined properties/events/operators, static Kern members, generic variance, multi-dimensional arrays, CLR events/extension methods, and PDB debug symbols. See [Limitations and Quirks](docs/reference/limitations-and-quirks.md) for the complete, source-verified list.

## Repository Layout

```text
src/Kern.Compiler/    Kern compiler & CLI tool (`kern`, net8.0, System.CommandLine + MetadataLoadContext)
src/Kern.Sdk/         MSBuild project SDK (`Kern.Sdk/0.1.5`, bundles compiler under `tools/`)
tests/Lexer/          Lexer unit tests
tests/Parser/         Parser unit tests
tests/HelloWorld/     End-to-end compile/run tests (27 .kern files) & diagnostic rejections (103 cases)
tests/Assemblies/     C# <-> Kern interop library/consumer test harness
tests/Cli/            Packaged `kern` tool tests (Python)
tests/Sdk/            Packaged `Kern.Sdk` & ProjectReference/PackageReference tests (Python)
docs/                 Full English documentation (plus historical plans under docs/plans/)
.github/workflows/    CI build, tests, OIDC NuGet trusted publishing, and GitHub Releases
```

## Running Tests

```bash
dotnet run --project tests/Lexer/Lexer.csproj --configuration Release
dotnet run --project tests/Parser/Parser.csproj --configuration Release
dotnet msbuild tests/HelloWorld/HelloWorld.proj
```

For testing the packaged `kern` tool and `Kern.Sdk` against a local NuGet feed, see [Testing](docs/tooling/testing.md).

## Releases

Tagged pushes (`v*`) from `main` run [`.github/workflows/ci-release.yml`](.github/workflows/ci-release.yml), which verifies version parity across `Kern.Compiler.csproj`, `Kern.Sdk.csproj`, and the Git tag, runs all test suites, publishes both packages to NuGet.org via OIDC Trusted Publishing, and creates a GitHub Release with `SHA256SUMS.txt`. See [CI and Releases](docs/tooling/ci-and-releases.md).
