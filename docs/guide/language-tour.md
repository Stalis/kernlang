# Language Tour

These examples reflect the redesigned Kern language targeting .NET 8. See [30_redesign_comptime.kern](../../examples/30_redesign_comptime.kern) and [31_value_generics.kern](../../examples/31_value_generics.kern) for complete runnable programs.

## Variables and functions

```kern
fn add(a: i64, b: i64 = 2): i64 {
    return a + b
}

fn main() {
    var value = add(b: 3, a: 4)
    const name = "Kern"
    print(value)
    print(name)
}
```

Kern uses checked integer arithmetic and supports hex, binary, and octal literals, digit separators, bitwise operators, and shifts.

## Structs, struct literals, methods, and extensions

User-defined types are `struct`, `enum`, and `interface`. Initialize structs with struct literals (`Type { field: value }`) or regular helper functions. Both in-struct methods and extension functions are supported.

```kern
public struct Point {
    public x: i64
    public y: i64

    public fn add(other: Point): Point {
        return Point { x: self.x + other.x, y: self.y + other.y }
    }
}

public fn (self: Point) sum(): i64 {
    return self.x + self.y
}

fn main() {
    var p = Point { x: 3, y: 4 }.add(Point { x: 10, y: 20 })
    print(p.sum()) // 37
}
```

## Compile-time evaluation (`comptime`)

`comptime fn` runs at compile time over `BoundTree`, supporting structs, arrays, strings, loops, `match`, `defer`, and recursion (with bounded step and depth limits). Use `comptime { ... }` for compile-time blocks and `comptime assert(...)` for static checks.

```kern
comptime fn fib(n: i64): i64 {
    if n <= 1 { return n }
    return fib(n - 1) + fib(n - 2)
}

fn main() {
    comptime assert(fib(7) == 13, "fib(7) must equal 13")
    const total = comptime {
        var acc: i64 = 0
        var i: i64 = 1
        while i <= 6 {
            acc += i
            i += 1
        }
        acc
    }
    print(total) // 21
}
```

`comptime fn` declarations are **not** emitted as CLR methods, keeping the public C#-facing API clean. Public `comptime fn` and value-generic templates are stored in the `Kern.Comptime` embedded resource inside the `.dll` so other Kern projects can use them without the original `.kern` sources.

## Value generics and inline fixed-size arrays (`T[N]`)

Generic structs and functions accept both type parameters and `const` value parameters (`bool`, integers, `char`, `string`, `enum`). Fixed-size arrays `T[N]` compile to .NET 8 `[InlineArray(N)]` value types with zero heap allocation and a compile-time `.Length`.

```kern
public struct Vec<T, const N: i32> {
    public data: T[N]
}

public fn sum_vec<const N: i32>(v: Vec<i32, N>): i32 {
    var total: i32 = 0
    var i: i32 = 0
    while i < N {
        total += v.data[i]
        i += 1
    }
    return total
}

fn main() {
    var v = Vec<i32, 3> {}
    v.data[0] = 10
    v.data[1] = 20
    v.data[2] = 12
    print(v.data.Length)  // 3
    print(sum_vec<3>(v))  // 42
}
```

## Control flow, nullability, and references

- `for value in 1..=3`, `while`, `match` (exhaustive), `try`/`catch`/`finally`, and `defer` (reverse order on scope exit).
- `T?` denotes nullable types with flow narrowing after null checks.
- Managed references use `&` (`&T`, `&const T`, `&x`); `out` and `in` remain supported for CLR interop.

## CLR interop

CLR classes, generic types, constructors (`new List<i64>()`), properties, indexers, and delegates from .NET assemblies can be consumed directly. See [CLR Interop](clr-interop.md).
