# Statements and Control Flow

This chapter specifies Kern's statement forms, scoping rules, assignment and mutability checks, control-flow analysis, null narrowing, `defer` execution semantics, and `return` lifetime checking as implemented at commit `935e98a` (version `0.1.5`).

Related chapters: [Grammar](grammar.md) · [Expressions and Operators](expressions-and-operators.md) · [Semantics and Interop](semantics-and-interop.md) · [Limitations and Quirks](limitations-and-quirks.md)

---

## 1. Statement Forms

Statements are parsed by `KernParser.ParseStatement` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L322-L379)) and bound by `KernBinder.BindStatement` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L954-L1025)). Semicolons after statements are optional (`TryRead(TokenKind.Semicolon)`, [KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L316)).

| Statement | Syntax | Notes |
|---|---|---|
| Block | `{ stmt* }` | Introduces a nested lexical `NameScope`. Maximum nesting depth is `MaxBlockDepth = 256` ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L5)). |
| Variable declaration | `var name [: Type] = expr` | Initializer is required. Duplicate names in the same scope **or** shadowing outer locals/parameters are rejected (`scope.Names.Find(...) is not null`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L960-L961)). |
| Assignment | `target = expr` | `target` must be a writable `BoundPlace` (local, `ref` variable, field, or array element) or a writable CLR property/indexer (`ClrSetter`). |
| Call statement | `invocation` | Only `InvocationSyntax` (`CallSyntax`, `NewSyntax`, `MemberCallSyntax`, `InvokeSyntax`) may appear as a standalone expression statement ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L374-L375)). Return values of non-`void` calls are discarded with `pop`. |
| Conditional | `if cond { ... } [else if ... \| else { ... }]` | `cond` must have exact type `bool`. Braces are mandatory for `if` and `else` bodies. |
| Loop | `while cond { ... }` | `cond` must have exact type `bool`. Braces are mandatory. |
| Loop jump | `break` / `continue` | Allowed only when `scope.LoopDepth > 0`. Cannot cross a `defer` boundary. |
| Deferred cleanup | `defer { ... }` | Registers a cleanup block executed on any exit from the enclosing block (LIFO). |
| Return | `return [expr]` | Disallowed inside `defer` (`scope.DeferDepth != 0`). |

Parenthesized expressions, arithmetic expressions, literals, and `as` casts are **not** valid standalone statements ([KernParser.cs](../../src/Kern.Compiler/KernParser.cs#L370-L379)).

---

## 2. Variable Declarations and Assignments

### Variable Declarations

- When `: Type` is present, `Type` is passed as `expectedType` to the initializer and may include `ref` and byref-like types (`allowRefAndByRefLike: true`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L964)).
- When `: Type` is omitted, the variable takes the initializer's inferred type.
- Initializing a nullable local `var x: T? = nonNullExpr` immediately marks `x` as narrowed non-null in `scope.NarrowedNonNull` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L975-L976)).
- For `ref T` locals initialized from a `BoundRef`, the binder records the variable's `RefLifetime` (`Local` or `Caller`) in `scope.RefLifetimes` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L973-L974)).

### Assignments and Mutability Rules

Implemented in `KernBinder.BindAssignment` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1213-L1312)):

