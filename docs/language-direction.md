# Kern language direction

**Status: proposed direction, not a language specification or an implementation plan.** This document records design goals and unresolved choices. It does not change the current language contract; consult the [reference](README.md#language-reference), compiler, and tests for implemented behavior.

## Purpose

Kern aims to be a language for .NET with a small, coherent model for its own code, explicit contracts, compile-time programming, and direct access to the CLR ecosystem. Like Go, it should favor one obvious way to express an ordinary task. This is a guide to language design, not a promise that every equivalent expression can be forbidden.

Kern should use the strengths of .NET, including its libraries, tooling, runtime, metadata, and interoperability, without adopting every C# language feature as a feature for declaring Kern code.

## Kern and CLR boundaries

The direction separates three concerns:

1. **Kern's core model:** a deliberately limited set of constructs with a preferred idiom for routine Kern code, plus features chosen for Kern's own design goals.
2. **Consuming CLR APIs:** aim for full call-side compatibility with existing CLR APIs, even when those APIs use features Kern does not expose for its own declarations. This is a goal, not a statement that the current compiler supports all CLR signatures.
3. **Exporting and extending CLR APIs:** provide the declarations, metadata, and adaptation needed for selected .NET integration scenarios. The supported scope must be chosen explicitly; consuming an API alone does not guarantee that Kern can implement every type or contract expected by a framework.

For example, Kern could support calling CLR overloads and accessing CLR properties without making overloaded Kern functions or declared properties the default way to design Kern APIs. Whether and how to restrict existing declaration features remains open. Such a change would require migration and compatibility decisions, not just a documentation update.

## Transitive const

Retain and develop transitive `const` for method receivers and parameters. A const access path prevents mutation through that path, including through reachable fields and aliases derived from it, and prevents exposing mutable access or calling methods that require it. A const method can still mutate independent local state.

This is a restriction on access, not a claim of global immutability, purity, or thread safety. Another mutable alias can still change the same object. Contracts must remain meaningful across Kern assembly boundaries.

CLR APIs generally do not supply an equivalent transitive const contract. Calls into them must not silently invalidate Kern's guarantee. A conservative default and an explicit mechanism for trusted external contracts are candidates; their precise rules, representation, and ergonomics remain to be designed.

The current language already supports const views and const methods; see [Types](reference/types.md) and [Limitations and Quirks](reference/limitations-and-quirks.md) for the current contract and known boundaries. This direction does not assert that every desired cross-boundary guarantee is implemented.

## Explicit errors and CLR exceptions

Kern functions and methods should explicitly declare the types of expected errors they can return. Calling code should handle those errors or propagate them through its own contract. Error types, propagation, and handling are language design goals; no syntax or runtime representation is selected here.

Provide a way to turn a Kern error into a CLR exception for interoperability, and a way to handle CLR exceptions and translate them into Kern errors at an appropriate boundary. The declared error set is not a promise that arbitrary CLR code cannot throw other exceptions.

Open choices include the representation of errors in emitted signatures, how a CLR caller receives them, whether exception-throwing adapters are generated or explicit, how error contracts compose, and how cancellation and asynchronous errors interact with them. Unexpected failures and exceptions also need an explicit policy.

## Asynchronous execution

Support .NET 11 Runtime Async as a target for Kern's asynchronous functions where the target runtime supports it. Define the language-level async and await behavior independently of a particular lowering so that other target runtimes can be supported without changing source-level semantics.

Runtime Async is a preview feature for application code in .NET 11; target requirements and compatibility must be verified when implementing it. Its use does not by itself settle task types, awaitable interoperability, cancellation, error propagation, or fallback code generation. See Microsoft's [Runtime Async documentation](https://learn.microsoft.com/en-us/dotnet/csharp/asynchronous-programming/runtime-async) and [runtime design](https://github.com/dotnet/runtime/blob/main/docs/design/specs/runtime-async.md).

The current compiler does not implement `async`/`await`; see [Limitations and Quirks](reference/limitations-and-quirks.md).

## Compile-time programming

Make `comptime` a first-class part of Kern: compile-time code is written in ordinary Kern and can work with types, declarations, and assembly metadata as values. Compile-time reflection should be available from the outset of the feature, rather than requiring a separate macro language or a separate user-facing syntax for programming logic.

Distinguish inspecting metadata and computing values from generating new declarations. Both are relevant possibilities, but declaration generation requires explicit rules for name resolution, compilation phases, diagnostics, and tooling. Their scope and order of delivery are open.

Ordinary Kern syntax does not imply that every runtime operation must be available at compile time. The design must specify permitted CLR calls and effects, file and environment dependencies, determinism, build isolation, and how compile-time results enter the emitted program. It must also preserve useful diagnostics and incremental builds.

`comptime` is currently a reserved keyword, not an implemented execution or reflection facility.

## Decisions still needed

- Which Kern declaration features are core language facilities, and which CLR declaration scenarios require explicit interoperability support?
- What are the precise const rules for external APIs, aliases, metadata, and separate compilation?
- How are error sets expressed, propagated, represented, and mapped to CLR exceptions?
- What async types and awaitable patterns are supported on each target, and how do async and error contracts compose?
- What can compile-time code inspect, execute, and generate, and which effects and dependencies are allowed?
- How will compatibility and migration be handled when a proposed restriction differs from an already implemented feature?
