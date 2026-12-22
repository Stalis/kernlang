# Declarations and Modules

This document specifies modules, imports, top-level declarations, aggregates, constructors, visibility, inheritance, interfaces, enums, and the program entry point as implemented in [`KernBinder.cs`](../../src/Kern.Compiler/KernBinder.cs) and [`KernIlEmitter.cs`](../../src/Kern.Compiler/KernIlEmitter.cs) (commit `935e98a`, version `0.1.5`).

---

## 1. Modules

Each `.kern` source file may begin with an optional `module` declaration:

```kern
module Math.Geometry
```

* If omitted, the file belongs to the **unnamed default module** (displayed as `<default>` in diagnostics).
* Multiple files declaring the same `module` name (or all omitting `module`) are merged into a single `ModuleScope`.
* Type names must be unique within a module across classes, structs, `ref struct`s, enums, and interfaces.
* Forward references to types, functions, and members work across declarations and files within the same compilation.

### 1.1 Emitted CLR Static Module Classes

In [`KernIlEmitter.EmitProgram()`](../../src/Kern.Compiler/KernIlEmitter.cs), every module produces a CLR static class that hosts its top-level functions and extension methods:

| Module | Build Kind | CLR Namespace | CLR Type Name | Visibility |
| --- | --- | --- | --- | --- |
| Unnamed (`null`) | Executable (`!library`) | *(none)* | `<KernProgram>` | Non-public (`internal`) |
| Unnamed (`null`) | Library (`library`) | `Kern` | `<AssemblyName>` | `public` |
| Named (`Foo.Bar`) | Executable or library | `Foo.Bar` | `Module` (or `__Module` if `Foo.Bar` declares a type named `Module`) | `public` |

When emitting, unnamed modules are ordered before named modules.

---

## 2. Imports

Imports appear immediately after the optional `module` declaration and before all top-level declarations:

```kern
import System.Collections.Generic
import Math.Geometry as Geom
```

* Imports are **file-scoped** (`FileContext.Imports`); importing a module in one file does not import it in sibling files of the same module.
* Phase 1b verifies that every imported name matches either a declared Kern module in the compilation or a CLR namespace containing exported types in loaded/referenced assemblies. Otherwise binding fails with `Unknown module or namespace '<name>'.`.
* When an import omits `as`, its prefix name is the final dot-separated segment (e.g., `Generic` for `System.Collections.Generic`).
* When an import specifies `as Alias`, its prefix name is `Alias`.

> **Implementation quirk (aliased Kern imports):** In `KernBinder`, only CLR type lookup (`FindClrTypeWithImports`) checks `import.HasAlias` to suppress unqualified lookup. Kern type lookup (`TryResolveKernType`), unqualified function lookup (`CollectUnqualifiedFunctions`), and extension lookup (`TryBindExtensionCall`) **still** expose an aliased Kern module's types, functions, and extension methods unqualified. See [`LQ-Q13`](limitations-and-quirks.md#lq-q13-aliased-kern-imports-still-expose-symbols-unqualified).

---

## 3. Functions and Extension Methods

### 3.1 Top-Level Functions

```kern
fn add(a: i32, b: i32): i32 {
    return a + b
}

const fn identity<T>(x: T): T {
    return x
}
```

* All top-level functions are `public` static methods on their module's static class.
* Omitting `: Type` declares a `void` return type.
* Function overloading is supported within a module. Two functions collide (`Duplicate function`) if they have the same name, same generic type-parameter count, same parameter count, and exact same parameter `KernType` list (`SameParameterList`). Return type and parameter names do **not** distinguish overloads.
* `const fn` sets `BoundRoutine.IsConst = true`. On non-extension free functions, it does not modify parameter types.
* Generic type parameters and `where` constraints are supported.

### 3.2 Extension Methods

An extension method is a top-level function with a receiver parameter before the name:

```kern
const fn (self: Point) length_sq(): i32 {
    return self.x * self.x + self.y * self.y
}
```

* The receiver parameter name may be `self` or any identifier.
* The receiver becomes parameter 0 of the emitted static method (`IsExtension = true`).
* If declared `const fn`, `KernBinder` automatically marks parameter 0 as `const` via `AsConst` (if not already `const`).
* Inside an extension method, `self` refers to the receiver parameter (if named `self`) and does not require a class/struct owner.
* Extension methods are stored in `ModuleScope.ExtensionGroups` separately from ordinary functions and resolved after instance methods (see [Semantics and Interop](semantics-and-interop.md)).

### 3.3 Entry Point (`fn main()`)

* When compiling an executable (`!library`), **exactly one** top-level non-extension function named `main` must exist across all modules.
* `main` must have:
  * no receiver (not an extension method)
  * no parameters
  * no return type (implicit `void`)
  * no generic type parameters
* Missing `main` fails with `Expected an entry point 'fn main()'.`.
* Multiple `main` functions fail with `Multiple entry points 'main' found in modules '...' and '...'.`.
* When compiling a library (`library = true`), no entry point is required (and a function named `main` is treated as an ordinary function).

---

## 4. Classes, Structs, and `ref struct`

```kern
class Animal {
    protected name: string

    init(name: string) {
        self.name = name
    }

    public virtual fn speak(): string {
        return self.name
    }
}

struct Point {
    public x: i32
    public y: i32
}

ref struct Buffer {
    data: System.Span<u8>
}
```

### 4.1 Value vs. Reference vs. Byref-Like Aggregates

