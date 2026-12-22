# Binder and Type Checking

> **Snapshot:** Commit `935e98a` · Primary files: [`KernBinder.cs`](../../src/Kern.Compiler/KernBinder.cs) (`4,156` lines), [`BoundTree.cs`](../../src/Kern.Compiler/BoundTree.cs) (`517` lines), [`AssemblyReferences.cs`](../../src/Kern.Compiler/AssemblyReferences.cs) (`66` lines), [`NullableMetadata.cs`](../../src/Kern.Compiler/NullableMetadata.cs) (`121` lines)

`KernBinder` transforms parsed `CompilationUnitSyntax` trees into a fully typed, validated `BoundProgram`. All name resolution, module/import lookup, generic type parameter scoping, CLR metadata importing, nullability narrowing, `const`/`ref` enforcement, and reachability checking happen here.

For normative language rules, see [Types](../reference/types.md), [Declarations and Modules](../reference/declarations-and-modules.md), [Statements and Control Flow](../reference/statements-and-control-flow.md), and [Semantics and Interop](../reference/semantics-and-interop.md).

## `KernBinder.BindProgram` Phases

`BindUnits` constructs a fresh `KernBinder` instance and calls `BindProgram`, which executes **five numbered phases plus Phase 1b** so declarations can freely reference each other regardless of file or declaration order:

```mermaid
flowchart TD
    P1["Phase 1: Register modules, type shells, enums, and type parameter shells"]
    P1b["Phase 1b: Validate imports against Kern modules and CLR namespaces"]
    P2["Phase 2: Bind type constraints on aggregates/interfaces and interface method signatures"]
    P3["Phase 3: Declare functions and extension methods; check main() signature and uniqueness"]
    P4a["Phase 4a: BindBases and ValidateInheritance (class cycle detection)"]
    P4b["Phase 4b: BindMembers (constructors, fields, methods) and ValidateStructLayouts"]
    P4c["Phase 4c: ValidateOverrides and ValidateImplementations (Kern and CLR)"]
    P5["Phase 5: BindBody for functions, constructors (incl. base args), and methods"]
    Out["Return BoundProgram (unnamed module ordered first)"]

    P1 --> P1b --> P2 --> P3 --> P4a --> P4b --> P4c --> P5 --> Out
```

### Phase Breakdown

