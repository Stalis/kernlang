# IL Emission

> **Snapshot:** Commit `935e98a` · Primary files: [`IlEmitter.cs`](../../src/Kern.Compiler/IlEmitter.cs) (`969` lines), [`KernIlEmitter.cs`](../../src/Kern.Compiler/KernIlEmitter.cs) (`1,494` lines)

`KernIlEmitter` lowers a `BoundProgram` directly into an ECMA-335 PE assembly (`BlobBuilder`) using `System.Reflection.Metadata.Ecma335`. It emits no PDB/debug symbols and performs no separate optimization pass.

For the base/subclass split between `IlEmitter` and `KernIlEmitter`, see [Compiler Architecture](architecture.md#base-and-subclass-hierarchies).

## Metadata Pre-Reservation & Emission Order

Because ECMA-335 requires contiguous `FieldList` and `MethodList` ranges per `TypeDef` and forward references between types and methods are ubiquitous in Kern, `KernIlEmitter.EmitProgram` runs in strict passes:

1. **Handle reservation pass** (computes exact `TypeDefinitionHandle` and `MethodDefinitionHandle` values before emitting rows):
   - Module static classes (unnamed module first: `Kern.<assemblyName>` for libraries, `<KernProgram>` for executables; named modules: `<module>.Module`, or `<module>.__Module` if the module declares a type named `Module`), plus all module functions and extensions.
   - Aggregates (`class`, `struct`, `ref struct`), plus all constructors and methods.
   - Enums (no methods).
   - Interfaces, plus all interface methods (records `firstInterfaceMethod`).
2. **TypeDef & member emission pass:**
   - Static module classes (`DefineStaticClass`: `Abstract | Sealed`, `Public` for named modules and libraries, `NotPublic` for executable `<KernProgram>`).
   - Aggregates (`DefineAggregate`: `Public | Sealed | SequentialLayout` extending `System.ValueType` for structs; `Public` extending `BaseType` or `System.Object` for classes). Records `IsByRefLikeAttribute` for `ref struct` and queues generic parameters.
   - Aggregate fields (`DefineField`), queuing nullable metadata and `ConstAttribute` when `field.Type.IsConst`.
   - Enums (`DefineEnum`: `Public | Sealed` extending `System.Enum`, with `value__ : Int32` instance field and `Literal | Static | HasDefault` fields with `AddConstant`).
   - Interfaces (`DefineInterface`: `Public | Interface | Abstract`), queuing generic parameters.
   - `InterfaceImpl` rows via `ImplementInterface`, **sorted by `CodedIndex.TypeDefOrRefOrSpec`** as required by ECMA-335.
3. **Method body & signature emission pass:**
   - Module functions and extension methods (`EmitRoutine`).
   - Aggregate constructors and methods (`EmitRoutine`).
   - Interface abstract methods (`DefineInterfaceMethod`: `Public | Abstract | Virtual | NewSlot | HideBySig`, `bodyOffset: -1`).
4. **Finalization (`IlEmitter.BuildAssembly`):**
   - `FinalizeGenericParameters()`: sorts queued `GenericParam` entries by `(CodedIndex.TypeOrMethodDef(Owner), Index)` per ECMA-335, then writes `GenericParam` and `GenericParamConstraint` rows.
   - `FinalizeCustomAttributes()`: emits synthetic marker/nullable attribute types if needed, encodes attribute blobs, sorts by `CodedIndex.HasCustomAttribute(Parent)` per ECMA-335, and writes `CustomAttribute` rows.
   - Serializes via `ManagedPEBuilder` with `PEHeaderBuilder.CreateLibraryHeader()` (when `entryPoint.IsNil`) or `CreateExecutableHeader()`, `MetadataRootBuilder`, and the method `bodies` stream.

### Method Attributes Mapping

In `EmitRoutine`:

| Kern construct | CLR `MethodAttributes` |
| --- | --- |
| Visibility (`public` / `protected` / `private`) | `Public` / `Family` / `Private` |
| Constructor (`.ctor`) | `\| SpecialName \| RTSpecialName` |
| Module function / extension | `\| Static` |
| Instance method / constructor | `\| HideBySig` |
| `virtual fn` | `\| Virtual \| NewSlot` |
| `override fn` | `\| Virtual` |
| Implicit Kern or CLR interface implementation | `\| Virtual \| NewSlot \| Final` (satisfies CLR slot without making it overridable in Kern) |

## Contract Assembly Remapping & `SlotType`

`IlEmitter.ResolveExportAssembly` maps runtime-core types loaded from `System.Private.CoreLib` or `System.Runtime` (public key token `B03F5F7F11D50A3A`) to the appropriate reference contract assembly (`System.Runtime`, or `System.Collections` if present there). Non-core assemblies are referenced directly by name, version, culture, and public key token.

`SlotType` is `IlEmitter`'s internal signature representation bridging `KernType` and ECMA-335 blobs:

- Encodes `PrimitiveTypeCode`, `EntityHandle` (TypeDef/TypeRef), `IsValueType`, `ArrayDepth` (SZ arrays), `IsNullableValueType` (`System.Nullable<T>`), `IsByRef` (`SignatureTypeCode.ByReference`), `TypeParameterIndex` (`!n`), `MethodParameterIndex` (`!!n`), and `GenericArguments` (`TypeSpec`).
- `ReferenceType`, `ReferenceField`, `ReferenceConstructor`, `ReferenceMethod`, `ReferenceTypeSpecification`, `genericMemberRefs`, and `nullableMembers` cache handles to avoid duplicate metadata rows.

## Synthesized Custom Attributes

`IlEmitter.FinalizeCustomAttributes` emits attribute definitions directly into the output assembly on demand (only when used):

| Attribute | Namespace | Visibility | Emitted when |
| --- | --- | --- | --- |
| `NullableAttribute` | `System.Runtime.CompilerServices` | `NotPublic` | Any non-void, non-`ref`, non-type-parameter reference type or array appears on a field, parameter, or return value |
| `NullableContextAttribute` | `System.Runtime.CompilerServices` | `NotPublic` | Emitted alongside `NullableAttribute` definitions (helper infrastructure in `EmitNullableAttributeDefinitions`) |
| `IsByRefLikeAttribute` | `System.Runtime.CompilerServices` | `NotPublic` | Any `ref struct` (`BoundAggregate.IsRefStruct`) is emitted |
| `IsReadOnlyAttribute` | `System.Runtime.CompilerServices` | `NotPublic` | Any `const fn` method on a `struct` (`routine.Owner is { IsStruct: true }`) is emitted |
| `ConstAttribute` | `Kern.Runtime.CompilerServices` | **`Public`** | Any `const`-typed field, parameter, or return value, or any `const fn` method/interface method is emitted |

Nullability flag bytes follow the Roslyn/ECMA convention: `0` = oblivious/value-type placeholder, `1` = not-null, `2` = nullable. For arrays, `flags` has length `ArrayDepth + 1` (outermost array first, leaf element last). For generic instantiations, `CollectGenericNullabilityFlags` flattens arguments depth-first.

## Generics Emission

- **Generic types & methods:** Aggregate and interface names use ``Name`N`` (`ClrName`). Generic parameters receive `ReferenceTypeConstraint` (`class`), `NotNullableValueTypeConstraint | DefaultConstructorConstraint` (`struct`), and/or `DefaultConstructorConstraint` (`new()`), plus `GenericParamConstraint` rows for type constraints.
- **Open-vs-closed member refs:** Calling constructors, fields, or methods on a generic instantiation (`IsGenericInstance`) emits a `MemberRef` parented by a `TypeSpec` (`ReferenceMemberOnTypeSpec` / `ReferenceFieldOnTypeSpec`), while generic method calls wrap the target handle in a `MethodSpec` (`ReferenceMethodSpecification`).
- **Generic structs:** Constructors initialize `this` with `initobj` targeting the open generic `TypeSpec` (e.g., `Pair<!0, !1>`).
- **CLR generic references:** `FindOpenConstructor` / `FindOpenMethod` map closed reflection handles back to their generic definitions by matching `MetadataToken` before encoding signatures.

## Key IL Lowering Patterns

### Stack Depth Tracking

`MethodBodyStreamEncoder.AddMethodBody` requires an explicit `maxStack` integer. Rather than running a separate abstract stack interpreter, each `Emit*` helper returns an estimated peak stack depth that callers combine via `Math.Max`.

### Constructors & Struct Receivers

- **Class constructors:** Load `arg 0`, emit `BaseArguments`, and call the resolved Kern base constructor, CLR base constructor, or `System.Object::.ctor` (`CallBaseConstructor`).
- **Struct constructors:** Load `arg 0` and execute `initobj` on the struct type before running the constructor body.
- **`EmitStructReceiver`:** Uses `BoundPlace.IsWritableStruct` to take an address in place (`ldarg.0`, `ldloca`, `ldflda`, `ldsflda`, `ldelema`) for writable places, or spills temporary rvalue structs into a newly allocated local via `SpillAddress` (`stloc` + `ldloca`).

### Arithmetic, Comparisons & Conversions

| Operation / Conversion | Emitted IL | Notes |
| --- | --- | --- |
| Signed integer `+`, `-`, `*` | `add.ovf`, `sub.ovf`, `mul.ovf` | Followed by `EmitSubWordCheck` (`conv.ovf.i1`/`i2`) for `i8`/`i16` |
| Unsigned integer `+`, `-`, `*` | `add.ovf.un`, `sub.ovf.un`, `mul.ovf.un` | Followed by `EmitSubWordCheck` (`conv.ovf.u1.un`/`u2.un`) for `u8`/`u16` |
| Floating-point `+`, `-`, `*` | `add`, `sub`, `mul` | Followed by `conv.r4` for `f32` |
| `/` | `div` / `div.un` | Followed by `EmitSubWordCheck` for narrow integers and `f32` |
| `%` | `rem` / `rem.un` | `EmitSubWordCheck` is omitted ([`LQ-B05`](../reference/limitations-and-quirks.md#lq-b05-emitbinary-omits-emitsubwordcheck-for-remainder-)) |
| Unary `-` (integer) | `0`, load operand, `sub.ovf` | Spills operand to a local first; `EmitSubWordCheck` for narrow types |
| Unary `-` (float) | `neg` | Followed by `conv.r4` for `f32` |
| `!` | `ldc.i4.0`, `ceq` | Also used to invert `!=`, `<=`, `>=` |
| `&&` and `\|\|` | `dup`, `brfalse`/`brtrue`, `pop`, rhs | Short-circuiting |
| `==` / `!=` on `T?` | `get_HasValue`, `bne.un`, `GetValueOrDefault()` + `ceq` | Compares nullable value types against `null` via `get_HasValue` |
| `NumericChecked`, `EnumToInt`, `IntToEnum` | `conv.ovf.{i,u}{1,2,4,8}[.un]` | Overflow-checked; no-op if source and target primitives match |
| `NumericToFloat` | optional `conv.r.un`, then `conv.r4`/`conv.r8` | `conv.r.un` emitted for unsigned integers and unsigned CLR enums |
| `FloatToFloat` | `conv.r4` or `conv.r8` | Direct IEEE conversion |
| `Box` / `Unbox` / `ReferenceCast` | `box` / `unbox.any` / `castclass` | Uses `GetTypeToken` |
| `NullableWrap` / `NullableUnwrap` | `newobj Nullable<T>::.ctor(T)` / `call Nullable<T>::get_Value()` | |
| `NullCheck` / `NullCheckAndCast` | `dup`, `brtrue ok`, `pop`, `newobj NullReferenceException::.ctor()`, `throw` | Followed by `unbox.any` or `castclass` for `NullCheckAndCast` |
| `BoundNull` (`T?`) | `ldloca`, `initobj Nullable<T>`, `ldloc` | Allocates a temporary local; reference `null` emits `ldnull` |
| `BoundNewClr` (no ctor) | `ldloca`, `initobj T`, `ldloc` | Default-initializes value types without a parameterless constructor |
| `BoundArrayLength` | `ldlen`, `conv.i8` | Kern exposes `array.Length` as `i64` |
| `BoundClrFieldPlace` (`IsLiteral`) | Constant load (`ldc.*` / `ldstr` / `ldnull`) | Inlines literal constants directly instead of `ldsfld` |

### Indirect `ref` Access

- `EmitAddress` emits `ldarg`/`ldloc` directly for existing `ref` variables, `ldarga`/`ldloca` for normal variables, `ldflda`/`ldsflda` for fields, and `ldelema` for array elements.
- `EmitLoadIndirect` / `EmitStoreIndirect` select `ldobj`/`stobj` for generic type parameters, structs, and `Nullable<T>`; `ldind.ref`/`stind.ref` for reference types and arrays; and typed `ldind.*`/`stind.*` opcodes for primitives.

### Calls & Delegates

- **Kern calls (`EmitKernCall`):** Uses `call` for static functions, extension methods, and struct instance methods; uses `callvirt` for class and interface instance calls.
- **CLR calls (`EmitClrCall`):**
  - `Nullable<T>` receivers dispatch `get_HasValue`, `get_Value`, and `GetValueOrDefault` directly via `call` on `TypeSpec` `MemberRef`.
  - Instance virtual calls on value types emit `constrained. <T>` followed by `callvirt`.
  - Static calls, `IsNonVirtual` calls, and non-virtual struct calls emit `call`.
- **Delegates (`EmitDelegateCreate` / `EmitDelegateInvoke`):**
  - Loads receiver (or `ldnull` for static), boxing value-type receivers.
  - Uses `dup` + `ldvirtftn` for virtual/override/interface Kern methods and virtual CLR methods; `ldftn` otherwise.
  - Constructs the `Action`/`Func` instance with `newobj`, and invokes it via `callvirt Invoke`.

### `defer` Lowering to `try`/`finally`

`EmitStatements` lowers `defer` statements within each block into nested CLR `try`/`finally` exception regions (no hidden state machine):

1. When encountering a `BoundDefer` registration, it emits a `nop` (ensuring any preceding branch targets stay outside the protected region), marks `tryStart`, pushes `(tryStart, cleanup)` onto a block-local list, and increments `protectedDepth`.
2. At the end of the block, it iterates the list **in reverse order** (LIFO):
   - If the block falls through, emits `leave end`.
   - Marks `handlerStart`, emits the cleanup block statements (with `loop: null`), and emits `endfinally`.
   - Marks `end` and calls `il.ControlFlowBuilder.AddFinallyRegion(tryStart, handlerStart, handlerStart, end)`.
3. **Exits crossing protected regions:**
   - `return` when `protectedDepth > 0` stores the return value (if any) in a lazily created local `context.ReturnSlot` and emits `leave` to `context.ReturnLabel`, where `EmitRoutine` later emits `ldloc` + `ret`.
   - `break` / `continue` emit `leave` instead of `br` whenever `protectedDepth != target.ProtectedDepth`.

> **Note:** Check [Diagnostics, Limitations, and Quirks](../reference/limitations-and-quirks.md) for verified edge cases in `defer`, generics, and emission.

## Where to Go Next

- [Compiler Architecture](architecture.md) — End-to-end pipeline and file map.
- [Binder and Type Checking](binder-and-type-checking.md) — How `BoundProgram` is constructed and validated.
- [Testing](../tooling/testing.md) — How emitted assemblies are verified against the .NET runtime and C# consumers.
