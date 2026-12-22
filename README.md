# Kern

Kern is a statically typed programming language that compiles directly to .NET 8 assemblies (ECMA-335 IL) with checked integer arithmetic, explicit nullability, `defer`, value/reference types, `ref struct`, `const` methods, generics, and direct CLR interoperability.

> **Current state:** The compiler and SDK projects declare package version **0.1.7** and target **net8.0**. The current development tree includes features from the historical v0.2 language and CLR integration design; the future 0.2.0 direction is separate. Package availability depends on the configured feed.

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
<Project Sdk="Kern.Sdk/0.1.7">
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

## Language and CLR integration

- **Types and safety:** fixed-width integers, floating-point types, CLR Decimal, classes, structs, interfaces, enums, tuples, generics, nullable types, vectors and rectangular arrays, managed references, and const views.
- **Control flow:** conditional branches, loops, ranges, match, exceptions, and LIFO defer.
- **Abstraction:** lambdas and closures, properties and indexers, operator overloads, extension methods, variance, named and default arguments, and reference parameters.
- **CLR interop:** direct CLR member calls, CLR event subscriptions, explicit interface implementations, attributes, and P/Invoke.
- **Tooling:** executable and library builds, Portable PDB output, deterministic MVIDs, and MSBuild project and package references.

See [Limitations and Quirks](docs/reference/limitations-and-quirks.md) for current boundaries.

## Repository Layout

The files in [`examples/`](examples/) are numbered in a suggested learning order, from basic programs to advanced language and CLR features. Each is compiled and run separately by the end-to-end tests.

```text
src/Kern.Compiler/    Kern compiler & CLI tool (`kern`, net8.0, System.CommandLine + MetadataLoadContext)
src/Kern.Sdk/         MSBuild project SDK (`Kern.Sdk/0.1.7`, bundles compiler under `tools/`)
tests/Lexer/          Lexer unit tests
tests/Parser/         Parser unit tests
examples/             Runnable Kern examples, validated by the end-to-end tests
tests/EndToEnd/       End-to-end compile/run and diagnostic tests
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
dotnet msbuild tests/EndToEnd/EndToEnd.proj
```

For testing the packaged `kern` tool and `Kern.Sdk` against a local NuGet feed, see [Testing](docs/tooling/testing.md).

## Releases

Tagged pushes (`v*`) from `main` run [`.github/workflows/ci-release.yml`](.github/workflows/ci-release.yml), which verifies version parity across `Kern.Compiler.csproj`, `Kern.Sdk.csproj`, and the Git tag, runs all test suites, publishes both packages to NuGet.org via OIDC Trusted Publishing, and creates a GitHub Release with `SHA256SUMS.txt`. See [CI and Releases](docs/tooling/ci-and-releases.md).
