# Binder and Type Checking

[KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs) binds a compilation as a collection of units. It registers modules and type shells, validates imports and constraints, declares routines, binds bases and members, validates inheritance and interface contracts, and binds bodies.

[KernType](../../src/Kern.Compiler/BoundTree.cs) represents primitives, Kern and CLR types, generic parameters and arguments, reference and const qualifiers, nullability, and array layers. The binder checks assignment, access, overload resolution, conversions, reference lifetimes, and selected control-flow properties. CLR type inspection uses [AssemblyReferences.cs](../../src/Kern.Compiler/AssemblyReferences.cs) and [NullableMetadata.cs](../../src/Kern.Compiler/NullableMetadata.cs).

Implementation is split across partial files:

- [Calls](../../src/Kern.Compiler/KernBinder.Calls.cs) handles shaped arguments, defaults, `params`, CLR calls, and lambda capture analysis.
- [Control flow](../../src/Kern.Compiler/KernBinder.ControlFlow.cs) binds ranges, loops, tuples, exceptions, and patterns.
- [Declarations](../../src/Kern.Compiler/KernBinder.Declarations.cs), [interfaces](../../src/Kern.Compiler/KernBinder.Interfaces.cs), and [metadata](../../src/Kern.Compiler/KernBinder.Metadata.cs) bind members and CLR-facing declarations.
- [Operations](../../src/Kern.Compiler/KernBinder.Operations.cs) binds numeric constants, events, and compound assignments.

The resulting bound tree preserves the selected routines, CLR members, conversions, captures, and source spans for emission.
