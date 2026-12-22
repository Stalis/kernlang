# Expressions and Operators

This chapter specifies Kern's expression forms, operator precedence, literal typing, arithmetic and comparison semantics, casts, object and array allocation, member access, invocation, delegate binding, and `ref` expressions as implemented at commit `935e98a` (version `0.1.5`).

Related chapters: [Grammar](grammar.md) · [Types](types.md) · [Statements and Control Flow](statements-and-control-flow.md) · [Semantics and Interop](semantics-and-interop.md) · [Limitations and Quirks](limitations-and-quirks.md)

---

## 1. Operator Precedence and Associativity

Expression parsing is driven by `KernParser.ParseExpression` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L550-L625)). Higher numbers bind more tightly.

| Precedence | Category | Operators / Forms | Associativity | Notes |
|---:|---|---|---|---|
| 8 | Primary & postfix | Literals, names, `self`, `(expr)`, `new T(...)`, `new T[n]`, `.member`, `.method(...)`, `[index]`, `(args)` | Left | `ParsePostfix` attaches `.`, `[...]`, and `(...)` after primaries **and** after `as Type`. |
| 7 | Unary prefix | `+e`, `-e`, `!e`, `ref e` | Right | Calls `ParseExpression(7, depth + 1)`. |
| 7 | Cast | `e as T` | Left | Checked in the binary loop at precedence `7`; followed immediately by `ParsePostfix`. |
| 6 | Multiplicative | `*`, `/`, `%` | Left | |
| 5 | Additive | `+`, `-` | Left | |
| 4 | Relational | `<`, `<=`, `>`, `>=` | Left | |
| 3 | Equality | `==`, `!=` | Left | |
| 2 | Logical AND | `&&` | Left | Short-circuiting. |
| 1 | Logical OR | `\|\|` | Left | Short-circuiting. |

### Notable Precedence Interactions

- **Unary prefix vs. `as`**: Because unary `+`, `-`, `!`, and `ref` recurse with `minimumPrecedence = 7` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L555-L565)), and `as` is accepted when `7 >= minimumPrecedence` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L596-L604)), `as` binds **tighter** than unary prefix operators:
  - `-x as i32` parses as `-(x as i32)`.
  - `!x as bool` parses as `!(x as bool)`.
  - `ref x as T` parses as `ref (x as T)` (which is then rejected because a cast is not a writable place).
  - Use `( -x ) as i32` when the cast must wrap the unary expression.
- **Postfix after `as`**: After `e as T`, `ParsePostfix` runs immediately ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L601-L602)), so `obj as Foo.Bar` parses `Foo.Bar` as the target type `T`, whereas `(obj as Foo).bar` accesses member `bar` on the cast result.
- **Expression nesting limit**: `ExpressionSyntax.MaxDepth` is `256` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L673-L675)), enforced in both `KernParser.ParseExpression` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L552-L553)) and `KernBinder.BindExpression` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2712-L2713)). Dotted field chains are bound iteratively in `BindName`/`EmitField` so deeply nested field access does not overflow the expression stack ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L1308-L1334)).
- **Speculative generic type arguments**: `<T, ...>` in expression position is parsed via `Mark`/`Commit`/`Rewind` lookahead only when immediately followed by `(` or `.` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L208-L230)). Otherwise `<` is parsed as the relational operator.
- **Lexed-only operators**: `^`, `~`, single `&`, and single `|` are tokenized as `TokenKind.Operator` ([KernLexer.cs](../../src/Kern.Compiler/KernLexer.cs#L129)) but are not accepted by `ParseExpression`. See [Limitations and Quirks](limitations-and-quirks.md#2-unimplemented-and-reserved-features).

---

## 2. Primary Expressions and Literals

Literal binding is implemented in `KernBinder.BindLiteral` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3947-L4006)) and minimum signed integer negation in `KernBinder.BindUnary` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2999-L3015)).

