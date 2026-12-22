# Semantics and Interop

Kern resolves names against the current module, imports, and referenced CLR assemblies. CLR assemblies are inspected with `MetadataLoadContext`. Compilation does not execute their static constructors. Aliased Kern imports do not introduce their members unqualified.

## Calls and overloads

Functions, constructors, methods, extensions, and supported CLR methods participate in overload resolution. Arguments may be positional or named. Named arguments map to parameter names while their expressions retain source evaluation order. A positional argument cannot follow a named argument. Optional arguments have constant defaults. A final vector parameter can use `params`.

Reference parameters use `name: ref T`, `name: out T`, or `name: in T`. Calls use `ref x`, `out x`, `out var x`, `out _`, and `in x`. An `out` parameter must be assigned on normal return. CLR generic method arguments can be explicitly specified or inferred when the available argument types provide enough information. Method group conversions support explicit generic arguments.

Kern does not generally perform implicit numeric widening. Nullability and constness participate in assignability. CLR reference nullability is imported from nullable metadata. Oblivious CLR reference annotations are treated as nullable by the importer.

## CLR declarations

Properties and indexers emit CLR property metadata and accessor methods. A Kern explicit interface implementation uses a private method with a CLR `MethodImpl` association. Generic interface variance is validated and recorded in metadata. CLR event subscriptions use `+=` and `-=` to call event accessors.

Attributes use `@Name(...)` and can target types, methods, constructors, fields, properties, parameters, and return values. Parameter attributes precede the parameter name. A return attribute follows the return-type colon, as in `fn f(): @Attr i32`. Attribute arguments must be supported CLR constants. `@DllImport(...)` on a static `extern fn` describes a native import. Assembly version is supplied through the SDK or CLI.

CLR pointer types, function pointers, varargs methods, and several signatures with required custom modifiers are unsupported. Consult [Limitations and Quirks](limitations-and-quirks.md) and compiler diagnostics for current boundaries.
