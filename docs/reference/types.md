# Types

Kern targets .NET 8. Built-in numeric names map to CLR primitives.

| Kern | CLR |
| --- | --- |
| `i8`, `i16`, `i32`, `i64` | `SByte`, `Int16`, `Int32`, `Int64` |
| `u8`, `u16`, `u32`, `u64` | `Byte`, `UInt16`, `UInt32`, `UInt64` |
| `f32`, `f64` | `Single`, `Double` |
| `bool`, `char`, `string`, `object` | `Boolean`, `Char`, `String`, `Object` |

Use CLR names such as `System.Decimal`, `System.IntPtr`, and `System.UIntPtr` directly. `19.99m` is a Decimal literal. Unsuffixed integers default to `i64` and unsuffixed floating-point numbers to `f64`, with contextual typing where supported. Integer arithmetic is checked.

## Composite types

- `struct` and `enum` are user-defined value types. `interface` defines a contract. CLR `class` and delegate types can be consumed directly from referenced assemblies.
- `T[N]` is an inline fixed-size array backed by a synthesized `[System.Runtime.CompilerServices.InlineArray(N)]` value type (zero heap allocation). `N` must be a positive compile-time 32-bit integer expression. `.Length` evaluates to a compile-time `i64` constant.
- `T[]` is a managed CLR vector, `T[][]` is jagged, and `T[,]` is rectangular. Allocate with `new i32[n][]` or `new i32[rows, cols]`.
- `T?` is nullable. Nullability can occur at individual array layers, as in `i32[]?[]`. A nullable value type uses `System.Nullable<T>`.
- `(i32, string)` is a tuple backed by `System.ValueTuple`. `var (a, b) = pair` and `const (a, b) = pair` destructure a tuple.
- `(i32) -> string` describes a delegate.
- Pure type generics (`List<T>`, `fn id<T>`) emit as native CLR generics.
- Value generics (`struct Vec<T, const N: i32>`, `fn sum_vec<const N: i32>`) are monomorphized into deterministic CLR types/methods (e.g. `Vec__Int32__3`, `sum_vec__3`). Allowed `const` parameter types: `bool`, integers (`i8..i64`, `u8..u64`), `char`, `string`, and `enum` (floating-point types are rejected).

## References and const

Managed references use `&` exclusively (`&T`, `&const T`, `&x`). `ref` remains reserved as a keyword only to emit a clear diagnostic on `ref struct` and cannot be used as an identifier. Local `const` prevents rebinding and gives a const view of an object. The compiler checks reference lifetimes and rejects escaping references to local state.