| Literal | Contextual Hint | Resulting Type | Range / Decoding Rules |
|---|---|---|---|
| Integer (`42`, `0`, `127`) | Integer type `T` (or `T?`) | `T` | Must fit `[0, T.MaxValue]`; default without hint is `i64`. |
| Negated integer (`-128`, `-2147483648`, `-9223372036854775808`) | Signed integer `T` (or `T?`) | `T` | Special-cased in `BindUnary` so exact `MinValue` magnitudes (`128`, `32768`, `1 << 31`, `1 << 63`) parse without overflowing `MaxValue` first. Default without hint is `i64`. |
| Negated integer | Unsigned integer `T` | Compile error | `Numeric literal '-...' is out of range for ...`. |
| Real (`3.14`, `1e5`, `2.5E-3`) | `f32` (or `f32?`) | `f32` | Parsed with `float.TryParse` (invariant culture); must be finite (`float.IsFinite`). |
| Real | Any other or no hint | `f64` | Parsed with `double.TryParse` (invariant culture); must be finite (`double.IsFinite`). |
| Boolean (`true`, `false`) | Any | `bool` | Emitted as `i4` constants `1` / `0`. |
| Character (`'a'`, `'\n'`) | Any | `char` | Single UTF-16 code unit; escapes: `\0`, `\n`, `\r`, `\t`, `\\`, `\'`, `\"`. |
| String (`"hi\n"`) | Any | `string` | Same escape decoding as `char` (`DecodeEscape`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L4018-L4024)). |
| `null` | Nullable `T?` | `T?` | Produces `BoundNull(T?)`. |
| `null` | Non-nullable `T` | Compile error | `Cannot assign 'null' to non-nullable type 'T'.` |
| `null` | No expected type | Compile error | `Cannot infer type of 'null'; specify a nullable type.` |

Numeric literals do **not** have type suffixes (such as `42u` or `1.0f`); contextual typing supplies the concrete type when available (variable annotation, assignment target, return type, cast target, single-candidate call parameter, `==`/`!=` peer integer type, or arithmetic sibling).

### `self`

`self` refers to the current instance inside class/struct constructors and instance methods ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1322-L1331)). It is unavailable:
- in free functions,
- in extension functions (where `self` is treated as a normal receiver parameter name, see [Declarations and Modules](declarations-and-modules.md)),
- inside `: base(...)` constructor initializer arguments (`SelfAvailable == false`).

Inside a `const fn`, `self` has type `const SelfType`.

---

## 3. Unary Operators

Implemented in `KernBinder.BindUnary` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2995-L3031)) and `KernIlEmitter.EmitNegation` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L939-L963)).

| Operator | Operand Type | Result Type | Semantics & IL |
|---|---|---|---|
| `+x` | Any numeric (`i8`..`u64`, `f32`, `f64`) | Same as operand | Identity (no IL emitted). |
| `-x` | Signed integer (`i8`, `i16`, `i32`, `i64`) | Same as operand | Checked negation: `0 - x` via `sub.ovf` plus `EmitSubWordCheck` (`conv.ovf.i1` / `conv.ovf.i2`). Throws `OverflowException` on `MinValue`. |
| `-x` | Floating-point (`f32`, `f64`) | Same as operand | IEEE 754 `neg` (followed by `conv.r4` for `f32`). |
| `-x` | Unsigned integer (`u8`..`u64`) | Compile error | `Operator '-' cannot be applied to unsigned type ...` |
| `!x` | `bool` | `bool` | `x == 0` (`ldc.i4.0; ceq`). |
| `ref p` | Writable `BoundPlace` | `ref T` | Address of variable, field, or array element (`ldloca`, `ldarga`, `ldflda`, `ldsflda`, `ldelema`). Rejects non-`ref` parameters, `const` access paths, `readonly`/literal CLR fields, and CLR properties ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2727-L2743)). |

---

## 4. Binary Operators

Implemented in `KernBinder.BindBinary` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3033-L3139)) and `KernIlEmitter.EmitBinary` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L1123-L1173)).

