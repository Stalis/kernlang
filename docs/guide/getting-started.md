# Getting Started

This guide walks through installing and running the **Kern** compiler (`kern`), compiling your first executable and library, and setting up MSBuild projects with `Kern.Sdk`.

> **Snapshot:** Version **`0.1.5`** · Target runtime **`net8.0`** · Verified against commit `935e98a`

## Prerequisites

- **.NET 8 SDK** (`net8.0`). Both `Kern.Compiler` and `Kern.Sdk` currently target `net8.0` only; `Kern.Sdk` fails the build if `TargetFramework` is set to anything else.
- Optional: a local clone of this repository if you want to run the compiler directly from source or run the test suite.

## Hello, World with the `kern` CLI

The compiler is packaged as a .NET global tool named `kern` (`Kern.Compiler` `0.1.5`).

### Option 1: Install the global tool

```bash
dotnet tool install --global Kern.Compiler --version 0.1.5
```

### Option 2: Run from source

From the repository root, invoke the compiler project directly with `dotnet run`:

```bash
dotnet run --project src/Kern.Compiler/Kern.Compiler.csproj -- --help
```

### Write and run your first program

Create `hello.kern` (from [`tests/HelloWorld/hello.kern`](../../tests/HelloWorld/hello.kern)):

```kern
fn main() {
    print("Hello, World!")
}
```

Compile and run it in one step:

```bash
kern run hello.kern
```

Expected output:

```text
Hello, World!
```

To compile without running:

```bash
kern build hello.kern --output out
```

Running `kern build` writes two files into `out/`:

- `hello.dll` — the compiled ECMA-335 IL assembly (named after the first source file unless `--assembly-name` is passed).
- `hello.runtimeconfig.json` — runtime configuration targeting `net8.0` (`Microsoft.NETCore.App` `8.0.0`).

You can execute the built assembly with `dotnet out/hello.dll`.

> **Note:** When `--output` (`-o`) is omitted, output goes to `./bin`. The compiler writes artifacts into a temporary staging directory (`.kern-<guid>`) inside the output directory before moving them into place.

## Common CLI Workflows

### Build a class library

Use `--library` to compile without requiring `fn main()`. Library mode omits `<AssemblyName>.runtimeconfig.json` (and deletes an existing one with that name in the output directory if present):

```bash
kern build exports.kern --library --assembly-name MyLib --output out
```

### Compile multiple source files

Pass multiple `.kern` files as positional arguments:

```bash
kern build math.kern main.kern --assembly-name App --output out
```

When multiple files are passed, diagnostics include the source file path along with line and column numbers.

### Reference external .NET assemblies

Pass `--reference <path>` once per assembly:

```bash
kern build exports.kern --library --reference path/to/ForeignApi.dll --output out
```

Each referenced DLL is also copied into the output directory unless it is already located there. If a reference filename collides with `<AssemblyName>.dll` or `<AssemblyName>.runtimeconfig.json`, the compiler exits with an error.

> **Note:** See the [CLI Reference](../tooling/cli.md) for all flags (including the internal `--source-list` and `--reference-list` flags used by MSBuild), `DOTNET_HOST_PATH`, and exit codes.

## Building with `Kern.Sdk` (MSBuild / `dotnet`)

For multi-file projects, project-to-project references, or NuGet packages, use `Kern.Sdk`. The SDK bundles `Kern.Compiler` inside its `tools/` directory, so you do not need to install `kern` separately.

### Executable project

Create `App.kernproj`:

```xml
<Project Sdk="Kern.Sdk/0.1.5">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
</Project>
```

Place one or more `.kern` files in the project directory (for example `main.kern`), then run:

```bash
dotnet build
dotnet run
```

### Library project

`OutputType` defaults to `Library` and `TargetFramework` defaults to `net8.0` in [`Sdk.props`](../../src/Kern.Sdk/Sdk/Sdk.props), so a minimal library project file is:

```xml
<Project Sdk="Kern.Sdk/0.1.5">
</Project>
```

### Project layout and MSBuild defaults

`Kern.Sdk` automatically includes `**/*.kern` while excluding default MSBuild excludes, `bin/**`, and `obj/**` (see [`Sdk.targets`](../../src/Kern.Sdk/Sdk/Sdk.targets)).

| Property | Default | Notes |
| --- | --- | --- |
| `OutputType` | `Library` | Must be `Exe` or `Library`; other values fail `_ValidateKernProject`. |
| `TargetFramework` | `net8.0` | Must be `net8.0`; other TFMs fail `_ValidateKernProject`. |
| `EnableDefaultKernItems` | `true` | Set to `false` to list `<KernCompile Include="..." />` items manually. |
| `UseAppHost` | `false` | Runs via `dotnet <Assembly>.dll`; no native apphost is produced. |
| `ProduceReferenceAssembly` | `false` | No separate `ref/` assembly is generated. |
| `DebugSymbols` | `false` | PDB debug symbols are not emitted in v0.1.5. |
| `GenerateAssemblyInfo` | `false` | Assembly metadata attributes are not auto-generated. |
| `GenerateTargetFrameworkAttribute` | `false` | `TargetFrameworkAttribute` is not auto-generated. |

To reference C#, F#, other Kern projects, or NuGet packages, add standard `<ProjectReference>` or `<PackageReference>` items inside an `<ItemGroup>`. See the [CLR Interop Guide](clr-interop.md) for complete examples.

## Diagnostics and Errors

`Kern.Compiler` currently uses a fail-fast diagnostic model: it reports the first parse, bind, or I/O error to `stderr` and exits with code `1`. In MSBuild-style single-error format, compiler diagnostics look like:

```text
path/to/file.kern(line,column): error KERN0001: <message>
```

Single-file CLI invocations format locations as `line:column: <message>`.

## Next Steps

- [Language Tour](language-tour.md) — Learn Kern syntax and semantics through verified examples from the test suite.
- [CLR Interop Guide](clr-interop.md) — Call .NET APIs, consume NuGet packages, and export Kern libraries to C# and F#.
- [CLI Reference](../tooling/cli.md) and [SDK and MSBuild](../tooling/sdk-and-msbuild.md) — Detailed tooling reference.
- [Testing](../tooling/testing.md) — Run the compiler, interop, CLI, and SDK test suites.
- [Limitations and Quirks](../reference/limitations-and-quirks.md) — Know the exact boundaries of v0.1.5 before writing production code.