- **Parameters and `self`**: Assigning directly to `self` or to a non-`ref` parameter is a compile error. Assigning to a field of `self` is permitted if `self` is writable (i.e., not inside a `const fn`).
- **`const` mutability checks**:
  - Cannot assign to a field of a `const` receiver (`BoundFieldPlace` or `BoundClrFieldPlace`).
  - Cannot assign to an element of a `const` array (`BoundIndex`).
  - Cannot assign to a CLR property on a `const` receiver ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1611-L1612)).
  - **Quirk**: When mutating a field via `self.x = v` or `obj.x = v` on a `const` receiver, the parser represents the target as `NameSyntax` (`Token = Name.First`), so the diagnostic reports the root identifier (e.g., `'self'` or `'obj'`) rather than the field name `'x'` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1252-L1256)). See [LQ-B02](limitations-and-quirks.md#lq-b02-bindassignment-reports-wrong-name-for-const-field-error).
- **Writable struct receivers**: Mutating a field of a value type requires `BoundPlace.IsWritableStruct(receiver)` to be `true` ([BoundTree.cs](../../src/Kern.Compiler/BoundTree.cs#L433-L448)). Walking through enclosing value-type field accesses, the root must be `self`, an array element (`BoundIndex`), a dereference (`BoundDeref`), a non-parameter local (`BoundVariablePlace { IsParameter: false }`), or a `ref` variable/parameter. Mutating a field on a temporary struct or a non-`ref` struct parameter is rejected.
- **`ref` variable assignment**:
  - `r = ref place`: **rebinds** `r` to a new target (disallowed if `r` is a `ref` parameter) and updates `scope.RefLifetimes[r]`.
  - `r = expr` (where `expr` is not `ref ...`): **writes through** `r` to the referenced location (`BoundDeref` + `stind.*` / `stobj`).
  - Note: in `KernIlEmitter.cs`, `BoundVariablePlace` ref-reassignment emits `il.StoreLocal(variable.Variable.Ordinal)` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L486-L491)), relying on the binder to reject `ref` parameter rebinding. See [LQ-Q02](limitations-and-quirks.md#lq-q02-boundvariableplace-ref-reassignment-always-uses-storelocal).
- **Null narrowing update**: Assigning a non-nullable value to a nullable variable adds it to `NarrowedNonNull`; assigning a nullable value removes it ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1304-L1310)).
- **Statement-level `self.field` vs. `obj.field`**: Because `ParseStatement` starts with `ParseNamedExpression` followed by `ParsePostfix`, `self.field = v` and `obj.field = v` parse as `NameSyntax`, whereas `(expr).field = v` and `arr[0].field = v` parse as `FieldAccessSyntax`.

---

## 3. Definite Flow Analysis and Unreachability

Each `BoundStatement` computes a `FlowExit` bitmask ([BoundTree.cs](../../src/Kern.Compiler/BoundTree.cs#L378-L429)):

```csharp
[Flags]
internal enum FlowExit { None = 0, Next = 1, Break = 2 }
```

`FallsThrough` is `(Exits & FlowExit.Next) != 0`.

| Statement | `Exits` |
|---|---|
| Declaration, assignment, expression statement, `defer` | `FlowExit.Next` |
| `return` | `FlowExit.None` |
| `break` | `FlowExit.Break` |
| `continue` | `FlowExit.None` |
| `BoundBlock` | Starts as `Next`; sequentially replaces `Next` with each statement's `Exits` while `Next` remains set, stopping early on non-fallthrough statements. |
| `BoundIf` | `Body.Exits \| (Alternative?.Exits ?? FlowExit.Next)` |
| `BoundWhile` | `FlowExit.None` only when `Condition` is literally `BoundInteger { Value: 1 }` (`while true`) **and** `(Body.Exits & FlowExit.Break) == 0`; otherwise `FlowExit.Next`. |

Two hard compile errors follow from `FlowExit`:
1. **Unreachable code**: Any statement immediately following a statement with `!FallsThrough` in the same block is a compile error (`Unreachable statement.`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L930-L931)).
2. **Missing return**: Any non-`void` function or method whose body is empty or whose last statement `FallsThrough` is a compile error (`... must return a value.`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L914-L915)).

---

## 4. Flow-Sensitive Null Narrowing

Kern tracks non-null knowledge for **unqualified nullable local variables and parameters** in `RoutineScope.NarrowedNonNull`.

### Condition Extraction (`ExtractNullNarrowing`)

Implemented in [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1065-L1117):

| Condition Pattern | Added to `WhenTrue` | Added to `WhenFalse` |
|---|---|---|
| `v != null` or `null != v` | `v` | — |
| `v == null` or `null == v` | — | `v` |
| `!e` | `WhenFalse(e)` | `WhenTrue(e)` |
| `a && b` | `WhenTrue(a) ∪ WhenTrue(b)` | — |
| `a \|\| b` | — | `WhenFalse(a) ∪ WhenFalse(b)` |
| Anything else | — | — |

Narrowing applies only when `v` is an unqualified `NameSyntax` resolving to a nullable variable (`v.Type.IsNullable`). Fields (`self.x != null`), array elements (`arr[0] != null`), and method calls are **not** narrowed.

### Merging Across Branches (`BindIf`)

Implemented in [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1027-L1063):

- `then` body receives `before ∪ WhenTrue`.
- `else` / `else if` branch receives `before ∪ WhenFalse`.
- After `if`:
  - Both branches fall through: `afterBody ∩ afterAlt`.
  - Only `else` falls through (e.g., `if x == null { return }`): `afterAlt`.
  - Only `then` falls through (e.g., `if x != null { ... } else { return }`): `afterBody`.
  - Neither falls through: `before`.

### Loops (`BindWhile` and `CollectAssignedVariables`)

