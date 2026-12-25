# Declarations and Modules

A file can start with `module A.B`, followed by imports and declarations. Imports use `import A.B` or `import A.B as Alias`. Compilation may include multiple source files and modules, and automatically loads `Kern.Comptime` templates embedded in referenced `.dll` assemblies.

```kern
module Example

public fn answer(): i32 { return 42 }

public struct Counter {
    public value: i32
    public fn read(): i32 { return self.value }
}

public fn (self: Counter) doubled(): i32 { return self.value * 2 }
```

Top-level types, functions, and extension functions default to `internal`; `public` exports them to another assembly. Members default to `private`, with `public`, `protected`, and `internal` available where applicable.

Executable compilation requires one parameterless `fn main()` without a return type. A library does not require an entry point. Free functions are emitted on a static CLR module container. Extension declarations use `fn (self: T) name(...)`.

## Supported user-defined declarations

- `struct` (value type): fields (`name: Type` or `name: Type = expr`) and methods (`fn name(...)`). Initialized with struct literals (`Point { x: 1, y: 2 }` or `Point {}`) or regular factory functions.
- `enum` (optional integer backing type, e.g. `enum Flags: u8 { None = 0, Read = 1 }`).
- `interface` (with optional `in`/`out` variance on generic parameters).
- `fn` (free functions, `comptime fn`, extension functions, value-generic `fn foo<T, const N: i32>`).

## Removed C#-style declarations

The following are rejected with explicit diagnostics and must not be declared in Kern source (though CLR types that expose them can still be consumed):
- `class`, `ref struct`, `virtual`/`override`, `abstract`/`sealed` types
- constructors (`TypeName(...)`, `init(...)`, `: base(...)`, static constructors)
- properties (`name: Type { get; set; }`) and indexers (`self[...]: Type { ... }`)
- `operator` declarations

## `comptime` and cross-assembly templates

- `comptime fn` declarations are **not** emitted as CLR methods, keeping the C#-facing assembly API clean.
- Public `comptime fn` and public value-generic `struct`/`fn` templates are stored in the `Kern.Comptime` embedded resource (`KRNC`, format version 2) inside the PE `.dll`.
