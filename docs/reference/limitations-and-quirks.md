# Diagnostics, Limitations, and Quirks

This page describes current boundaries for the compiler at `f9f3ef2`. The [v0.2 design plan](../plans/2026-12-22-kern-v0.2-language-and-clr-design.md) records the earlier design and its historical issue identifiers.

## Language boundaries

- `comptime fn` currently supports only top-level functions with primitive (boolean, integer, or floating-point) parameters and return values, evaluated with a bounded step limit. `extern comptime fn`, non-constant arguments, and non-primitive comptime signatures are rejected. `async`/`await`, `yield`, custom Kern event declarations, a `using` construct, and source-level assembly attributes have no language implementation.
- A lambda without a contextual delegate requires explicit parameter types. Captures of `ref` locals, reference parameters, and byref-like values are rejected.
- A local range can be used as a `for` source. Range values cannot be fields, public signature types, or captures.
- Auto-indexers are rejected. Indexer accessors require bodies.
- CLR pointer types, function pointers, varargs methods, and some signatures with required custom modifiers are unsupported.
- CLR references with oblivious nullability metadata are imported as nullable. Explicitly check or cast values as needed.
- `print` takes exactly one argument. It can be shadowed by a matching declared function.
- `init(...)` is no longer constructor syntax. Use `TypeName(...)`.

The lexer and parser impose nesting limits to bound recursion. `return` and bare `throw` are line-sensitive. A line break after either keyword ends the statement.

## Known implementation quirks

- **LQ-B02** — A const-field assignment diagnostic can name the root of a dotted expression, such as `self`, rather than the field being assigned. The check still rejects the mutation.
- **LQ-B06** — In `new T[n][m]`, the second bracket is parsed as an index on the newly allocated vector. Use `new T[rows, cols]` for rectangular allocation and `new T[n][]` for a jagged outer vector.
- **LQ-B07** — The ordinary multi-candidate Kern overload path infers generic arguments through `BuildMethodTypeMap` without the constraint validation performed by the single-candidate path. Check constraints explicitly when relying on overloaded generic calls.
- **LQ-Q03** — Loop nullability invalidation tracks direct local assignments but does not track mutation through `&` aliases. A nullable local can retain stale non-null narrowing after indirect mutation.
- **LQ-Q11** — The flow state after a `while` loop does not apply the condition's false-path narrowing.
- **LQ-Q12** — Runtime negation of a signed minimum integer throws `OverflowException`; the binder handles the corresponding minimum literal separately.

The original issue descriptions are preserved in the Git history before this documentation update. Issues fixed in earlier phases, including LQ-B01, LQ-B03–B05, LQ-B08, LQ-Q04, LQ-Q07, LQ-Q08, LQ-Q13, and LQ-Q14, no longer describe the current implementation.

## Diagnostics

A single positional source file without `--source-list` reports `line:column: message`. Multiple source files and source-list builds report `path(line,column): error KERN0001: message`. Compilation stops on an error and output publication follows successful emission.

Existing tests under [Lexer](../../tests/Lexer/Program.cs), [Parser](../../tests/Parser/Program.cs), [EndToEnd](../../tests/EndToEnd/EndToEnd.proj), and [Assemblies](../../tests/Assemblies/) are the most precise executable examples of supported and rejected behavior.