| Phase | Lines in `KernBinder.cs` | Key actions | Key errors thrown |
| --- | --- | --- | --- |
| **Phase 1** | 40–103 | Creates `ModuleScope` per distinct module name (`""` key for unnamed module) and `FileContext` per file with `ImportEntry` records. Creates shell `BoundAggregate` (with `AggregateScope`), `BoundInterface`, and complete `BoundEnum` (`BindEnum` validates `value__` reservation, `Int32` range, duplicate names). Allocates `BoundTypeParameter` shells via `CreateTypeParameters`. | Duplicate class/struct/enum/interface in a module, duplicate type parameter, `value__` enum member, out-of-range enum value |
| **Phase 1b** | 105–113 | Validates every `import` target exists either in `modules` (Kern module) or in `ClrNamespaceExists` (lazily built `clrTypeIndex` over exported types). | `Unknown module or namespace '...'` |
| **Phase 2** | 115–128 | Pushes each aggregate's/interface's type parameters onto `typeParamScopes`. Calls `BindTypeConstraints` (`class`, `struct`, `new`/`new()`, type constraints) and `BindInterface` (method signatures, method-level type params and constraints, duplicate method checks). | Unknown type parameter in `where`, duplicate interface method, invalid constraint type |
| **Phase 3** | 130–201 | Declares top-level functions and extension methods (`receiver is not null`). Sets `self` parameter to `const` for `const fn` extension methods. Registers into `FunctionGroups` or `ExtensionGroups` (and `Functions.TryAdd` for the first overload). Enforces `fn main()` has no params, return type, or type params, and checks entry-point uniqueness (or existence when `!library`). | Invalid `main` signature, duplicate function/extension with identical parameter list, multiple `main` entry points, missing `main` for executables |
| **Phase 4** | 203–225 | **4a:** `BindBases` (single base class first, multiple Kern/CLR interfaces; rejects structs inheriting types, sealed/non-public CLR classes, delegates/special bases like `System.Enum`/`System.ValueType`/`System.Array`) → `ValidateInheritance` (iterative cycle check on class `BaseClass` chains). **4b:** `BindMembers` (synthesizes default public parameterless `.ctor` if none declared; binds constructors, fields—disallowing `ref`/byref-like fields outside `ref struct`—and methods; rejects `protected`/`virtual`/`override` on structs or private methods) → `ValidateStructLayouts` (iterative DFS cycle check over value-type fields). **4c:** `ValidateOverrides` (matches Kern virtual base or overridable CLR base method, enforces visibility/signature/`const` preservation, ensures all abstract CLR base methods are overridden) → `ValidateImplementations` (matches Kern and CLR interface methods, sets `ImplementsInterfaceMethod` / `ImplementsClrInterfaceMethod`). | Inheritance cycle, recursive struct layout, invalid base/interface, missing/mismatched override, unimplemented abstract CLR method or interface method, `ref`/byref-like field in non-`ref struct` |
| **Phase 5** | 227–268 | Runs `BindBody` for every module function/extension, every aggregate constructor (passing `baseInitializer`), and every aggregate method (pushing both type-level and method-level type parameter scopes). Verifies non-`void` routines cannot fall through (`body.Count == 0 \|\| body[^1].FallsThrough`). Orders `BoundProgram.Modules` with the unnamed module (`Name is null`) first. | Missing return value, unreachable statement, type/nullability/`const`/`ref`/overload errors |

## Scope & Symbol Structures

Private helper types at the bottom of [`KernBinder.cs`](../../src/Kern.Compiler/KernBinder.cs) track lexical and declaration state:

| Type | Scope | Contents |
| --- | --- | --- |
| `ModuleScope` | One per unique module name (`""` for unnamed) | `Functions` (first overload), `FunctionGroups` (`name → List<BoundRoutine>`), `ExtensionGroups`, `Aggregates`, `Enums`, `Interfaces` |
| `FileContext` | One per `CompilationUnitSyntax` | `Module`, `Imports` (`ImportEntry(FullName, PrefixName, HasAlias, Site)`) |
| `AggregateScope` | One per `BoundAggregate` | `Constructors`, `Fields`, `Methods`, `MethodGroups` |
| `RoutineScope` | One per bound function/ctor/method body | `Routine`, `File`, `SelfAvailable` (`false` during base constructor arguments), `LoopDepth`, `DeferDepth`, `Names` (`NameScope` chain), `Locals`, `NarrowedNonNull` (`HashSet<BoundVariable>`), `RefLifetimes` (`Dictionary<BoundVariable, RefLifetime>`) |
| `NameScope` | One per block/routine | Parent link + `Variables` dictionary for lexical lookup and duplicate-variable checking |
| `typeParamScopes` | Stack on `KernBinder` | Active generic type parameter dictionaries pushed/popped via `PushTypeParameters` (`PopScope` / `NoopScope`) |

## `BoundTree` Data Model

All public semantic nodes live in [`BoundTree.cs`](../../src/Kern.Compiler/BoundTree.cs). The single binder-private node `ClrSetter` (representing a writable CLR property or indexer before lowering to a setter `BoundClrCall`) lives in [`KernBinder.cs`](../../src/Kern.Compiler/KernBinder.cs).

### `KernType`

`KernType` is a `readonly struct` combining a core identity with modifier flags:

