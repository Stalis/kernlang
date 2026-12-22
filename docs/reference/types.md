# Types

This document specifies Kern's type system as represented by `KernType` in [`BoundTree.cs`](../../src/Kern.Compiler/BoundTree.cs) and resolved in [`KernBinder.cs`](../../src/Kern.Compiler/KernBinder.cs) (commit `935e98a`, version `0.1.5`).

For assignability, explicit conversions (`as`), overload scoring, and CLR import rules, see [Semantics and Interop](semantics-and-interop.md).

---

## 1. Primitive and Core Types

Built-in type names are identifiers resolved by `KernBinder.ResolveTypeName()` when unqualified and without type arguments:

| Kern Type | `PrimitiveTypeCode` | CLR Type | Kind | Range / Representation |
| --- | --- | --- | --- | --- |
| `i8` | `SByte` | `System.SByte` | Value (signed int) | `-128` to `127` |
| `u8` | `Byte` | `System.Byte` | Value (unsigned int) | `0` to `255` |
| `i16` | `Int16` | `System.Int16` | Value (signed int) | `-32,768` to `32,767` |
| `u16` | `UInt16` | `System.UInt16` | Value (unsigned int) | `0` to `65,535` |
| `i32` | `Int32` | `System.Int32` | Value (signed int) | `-2,147,483,648` to `2,147,483,647` |
| `u32` | `UInt32` | `System.UInt32` | Value (unsigned int) | `0` to `4,294,967,295` |
| `i64` | `Int64` | `System.Int64` | Value (signed int) | `-9,223,372,036,854,775,808` to `9,223,372,036,854,775,807` |
| `u64` | `UInt64` | `System.UInt64` | Value (unsigned int) | `0` to `18,446,744,073,709,551,615` |
| `f32` | `Single` | `System.Single` | Value (float) | IEEE 754 binary32 (~±1.5×10⁻⁴⁵ to ±3.4×10³⁸) |
| `f64` | `Double` | `System.Double` | Value (float) | IEEE 754 binary64 (~±5.0×10⁻³²⁴ to ±1.7×10³⁰⁸) |
| `bool` | `Boolean` | `System.Boolean` | Value | `true` or `false` |
| `char` | `Char` | `System.Char` | Value | UTF-16 code unit (`U+0000` to `U+FFFF`) |
| `string` | `String` | `System.String` | Reference | Immutable UTF-16 string |
| `object` | `Object` | `System.Object` | Reference | Root CLR reference type |

There is **no** `nint`/`nuint`, `decimal`, `i128`/`u128`, or tuple type built into Kern.

### 1.1 `void`

`void` (`KernType.Void`, `PrimitiveTypeCode.Void`) is **not** a first-class type and is not a keyword:

* Omitting `: Type` on a function, method, or interface method gives it return type `KernType.Void`.
* Writing `: void` explicitly on a function, method, or variable fails with `Unknown or unsupported type 'void'.`
* `void` is accepted syntactically **only** as the return type of a function type: `(T) -> void`.
* `void` cannot be nullable, `const`, `ref`, boxed, printed, or used as an array element or type argument.

---

## 2. `KernType` Classification

`BoundTree.cs` defines the following exact classification properties on `KernType`:

| Property | True When |
| --- | --- |
| `IsVoid` | `ArrayDepth == 0`, `!IsNullable`, `!IsByRef`, `Primitive == Void`, and no aggregate/enum/interface/CLR type/type parameter |
| `IsSignedInteger` | `ArrayDepth == 0`, `!IsNullable`, `!IsByRef`, `Primitive` in `{SByte, Int16, Int32, Int64}` |
| `IsUnsignedInteger` | `ArrayDepth == 0`, `!IsNullable`, `!IsByRef`, `Primitive` in `{Byte, UInt16, UInt32, UInt64}` |
| `IsInteger` | `IsSignedInteger \|\| IsUnsignedInteger` |
| `IsFloatingPoint` | `ArrayDepth == 0`, `!IsNullable`, `!IsByRef`, `Primitive` in `{Single, Double}` |
| `IsNumeric` | `IsInteger \|\| IsFloatingPoint` |
| `IsValueType` | `!IsVoid`, `!IsByRef`, `ArrayDepth == 0`, and one of: `struct`/`ref struct`, `enum`, CLR value type, type parameter with `struct` constraint, or primitive other than `string`/`object`/`void` |
| `IsReferenceType` | `!IsVoid`, `!IsByRef`, `!IsValueType`, and `typeParameter == null`; **or** `typeParameter` with `class` constraint (`!IsByRef && ArrayDepth == 0`) |
| `IsNullableValueType` | `IsNullable && IsValueType && !IsByRef` (maps to `System.Nullable<T>`) |
| `IsEnum` | `ArrayDepth == 0`, `!IsNullable`, `!IsByRef`, and either Kern `enum` or CLR `IsEnum` |
| `IsByRefLike` | `!IsByRef`, `ArrayDepth == 0`, and either `ref struct` or CLR `IsByRefLike` (e.g., `System.Span<T>`) |
| `IsDelegate` | `!IsByRef`, `ArrayDepth == 0`, `clrType != null`, and base chain contains `System.MulticastDelegate` or `System.Delegate` |
| `IsGenericInstance` | `ArrayDepth == 0` and `GenericArguments.Count > 0` |

