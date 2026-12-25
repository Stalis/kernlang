# Diagnostics, Limitations, and Quirks

This page describes current boundaries for the redesigned Kern compiler targeting .NET 8.

## Language boundaries

- User-defined `class`, `ref struct`, constructors (`TypeName(...)`, `init(...)`, `: base(...)`), properties, indexers, `virtual`/`override`, and `operator` declarations are intentionally removed and rejected with explicit diagnostics.
- `comptime` evaluation runs over `BoundTree` with default limits of `100_000` steps and recursion depth `64`. It supports primitives, strings, enums, structs, arrays, `if`/`else`, `while`, `break`/`continue`, `defer`, `match`, recursion, `comptime { ... }`, and `comptime assert(cond[, msg])`.
- `const` generic parameters allow `bool`, integers (`i8..i64`, `u8..u64`), `char`, `string`, and `enum`. Floating-point types (`f32`/`f64`) are rejected as specialization keys.
- `T[N]` inline fixed-size arrays require a positive compile-time 32-bit integer `N`.
- `Kern.Comptime` embedded resources use magic `KRNC` and format version `2`. Referencing an assembly with an incompatible format version reports an error.
- `async`/`await`, `yield`, custom Kern event declarations, and a `using` construct are not implemented.
- CLR pointer types, function pointers, and varargs methods are unsupported.
- `print` takes exactly one argument.

## Diagnostics

A single positional source file without `--source-list` reports `line:column: message`. Multiple source files and source-list builds report `path(line,column): error KERN0001: message`. Compilation stops on an error and output publication follows successful emission.
