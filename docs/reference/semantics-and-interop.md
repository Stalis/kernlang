# Semantics and Interop

This chapter specifies Kern's assignability rules, overload resolution, generics and constraints, `const` checking, inheritance and interface implementation verification, CLR type and nullable metadata import, and module/type lookup as implemented at commit `935e98a` (version `0.1.5`).

Related chapters: [Types](types.md) · [Declarations and Modules](declarations-and-modules.md) · [Expressions and Operators](expressions-and-operators.md) · [Limitations and Quirks](limitations-and-quirks.md)

---

## 1. Assignability and Implicit Conversions

Implemented in `KernBinder.IsAssignable` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3800-L3868)) and `KernBinder.ConvertAssignable` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3870-L3882)).

Assignability (`expected <- actual`) succeeds if and only if:

1. Neither type is `void`.
2. `expected == actual` (exact match).
3. If `actual` is byref-like (`ref struct`, `Span<T>`), `expected` must also be byref-like (no boxing to `object` or interfaces).
4. **Const safety**: If `actual.IsConst && !expected.IsConst`, `expected` must satisfy `IsTriviallyImmutable` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1652-L1653)): `ArrayDepth == 0 && (Primitive is not (default or Object) || IsEnum)`.
5. **`ref` types**: If either is `ref`, both must be `ref` with matching `WithoutByRef.WithoutConst` types.
6. **Implicit `const` widening**: `T -> const T` when `expected.WithoutConst <- actual`.
7. **Implicit nullable widening**: `T -> T?` when `expected.NonNullable.WithoutConst == actual.WithoutConst`.
8. **Nullability safety**: If `actual.IsNullable && !expected.IsNullable`, assignability fails.
9. After stripping `IsNullable` and `IsConst`, one of the following holds:
   - `exp == act`.
   - `act` is a type parameter with a constraint assignable to `exp`.
   - `exp` is a Kern class and `act` is the same class or a subclass.
   - `exp` is a Kern interface and `act` (or an ancestor) implements `exp` (`Implements`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3884-L3892)).
   - `exp` is `object` (with `ArrayDepth == 0`).
   - `exp` is a non-array CLR type and either:
     - `act` is a Kern aggregate implementing that CLR interface (`ImplementsClrInterface`) or deriving from that CLR class (`GetEffectiveClrBase`); or
     - `act` is a non-array CLR type implementing that CLR interface or deriving from that CLR class.

Implicit conversions emitted by `ConvertAssignable`:
- `BoundNull` -> `BoundNull(expected)`.
- `T` (value type) -> `T?` -> `ConversionKind.NullableWrap`.
- Non-nullable value type -> interface or `object` -> `BoundBox`.
- `Nullable<T>` -> `object` -> `BoundBox`.

There is **no** implicit numeric widening (e.g., `i32` is not assignable to `i64` or `f64`).

**Quirk**: Primitives (`i32`, `string`, `bool`, etc.) have `ClrType == null`, so step 9 does not match them against CLR interfaces such as `System.IComparable` (only `object`). See [LQ-Q04](limitations-and-quirks.md#lq-q04-primitives-not-implicitly-assignable-to-clr-interfaces).

---

## 2. Overload Resolution and Generics

Overload scoring and comparison are shared across Kern functions/methods, extensions, Kern constructors, CLR constructors, and CLR methods.

### Scoring (`ScoreOverload`)

Implemented in [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2650-L2671). Each argument receives an integer rank (lower is better); any non-assignable argument disqualifies the candidate:

| Rank | Condition |
|---:|---|
| `0` | Exact match (`arg.Type == param`). |
| `1` | `null` passed to nullable `param`, **or** `T -> T?` widening, **or** `T -> const T` widening. |
| `2` | Any other assignable conversion (`IsAssignable(param, arg.Type)`). |

### Comparison (`CompareRanks`)

Implemented in [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2673-L2691):

1. Candidate `left` beats `right` if `left` is strictly better in at least one argument position and strictly worse in none (Pareto dominance).
2. If neither dominates by argument ranks, a **non-generic** candidate beats a **generic** candidate (`leftGeneric != rightGeneric`).
3. Otherwise the candidates tie (`0`), yielding an ambiguity error.

### Single-Candidate Fast Path vs. Multi-Overload Path

In `BindKernOverloadWithGenerics` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2313-L2410)):
- **Single arity match**: Binds each argument with `expectedType` set to the parameter type (preserving contextual literal typing and delegate conversion). Performs greedy left-to-right type-argument inference (`TryInferTypeArgs`) and **validates all `where` constraints**.
- **Multiple arity matches**: Evaluates every argument **once without `expectedType`**, infers type arguments via `BuildMethodTypeMap`, scores all candidates, and selects the unique winner.
  - **Quirk**: The multi-overload path (`BuildMethodTypeMap`) does **not** call `ValidateKernTypeConstraints` on inferred type arguments. See [LQ-B07](limitations-and-quirks.md#lq-b07-multi-overload-inference-skips-where-constraint-validation).

For **CLR calls**, `BindClrCallArguments` supplies contextual `expectedType` only when there is exactly **1** arity-matching candidate ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2465-L2484)). Generic CLR methods require explicit type arguments (`M<T>(...)`); type argument inference is not performed for CLR methods ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2568-L2589)).

