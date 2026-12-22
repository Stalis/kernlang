# CLR Interop Guide

Kern compiles directly to ECMA-335 IL on **`net8.0`** with no FFI shim. This guide covers calling .NET APIs, referencing external assemblies and NuGet packages, and exporting Kern libraries to C# and F#.

> **Snapshot:** Version **`0.1.5`** · Target runtime **`net8.0`** · Verified against commit `935e98a`

For normative binding and metadata rules, see [Semantics and Interop](../reference/semantics-and-interop.md).

## Calling .NET Static APIs

You can reference types by full CLR name (for example `System.Console`) or omit the `System.` prefix when `System` is in scope (for example `Console`, `String`, `Int32`).

From [`tests/HelloWorld/interop.kern`](../../tests/HelloWorld/interop.kern):

```kern
fn main() {
    var message: System.String = String.Concat("Hello, ", "CLR!")
    System.Console.WriteLine(message)
    var count: Int32 = 6 * 7
    var parsed: System.Int32 = System.Int32.Parse("7")
    Console.WriteLine(System.Math.Max(count, parsed))
    System.Console.WriteLine(System.Math.Abs(-count))
    count = -2147483648
    System.Console.WriteLine(count)
    System.Console.WriteLine(System.String.IsNullOrEmpty(""))
    System.Math.Abs(-1)
    System.Console.WriteLine(2147483648)
}
```

Output: `Hello, CLR!`, `42`, `42`, `-2147483648`, `True`, `2147483648`.

For other namespaces, add an `import` directive at the top of the file (for example `import System.Collections.Generic`, as in [`tests/HelloWorld/generics.kern`](../../tests/HelloWorld/generics.kern)).

## Instance Methods, Properties, Indexers, and Shadowing

Instance methods work on strings, primitives, booleans, and objects, and can be chained freely. From [`tests/HelloWorld/instances.kern`](../../tests/HelloWorld/instances.kern) and [`tests/HelloWorld/chains.kern`](../../tests/HelloWorld/chains.kern):

```kern
fn main() {
    var text = " kern "
    text.Trim().ToLowerInvariant()
    print(text.Trim().ToUpperInvariant())
    print(System.Int32.Parse("42").ToString("X").ToLowerInvariant())
    print(System.Int32.Parse("42").Equals(System.Int32.Parse("7").GetHashCode()))
    var result: Int32 = 1 + 2 * System.Int32.Parse("3").GetHashCode()
    print(result)
    print((1 + 2).ToString())
    print(System.String.Concat(" left ".Trim(), "-", " right ".Trim()))
}
```

Output: `KERN`, `2a`, `False`, `7`, `3`, `left-right`.

CLR properties (getters and setters) and single-argument indexers (such as `string[Int32]`) use standard member and bracket syntax. Local variables shadow short CLR type names (for example `Environment` below), while full `System.Environment` remains accessible.

From [`tests/HelloWorld/clr-properties.kern`](../../tests/HelloWorld/clr-properties.kern):

```kern
class Settings { public ExitCode: i64 }

fn main() {
    var text = "Kern😀"
    var size: Int32 = text.Length
    print(size)
    print(text[0])
    var offset: Int32 = 2
    print(text[offset])
    print(" Kern ".Trim()[3])
    print(System.Char.IsHighSurrogate(text[4]))
    print(System.Char.IsLowSurrogate(text[5]))

    var saved = System.Environment.ExitCode
    defer { System.Environment.ExitCode = saved }
    System.Environment.ExitCode = 42
    print(Environment.ExitCode)
    print(System.Environment.ExitCode.ToString("X"))
    var zero: Int32 = 0
    print(System.Environment.NewLine.Length > zero)

    var Environment = new Settings()
    Environment.ExitCode = 17
    print(Environment.ExitCode)
}
```

Output: `6`, `K`, `r`, `n`, `True`, `True`, `42`, `2A`, `True`, `17`.

Notice that `text.Length` is `6` and indexing returns UTF-16 `char` code units, matching `System.String` on .NET.

## Referencing External Assemblies with `kern`

Pass `--reference <path>` for each external DLL:

