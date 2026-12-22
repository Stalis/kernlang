# Kern CLI (`kern`)

The `kern` command-line interface is packaged as a .NET global/local tool by [`Kern.Compiler`](../../src/Kern.Compiler/Kern.Compiler.csproj) (`PackageId`: `Kern.Compiler`, `ToolCommandName`: `kern`, version `0.1.5`, target framework `net8.0`). Its entry point is [`src/Kern.Compiler/Program.cs`](../../src/Kern.Compiler/Program.cs), built on `System.CommandLine` `2.0.0` and `System.Reflection.MetadataLoadContext` `8.0.0`.

## Invocation

```text
kern <command> [source...] [options]
dotnet Kern.Compiler.dll <command> [source...] [options]
```

When invoked with no arguments, `kern` rewrites `args` to `["--help"]` and prints the root help text. Standard `System.CommandLine` options (`--help` / `-h` / `-?` and `--version`) are available.

## Subcommands

| Subcommand | Description |
| --- | --- |
| `build` | Compile one or more Kern source files into a .NET assembly (executable or library). |
| `run` | Compile one or more Kern source files as an executable and run the resulting assembly with `dotnet`. |

## Positional Arguments

| Argument | Arity | Description |
| --- | --- | --- |
| `source` | `0..*` | Kern source files to compile. Required unless sources are supplied via `--source-list`. |

If the combined list of positional `source` arguments and non-whitespace lines from `--source-list` is empty, compilation fails with:

```text
At least one source file is required.
```

## Options

| Option | Alias | Type | Default | Commands | Description |
| --- | --- | --- | --- | --- | --- |
| `--output` | `-o` | `string` | `bin` | `build`, `run` | Directory for build output (created if it does not exist). |
| `--assembly-name` | — | `string?` | Stem of first source file | `build`, `run` | Output assembly base name (without `.dll`). |
| `--reference` | — | `string[]` | `[]` | `build`, `run` | Path to a referenced assembly; may be specified multiple times. |
| `--library` | — | `bool` | `false` | `build` only | Build a class library without an entry point or `.runtimeconfig.json`. |
| `--source-list` | — | `string?` | `null` | `build`, `run` *(hidden)* | Path to a text file containing source file paths, one per line. Blank/whitespace lines are ignored. |
| `--reference-list` | — | `string?` | `null` | `build`, `run` *(hidden)* | Path to a text file containing compile-time reference assembly paths, one per line. Blank/whitespace lines are ignored. |

Passing `--library` to `run` is rejected by command parsing with exit code `1`.

## Assembly Name Validation

When `--assembly-name` is omitted, the compiler uses `Path.GetFileNameWithoutExtension(paths[0])`. Whether supplied explicitly or derived from the first source file, the name must:

- Be non-empty and non-whitespace
- Not be `.` or `..`
- Not contain any character from `Path.GetInvalidFileNameChars()`, `/`, or `\`

Otherwise, the CLI prints `The assembly name must be a valid file name.` to `stderr` and exits with code `1`.

## Source Handling and Diagnostics

Source files are read completely into memory before lexing. Each file is lexed and parsed independently into a `CompilationUnitSyntax`, and all units are bound together via `KernBinder.BindUnits`.

Diagnostic format depends on how sources were passed (see [`SourceLocations.cs`](../../src/Kern.Compiler/SourceLocations.cs)):

- **Single positional source file** (no `--source-list`): `<line>:<column>: <message>`
- **Multiple source files or `--source-list` present**: `<path>(<line>,<column>): error KERN0001: <message>` (MSBuild-compatible diagnostic format, applied via `FileTokenStream`)

Missing source files fail with `Source file not found: <path>`.

## References: `--reference` vs. `--reference-list`

Reference resolution is implemented in [`AssemblyReferences.cs`](../../src/Kern.Compiler/AssemblyReferences.cs) using `MetadataLoadContext`, so referenced assemblies are inspected solely as metadata—static constructors are never executed during compilation.

| Behavior | `--reference` | `--reference-list` |
| --- | --- | --- |
| Compile-time metadata source | Uses the `--reference` paths. | Reads non-whitespace lines from the file. **Replaces** `--reference` for compile-time resolution (`referenceList is null ? references : File.ReadAllLines(referenceList)...`). |
| Default platform assemblies | Pre-populates resolver paths with the host .NET 8 runtime directory (`TRUSTED_PLATFORM_ASSEMBLIES`). | Does **not** pre-populate host runtime paths (`targetReferences: true`). |
| Core assembly name | `typeof(object).Assembly.GetName().Name` | `"System.Runtime"` |
| Forwarded / cross-assembly types | Checks `candidate.Assembly == assembly` during lookup. | Allows type resolution across the target reference set (including type forwards). |
| **Runtime copying to `--output`** | **Yes.** Copies each `--reference` DLL into staging and moves it into `--output` (overwriting existing files), unless the file is already directly in `--output`. | **No.** `--reference-list` skips runtime copying completely; the caller (such as MSBuild in [`Kern.Sdk`](sdk-and-msbuild.md)) is responsible for copying runtime assets. |

### Reference Conflict Checks

Before loading metadata, `AssemblyReferences` validates every reference:

- A reference whose assembly simple name matches the output assembly name (case-insensitive) fails with:
  `Assembly reference '<path>' conflicts with output assembly '<outputName>'.`
- Two references (or a reference and a pre-populated platform assembly) with the same assembly simple name (case-insensitive) fail with:
  `Conflicting assembly references for '<name>': '<other>' and '<path>'.`
- During runtime copying of `--reference` entries, if a referenced file's name matches `<name>.dll` or `<name>.runtimeconfig.json` (case-insensitive), the build fails with:
  `Reference '<reference>' conflicts with an output file.`

## Output Staging and Atomicity

Compilation emits the assembly image into memory first (`KernIlEmitter.Emit`). Only after parsing, binding, and IL emission succeed does the CLI touch the output directory:

1. Ensures the `--output` directory exists.
2. Creates a temporary staging directory named `.kern-<32-hex-guid>` inside `--output`.
3. Writes `<name>.dll` into staging.
4. For executables (`--library` not set), writes `<name>.runtimeconfig.json` into staging:
   ```json
   {"runtimeOptions":{"tfm":"net8.0","framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}
   ```
5. Copies each `--reference` DLL into staging (skipping files already at `<output>/<fileName>`).
6. Moves staged reference DLLs into `--output` with `overwrite: true`.
7. Moves `<name>.dll` into `--output` with `overwrite: true`.
8. If `--library` is set, deletes any existing `<output>/<name>.runtimeconfig.json`; otherwise moves the staged `<name>.runtimeconfig.json` into `--output` with `overwrite: true`.
9. Deletes the staging directory in a `finally` block (ignoring `IOException` and `UnauthorizedAccessException`).

If any error occurs before step 6, previously built artifacts in `--output` remain unchanged.

## Execution (`run`)

After staging succeeds, `kern run` launches the compiled executable:

- Host binary: `DOTNET_HOST_PATH` environment variable if set; otherwise `"dotnet"`.
- Arguments: `[Path.Combine(output, name + ".dll")]` (`UseShellExecute = false`).
- Standard I/O is inherited by the child process.
- The CLI waits for the process to exit and returns its exit code directly.

If starting the host fails, `Process.Start` throws `IOException("Failed to start dotnet.")` (or `Win32Exception`).

## Exit Codes

| Code | Meaning |
| --- | --- |
| `0` | `build` succeeded, `--help`/`--version` succeeded, or `run` launched a program that exited with `0`. |
| `1` | Command-line parse error (e.g., unknown subcommand, `--library` with `run`), or a caught build/runtime-launch error written to `stderr`: `IOException`, `UnauthorizedAccessException`, `ArgumentException`, `BadImageFormatException`, `ParseException`, `CompilationException`, or `Win32Exception`. |
| *Child exit code* | Returned verbatim by `kern run` when the compiled program runs and exits non-zero. |

## Environment Variables

| Variable | Default | Purpose |
| --- | --- | --- |
| `DOTNET_HOST_PATH` | `dotnet` | Path to the .NET host executable used by `kern run`. |

## Examples

```sh
# Build an executable into ./bin/hello.dll and ./bin/hello.runtimeconfig.json
kern build hello.kern

# Build and run with a custom output directory
kern run hello.kern -o out

# Build a library referencing an external .NET assembly (copies ForeignApi.dll to ./lib)
kern build Exports.kern --library --output lib --reference ForeignApi.dll

# Multi-file build with an explicit assembly name
kern build main.kern util.kern --assembly-name MyApp --output dist

# Run directly from the compiler assembly without installing the tool
dotnet Kern.Compiler.dll run hello.kern
```

## Packaging Details

[`src/Kern.Compiler/Kern.Compiler.csproj`](../../src/Kern.Compiler/Kern.Compiler.csproj) configures the tool package:

| Property | Value |
| --- | --- |
| `OutputType` | `Exe` |
| `TargetFramework` | `net8.0` |
| `ImplicitUsings` | `enable` |
| `Nullable` | `enable` |
| `PackAsTool` | `true` |
| `ToolCommandName` | `kern` |
| `PackageId` | `Kern.Compiler` |
| `Version` | `0.1.5` |

Dependencies: `System.Reflection.MetadataLoadContext` `8.0.0`, `System.CommandLine` `2.0.0`.

## See Also

- [SDK and MSBuild Integration](sdk-and-msbuild.md)
- [Testing](testing.md)
- [CI and Releases](ci-and-releases.md)
- [Documentation Index](../README.md)
