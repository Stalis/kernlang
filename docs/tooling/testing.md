# Testing

The repository has six test commands. The end-to-end suite includes the C# → Kern → C# assembly interoperability harness.

| Suite | Command |
| --- | --- |
| Lexer | `dotnet run --project tests/Lexer/Lexer.csproj --configuration Release` |
| Parser, binder, and IL | `dotnet run --project tests/Parser/Parser.csproj --configuration Release` |
| End-to-end and CLR interop | `dotnet msbuild tests/EndToEnd/EndToEnd.proj` |
| CLI | `python3 tests/Cli/test_cli.py <kern-executable-or-dll> [ForeignApi.dll]` |
| SDK | `python3 tests/Sdk/test_sdk.py <local-nuget-feed>` |
| SDK references | `python3 tests/Sdk/test_references.py <local-nuget-feed>` |

The Python scripts use `KERN_VERSION` when set and otherwise default to `0.1.7`. The examples include culture-sensitive numeric output. Run with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` when the host's decimal formatting differs from the expected output.

Each `.kern` file in [examples](../../examples/) is compiled and run by the end-to-end suite. Examples use the `XX_name.kern` naming format and are numbered in a suggested learning order. When adding an example, add a `TestCase` with its expected output to [EndToEnd.proj](../../tests/EndToEnd/EndToEnd.proj); the suite rejects unregistered or missing examples. Each example is compiled separately.

## Coverage

The lexer and parser suites check tokenization, syntax, binding, emitted assemblies, diagnostics, and CLR behavior. The end-to-end project currently contains 31 executable fixtures and 103 rejection cases. It also builds [ForeignApi](../../tests/Assemblies/Reference/Arithmetic.cs), compiles [Exports.kern](../../tests/Assemblies/Exports.kern), and runs a [C# consumer](../../tests/Assemblies/Consumer/Program.cs). Tests include syntax from the historical v0.2 plan, closures, rectangular arrays, CLR events, properties, variance, and explicit interface implementations.

CLI tests cover builds, execution, references, deterministic rebuilds, and preservation of DLL/PDB output after a rejected build. SDK tests cover project builds, references, package references, PDB output, and clean.

## Local package feed

```sh
mkdir -p artifacts/packages
dotnet pack src/Kern.Compiler/Kern.Compiler.csproj --configuration Release --output artifacts/packages
dotnet pack src/Kern.Sdk/Kern.Sdk.csproj --configuration Release --output artifacts/packages
python3 tests/Cli/test_cli.py src/Kern.Compiler/bin/Release/net8.0/Kern.Compiler.dll
python3 tests/Sdk/test_sdk.py "$(pwd)/artifacts/packages"
python3 tests/Sdk/test_references.py "$(pwd)/artifacts/packages"
```

The reference tests need the .NET SDK's F# library packs. CI installs the packaged CLI before running its smoke test. See [CI and Releases](ci-and-releases.md).