Implemented in [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L991-L1007) and [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1119-L1143):

1. `CollectAssignedVariables` scans the loop body (recursing into blocks, `if`/`else`, `while`, and `defer`) for unqualified `NameSyntax` assignments.
2. Variables assigned in the body are removed from `NarrowedNonNull` **before** binding the loop condition (preventing unsound narrowing across iterations).
3. Inside the loop body, `WhenTrue` from the condition is added.
4. After the loop, `saved` is restored with loop-assigned variables removed. (`WhenFalse` from the loop condition is **not** applied after the loop.)

**Limitation**: Because `CollectAssignedVariables` only inspects unqualified `AssignmentSyntax` targets, mutating a nullable local indirectly through a `ref` alias does not invalidate narrowing. See [LQ-Q03](limitations-and-quirks.md#lq-q03-collectassignedvariables-does-not-track-ref-aliases).

### Effect of Narrowing

When a narrowed variable is read with member access (`x.Prop`) or where `expectedType` is non-nullable (`{ IsNullable: false }`), `BindName` wraps the read in `NarrowExpression` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1339-L1340), [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1361-L1369)):
- For nullable reference types: `ConversionKind.Identity` (no runtime check).
- For `Nullable<T>`: `ConversionKind.NullableUnwrap` (calls `get_Value()`).

---

## 5. `defer` Statements

`defer { ... }` registers cleanup code bound to its **enclosing lexical block** (not the whole function).

### Binder Restrictions

Implemented in `BindStatement` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1013-L1020)) and `BindReturn` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1147-L1148)):
- `return` is **forbidden** anywhere inside `defer` (`'return' is not allowed inside defer.`).
- `scope.LoopDepth` is reset to `0` while binding the `defer` body, so `break`/`continue` cannot jump to a loop outside the `defer`. A loop declared inside the `defer` body may use its own `break`/`continue`.

### IL Lowering and Execution Order

Implemented in `KernIlEmitter.EmitStatements` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L426-L467)):

- For each `BoundDefer` encountered in a block, the emitter writes `nop`, marks `tryStart`, increments `protectedDepth`, and records `(tryStart, cleanup)`.
- All subsequent statements in the same block execute inside the `try` region.
- At the end of the block, recorded `defer` blocks are emitted in **reverse registration order (LIFO)** as CLR `finally` regions (`AddFinallyRegion(tryStart, handlerStart, handlerStart, end)`).
- Exiting a `try` region via normal fallthrough uses `leave end`.
- Exiting via `return` when `protectedDepth > 0` stores the return value (if non-`void`) into a shared local `context.ReturnSlot` and emits `leave context.ReturnLabel`, which loads the slot and executes `ret` outside all `finally` handlers ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L533-L547), [KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L349-L354)).
- Exiting via `break`/`continue` across a `protectedDepth` boundary emits `leave` instead of `br` ([KernIlEmitter.cs](../../src/Kern.Compiler/KernIlEmitter.cs#L562-L566)).
- Unhandled exceptions unwind through the CLR `finally` handlers in LIFO order automatically.

---

## 6. `return` Statements and `ref` Lifetime Rules

Implemented in `KernBinder.BindReturn` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1145-L1175)) and `GetRefLifetime` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1177-L1211)).

- A `void` routine may only use bare `return`; non-`void` routines must return an assignable value.
- When returning `ref T`, Kern enforces a two-level lifetime check (`enum RefLifetime { Local, Caller }`, [KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L4029)):

| Place Expression | `RefLifetime` | Returnable as `ref T`? |
|---|---|---|
| `ref` parameter | `Caller` | Yes |
| Non-`ref` local or parameter | `Local` | **No** (compile error) |
| `ref` local variable | Tracked from initializer/reassignment in `scope.RefLifetimes` | Yes iff `Caller` |
| Dereference `*r` (`BoundDeref`) | Lifetime of `r` if `r` is a variable; else `Caller` | Yes iff `Caller` |
| Array element (`BoundIndex`) | `Caller` | Yes |
| Reference-type field (Kern or CLR) | `Caller` | Yes |
| Static CLR field | `Caller` | Yes |
| Value-type field (Kern or CLR) | Recursive lifetime of receiver if `BoundPlace`; else `Local` | Yes iff `Caller` |

Additionally, returning the result of a `BoundCall` that returns `ref T` is rejected if **any** argument is a `BoundRef` with `RefLifetime.Local` ([KernBinder.cs](../../src/Kern.Compiler/KernBinder.cs#L1168-L1169)).
