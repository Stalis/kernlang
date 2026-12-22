# `Kern.Sdk` and MSBuild Integration

[`Kern.Sdk`](../../src/Kern.Sdk/Kern.Sdk.csproj) is an MSBuild project SDK (`PackageId`: `Kern.Sdk`, `Version`: `0.1.7`) that integrates Kern compilation into the standard `Microsoft.NET.Sdk` build, run, clean, `ProjectReference`, and `PackageReference` lifecycle.

## Package Layout

`Kern.Sdk` **bundles `Kern.Compiler` directly inside `tools/`** rather than declaring it as a NuGet package dependency. This keeps the SDK package self-contained when restored by MSBuild.

In [`src/Kern.Sdk/Kern.Sdk.csproj`](../../src/Kern.Sdk/Kern.Sdk.csproj):

| Property / Item / Target | Value / Purpose |
| --- | --- |
| `TargetFramework` | `net8.0` |
| `PackageId` | `Kern.Sdk` |
| `Version` | `0.1.7` |
| `IncludeBuildOutput` | `false` — no `lib/` assembly is packed for `Kern.Sdk` itself. |
| `SuppressDependenciesWhenPacking` | `true` — prevents emitting package dependencies in the `.nuspec`. |
| `NoWarn` | `$(NoWarn);NU5128` — suppresses the missing `lib/`/`ref/` asset warning for tools/SDK packages. |
| `Sdk/Sdk.props`, `Sdk/Sdk.targets` | Packed into `Sdk/` inside the `.nupkg`. |
| `ProjectReference` to `Kern.Compiler.csproj` | `ReferenceOutputAssembly="false"`, `PrivateAssets="all"` — enforces build order without creating a runtime or package dependency. |
| `PackKernCompiler` target | Runs `BeforeTargets="_GetPackageFiles"`; builds `Kern.Compiler.csproj` for `Configuration=$(Configuration)` and packs `../Kern.Compiler/bin/$(Configuration)/net8.0/*.dll` and `*.json` into `tools/`. |

Resulting `.nupkg` layout:

```text
Kern.Sdk.0.1.7.nupkg
├── Sdk/
│   ├── Sdk.props
│   └── Sdk.targets
└── tools/
    ├── Kern.Compiler.dll
    ├── *.dll
    └── *.json
```

## Minimal Project File

```xml
<Project Sdk="Kern.Sdk/0.1.7">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <AssemblyName>Demo</AssemblyName>
  </PropertyGroup>
</Project>
```

Projects conventionally use the `.kernproj` extension. When `<OutputType>` is omitted, it defaults to `Library`.

## MSBuild Properties (`Sdk/Sdk.props`)

[`src/Kern.Sdk/Sdk/Sdk.props`](../../src/Kern.Sdk/Sdk/Sdk.props) imports `Sdk.props` from `Microsoft.NET.Sdk` and sets the following defaults:

| Property | Default | Overridable | Purpose |
| --- | --- | --- | --- |
| `OutputType` | `Library` | Yes (`Condition == ''`) | Output kind. Only `Exe` and `Library` are supported. |
| `TargetFramework` | `net8.0` | Yes (`Condition == ''`) | Target framework. Only `net8.0` is currently supported. |
| `EnableDefaultKernItems` | `true` | Yes (`Condition == ''`) | Controls automatic inclusion of `**/*.kern` as `KernCompile` items. |
| `GenerateAssemblyInfo` | `false` | Forced | Disables C# assembly-info code generation. |
| `GenerateTargetFrameworkAttribute` | `false` | Forced | Disables `[TargetFramework]` source generation. |
| `ProduceReferenceAssembly` | `false` | Forced | Disables separate `ref/` assembly output. |
| `UseAppHost` | `false` | Forced | Runs executables via `dotnet <AssemblyName>.dll` rather than a native apphost. |
| `DebugSymbols` | `false` in SDK props, `true` in SDK targets | Set by the SDK | Portable PDBs are emitted alongside the DLL. |
| `DebugType` | `portable` | Set by SDK targets | Portable PDB format. |

In [`src/Kern.Sdk/Sdk/Sdk.targets`](../../src/Kern.Sdk/Sdk/Sdk.targets), the library option and assembly version are computed. `AssemblyVersion` takes precedence over `Version` and is passed via `--assembly-version`.

| Property | Condition | Value |
| --- | --- | --- |
| `KernLibraryOption` | `'$(OutputType)' == 'Library'` | `--library` |

## Default Items (`Sdk/Sdk.targets`)

When `$(EnableDefaultKernItems)` is `'true'`, all `.kern` files under the project directory are added automatically:

```xml
<ItemGroup Condition="'$(EnableDefaultKernItems)' == 'true'">
  <KernCompile Include="**/*.kern"
               Exclude="$(DefaultItemExcludes);$(DefaultExcludesInProjectFolder);$(BaseOutputPath)**;$(BaseIntermediateOutputPath)**" />
</ItemGroup>
```

