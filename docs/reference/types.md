# Types

Kern targets .NET 8. Built-in numeric names map to CLR primitives.

| Kern | CLR |
| --- | --- |
| `i8`, `i16`, `i32`, `i64` | `SByte`, `Int16`, `Int32`, `Int64` |
| `u8`, `u16`, `u32`, `u64` | `Byte`, `UInt16`, `UInt32`, `UInt64` |
| `f32`, `f64` | `Single`, `Double` |
| `bool`, `char`, `string`, `object` | `Boolean`, `Char`, `String`, `Object` |

Use CLR names such as `System.Decimal`, `System.IntPtr`, and `System.UIntPtr` directly. `19.99m` is a Decimal literal. Unsuffixed integers default to `i64` and unsuffixed floating-point numbers to `f64`, with contextual typing where supported. Integer arithmetic is checked and implicit numeric widening is not generally provided.

## Composite types

- `class` is a reference type. `struct`, `readonly struct`, `ref struct`, and `enum` are value types. Enum storage defaults to `i32` and can be declared as another fixed-width integer type.
- `T[]` is a vector, `T[][]` is jagged, and `T[,]` is rectangular. Allocate with `new i32[n][]` or `new i32[rows, cols]`. Rectangular arrays use one index per dimension.
- `T?` is nullable. Nullability can occur at individual array layers, as in `i32[]?[]`. A nullable value type uses `System.Nullable<T>`.
- `(i32, string)` is a tuple backed by `System.ValueTuple`. `var (a, b) = pair` and `const (a, b) = pair` destructure a tuple.
- `(i32) -> string` describes a delegate. `() -> i32?` returns a nullable integer, while `(() -> i32)?` is a nullable delegate.
- Generic classes, structs, interfaces, and routines support `where` constraints. Interfaces can declare `out` or `in` type parameters subject to variance checking.

## References and const

`ref T` is a managed reference, and `ref const T` is a reference through which `T` cannot be mutated. `const ref T` is not a valid type ordering. Local `const` prevents rebinding and gives a const view of an object. For a reference local, `const r: ref T` prevents rebinding while allowing writes to the referenced mutable value. The compiler checks reference lifetimes and rejects escaping references to local state.

Range expressions produce a local range value. Its endpoints must be matching integer types. Range values are consumed by `for` and cannot appear in public signatures or fields.