Kern performs **no implicit numeric widening** in binary expressions; both operands must resolve to the same numeric type (literals may adopt the sibling's type in `==`/`!=` or the contextual `expectedType` in arithmetic and relational operators).

### Arithmetic Operators

| Operator | Operand Types | Result Type | Overflow & Special Semantics |
|---|---|---|---|
| `+` | Matching numeric | Same | Signed int: `add.ovf`; unsigned int: `add.ovf.un`; float: `add`. Sub-word check for `i8`, `u8`, `i16`, `u16`, and `conv.r4` for `f32`. |
| `-` | Matching numeric | Same | Signed int: `sub.ovf`; unsigned int: `sub.ovf.un`; float: `sub`. Sub-word / `conv.r4` check emitted. |
| `*` | Matching numeric | Same | Signed int: `mul.ovf`; unsigned int: `mul.ovf.un`; float: `mul`. Sub-word / `conv.r4` check emitted. |
| `/` | Matching numeric | Same | Signed int / float: `div`; unsigned int: `div.un`. Sub-word / `conv.r4` check emitted. Integer divide-by-zero throws `DivideByZeroException`; float follows IEEE 754 (`±Infinity`, `NaN`). |
| `%` | Matching numeric | Same | Signed int / float: `rem`; unsigned int: `rem.un`. **Quirk**: `EmitSubWordCheck` is **omitted** for `Remainder` — see [LQ-B05](limitations-and-quirks.md#lq-b05-emitbinary-omits-emitsubwordcheck-for-remainder-). |

### Relational Operators

| Operator | Operand Types | Result Type | IL Lowering & `NaN` Behavior |
|---|---|---|---|
| `<` | Matching numeric or `char` | `bool` | `clt` (signed / float) or `clt.un` (unsigned). `NaN < x` is `false`. |
| `>` | Matching numeric or `char` | `bool` | `cgt` (signed / float) or `cgt.un` (unsigned). `NaN > x` is `false`. |
| `<=` | Matching numeric or `char` | `bool` | `cgt.un` (float / unsigned) or `cgt` (signed), then logical NOT. `NaN <= x` is `false`. |
| `>=` | Matching numeric or `char` | `bool` | `clt.un` (float / unsigned) or `clt` (signed), then logical NOT. `NaN >= x` is `false`. |

### Equality Operators (`==`, `!=`)

`==` and `!=` evaluate operands in the following order ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3052-L3105)):

1. **`null == null` / `null != null`**: Constant-folded to `true` / `false`.
2. **One operand is `null`**: The other operand must be nullable (`T?`). Comparing a non-nullable value with `null` is a compile-time error. For `Nullable<T>`, lowered to `!x.HasValue` (`==`) or `x.HasValue` (`!=`).
3. **Integer literal balancing**: If one operand is a numeric literal and the other is an integer (or nullable integer), the literal is re-bound with the other operand's non-nullable integer type.
4. **Unified nullability**: If both operands share the same non-nullable, non-`const` type and at least one is nullable, the non-nullable side is converted to `T?`.
5. **`string` / `string?`**: Lowered to a static call to `System.String.Equals(string?, string?)` (negated with `!` for `!=`), performing ordinal **value equality**, not reference equality.
6. **Other supported types**: Matching numeric, `Nullable<T>`, `char`, `bool`, enum, or reference types (`IsReferenceType`). Lowered to `ceq` (or `EmitNullableEquality` for two `Nullable<T>` operands, [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L1185-L1228)).
   - **Quirk**: Because `KernType.IsReferenceType` returns `false` for `T[]` when `T` is a type parameter ([BoundTree.cs](../../src/Kern.Compiler/BoundTree.cs#L93-L94)), comparing two `T[]` values is rejected. See [LQ-B04](limitations-and-quirks.md#lq-b04-kerntypeisreferencetype-is-false-for-generic-arrays-t).

### Logical Operators (`&&`, `||`)

Both operands must be `bool`. Both operators **short-circuit** using `dup; brfalse/brtrue end; pop; <rhs>` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L1136-L1146)).

While binding the right-hand operand:
- For `left && right`, `ExtractNullNarrowing(left).WhenTrue` is active.
- For `left || right`, `ExtractNullNarrowing(left).WhenFalse` is active.

The outer scope's narrowing set is restored immediately after binding `right`.

---

## 5. Cast Expressions (`as`)