Note that an unconstrained type parameter `T` has both `IsValueType == false` and `IsReferenceType == false`.

---

## 3. User-Defined and CLR Types

* **Classes (`class`)** — Reference types supporting single class inheritance (Kern or public non-sealed CLR class), multiple interface implementation, `virtual`/`override` dispatch, and `public`/`protected`/implicit `private` members.
* **Structs (`struct`)** — Value types supporting interface implementation but no base class inheritance and no `protected`, `virtual`, or `override` members. Recursive value-type field layouts are rejected.
* **Ref structs (`ref struct`)** — Byref-like value types (`IsByRefLike == true`). Can store `ref` and byref-like fields; see [Byref-Like Restrictions](#72-ref-struct-and-byref-like-restrictions).
* **Enums (`enum`)** — Value types backed exclusively by `System.Int32`. Members are compile-time `Int32` constants; `value__` is reserved.
* **Interfaces (`interface`)** — Reference contracts containing only implicitly `public` abstract methods (optionally `const fn` and generic).
* **CLR types** — Any public (or nested public) type from loaded or referenced assemblies, including generic types, delegates, enums, structs, `ref struct`s (such as `Span<T>`), and classes. Non-public CLR types, pointers (`T*`), and function pointers (`delegate*`) are rejected on import.

---

## 4. Type Modifiers

All type modifiers are applied by `KernBinder.ResolveType()` in a fixed order:

| Syntax | Meaning | Representation | Notes |
| --- | --- | --- | --- |
| `T?` | Nullable `T` | `IsNullable = true` | `System.Nullable<T>` for value types; nullable annotation for reference types |
| `T[]` | 1D SZ array (rank 1) | `ArrayDepth += 1` | Only SZ arrays (`[]`); multi-dimensional `[,]` arrays are unsupported |
| `T?[]` | Array of nullable `T` | `ElementIsNullable = true`, `ArrayDepth >= 1` | Leaf element nullability |
| `T[]?` | Nullable array of `T` | `IsNullable = true`, `ArrayDepth >= 1` | Outermost array nullability |
| `T?[]?` | Nullable array of nullable `T` | Both flags `true` | Intermediate `?` in `T[]?[]` is **silently dropped** (see [Grammar §6.4](grammar.md#64-nested-nullable-array-modifiers)) |
| `const T` | Read-only access view | `IsConst = true` | No-op on primitive/enum value types (see [§6](#6-const-types)) |
| `ref T` | Managed byref (`T&`) | `IsByRef = true` | Applied **after** nullability and `const` |
| `ref const T` | Read-only managed byref | `IsByRef = true`, `IsConst = true` | `const ref T` is a syntax error |
| `ref T?` | Managed byref to nullable `T?` | `IsByRef = true`, `IsNullable = true` | **Not** a nullable byref |

### 4.1 Arrays

* Kern supports only single-dimensional zero-based (SZ) arrays and jagged arrays (`T[][]`, up to `MaxArrayDepth = 32`).
* Arrays expose a read-only `.Length` property returning `i64` (`BoundArrayLength`).
* `ref` and byref-like types cannot be array elements.
* Nested array nullability limitation: `KernType` stores only `ElementIsNullable` (for the innermost leaf element type) and `IsNullable` (for the outermost array). Intermediate nullability markers like the middle `?` in `string[]?[]` are discarded during parsing.

---

## 5. Nullability

* By default, types are **non-nullable**. Appending `?` produces a nullable type.
* On **value types**, `T?` maps to `System.Nullable<T>` and exposes:
  * `.HasValue` (`bool`)
  * `.Value` (`T`)
  * `.GetValueOrDefault()` and `.GetValueOrDefault(defaultValue: T)` (`T`)
* On **reference types**, `T?` retains the underlying CLR type and emits C# nullable metadata (`NullableAttribute`) on assemblies.
* `T?` cannot be applied to `void`, `ref T`, or byref-like types (`ref struct` / `Span<T>`).
* On CLR generic types, `System.Nullable<T>` is automatically normalized to `T?` (`NullableMetadata.IsNullableValueType(clrType)`).
* For flow-sensitive null narrowing (`== null`, `!= null`), see [Statements and Control Flow](statements-and-control-flow.md).
* For oblivious CLR reference types being treated as nullable on import, see [Semantics and Interop](semantics-and-interop.md).

---

## 6. `const` Types

`KernType.AsConst` defines where `const` takes effect:

```csharp
internal KernType AsConst =>
    IsVoid || IsValueType && ArrayDepth == 0 && aggregate is null && clrType is null
        ? this
        : this with { IsConst = true };
```

* On **primitive and enum value types** (with `ArrayDepth == 0`), `const` is a **no-op**: `const i32` is identical to `i32`.
* On **reference types** (including `string`, `object`, classes, interfaces, delegates, arrays), **Kern structs**, **CLR structs**, and **type parameters**, `IsConst` is set to `true`.
* Note: `IsTriviallyImmutable` returns `true` for scalar primitives including `string` (when `ArrayDepth == 0` and not `object`) and enums, allowing `const string` to convert back to `string` and preventing `const` propagation from turning immutable scalars read-only.
* Mutation of fields, CLR properties, array elements, or taking mutable `ref` through a `const` access path is rejected. Only `const fn` methods (and CLR methods annotated with `ConstAttribute` / `IsReadOnlyAttribute`, plus all `System.String` methods) may be called on a `const` receiver.

---

## 7. `ref` and Byref-Like (`ref struct`) Types

### 7.1 Allowed Positions

`KernBinder.ResolveType(type, file, allowRefAndByRefLike)` permits `ref T` and byref-like types **only** in:

* Parameters and return types of free functions, extension methods, aggregate methods, and interface methods
* Constructor parameters
* Local `var` variable type annotations
* Fields of a `ref struct`

They are **forbidden** in:

* Fields of a `class` or ordinary `struct`
* Generic type arguments (Kern or CLR)
* Array element types
* Nullable types (`T?`)
* Function-type parameters and return types
* `as` cast targets (for non-byref-like conversions; byref-like values cannot be boxed)

### 7.2 `ref struct` and Byref-Like Restrictions

Types with `IsByRefLike == true` (Kern `ref struct` and CLR `ref struct` such as `Span<T>`):

* Cannot be boxed or assigned to `object` or an interface.
* Cannot be passed to `print(...)`.
* Cannot be cast with `as` to a non-byref-like type.
* Cannot be made nullable or stored in arrays, non-`ref struct` fields, or generic type arguments.

For `ref` parameter/return lifetime rules (`Local` vs. `Caller`), see [Semantics and Interop](semantics-and-interop.md).

---

## 8. Function Types and Delegates

A function type `(P1, P2, ...) -> R` lowers directly to a CLR delegate type:

| Return Type | Delegate Mapping |
| --- | --- |
| `void` | `System.Action` (0 params) or `System.Action<P1, ...>` |
| Non-`void` `R` | `System.Func<P1, ..., R>` |

* Parameter and return types of a function type cannot be `ref` or byref-like.
* Function types can be declared nullable (`() -> void?`) or `const`, subject to the parser's [`?` greediness quirk](grammar.md#63-function-type-return--greediness): `() -> i32?` parses as returning `i32?`, not as a nullable delegate.
* Kern has **no lambdas or closures**; delegate values are created by referencing a matching named function, static method, or instance method (in a context with an expected delegate type), or by using CLR delegate types directly.
* Invoking a delegate value (`d(args)`) binds to the CLR `Invoke` method.

---

## 9. Generics and Type Parameter Substitution

* Generic type parameters are introduced on classes, structs, `ref struct`s, interfaces, functions, extension methods, aggregate methods, and interface methods.
* Generic type arguments are invariant (`Box<Dog>` is not assignable to `Box<Animal>`).
* Supported `where` constraints:
  * `class` — requires `actual.IsReferenceType`
  * `struct` — requires `actual.IsValueType && !actual.IsNullableValueType`
  * `new` or `new()` — requires a value type, a type parameter with `new()`/`struct`, or a class with a public parameterless constructor
  * `Type` — requires `IsAssignable(constraint, actual)`
* Note: neither parser nor binder forbids combining contradictory constraints such as `where T: class, struct` (which simply cannot be satisfied by any type argument).
* When `KernType.Substitute(map)` replaces a type parameter `T` with `replacement`:
  * If `ArrayDepth > 0`: array depths add (`replacement.ArrayDepth + ArrayDepth`), outermost nullability uses `IsNullable`, and element nullability uses `ElementIsNullable || replacement.IsNullable`.
  * Else if `IsNullable`: `replacement.AsNullable` is applied.
  * If `IsByRef`: `replacement.AsByRef` is applied.
  * If `IsConst`: `replacement.AsConst` is applied.

---

## Related Documents

* [Grammar](grammar.md)
* [Declarations and Modules](declarations-and-modules.md)
* [Expressions and Operators](expressions-and-operators.md)
* [Semantics and Interop](semantics-and-interop.md)
* [Limitations and Quirks](limitations-and-quirks.md)