Files under `bin/` (`$(BaseOutputPath)`), `obj/` (`$(BaseIntermediateOutputPath)`), and standard MSBuild default excludes are ignored. To explicitly control the compiled file list, set `<EnableDefaultKernItems>false</EnableDefaultKernItems>` and add `<KernCompile Include="..." />` items manually.

## MSBuild Targets (`Sdk/Sdk.targets`)

[`src/Kern.Sdk/Sdk/Sdk.targets`](../../src/Kern.Sdk/Sdk/Sdk.targets) imports `Sdk.targets` from `Microsoft.NET.Sdk` and defines/overrides three targets:

### `CreateManifestResourceNames`

Empty stub target (`<Target Name="CreateManifestResourceNames" />`) to satisfy `Microsoft.NET.Sdk` without invoking a language-specific resource name task.

### `_ValidateKernProject`

Runs `BeforeTargets="CollectPackageReferences;PrepareForBuild"`. Emits build errors when constraints are violated:

| Condition | Error Message |
| --- | --- |
| `'$(TargetFramework)' != 'net8.0'` | `Kern.Sdk currently supports only net8.0.` |
| `'$(OutputType)' != 'Exe' and '$(OutputType)' != 'Library'` | `Kern.Sdk supports only Exe and Library output types.` |

### `CoreCompile`

Replaces the `Microsoft.NET.Sdk` compiler invocation:

1. Fails with `No Kern source files were found.` if `'@(KernCompile)' == ''`.
2. Ensures `$(IntermediateOutputPath)` exists.
3. Writes `@(KernCompile->'%(FullPath)')` (UTF-8, one path per line) to `$(IntermediateOutputPath)kern.sources`.
4. Writes `@(ReferencePath->'%(FullPath)')` (UTF-8, one path per line) to `$(IntermediateOutputPath)kern.references`.
5. Executes the bundled compiler:
   ```text
   dotnet "<MSBuildThisFileDirectory)../tools/Kern.Compiler.dll" build \
     --reference-list "$(IntermediateOutputPath)kern.references" \
     --source-list "$(IntermediateOutputPath)kern.sources" \
     --assembly-name "$(AssemblyName)" \
     --output "$(IntermediateOutputPath)" \
     $(KernLibraryOption) $(_KernVersionOption)
   ```
6. Registers generated files in `FileWrites` so `dotnet clean` removes them:
   - `$(IntermediateOutputPath)kern.sources`
   - `$(IntermediateOutputPath)kern.references`
   - `$(IntermediateOutputPath)$(AssemblyName).dll`
   - `$(IntermediateOutputPath)$(AssemblyName).pdb`
   - `$(IntermediateOutputPath)$(AssemblyName).runtimeconfig.json`

## Reference Flow and Multi-Language Interop

Because `CoreCompile` passes `--reference-list` (and **not** `--reference`):

1. `Kern.Compiler` inspects only the exact compile-time reference set resolved by MSBuild in `@(ReferencePath)` (including targeting-pack assemblies and `ref/` assemblies from NuGet packages).
2. `Kern.Compiler` does **not** copy any reference DLLs itself—`Microsoft.NET.Sdk` handles copying runtime assets (including `lib/` DLLs from packages and transitive dependencies) into `bin/<Configuration>/net8.0/`.
3. Because `--source-list` is passed, `Kern.Compiler` wraps each lexer in `FileTokenStream`, emitting MSBuild-recognized diagnostics (`<full-path>(<line>,<column>): error KERN0001: <message>`).

The SDK test suite verifies all of the following configurations (see [Testing](testing.md)):

- C# and F# projects consuming a Kern library via `<ProjectReference>`
- A Kern executable consuming C#, F#, another Kern project, and `net8.0` framework assemblies via `<ProjectReference>`
- Kern executables and libraries consuming NuGet packages with distinct `ref/net8.0/` and `lib/net8.0/` DLLs and transitive dependencies via `<PackageReference>`
- C# and F# projects consuming a Kern library that itself depends on a `<PackageReference>`
- Clean errors for missing packages, missing project references, and CLR calls whose generic type arguments cannot be inferred

## Using a Local SDK Feed

When testing locally packed packages from `artifacts/packages/` (which is gitignored build output, not committed to the repository), point NuGet to that directory via a `NuGet.Config`:

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="./artifacts/packages" />
  </packageSources>
</configuration>
```

Then run standard .NET CLI commands:

```sh
dotnet build App.kernproj
dotnet run --project App.kernproj
dotnet clean App.kernproj
```

## See Also

- [Kern CLI](cli.md)
- [Testing](testing.md)
- [CI and Releases](ci-and-releases.md)
- [Documentation Index](../README.md)
