# Kern Documentation

Technical documentation for the **Kern** programming language, its compiler (`Kern.Compiler`), MSBuild SDK (`Kern.Sdk`), tooling, and internals.

> **Snapshot:** Commit [`935e98a`](../README.md) (`935e98a9f583b6db61c0f0823ef6217d7b325a27`, 2026-12-22) · Package version **`0.1.5`** · Target runtime **`net8.0`** (ECMA-335 IL)

This documentation reflects the **actual implemented state** of the codebase at this commit—not aspirational design notes. Known gaps, reserved keywords, and verified compiler quirks are documented explicitly.

## Start Here

- **New to Kern?** Start with [Getting Started](guide/getting-started.md), then skim the [Language Tour](guide/language-tour.md).
- **Working with .NET?** Read the [CLR Interop Guide](guide/clr-interop.md) and [Semantics and Interop](reference/semantics-and-interop.md).
- **Need exact language rules?** Browse the [Language Reference](#language-reference) (Go-style normative specs and tables, Zig-style implementation honesty).
- **Building, testing, or releasing?** Check [Tooling & Infrastructure](#tooling--infrastructure).
- **Hacking on the compiler?** Read [Compiler Internals](#compiler-internals).

## Documentation Map

### Guide

Progressive walkthroughs focused on writing real Kern programs and libraries.

- [Getting Started](guide/getting-started.md) — Install `kern` and `Kern.Sdk/0.1.5`, build executables and libraries, project layouts.
- [Language Tour](guide/language-tour.md) — Feature-by-feature tour built on verified examples from the test suite.
- [CLR Interop Guide](guide/clr-interop.md) — Consuming .NET APIs, `ProjectReference` / `PackageReference`, and exporting Kern libraries to C#.

### Language Reference

Normative specification of syntax, types, semantics, diagnostics, and current boundaries.

- [Lexical Structure](reference/lexical-structure.md) — Source positions, whitespace, comments, identifiers, all 31 keywords, tokens, literals, and escapes.
- [Grammar](reference/grammar.md) — Complete EBNF grammar matching `KernParser.cs`, nesting limits, and syntax quirks.
- [Types](reference/types.md) — Built-in primitives and CLR mappings, enums, classes, structs, `ref struct`, interfaces, arrays, function/delegate types, generics, nullability, `const`, and `ref`.
- [Declarations and Modules](reference/declarations-and-modules.md) — `module`, `import` / `as`, functions, extension methods, aggregates, constructors, visibility, `virtual`/`override`, and `fn main()`.
- [Expressions and Operators](reference/expressions-and-operators.md) — Literals, contextual typing, postfix chains, operator precedence, checked arithmetic, casts, delegates, `ref`, and `print`.
- [Statements and Control Flow](reference/statements-and-control-flow.md) — Blocks, `var`, assignment, `if`/`else`, `while`, `break`/`continue`, `defer`, `return`, reachability, and flow-sensitive null narrowing.
- [Semantics and Interop](reference/semantics-and-interop.md) — Assignability, explicit conversions, overload scoring, extension resolution priority, `const` rules, `ref` lifetimes, CLR import rules, and `NullableMetadata`.
- [Diagnostics, Limitations, and Quirks](reference/limitations-and-quirks.md) — Diagnostic format (`KERN0001`), fail-fast model, reserved/unimplemented features, and the authoritative list of verified compiler bugs and quirks.

### Tooling & Infrastructure

Commands, MSBuild integration, test suites, and release automation.

- [CLI (`kern`)](tooling/cli.md) — `build` and `run` commands, flags (including internal list flags), output staging, `runtimeconfig.json`, `DOTNET_HOST_PATH`, and exit codes.
- [SDK and MSBuild (`Kern.Sdk`)](tooling/sdk-and-msbuild.md) — Package layout, `Sdk.props`, `Sdk.targets`, default globs, `CoreCompile`, bundled `tools/`, and reference handling.
- [Testing](tooling/testing.md) — Five test layers across six runnable commands (`Lexer`, `Parser`, `HelloWorld` including `TestAssemblies`, `CLI`, `SDK`, and `SDK References`), exact commands, and fixture inventory.
- [CI and Releases](tooling/ci-and-releases.md) — GitHub Actions workflow, version parity checks, OIDC NuGet Trusted Publishing, GitHub Releases, tags, and local artifacts.

### Compiler Internals

How `Kern.Compiler` turns `.kern` source files into .NET assemblies.

- [Architecture](internals/architecture.md) — End-to-end pipeline diagram, file map, and base/subclass hierarchies (`Lexer`, `Parser`, `IlEmitter`).
- [Binder and Type Checking](internals/binder-and-type-checking.md) — Five-phase (+ Phase 1b) binding, `BoundTree` node categories, `AssemblyReferences` / `MetadataLoadContext`, and `NullableMetadata`.
- [IL Emission](internals/il-emission.md) — ECMA-335 metadata emission, forward-reference pre-reservation, generics, checked opcodes, `defer` lowering to `try`/`finally`, and synthesized attributes.

## Feature Status at `935e98a`

| Area | Status | Notes |
| --- | --- | --- |
| Primitives, checked arithmetic, explicit `as` casts | Implemented | `i8`–`i64`, `u8`–`u64`, `f32`, `f64`, `bool`, `char`, `string`, `object`; no implicit numeric widening |
| Control flow & `defer` | Implemented | `if`/`else`, `while`, `break`, `continue`, `return`, LIFO `defer` via CLR `try`/`finally` |
| Modules & `import [as]` | Implemented | Multi-file compilation supported; no standalone multi-file module fixture in `HelloWorld.proj` yet |
| Classes, structs, `ref struct`, enums, interfaces | Implemented | Single class inheritance, multiple interfaces, `Int32`-backed enums, `virtual`/`override`, `public`/`protected`/implicit `private` |
| Overloads & extension methods | Implemented | Free functions, instance methods, `fn (self: T) ...`, Pareto-ranked resolution |
| Generics & constraints | Partial | `class`, `struct`, `new`/`new()`, type constraints; no variance; constraints skipped on some multi-overload paths |
| Nullability & flow narrowing | Implemented | `T?`, `Nullable<T>`, `NullableAttribute` emission, `== null`/`!= null` narrowing; oblivious CLR refs treated as nullable |
| Function types / delegates | Implemented | `(T...) -> R` lowers to `System.Action`/`System.Func`; no lambdas |
| `ref` & `const` | Implemented | `ref` params/locals/returns with `Local`/`Caller` lifetime check; `const fn` & `ConstAttribute`/`IsReadOnlyAttribute` |
| CLR interop & external assemblies | Implemented | Static/instance methods, properties, single-arg indexers, constructors, arrays, interfaces, `ProjectReference`/`PackageReference`; no CLR events or CLR extension methods |
| `comptime` | Reserved | Tokenized as a keyword in `KernLexer`, unused in `KernParser` |
| Bitwise/shift ops, `for`/`foreach`/`switch`/`try`/`catch`/`throw`, lambdas, properties, static Kern members, PDBs | Not implemented | See [Limitations and Quirks](reference/limitations-and-quirks.md) |

## Historical Documents

The directory [`plans/`](plans/) contains historical design and implementation plans created before parts of the current runtime were implemented:

- [2026-12-07-gitnexus-plan-kern-runtime-foundations.md](plans/2026-12-07-gitnexus-plan-kern-runtime-foundations.md) — Historical plan written against commit `bc2182eb328f1fec0564e99fbf34d853b0776309`. It may reference superseded designs or removed files and is **not** part of the current specification.
