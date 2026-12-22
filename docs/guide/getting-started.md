# Getting Started

Kern compiles source to .NET 8 assemblies. The repository currently declares compiler and SDK package version `0.2.0`. The v0.2 language design label refers to the current development work and does not by itself indicate a published package version.

## Build and run a file

Create `hello.kern`:

```kern
fn main() {
    print("Hello, World!")
}
```

With a locally available compiler:

```sh
dotnet run --project src/Kern.Compiler/Kern.Compiler.csproj -- run hello.kern
dotnet run --project src/Kern.Compiler/Kern.Compiler.csproj -- build hello.kern --output out
```

A build writes a DLL and Portable PDB. Executable builds also write a runtime configuration file. A library build uses `--library` and does not require `main`.

The tool can also be installed from a feed that contains the desired `Kern.Compiler` package:

```sh
dotnet tool install --global Kern.Compiler --version 0.2.0
kern run hello.kern
```

Package availability and its contents depend on the configured NuGet feed.

## Use the SDK

A project can use the locally available `Kern.Sdk` package:

```xml
<Project Sdk="Kern.Sdk/0.2.0">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
  </PropertyGroup>
</Project>
```

Place `.kern` files next to the project and run `dotnet build` or `dotnet run`. The SDK includes Kern files by default and supports project and package references. It emits a Portable PDB with the assembly. See [SDK and MSBuild](../tooling/sdk-and-msbuild.md) for configuration and [CLI](../tooling/cli.md) for direct compilation.