Explicit conversions use `operand as TargetType`, bound in `KernBinder.BindCast` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2927-L2993)) and emitted in `KernIlEmitter.EmitConversion` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L965-L1042)).

Because `BindCast` passes `expectedType: target` when binding `operand`, literals adapt directly to `target` (for example, `10 as i32` binds as `BoundInteger(10, i32)` with no conversion node).

| Source | Target | `ConversionKind` | Runtime Behavior |
|---|---|---|---|
| `null` | `T?` | *(no conversion)* | Produces `BoundNull(T?)`. |
| `T` | `T` | *(no conversion)* | Identity. |
| `T` (value type) | `T?` | `NullableWrap` | `new Nullable<T>(value)`. |
| `T` (ref type) | `T?` | *(no conversion)* | Identity. |
| `T?` (value type) | `T` | `NullableUnwrap` | Calls `Nullable<T>.get_Value()`; throws `InvalidOperationException` if `null`. |
| `T?` (ref type) | `T` | `NullCheck` | Throws `NullReferenceException` if `null`. |
| Integer | Integer | `NumericChecked` | `conv.ovf.*` / `conv.ovf.*_un`; throws `OverflowException` on overflow. |
| Integer | Float | `NumericToFloat` | `conv.r.un` (if unsigned) + `conv.r4` / `conv.r8`. |
| Float | Integer | `NumericChecked` | `conv.ovf.*`; throws `OverflowException` on out-of-range or `NaN`. |
| Float | Float | `FloatToFloat` | `conv.r4` / `conv.r8`. |
| Enum | Integer | `EnumToInt` | `conv.ovf.*` using enum's underlying signedness. |
| Integer | Enum | `IntToEnum` | `conv.ovf.*` using enum's underlying signedness. |
| Value type `V` | Reference type `R` (assignable) | `Box` | `box V`. |
| Reference type `R` | Value type `V` (assignable) | `Unbox` or `NullCheckAndCast` | `unbox.any V` (preceded by `EmitNullCheck` when `R` is nullable and `V` is non-nullable). |
| Reference type `R1` | Reference type `R2` (upcast) | `NullCheck` or identity | Throws `NullReferenceException` if `R1` is nullable and `R2` is non-nullable; otherwise identity. |
| Reference type `R1` | Reference type `R2` (downcast or interface) | `ReferenceCast` or `NullCheckAndCast` | `castclass R2` (preceded by `EmitNullCheck` when `R1` is nullable and `R2` is non-nullable). |

Safety rejections in `BindCast`:
- Casting a byref-like type (`ref struct`, `Span<T>`) to a non-byref-like type is rejected (`Byref-like type '...' cannot be boxed.`).
- Casting `const T` to mutable `U` is rejected unless `IsTriviallyImmutable(U)` holds ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2936-L2937)).

---

## 6. Allocation Expressions (`new`)

- **Object / struct construction**: `new T(args...)` and `new T<A, ...>(args...)` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1755-L1811)).
  - On a type parameter `T`: allowed only with `where T: new()` or `where T: struct` and zero arguments; lowers to `System.Activator.CreateInstance<T>()`.
  - On a Kern interface: compile error.
  - On a Kern class/struct: resolves constructor overload via `BindKernOverload` and emits `newobj`.
  - On a CLR type: requires public, non-abstract, non-interface type. Zero-argument `new S()` on a CLR value type with no explicit parameterless constructor emits `initobj`.
