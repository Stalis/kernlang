# Kern Documentation

Kern is a statically typed, compact programming language targeting .NET 8 (ECMA-335 IL) with bidirectional CLR interoperability, full compile-time evaluation (`comptime`), value generics (`<T, const N: i32>`), inline fixed-size arrays (`T[N]` via `InlineArrayAttribute`), and cross-assembly `Kern.Comptime` metadata resources.

User-defined declarations are intentionally minimal: `struct`, `enum`, `interface`, free functions `fn`, methods inside `struct`, and extension functions `fn (self: T) ...`. CLR classes, properties, indexers, constructors, and events can be *consumed* directly from .NET assemblies, but cannot be declared in Kern source.

## Guides

- [Getting Started](guide/getting-started.md)
- [Language Tour](guide/language-tour.md)
- [CLR Interop](guide/clr-interop.md)

## Language reference

- [Lexical Structure](reference/lexical-structure.md)
- [Grammar](reference/grammar.md)
- [Types](reference/types.md)
- [Declarations and Modules](reference/declarations-and-modules.md)
- [Expressions and Operators](reference/expressions-and-operators.md)
- [Statements and Control Flow](reference/statements-and-control-flow.md)
- [Semantics and Interop](reference/semantics-and-interop.md)
- [Limitations and Quirks](reference/limitations-and-quirks.md)

## Tooling and internals

- [CLI](tooling/cli.md), [SDK and MSBuild](tooling/sdk-and-msbuild.md), [Testing](tooling/testing.md), and [CI and Releases](tooling/ci-and-releases.md)
- [Architecture](internals/architecture.md), [Binder and Type Checking](internals/binder-and-type-checking.md), and [IL Emission](internals/il-emission.md)
