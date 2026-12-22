# Kern Documentation

This documentation describes the Kern language and compiler implementation introduced through commit `f9f3ef2`. The compiler and SDK projects currently declare package version `0.2.0` and target `net8.0`. The language and CLR integration work is described as v0.2 in the [design plan](plans/2026-12-22-kern-v0.2-language-and-clr-design.md). Package versions are independent of that design label.

The [language direction](language-direction.md) records proposed longer-term principles and open decisions; it does not describe implemented semantics.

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

The [plans](plans/) directory records historical design decisions and implementation plans. The compiler and tests determine current behavior where a plan and the implementation differ.
