# Compiler Architecture

The compiler reads one or more source files (plus any `Kern.Comptime` templates loaded from referenced `.dll` assemblies), lexes and parses each file, binds and specializes declarations via `KernBinder` / `ComptimeEvaluator` / `Monomorphizer`, and emits an ECMA-335 PE assembly (with embedded `Kern.Comptime` metadata if applicable) and Portable PDB.

```text
.kern sources + Kern.Comptime from referenced .dlls
        ↓
KernLexer → KernParser → syntax trees
                              ↓
CLR references → MetadataLoadContext → KernBinder (+ KernBinder.Specialization)
                                           ↕                    ↓
                                  ComptimeEvaluator      Monomorphizer (const-generics + InlineArray)
                                           ↓
                              KernIlEmitter → PE (+ Kern.Comptime resource) + Portable PDB
```

- [Lexer.cs](../../src/Kern.Compiler/Lexer.cs) and [KernLexer.cs](../../src/Kern.Compiler/KernLexer.cs) provide token streams, source positions, and Kern tokenization.
- [Parser.cs](../../src/Kern.Compiler/Parser.cs), [KernParser.cs](../../src/Kern.Compiler/KernParser.cs), and its partial files build syntax records including struct literals, `comptime` expressions/blocks/asserts, `<T, const N>` generic parameters, and `T[N]` fixed-size array types.
- [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs), [KernBinder.Specialization.cs](../../src/Kern.Compiler/KernBinder.Specialization.cs), and partial files resolve declarations, overloads, types, control flow, attributes, and CLR metadata into [BoundTree.cs](../../src/Kern.Compiler/BoundTree.cs).
- [ComptimeEvaluator.cs](../../src/Kern.Compiler/ComptimeEvaluator.cs) evaluates `comptime fn`, `comptime { ... }`, `comptime assert(...)`, fixed array lengths, and `const` generic arguments directly over `BoundTree`.
- [Monomorphizer.cs](../../src/Kern.Compiler/Monomorphizer.cs) manages deterministic mangling, specialization caches, and `[InlineArray(N)]` descriptors.
- [ComptimeMetadata.cs](../../src/Kern.Compiler/ComptimeMetadata.cs) serializes and loads the `Kern.Comptime` embedded resource (`KRNC` magic, format version 2) so public `comptime fn` and value-generic templates travel inside `.dll` files without exposing CLR method stubs to C#.
- [IlEmitter.cs](../../src/Kern.Compiler/IlEmitter.cs) and [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs) emit metadata, method bodies, `[InlineArray(N)]` structs, closures, exception regions, and manifest resources. [PortableSymbols.cs](../../src/Kern.Compiler/PortableSymbols.cs) writes debug information.
- [Program.cs](../../src/Kern.Compiler/Program.cs) provides `build` and `run`. [Kern.Sdk](../../src/Kern.Sdk/) integrates the compiler with MSBuild.