### Extension Method Resolution

Implemented in `TryBindExtensionCall` and `BindExtensionOverload` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2102-L2207)):

1. Instance members (Kern interface, Kern class/struct, CLR base/object, CLR instance) **always** win over extensions.
2. Current-module extensions take precedence over imported-module extensions (if any local extension matches the receiver type after filtering, imported extensions are not considered).
3. Extension overload ranking passes the receiver as argument 0 and scores all candidates identically via `ScoreOverload` / `CompareRanks`.

### Generic Type Constraints

Implemented in `ValidateKernTypeConstraints` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3340-L3353)) and `CheckClrGenericParameterConstraint` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3375-L3394)):

| Constraint | Check |
|---|---|
| `class` | `actual.IsReferenceType` (note [LQ-B04](limitations-and-quirks.md#lq-b04-kerntypeisreferencetype-is-false-for-generic-arrays-t) for `T[]`). |
| `struct` | `actual.IsValueType && !actual.IsNullableValueType`. |
| `new()` | `HasPublicParameterlessConstructor`: value type, type parameter with `new()`/`struct`, Kern class with public 0-arg `init`, or non-abstract CLR class with public 0-arg constructor. |
| `Base` / `Interface` | `IsAssignable(constraint, actual)`. |
| `ref` / byref-like | Rejected as generic type arguments in `RejectByRefOrByRefLikeTypeArg` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3171-L3175)). |

---

## 3. `const` Semantics

`KernType.AsConst` ([BoundTree.cs](../../src/Kern.Compiler/BoundTree.cs#L124)) marks a type `IsConst = true`, **except** for `void` and non-array built-in value types without `aggregate`/`clrType` (`i8`..`u64`, `f32`, `f64`, `bool`, `char`, Kern enums), which are silently normalized to non-`const`.

- **Access propagation**: Reading a field from a `const` receiver marks the field's effective type `const` unless `IsTriviallyImmutable` holds ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1722-L1725), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1645-L1648)). Indexing a `const` array marks the element type `const` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1515-L1516)).
- **Method calls**: Calling a non-`const` Kern method/interface method on a `const` receiver is rejected. Overrides and interface implementations cannot weaken a `const fn` contract ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L475-L476), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L609-L610)).
- **CLR `const` recognition** (`IsClrMethodConst`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1655-L1671)): A CLR method or property getter is treated as `const` if and only if:
  1. Its declaring type is `System.String`, **or**
  2. The method itself carries `Kern.Runtime.CompilerServices.ConstAttribute` or `System.Runtime.CompilerServices.IsReadOnlyAttribute`.
  (A `readonly struct`'s type-level attribute is **not** inspected.)
- **Metadata emission**: `const` Kern fields, return parameters, parameters, and methods emit `Kern.Runtime.CompilerServices.ConstAttribute`; `const fn` on a Kern `struct` also emits `IsReadOnlyAttribute` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L384-L389)).

---

## 4. Inheritance, Overrides, and Interface Verification

Implemented in `ValidateOverrides` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L462-L509)), `CollectAbstractClrMethods` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L547-L576)), and `ValidateImplementations` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L594-L654)):

- **Kern overrides**: Must match visibility, signature (with generic base substitution, ignoring `const` on types), and must not weaken `const fn`. The base method must be `virtual` or `override`.
- **CLR overrides**: Must be `virtual`, non-`final`, non-generic, accessible (`public` or `protected`), with matching visibility and signature (ignoring nullability and `const`).
- **Abstract CLR base methods**: `CollectAbstractClrMethods` walks `clrBase` up the hierarchy tracking seen methods by `method.Name + "/" + method.GetParameters().Length`, and `ValidateOverrides` verifies implementation with `FindMethod(type, abstractMethod.Name)`.
  - **Quirk**: Keying by `name/arity` and checking with `FindMethod` (which returns only the first method matching by name) misses overloaded abstract CLR methods with the same name and arity, or matching by name without checking parameter types. See [LQ-B08](limitations-and-quirks.md#lq-b08-abstract-clr-and-interface-verification-matches-by-name-only).
- **Kern interface implementations**: Looked up by `FindMatchingMethodByNameAndParams` with `FindMethod` fallback; must be `public`, match signature (ignoring `const` on types), and preserve `const fn`.
- **CLR interface implementations**: Expands transitive super-interfaces via `GetInterfaces()`, skips non-abstract (default interface) methods, and verifies each method using `FindMethod(type, signature.Name)`. Same name-only lookup quirk ([LQ-B08](limitations-and-quirks.md#lq-b08-abstract-clr-and-interface-verification-matches-by-name-only)).
- **Explicit vs. implicit**: All interface implementations are implicit and emitted as `virtual | newslot | final` unless declared `virtual`/`override` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L371-L379)).

---

## 5. CLR Type Import and Lookup

Implemented in `FindClrTypeWithImports` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3452-L3479)), `FindClrType` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3514-L3545)), and `TryImportClrTypeWithMap` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3658-L3757)).

