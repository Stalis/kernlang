# CLR Interop

Kern binds CLR types and members from .NET and explicitly referenced assemblies. Imports make namespaces available by name. Pass `--reference path/to/Library.dll` to the CLI or add a `ProjectReference` or `PackageReference` to an SDK project.

```kern
import System.Collections.Generic

fn main() {
    var values = new List<i32>()
    values.Add(42)
    print(values[0])
}
```

CLR methods, constructors, fields, properties, indexers, enums, interfaces, delegates, generic methods, vectors, and rectangular arrays can be used where their signatures are supported. CLR reference nullability is read from metadata; oblivious annotations are treated as nullable.

## Exposing Kern declarations

Top-level types and functions are `internal` by default. Mark declarations `public` for consumers in other assemblies. A free function appears on a CLR static module container. An explicit interface method is attached to the interface method in CLR metadata.

```kern
public interface Source<out T> {
    fn get(): T
}

public class Greeting: Source<string> {
    fn Source<string>.get(): string { return "hello" }
}
```

Properties and indexers are visible to CLR consumers. Refer to [Exports.kern](../../tests/Assemblies/Exports.kern) and the [C# consumer](../../tests/Assemblies/Consumer/Program.cs) for tested examples.

## Attributes, native calls, and events

Attributes use `@Name(...)` and support positional and named arguments. A return attribute appears after the return colon. An `extern fn` with `@DllImport` emits a native import:

```kern
import System.Runtime.InteropServices

@DllImport("libc", EntryPoint: "puts")
extern fn puts(text: string): i32
```

The native library name and function signature must match the target platform. CLR events can be subscribed to and unsubscribed from using `+=` and `-=`. Kern does not provide source syntax for declaring custom events.

See [Semantics and Interop](../reference/semantics-and-interop.md) for call binding and [Limitations and Quirks](../reference/limitations-and-quirks.md) for unsupported CLR signatures.