```bash
dotnet build tests/Assemblies/Reference/Reference.csproj --output out
kern build tests/Assemblies/Exports.kern --library --reference out/ForeignApi.dll --output out
```

Key behaviors enforced by [`AssemblyReferences.cs`](../../src/Kern.Compiler/AssemblyReferences.cs) and [`Program.cs`](../../src/Kern.Compiler/Program.cs):

- **Metadata-only inspection:** The compiler loads references using `System.Reflection.MetadataLoadContext`, so static constructors in referenced assemblies **never run during compilation** (verified by the `KERN_CTOR_MARKER` check in [`tests/Assemblies/Reference/Arithmetic.cs`](../../tests/Assemblies/Reference/Arithmetic.cs)).
- **No duplicate names:** Passing two references with the same simple assembly name—or a reference whose assembly name matches the output assembly—fails with a diagnostic error.
- **Runtime copying:** The CLI copies each `--reference` DLL into the output directory unless it is already there.

## Referencing Projects and Packages with `Kern.Sdk`

With `Kern.Sdk/0.1.5`, you use standard MSBuild `<ProjectReference>` and `<PackageReference>` items. The following patterns are all exercised in [`tests/Sdk/test_references.py`](../../tests/Sdk/test_references.py).

### Kern consuming C#, F#, and Kern libraries

```xml
<Project Sdk="Kern.Sdk/0.1.5">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../CsLib/CsLib.csproj" />
    <ProjectReference Include="../FsLib/FsLib.fsproj" />
    <ProjectReference Include="../Klib/Klib.kernproj" />
  </ItemGroup>
</Project>
```

```kern
fn main() {
    print(Foreign.Api.Value() + Other.Api.Value())
    print(Kern.Klib.answer())
    print(System.IO.File.Exists("App/main.kern"))
}
```

### C# and F# consuming a Kern library

Reference the `.kernproj` directly from `.csproj` or `.fsproj`:

```xml
<ItemGroup>
  <ProjectReference Include="../Klib/Klib.kernproj" />
</ItemGroup>
```

In C#:

```csharp
System.Console.WriteLine(Kern.Klib.answer());
```

In F#:

```text
printfn "%d" (Kern.Klib.answer())
```

### Consuming NuGet packages

```xml
<Project Sdk="Kern.Sdk/0.1.5">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Test.Package" Version="1.0.0" />
  </ItemGroup>
</Project>
```

MSBuild resolves compile-time `ref/` assemblies separately from runtime `lib/` assemblies (passed to the compiler via `--reference-list`), and copies both the package DLL and its transitive dependencies into the output directory.

## Exporting Kern Libraries to C#

### Where exported symbols live

In [`KernIlEmitter.cs`](../../src/Kern.Compiler/KernIlEmitter.cs), emitted top-level functions are placed on a public static class determined by `module` and build mode:

| Source declaration | Mode | CLR container type |
| --- | --- | --- |
| No `module` header | `--library` | `Kern.<AssemblyName>` (public static class) |
| No `module` header | Executable | `<KernProgram>` (non-public static class) |
| `module Foo.Bar` | Either | `Foo.Bar.Module` (or `Foo.Bar.__Module` if a type named `Module` exists in that module) |

Classes, structs, enums, and interfaces declared without a `module` header are emitted in the global namespace; those declared inside `module Foo.Bar` are emitted in namespace `Foo.Bar`.

### Bidirectional interop example

Given the C# API in [`tests/Assemblies/Reference/Arithmetic.cs`](../../tests/Assemblies/Reference/Arithmetic.cs) (interfaces, abstract classes, structs, enums, nullable APIs, and `ref` methods), [`tests/Assemblies/Exports.kern`](../../tests/Assemblies/Exports.kern) shows every major interop pattern in one library:

```kern
fn answer(): Int32 {
    var initial = Foreign.Arithmetic.Initial
    Foreign.Arithmetic.RejectNegative(initial)
    return Foreign.Arithmetic.Increment(initial)
}

fn nonNullText(s: string): string {
    return Foreign.Arithmetic.EchoNonNull(s)
}

fn maybeText(s: string?): string? {
    return Foreign.Arithmetic.MaybeEcho(s)
}

fn nullableInt(n: i32?): i32? {
    return n
}

fn doubleSum(): i32 {
    var items = new i32[2]
    items[0] = 10
    items[1] = 11
    var doubled = Foreign.Arithmetic.DoubleAll(items)
    return doubled[0] + doubled[1]
}

class KernGreeter: Foreign.IGreeter {
    public fn Greet(name: string): string {
        return System.String.Concat("Hello, ", name)
    }
}

class KernWidget: Foreign.WidgetBase {
    init(seed: i32): base(seed) {}
    public override fn Label(): string { return "kern-widget" }
    public override fn Compute(value: i32): i32 { return self.Seed + value + 10 }
}

class GenericBox<T> {
    public value: T
    init(value: T) { self.value = value }
    public fn get(): T { return self.value }
}

fn addOne(x: i32): i32 { return x + 1 }
fn makeIncrementer(): (i32) -> i32 { return addOne }
fn callDelegate(f: (i32) -> i32, x: i32): i32 { return f(x) }

fn takeRefRoundtrip(x: i32): i32 {
    var v: i32 = x
    Foreign.Arithmetic.TakeRef(ref v)
    return v
}

struct ReadOnlyCounter {
    public count: i32
    init(count: i32) { self.count = count }
    public const fn read(): i32 { return self.count }
}
```

From C# ([`tests/Assemblies/Consumer/Program.cs`](../../tests/Assemblies/Consumer/Program.cs)), you consume all of those seamlessly:

```csharp
Foreign.IGreeter greeter = new KernGreeter();
var greeting = greeter.Greet("CLR"); // "Hello, CLR"

Foreign.WidgetBase widget = new KernWidget(30);
var label = widget.Label();     // "kern-widget"
var value = widget.Compute(2);  // 42

var gbox = new GenericBox<int>(42);
var boxedValue = gbox.get();    // 42

Func<int, int> fromKern = Kern.Exports.makeIncrementer();
var inc = fromKern(41);         // 42
var doubled = Kern.Exports.callDelegate(x => x * 2, 21); // 42

var afterRef = Kern.Exports.takeRefRoundtrip(41); // 42
```

### Metadata emitted for C# consumers

Verified directly in [`tests/Assemblies/Consumer/Program.cs`](../../tests/Assemblies/Consumer/Program.cs):

- **Nullability:** Kern emits `System.Runtime.CompilerServices.NullableAttribute` on library parameters and return values (`1` for non-nullable like `string`, `2` for nullable like `string?`).
- **Oblivious CLR references:** When importing from `#nullable disable` assemblies (such as `Foreign.LegacyApi.Unannotated`), reference types are treated as nullable in Kern rather than assumed non-null.
- **Readonly `const fn`:** On structs, `const fn` emits both `Kern.Runtime.CompilerServices.ConstAttribute` and `System.Runtime.CompilerServices.IsReadOnlyAttribute`, so C# recognizes them as `readonly` struct methods and Kern recognizes `const` annotations when re-importing Kern libraries.

## Current Interop Limitations

Keep these v0.1.5 boundaries in mind when integrating with existing .NET libraries:

- **Calling `ref` parameters requires `ref`:** Passing `x` instead of `ref x` to a CLR method such as `Foreign.Arithmetic.TakeRef(ref int)` fails at compile time.
- **Unsupported CLR generic / byref-like signatures:** Calling CLR methods whose generic type arguments cannot be resolved cleanly (such as `System.Array.Empty()` without supported instantiation) or methods taking `Span<T>` / byref-like types in unsupported positions fails with a diagnostic.
- **No CLR events or CLR extension methods:** Extension methods declared with C#'s `this` parameter syntax are not automatically surfaced as instance methods in Kern, and CLR events cannot be subscribed to directly.
- **No multi-dimensional arrays:** `T[,]` is unsupported; use jagged arrays (`T[][]`).
- **Target framework:** `net8.0` only.

See [Limitations and Quirks](../reference/limitations-and-quirks.md) for the complete list and [Binder and Type Checking](../internals/binder-and-type-checking.md) for how `AssemblyReferences` and `NullableMetadata` work internally.
