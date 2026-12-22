# IL and Metadata Emission

[KernIlEmitter](../../src/Kern.Compiler/KernIlEmitter.cs) reserves type and method handles before emitting definitions. [IlEmitter](../../src/Kern.Compiler/IlEmitter.cs) builds metadata, signatures, references, method bodies, and the PE image.

The emitter writes CLR type, method, field, property, interface, generic-parameter, attribute, and P/Invoke metadata. Explicit interface methods use `MethodImpl`. Rectangular arrays use CLR array member references for construction and access. Checked arithmetic and conversion opcodes implement Kern's integer semantics.

[Control-flow emission](../../src/Kern.Compiler/KernIlEmitter.ControlFlow.cs) creates catch, filter, and finally regions, stores expression results when necessary, and uses `leave` for transfers out of protected regions. `defer` is emitted as nested finally regions. [Closure emission](../../src/Kern.Compiler/KernIlEmitter.Closures.cs) plans display classes and captured-variable storage.

[PortableSymbols.cs](../../src/Kern.Compiler/PortableSymbols.cs) writes Portable PDB documents, sequence points, and local scopes. CLI builds use absolute source paths and SHA-256 source checksums. The PE debug directory identifies the PDB. The emitter derives a deterministic MVID from an image without debug links, then writes the final PE and symbols. SDK builds copy the PDB alongside the DLL.