- **Array allocation**: `new T[len]` and jagged `new T[len][]...` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L473-L492), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2756-L2761)).
  - `len` must be non-nullable `i32`, `i64`, `u32`, or `u64` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1703-L1709)); converted to `i4` with `conv.ovf.i4` / `conv.ovf.i4_un` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L1238-L1245)).
  - Element type cannot be `ref` or byref-like.
  - **Parser quirk (`new T[n][m]`)**: Because `ParseNew` only loops on empty `[]` pairs, `new T[n][m]` parses as `(new T[n])[m]` — allocating a 1D array and immediately indexing it — instead of allocating a multidimensional or rectangular array ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L483-L490)). See [LQ-B06](limitations-and-quirks.md#lq-b06-new-tnm-parses-as-new-tnm).

---

## 7. Member Access and Indexing

- **Kern fields**: Resolved up the class inheritance chain in `TryFindKernField` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1711-L1727)), enforcing `private` / `protected` / `public` visibility and propagating `const` to non-trivially-immutable field types.
- **Arrays**: `.Length` returns `i64` (read-only; `ldlen; conv.i8`). Indexing accepts `i32`, `i64`, `u32`, or `u64`. Const arrays propagate `const` to their indexed element type.
- **Nullable value types (`T?`)**: Only `.HasValue` (`bool`), `.Value` (`T`), `.GetValueOrDefault()`, and `.GetValueOrDefault(defaultValue)` are accessible directly ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1463-L1478), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2209-L2229)). Writing to members on `T?` is disallowed.
- **Nullable reference types (`T?`)**: Direct member access and indexing are compile errors until narrowed non-null or cast with `as T`.
- **CLR members**: On CLR types and Kern classes inheriting from CLR base classes, **properties are tried before fields** (`TryBindClrProperty` before `TryBindClrField`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1443-L1457), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1489-L1498)). Single-parameter CLR default indexers (`this[k]`) are supported via `Type.GetDefaultMembers()`.
- **Static members and enums**: Qualified names resolve Kern enums (`Color.Red`), CLR enums, and CLR static properties/fields in `BindName` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1343-L1350)).

---

## 8. Calls and `print` Special Form

- **Local delegate variables/parameters**: Invoking `f(args)` where `f` is a local or parameter of delegate type (`Action<...>`, `Func<...>`, or CLR delegate) emits `Invoke` via `callvirt` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1822-L1828), [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L928-L937)). Calling an arbitrary delegate-typed expression `getFn()(args)` uses `InvokeSyntax` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1747-L1753)).
- **Unqualified functions**: Resolved against the current module first, then imported modules (ambiguous cross-module matches error).
- **`print(expr)` special form**: If no unqualified Kern function named `print` is in scope, `print` is recognized as a compiler built-in taking exactly one non-`void`, non-byref-like argument ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1839-L1862)). Sub-word integers (`i8`, `u8`, `i16`, `u16`) widen to `i32`; reference types and `Nullable<T>` pass as `object?` (boxing value types via `BoundBox`). Each `PrimitiveTypeCode` caches its resolved `System.Console.WriteLine` overload.
- **Instance method call resolution** (`BindInstanceCall`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1997-L2067)):
  1. Auto-dereferences `ref` receivers.
  2. Handles `Nullable<T>` (`GetValueOrDefault`) and rejects nullable reference receivers.
  3. Checks Kern interface methods.
  4. Checks Kern class/struct instance methods (instance methods **always** beat extensions), then inherited CLR base class / `System.Object` methods.
  5. Checks CLR instance methods on primitives, `string`, `object`, external CLR types, and type parameters (via class constraint or `System.Object`).
  6. Checks extension methods (`TryBindExtensionCall`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2102-L2134)): current module extensions take precedence over imported module extensions.
  7. Falls back to `BindClrCall` for a clear CLR diagnostic if nothing matched.

Overload resolution ranking and `const` receiver rules are specified in [Semantics and Interop](semantics-and-interop.md#2-overload-resolution-and-generics).

---

## 9. Delegate Creation

Method groups (unqualified function, module-qualified function, CLR static method, Kern instance method, or CLR instance method) convert to a delegate type **only** in a context supplying `expectedType` where `IsDelegate == true` (variable initializer, assignment, return, cast, or single-candidate call argument) ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2719-L2726), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2778-L2925)).

- Matching requires exact parameter count, exact parameter types, and exact return type (for CLR delegates, nullability is ignored on parameter types during comparison at [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2901-L2904)).
- Generic Kern routines require explicit type arguments (`f<i32>`). Generic CLR methods are not supported for delegate creation.
- Creating a delegate from a non-`const` method on a `const` receiver is rejected.
- Value-type receivers are boxed when constructing the delegate (`EmitDelegateCreate`, [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L855-L875)). Virtual/override/interface methods emit `dup; ldvirtftn`; static and non-virtual methods emit `ldftn`.