| Feature | `class` | `struct` | `ref struct` |
| --- | --- | --- | --- |
| Type category | Reference | Value | Byref-like value |
| Base class inheritance | Single (Kern or CLR) | **Forbidden** | **Forbidden** |
| Interface implementation | Multiple (Kern or CLR) | Multiple (Kern or CLR) | Multiple (Kern or CLR) |
| `protected` members | Allowed | **Forbidden** | **Forbidden** |
| `virtual` / `override` methods | Allowed (`public`/`protected`) | **Forbidden** | **Forbidden** |
| `ref` / byref-like fields | **Forbidden** | **Forbidden** | Allowed |
| Recursive value-type field layout | Not applicable | **Forbidden** | **Forbidden** |

### 4.2 Visibility

Members of classes and structs have one of three visibility levels:

* **`public`** — accessible everywhere.
* **`protected`** — accessible only inside the declaring class and derived classes, and only through a receiver of the accessing class type or a subclass (`CheckAccess`). **Forbidden** on structs and `ref struct`s.
* **Implicit `private`** (no visibility keyword) — accessible only inside the declaring aggregate. There is **no** `private` keyword in Kern.

Kern has **no** `static` fields or methods inside classes or structs; use module-level functions for static helpers.

### 4.3 Constructors (`init`)

* Constructors are declared with `init(params) { body }` and **no** visibility modifier (see [`public init()` quirk](grammar.md#61-visibility-modifiers-on-init)).
* Constructors are always `MemberVisibility.Public`.
* Multiple overloaded constructors are permitted; duplicate parameter lists are rejected.
* If no constructor is declared, the binder synthesizes a default public parameterless constructor `.ctor()`.
* Classes with a Kern or CLR base class may chain with `: base(args)`. If omitted, the binder implicitly calls the base parameterless constructor.
* Using `: base(...)` on a type without a base class fails with `'base' requires a base class.`.
* `self` is **not** available inside `base(...)` arguments.
* Constructors cannot be `const`, generic, `virtual`, or `override`.

### 4.4 Fields

* Fields are declared as `[public | protected] name: Type [;]`.
* Duplicate field names in the same aggregate are rejected.
* Non-`ref struct` aggregates cannot declare `ref` or byref-like fields.
* Structs and `ref struct`s cannot form recursive value-type field cycles (`ValidateStructLayouts`).

### 4.5 Inheritance and `virtual` / `override`

* A class may list **at most one** base class, and it **must** appear first in the `: Base, I1, I2` list.
* A CLR base class must be public, non-sealed, and not `System.Delegate`, `System.MulticastDelegate`, `System.Enum`, `System.ValueType`, or `System.Array`.
* Inheritance cycles are rejected (`ValidateInheritance`).
* `virtual` and `override` are valid only on `public` or `protected` **class** methods.
* Overriding a Kern base method requires:
  * matching `Visibility`
  * base method is `virtual` or `override` (not `NonVirtual`)
  * matching parameter and return types after generic base-type substitution (ignoring `const`)
  * if the base method is `const fn`, the override must also be `const fn`
* Overriding a CLR base method matches public, `protected`, or `protected internal` virtual non-final non-generic instance methods with matching visibility and signature (ignoring nullability and `const`).
* Every abstract method on an effective CLR base class must be overridden. (See [Limitations and Quirks](limitations-and-quirks.md) regarding name-only lookup on `CollectAbstractClrMethods` checks.)

---

## 5. Interfaces

```kern
interface Measurable {
    const fn length(): i32;
}
```

* Every interface method is implicitly `public` abstract and must end with `;`.
* Optional `const fn`, method-level generic parameters, and `where` constraints are supported.
* Duplicate method signatures within the same interface are rejected.
* An aggregate implementing a Kern interface must define a `public` method for each interface method with matching signature (after generic substitution, ignoring `const` on types). If the interface method is `const fn`, the implementing method must also be `const fn`.
* An aggregate implementing a CLR interface must implement all abstract methods of that interface and its inherited CLR interfaces as `public` methods with matching signatures (ignoring nullability and `const`).
* **Quirk:** For CLR interface checks, `KernBinder.ValidateImplementations()` locates candidate methods using `FindMethod(type, signature.Name)` (first match by name only), so overloading a CLR interface method name on the implementing type can fail spuriously. For Kern interfaces, it tries `FindMatchingMethodByNameAndParams` first and falls back to `FindMethod`.

---

## 6. Enums

```kern
enum Color {
    Red,
    Green = 10,
    Blue,
    Negative = -1,
}
```

* Every Kern enum is backed by `System.Int32`.
* Members start at `0` and increment by `1` from the previous member unless given an explicit integer literal (with optional leading `-`).
* Values must parse as decimal integers within `Int32.MinValue`..`Int32.MaxValue`.
* The member name `value__` is forbidden (reserved for the CLR enum backing field).
* Duplicate member names are rejected; duplicate numeric values are allowed.
* A trailing comma after the last member is allowed.
* Enums cannot declare generic type parameters, fields, methods, or constructors.

---

## 7. Generic Declarations

| Construct | Type parameters `<T>` | `where` clauses |
| --- | --- | --- |
| `class`, `struct`, `ref struct` | Supported | Supported |
| `interface` | Supported | Supported |
| Free functions & extension methods | Supported | Supported |
| Class / struct / interface methods | Supported | Supported |
| `enum` | **Unsupported** | **Unsupported** |
| `init` constructors | **Unsupported** | **Unsupported** |

* Duplicate type parameter names on the same declaration are rejected.
* Referencing an unknown type parameter inside a `where` clause is rejected.
* Variance annotations (`in` / `out`) are not supported.

---

## Related Documents

* [Grammar](grammar.md)
* [Types](types.md)
* [Semantics and Interop](semantics-and-interop.md)
* [IL Emission](../internals/il-emission.md)
* [Limitations and Quirks](limitations-and-quirks.md)
