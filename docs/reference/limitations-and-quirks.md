# Limitations, Diagnostics, and Quirks

This is the **single authoritative registry** of diagnostic formatting, unimplemented/reserved features, known runtime/interop limits, and verified compiler bugs/quirks in Kern at commit `935e98a` (version `0.1.5`).

Related chapters: [Expressions and Operators](expressions-and-operators.md) · [Statements and Control Flow](statements-and-control-flow.md) · [Semantics and Interop](semantics-and-interop.md) · [CLI Tooling](../tooling/cli.md)

---

## 1. Diagnostics Model

Kern uses a **fail-fast, single-diagnostic** model: the first lexical, parse, bind, or metadata error throws `ParseException` or `CompilationException`, stops compilation immediately, prints the message to `stderr`, and exits with code `1` ([Program.cs](../../src/Kern.Compiler/Program.cs#L114-L118)). There is no error recovery, warning channel, or multi-diagnostic bag.

### Diagnostic Code and Formatting (`KERN0001`)

All file-backed errors share a single MSBuild-compatible error code `KERN0001` formatted by `SourceLocations.Format` ([SourceLocations.cs](../../src/Kern.Compiler/SourceLocations.cs#L7-L10)):

```csharp
public static string Format(SourcePosition position) => position is FilePosition file
    ? $"{file.Path}({file.Line},{file.Column}): error KERN0001: "
    : $"{position.Line}:{position.Column}: ";
```

- **Multi-file or `--source-list` builds**: `Program.cs` wraps each `KernLexer` in `FileTokenStream`, producing `FilePosition` and formatting as `<path>(<line>,<column>): error KERN0001: <message>`.
- **Single-file CLI builds (without `--source-list`)**: `Program.cs` does **not** wrap the lexer in `FileTokenStream` ([Program.cs](../../src/Kern.Compiler/Program.cs#L61-L64)), so diagnostics format as `<line>:<column>: <message>` without the file path or `error KERN0001:`.
- **Global / unpositioned errors**: Missing inputs, conflicting assembly names, or load errors without a token position print `<message>` directly ([AssemblyReferences.cs](../../src/Kern.Compiler/AssemblyReferences.cs#L54-L64)).

---

## 2. Unimplemented and Reserved Features

| Item | Status at `935e98a` | Source Evidence |
|---|---|---|
| `comptime` keyword | Lexed as `TokenKind.Keyword`, never parsed or implemented. | [KernLexer.cs](../../src/Kern.Compiler/KernLexer.cs#L30) |
| Bitwise operators (`^`, `~`, `&`, `\|`) | Tokenized as `TokenKind.Operator`, not handled in `ParseExpression`. | [KernLexer.cs](../../src/Kern.Compiler/KernLexer.cs#L129), [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L604-L613) |
| Shift operators (`<<`, `>>`) | Not tokenized as two-character shift operators (lexed as separate `<` / `>` tokens) and not parsed. | [KernLexer.cs](../../src/Kern.Compiler/KernLexer.cs#L139-L144), [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L604-L613) |
| Closures / lambdas / anonymous functions | Not in grammar. Function types (`(T) -> R`) can only bind named method groups or CLR delegates. | [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L417-L440), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2778-L2846) |
| `for` / `foreach` / `switch` / pattern matching / `try` / `catch` / `throw` | Not in lexer or parser. Only `if`/`else`, `while`, `break`, `continue`, `defer`, `return` exist. | [KernLexer.cs](../../src/Kern.Compiler/KernLexer.cs#L30-L33), [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L327-L364) |
| Numeric literal suffixes (`42u`, `1.0f`, `0xFF`, `0b10`) | Not supported by `KernLexer.ReadNumber`; decimal and scientific notation only. | [KernLexer.cs](../../src/Kern.Compiler/KernLexer.cs#L40-L62) |
| Implicit numeric widening (`i32` -> `i64`, `i32` -> `f64`) | Not supported; requires explicit `as` cast. | [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3800-L3868) |
| Generic CLR method type-argument inference | Not supported; callers must write `Method<T>(...)` explicitly. | [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2568-L2589) |
| Generic CLR delegate creation | Skipped during `MatchClrMethodToDelegate` (`method.IsGenericMethod`). | [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2894) |
| Generic `ref` / byref-like type arguments | Explicitly disallowed (`RejectByRefOrByRefLikeTypeArg`). | [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3171-L3175) |
| Multi-dimensional / non-SZ CLR arrays (`T[,]`) | Rejected during CLR type import. | [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3691-L3696) |
| Pointers (`T*`), function pointers (`delegate*`), varargs, `modreq` | Rejected during CLR type/method import. | [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3670-L3671), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3607-L3632) |
| `Nullable<T>` members beyond `HasValue`, `Value`, `GetValueOrDefault` | Rejected by `BindNullableMember` / `BindNullableMethodCall` (e.g., `ToString()`, `Equals(obj)`, `GetHashCode()`). | [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1463-L1478), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2209-L2229), [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L1377-L1386) |
| `struct` base classes / inheritance | Not supported; structs may implement interfaces only. | [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L365-L450) |
| Operator overloading / properties / indexers / events declarations | Not in grammar. CLR properties and single-argument indexers can be consumed, not declared. | [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L86-L136) |

---

## 3. Verified Compiler Bugs

Each entry below has been verified directly against the source code at commit `935e98a`.

### LQ-B01: `ReferenceMemberOnTypeSpec` cache key omits parameter types

- **Location**: [IlEmitter.cs](../../src/Kern.Compiler/IlEmitter.cs#L318-L330)
- **Code**: `var sigKey = $"{isInstance}:{genericParamCount}:{parameters.Count}:{result?.ToString()}";`
- **Impact**: Two overloaded methods or constructors on the same generic type specification (`Box<T>`) that share name, instance/static flag, generic parameter count, parameter count, and return type — differing **only** in parameter types — collide in `genericMemberRefs` and reuse the first `MemberReferenceHandle`. This emits invalid or mismatched IL calls.

### LQ-B02: `BindAssignment` reports wrong name for `const` field error

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1252-L1256)
- **Code**: Uses `assignment.Target.Token.Text` instead of `site.Text` when formatting `Cannot mutate field '...' through const access path '...'`.
- **Impact**: For standard dotted assignments (`self.x = 1`, `obj.x = 1`), `assignment.Target` is `NameSyntax`, whose `Token` is the root identifier (`self` / `obj`), not the mutated field `x`.

### LQ-B03: `ReferencePrimitiveType` missing `IntPtr` and `UIntPtr`

- **Location**: [IlEmitter.cs](../../src/Kern.Compiler/IlEmitter.cs#L527-L545)
- **Impact**: `IntPtr` / `UIntPtr` have no arm in `ReferencePrimitiveType` and are not mapped in `ClrValueType` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3771-L3788)). Any path passing `PrimitiveTypeCode.IntPtr` or `UIntPtr` to `ReferencePrimitiveType` throws `InvalidOperationException("Unsupported CLR primitive ...")`.

### LQ-B04: `KernType.IsReferenceType` is `false` for generic arrays `T[]`

- **Location**: [BoundTree.cs](../../src/Kern.Compiler/BoundTree.cs#L93-L94)
- **Code**: `!IsVoid && !IsByRef && !IsValueType && typeParameter is null || (typeParameter is { RequireClass: true } && !IsByRef && ArrayDepth == 0)`
- **Impact**: Although the `TypeParameter` property returns `null` when `ArrayDepth > 0`, the backing field `typeParameter` remains non-null. Therefore, for any `T[]` (even unconstrained or `where T: class`), `IsReferenceType` evaluates to `false` (and `IsValueType` is also `false`). This breaks `where U: class` constraint satisfaction with `T[]`, `==`/`!=` on `T[]`, reference casts involving `T[]`, and `print` of `T[]`.

### LQ-B05: `EmitBinary` omits `EmitSubWordCheck` for remainder (`%`)

- **Location**: [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L1169-L1170)
- **Code**: `if (op is BoundBinaryOperator.Add or BoundBinaryOperator.Subtract or BoundBinaryOperator.Multiply or BoundBinaryOperator.Divide) EmitSubWordCheck(il, operandType.Primitive);`
- **Impact**: `BoundBinaryOperator.Remainder` is omitted, so `f32 % f32` skips `conv.r4` (leaving excess JIT/evaluation-stack precision until stored or converted), and sub-word integers skip `conv.ovf.*` truncation.

### LQ-B06: `new T[n][m]` parses as `(new T[n])[m]`

- **Location**: [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L483-L490)
- **Impact**: `ParseNew` only treats empty `[]` suffixes as additional array dimensions. When a second bracket contains an expression `[m]`, it returns `ParseIndex(new NewArraySyntax(...))`, allocating a 1D array of length `n` and immediately indexing it at `m`.

### LQ-B07: Multi-overload inference skips `where` constraint validation

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2385-L2435)
- **Impact**: Only the single-candidate fast path (`arityMatches.Count == 1`, lines 2341 and 2367) calls `ValidateKernTypeConstraints`. When two or more overloads share the same arity, `BuildMethodTypeMap` infers type arguments without checking `class`/`struct`/`new()`/base/interface constraints, allowing invalid instantiations to pass binding.

### LQ-B08: Abstract CLR and interface verification matches by name only

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L504), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L557), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L646)
- **Impact**:
  - `CollectAbstractClrMethods` deduplicates methods by `name + "/" + paramCount` (ignoring parameter types across overloads).
  - `ValidateOverrides` checks abstract CLR method overrides via `FindMethod(type, abstractMethod.Name)`, which returns only the first method matching by name in `MethodGroups`.
  - `ValidateImplementations` checks CLR interface methods via `FindMethod(type, signature.Name)` (same name-only lookup), causing false failures or missed overrides when overloads exist.

---

## 4. Behavioral Quirks and Limits

### LQ-Q01: `const` is stripped from primitive value types and Kern enums

- **Location**: [BoundTree.cs](../../src/Kern.Compiler/BoundTree.cs#L124)
- **Detail**: `AsConst` returns `this` unchanged for non-array `i8`..`u64`, `f32`, `f64`, `bool`, `char`, and Kern enums. Writing `const i32` produces plain `i32`.

### LQ-Q02: `BoundVariablePlace` ref-reassignment always uses `StoreLocal`

- **Location**: [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L486-L491)
- **Detail**: Emits `il.StoreLocal(variable.Variable.Ordinal)` directly without checking `IsParameter`. Sound only because `KernBinder.BindAssignment` rejects reassigning `ref` parameters ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1274-L1275)).

### LQ-Q03: `CollectAssignedVariables` does not track `ref` aliases

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1119-L1143)
- **Detail**: Only direct unqualified assignments invalidate `NarrowedNonNull` across `while` loop iterations. Mutating a nullable local through a `ref` variable inside a loop leaves stale non-null narrowing active.

### LQ-Q04: Primitives not implicitly assignable to CLR interfaces

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3847-L3865)
- **Detail**: Built-in primitives carry `ClrType == null`, so `IsAssignable` only checks `exp.ClrType` against `act.Aggregate` or `act.ClrType`. A primitive like `i32` is assignable to `object`, not directly to `System.IComparable` or `System.IFormattable`.

### LQ-Q05: Single-file CLI builds omit `KERN0001` prefix

- **Location**: [Program.cs](../../src/Kern.Compiler/Program.cs#L61-L64)
- **Detail**: `FileTokenStream` is only attached when `paths.Length > 1 || sourceList is not null`. Single-file invocations emit `<line>:<column>: <message>` rather than `<path>(<line>,<column>): error KERN0001: <message>`.

### LQ-Q06: Hard-coded nesting limits

- **Location**: [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L5-L6), [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L673-L675)
- **Limits**: `MaxBlockDepth = 256`, `MaxArrayDepth = 32`, `ExpressionSyntax.MaxDepth = 256`.

### LQ-Q07: `IsClrMethodConst` ignores type-level `IsReadOnlyAttribute`

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1655-L1671)
- **Detail**: Only `System.String` methods and methods individually annotated with `Kern.Runtime.CompilerServices.ConstAttribute` or `System.Runtime.CompilerServices.IsReadOnlyAttribute` are treated as `const`. Methods on a CLR `readonly struct` without per-method `IsReadOnlyAttribute` are treated as non-`const`.

### LQ-Q08: `as` binds tighter than unary prefix operators

- **Location**: [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L555-L604)
- **Detail**: Both unary `+`/`-`/`!`/`ref` and binary `as` share precedence `7`, so `-x as i32` parses as `-(x as i32)` and `ref x as T` parses as `ref (x as T)`. Parenthesize the operand when casting the result of a unary operator.

### LQ-Q09: Multi-argument `print` and `print` shadowing

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1834-L1862)
- **Detail**: Built-in `print` accepts exactly one non-`void`, non-byref-like argument and is shadowed by any unqualified Kern function named `print` in the current or imported modules.

### LQ-Q10: Oblivious CLR reference types default to nullable

- **Location**: [NullableMetadata.cs](../../src/Kern.Compiler/NullableMetadata.cs#L10-L12), [NullableMetadata.cs](../../src/Kern.Compiler/NullableMetadata.cs#L83-L85)
- **Detail**: Any CLR reference parameter, return value, field, or property lacking `NullableAttribute` / `NullableContextAttribute` (flag `0`) is imported as nullable (`T?`), requiring explicit null checks or casts with `as T` before dereferencing.

### LQ-Q11: `BoundIf` / `BoundWhile` narrowing does not apply `WhenFalse` after loops

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L991-L1007)
- **Detail**: After `while x == null { ... }`, `x` is not narrowed to non-null.

### LQ-Q12: `EmitNegation` throws `OverflowException` on signed `MinValue`

- **Location**: [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L949-L962)
- **Detail**: Runtime negation computes `0 - x` with `sub.ovf` (plus `conv.ovf.i1`/`i2` for sub-word types), so negating `sbyte.MinValue`, `short.MinValue`, `int.MinValue`, or `long.MinValue` throws `OverflowException`. Only literal `-MinValue` tokens are special-cased during binding ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2999-L3015)).

### LQ-Q13: Aliased Kern imports still expose symbols unqualified

- **Location**: [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L2118), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3301), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L3416)
- **Detail**: Unlike CLR type lookup (`FindClrTypeWithImports`, line 3467), `TryResolveKernType`, `CollectUnqualifiedFunctions`, and `TryBindExtensionCall` do not check `import.HasAlias`. Importing a Kern module with `import Foo.Bar as B` still exposes its types, free functions, and extension methods under unqualified names.

### LQ-Q14: Expression-position `<T>` arguments require trailing `(` or `.`

- **Location**: [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L219-L243)
- **Detail**: `TryParseExpressionTypeArguments` commits speculative generic type arguments only when the closing `>` is immediately followed by `(` or `.`. Standalone generic names like `identity<i32>` or `obj.Method<i32>` in delegate-conversion position rewind and parse `<` as less-than instead of `GenericNameSyntax`.