### Type Resolution Order

1. Direct lookup via `FindClrType(fullName)` (prepends `System.` when the name has no dot).
   - When **not** using `--reference-list` (default mode), searches `System.Object`, `System.Console`, and `System.Collections.Generic.List<T>` assemblies, then all `--reference` assemblies.
   - When using `--reference-list` (MSBuild SDK mode), searches **only** the provided reference assemblies.
2. Each non-Kern-module `import`:
   - Aliased import (`import System.IO as io`): matches `io.File` -> `System.IO.File`.
   - Unaliased import (`import System.IO`): matches `File` -> `System.IO.File`.
3. Multiple distinct matches across assemblies or imports produce an ambiguity error.
4. Only `public` and nested-`public` types are visible (`IsPublicType`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3547-L3552)).

### Supported / Unsupported CLR Types

`TryImportClrTypeWithMap` maps CLR reflection types into `KernType`:

| CLR Type | Kern Representation | Status |
|---|---|---|
| `bool`, `char`, `i8`..`u64`, `f32`, `f64`, `string`, `object` (in core assembly) | Primitive `KernType` | Supported |
| `System.IntPtr`, `System.UIntPtr` | `KernType(clrType: ...)` | Imported, but `ReferencePrimitiveType` lacks cases ([LQ-B03](limitations-and-quirks.md#lq-b03-referenceprimitivetype-missing-intptr-and-uintptr)) |
| `T&` (`IsByRef`) | `ref T` | Supported |
| Single-dimensional SZ arrays (`T[]`, jagged `T[][]`) | `ArrayDepth = n` | Supported |
| Multi-dimensional (`T[,]`) or non-SZ arrays | Rejected | `only single-dimensional SZ arrays are supported` |
| `System.Nullable<T>` | `T?` | Supported (value-type nullables) |
| Pointers (`T*`) | Rejected | `pointer types are not supported` |
| Function pointers (`delegate*`) | Rejected | `function pointer types are not supported` |
| Varargs methods (`CallingConventions.VarArgs`) | Rejected | `varargs methods are not supported` |
| Required custom modifiers (`modreq`) | Rejected | `required custom modifiers are not supported` |
| Unmapped generic type parameters | Rejected | `generic type parameters are not supported` |
| Non-public types | Rejected | `type '...' is not public` |

---

## 6. Nullable Reference Metadata

Implemented in `NullableMetadata` ([NullableMetadata.cs](../../src/Kern.Compiler/NullableMetadata.cs#L1-L121)).

Flags follow the ECMA/Roslyn `NullableAttribute` / `NullableContextAttribute` convention:

| Flag | Meaning | Kern Import Policy |
|---:|---|---|
| `0` | Oblivious (unannotated) | Treated as **nullable** (`flag != 1`) for safety. |
| `1` | Not null | Imported as **non-nullable**. |
| `2` | Nullable | Imported as **nullable**. |

Resolution rules:
1. `System.Nullable<T>` is always nullable; all other value types are always non-nullable.
2. For reference types, `ReadFlag` checks `System.Runtime.CompilerServices.NullableAttribute` on the parameter/return/field/property first (single `byte` or `byte[]` indexed by `0` for the member and `depth` for array element type, falling back to index `0` if the array is shorter).
3. If no `NullableAttribute` is present, `FindContextFlag` walks up `member` -> `member.DeclaringType` -> enclosing types looking for `System.Runtime.CompilerServices.NullableContextAttribute`.
4. If neither attribute is found, returns `0` (oblivious -> treated as nullable).
5. Metadata load exceptions (`FileNotFoundException`, `FileLoadException`, `TypeLoadException`) when reading custom attributes are swallowed and treated as absent ([NullableMetadata.cs](../../src/Kern.Compiler/NullableMetadata.cs#L116-L118)).

On emission, Kern writes `NullableAttribute` bytes onto fields, parameters, return parameters, and array/generic type arguments (`1` for non-null, `2` for nullable, `0` for value-type array leaves/generic arguments; [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L247-L286)).
