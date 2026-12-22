# Compiler Architecture

The compiler reads one or more source files, lexes and parses each file, binds the resulting compilation units, and emits an ECMA-335 PE assembly and Portable PDB. The CLI stages outputs before publication. The SDK supplies source and reference lists through MSBuild.

```text
.kern sources → KernLexer → KernParser → syntax trees
                                      ↓
CLR references → MetadataLoadContext → KernBinder → BoundTree
                                                   ↓
                                      KernIlEmitter → PE + Portable PDB
```

- [Lexer.cs](../../src/Kern.Compiler/Lexer.cs) and [KernLexer.cs](../../src/Kern.Compiler/KernLexer.cs) provide token streams, source positions, and Kern tokenization.
- [Parser.cs](../../src/Kern.Compiler/Parser.cs), [KernParser.cs](../../src/Kern.Compiler/KernParser.cs), and its partial files build syntax records. Parser replay supports speculative generic-argument parsing.
- [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs) and its partial files resolve declarations, overloads, types, control flow, attributes, and CLR metadata into [BoundTree.cs](../../src/Kern.Compiler/BoundTree.cs).
- [IlEmitter.cs](../../src/Kern.Compiler/IlEmitter.cs) and [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs) emit metadata, method bodies, closures, and exception regions. [PortableSymbols.cs](../../src/Kern.Compiler/PortableSymbols.cs) writes debug information.
- [Program.cs](../../src/Kern.Compiler/Program.cs) provides `build` and `run`. [Kern.Sdk](../../src/Kern.Sdk/) integrates the compiler with MSBuild.

References are inspected as metadata through [AssemblyReferences.cs](../../src/Kern.Compiler/AssemblyReferences.cs). Compiler diagnostics use source coordinates and, for multi-file or source-list compilation, file paths.
