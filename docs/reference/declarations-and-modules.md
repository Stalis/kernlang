# Declarations and Modules

A file can start with `module A.B`, followed by imports and declarations. Imports use `import A.B` or `import A.B as Alias`. Aliased Kern imports resolve through the alias. Compilation may include multiple source files and modules.

```kern
module Example

public fn answer(): i32 { return 42 }

public class Counter {
    private value: i32
    public Counter(value: i32) { self.value = value }
    public fn read(): i32 { return self.value }
}
```

Top-level types, functions, and extension functions default to `internal`; `public` exports them to another assembly. Members default to `private`, with `public`, `protected`, and `internal` available where applicable. A type with no declared constructor receives a public parameterless constructor. Explicit constructors use the enclosing type name, can have access modifiers and parameters, and can chain with `: base(...)`. `init(...)` produces a migration diagnostic. A method named like its type still uses `fn`.

Executable compilation requires one parameterless `fn main()` without a return type. A library does not require an entry point. Free functions are emitted on a static CLR module container. Extension declarations use `fn (self: T) name(...)`.

## Types and members

A class can inherit one base class and implement interfaces. Methods can use `virtual` or `override`. `abstract`, `sealed`, and `static` apply to supported declarations, and a static constructor is written `static TypeName() { ... }`. `readonly struct` gives its instance methods const behavior.

Properties use `name: Type { get; set; }` or accessor bodies. An accessor may narrow visibility. Indexers use `self[index: i32]: Type { ... }`. Explicit interface implementation uses `fn IFace.Method(...) { ... }`. Operators use `public static operator +(a: T, b: T): T { ... }`.

An interface may declare `in` and `out` generic parameters. An enum can specify its storage type, for example `enum Flags: u8 { None = 0, Read = 1 }`. See [CLR Interop](../guide/clr-interop.md) for attributes, P/Invoke, and events.