- **Identity (mutually exclusive):** `Primitive` (`PrimitiveTypeCode`), `Aggregate` (`BoundAggregate?`), `Enum` (`BoundEnum?`), `Interface` (`BoundInterface?`), `ClrType` (`Type?`), `TypeParameter` (`BoundTypeParameter?`), plus optional `GenericArguments` (`KernType[]?`).
- **Modifiers (`private init`):** `ArrayDepth`, `IsNullable`, `ElementIsNullable`, `IsByRef`, `IsConst`.
- **Key helpers:** `LeafType`, `ElementType`, `Substitute(map)`, `WithGenericArguments`, `SameClrType` (compares generic definitions and assembly names), `IsByRefLike`, `IsDelegate` (walks `BaseType` for `System.Delegate`/`System.MulticastDelegate`).
- **Equality:** Compares all fields structurally, using `SameClrType` for `ClrType` so types loaded from matching assemblies equate cleanly.

### Declaration & Program Records

| Type | Role |
| --- | --- |
| `BoundProgram` | Root output: `EntryPoint?`, flat lists of `Functions`/`Aggregates`/`Enums`/`Interfaces`, plus `Modules` (`BoundModule[]`) |
| `BoundModule` | Per-module grouping emitted as one static class in IL |
| `BoundAggregate` | Class, `struct`, or `ref struct`; holds `TypeParameters`, `ClrName` (`Name` or ``Name`arity``), base/interface lists (both Kern and CLR), `Constructors`, `Fields`, `Methods` |
| `BoundEnum` | `Int32`-backed enum name, namespace, and `Members` map |
| `BoundInterface` | Generic-capable interface with `Methods` and `AllMethods` |
| `BoundField` | Field name, `KernType`, `MemberVisibility`, `BoundSpan` |
| `BoundRoutine` | Function, extension method, constructor (`.ctor`), instance method, or interface method; tracks `Owner`, `Interface`, `ModuleName`, `IsExtension`, `IsConst`, `Dispatch`, `ImplementsInterfaceMethod`, `OverridesClrMethod`, `ImplementsClrInterfaceMethod`, `BaseConstructor`, `BaseClrConstructor`, `BaseArguments`, `Locals`, `Body` |
| `BoundVariable` | Parameter or local with `Ordinal` (0-based for locals; 0-based for static params, 1-based for instance params because slot `0` is `self`), `IsParameter`, `BoundSpan` |
| `BoundTypeParameter` | Generic parameter with `Position`, `IsMethodParameter`, `RequireClass`, `RequireStruct`, `RequireNew`, `Constraints`, `Owner` |

### `BoundStatement` Hierarchy & Reachability

Every `BoundStatement` exposes `internal virtual FlowExit Exits` using `[Flags] enum FlowExit { None = 0, Next = 1, Break = 2 }`. `FallsThrough` is `(Exits & FlowExit.Next) != 0`.

| Node | `Exits` rule | Notes |
| --- | --- | --- |
| `BoundDeclaration` | `Next` | Local `var` declaration with initializer |
| `BoundAssignment` | `Next` | Writes to a `BoundPlace` |
| `BoundExpressionStatement` | `Next` | Call statement (or lowered `ClrSetter` call) |
| `BoundReturn` | `None` | Forbidden inside `defer` (`DeferDepth != 0`) |
| `BoundBlock` | Sequential composition | Stops propagating `Next` once a statement cannot fall through; `BindStatements` flags any subsequent statement as `Unreachable statement.` |
| `BoundIf` | `Body.Exits \| (Alternative?.Exits ?? Next)` | Merges `NarrowedNonNull` sets across falling-through branches |
| `BoundWhile` | `!IsUnconditional \|\| Body has Break ? Next : None` | `IsUnconditional` checks `Condition is BoundInteger { Value: 1 }` |
| `BoundLoopJump` | `Break` or `None` (`continue`) | Forbidden outside loops (`LoopDepth == 0`); `defer` temporarily resets `LoopDepth` to `0` |
| `BoundDefer` | `Next` | Registers cleanup block to run in LIFO order at enclosing block exit |

### `BoundExpression` & `BoundPlace` Hierarchies

`BoundPlace` is the abstract base for addressable locations. Its static helper `BoundPlace.IsWritableStruct(expr)` is shared between the binder (for assignment/mutation checks) and the IL emitter (for deciding whether to take an address directly or spill a temporary struct copy to a local).

- **Places (`: BoundPlace`):** `BoundVariablePlace`, `BoundDeref`, `BoundFieldPlace` (with `EffectiveType` for generic substitution / `const` propagation), `BoundClrFieldPlace`, `BoundIndex` (with `EffectiveType`), and binder-private `ClrSetter`.
- **Values & literals:** `BoundSelf`, `BoundNull`, `BoundInteger` (also represents `bool` as `0`/`1` and `char`), `BoundReal` (`f32`/`f64`), `BoundString`, `BoundRef`, `BoundNewArray`, `BoundArrayLength`.
- **Operators & conversions:** `BoundNegation`, `BoundLogicalNot`, `BoundBinary` (`BoundBinaryOperator`: arithmetic, comparison, `LogicalAnd`, `LogicalOr`), `BoundBox`, `BoundConversion` (`ConversionKind`).
- **Construction & calls:** `BoundNew`, `BoundNewClr`, `BoundCall`, `BoundClrCall` (supports `IsNonVirtual` and method `TypeArguments`), `BoundDelegateCreate`, `BoundDelegateInvoke`.

`ConversionKind` covers all 13 explicit/implicit value transitions: `Identity`, `NumericChecked`, `NumericToFloat`, `FloatToFloat`, `ReferenceCast`, `Box`, `Unbox`, `NullableWrap`, `NullableUnwrap`, `NullCheck`, `NullCheckAndCast`, `EnumToInt`, and `IntToEnum`.

## Key Binding Mechanisms

### Overload Resolution & Generic Inference

Both Kern overloads (`BindKernOverloadWithGenerics`) and CLR overloads (`BindClrMethodOverload`) use Pareto-ranked scoring (`ScoreOverload` + `CompareRanks`):

- Per-argument rank: `0` = exact match, `1` = `null` to nullable / `T` to `T?` / `T` to `const T`, `2` = any other `IsAssignable` conversion.
- A candidate beats another only if it is strictly better on at least one argument and worse on none; ties break in favor of non-generic over generic candidates, otherwise an ambiguity error is thrown.
- **Single-candidate fast path:** When `arityMatches.Count == 1`, `BindKernOverloadWithGenerics` passes each parameter's type as `expectedType` to `BindExpression`, enabling contextual typing for integer/float literals, `null`, and delegate method groups, and calls `ValidateKernTypeConstraints` on inferred or explicit type arguments.
- **Multi-overload path note:** When multiple overloads share the same arity, arguments are evaluated once without contextual hints, and `BuildMethodTypeMap` does not currently invoke `ValidateKernTypeConstraints` (likewise in `BindExtensionOverload`). See [Diagnostics, Limitations, and Quirks](../reference/limitations-and-quirks.md) for details.

### Flow-Sensitive Null Narrowing

`RoutineScope.NarrowedNonNull` tracks variables proven non-null on the current path:

- `ExtractNullNarrowing` recursively inspects `!`, `&&`, `||`, `== null`, and `!= null` to produce `(WhenTrue, WhenFalse)` sets for simple local/parameter names.
- `BindIf` intersects narrowed sets from branches that fall through; `BindBinary` (`&&`/`||`) temporarily narrows while binding the right-hand operand.
- `BindStatement` (`WhileSyntax`) calls `CollectAssignedVariables` to invalidate narrowing for any variable assigned inside the loop body before checking the condition and after exiting the loop.
- Reassigning a nullable variable updates `NarrowedNonNull` immediately; narrowing applies on member access or when `expectedType` is non-nullable via `NarrowExpression` (`NullableUnwrap` for `T?`, `Identity` conversion for reference types).

### `const` Propagation & `ref` Lifetimes

- `const` receivers propagate `IsConst` through non-trivially-immutable fields (`IsTriviallyImmutable` exempts primitives other than `object` and enums) and array elements, blocking writes, mutable `ref` creation, and calls to non-`const` methods.
- For CLR receivers, `IsClrMethodConst` treats all `System.String` methods and any method carrying `Kern.Runtime.CompilerServices.ConstAttribute` or `System.Runtime.CompilerServices.IsReadOnlyAttribute` as `const`.
- `ref` lifetimes use a two-value lattice `RefLifetime { Local, Caller }`: `ref` parameters and array elements / reference-type fields are `Caller`; non-`ref` locals and fields of local structs are `Local`. `BindReturn` rejects returning a `Local` reference or a call result passed a `Local` `ref` argument.

### `print` Lowering & Extension Resolution

- In `BindInstanceCall`, dispatch priority is: (1) Kern interface methods, (2) Kern aggregate instance methods, (3) CLR instance methods, (4) extension methods in the current module, (5) extension methods in imported modules.
- Unqualified `print(expr)` is a binder intrinsic (not a real Kern function) that resolves `System.Console.WriteLine`, promotes `i8`/`u8`/`i16`/`u16` to `i32`, boxes value types to `object?` when no typed overload matches, and emits a `BoundClrCall`.

## `AssemblyReferences` and `MetadataLoadContext`

[`AssemblyReferences.cs`](../../src/Kern.Compiler/AssemblyReferences.cs) isolates external assembly inspection from the compiler's own runtime assemblies:

- **Default mode (`targetReferences: false`):** Seeds `PathAssemblyResolver` with all DLLs from `TRUSTED_PLATFORM_ASSEMBLIES` located in `typeof(object).Assembly`'s directory, plus the user's `--reference` paths. Rejects duplicate assembly simple names or collisions with `outputName`.
- **Target mode (`targetReferences: true`, activated by `--reference-list` from `Kern.Sdk`):** Uses **only** the supplied reference paths and sets `MetadataLoadContext`'s core assembly name to `"System.Runtime"`. This lets the compiler bind against the project's exact targeting pack / NuGet graph instead of the host runtime.
- **Load diagnostics:** `DescribeLoadError` translates `FileNotFoundException`, `FileLoadException`, and `TypeLoadException` into concise `CompilationException` messages with optional `KERN0001` location prefixes.

## `NullableMetadata`

[`NullableMetadata.cs`](../../src/Kern.Compiler/NullableMetadata.cs) decodes C# / Roslyn nullability metadata on imported CLR members (`ParameterInfo`, `MethodInfo` return parameter, `FieldInfo`, `PropertyInfo`, and nested arrays):

- Interprets ECMA/Roslyn byte flags: `0` = oblivious, `1` = not-null, `2` = nullable.
- **Conservative policy:** Oblivious (unannotated) reference types are treated as nullable (`ReadFlag(...) != 1`).
- For `Nullable<T>` value types, `IsNullableValueType` always returns `true`; for non-nullable value types, `false`.
- For arrays, walks nested `IsArray` dimensions to compute `depth`, then reads the flag at `index: depth` for the leaf element type (falling back to element `0` if the attribute array is shorter, then to the nearest enclosing `NullableContextAttribute` on the member or declaring type chain, then `0`).
- Swallows `FileNotFoundException` / `FileLoadException` / `TypeLoadException` when scanning custom attributes so unrelated unreferenced attributes do not break member inspection.

## Where to Go Next

- [IL Emission](il-emission.md) — How `BoundProgram` becomes an ECMA-335 assembly.
- [Compiler Architecture](architecture.md) — Pipeline diagram, file map, and base/subclass hierarchies.
- [Diagnostics, Limitations, and Quirks](../reference/limitations-and-quirks.md) — Authoritative list of verified binder quirks and unimplemented features.
