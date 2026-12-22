# Language Tour

These examples use the syntax implemented in the current development tree. For a complete, runnable program, see [phase2.kern](../../tests/HelloWorld/phase2.kern).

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

Types may be annotated with `name: Type`. `const` prevents rebinding and provides a const view of mutable objects. Kern uses checked integer arithmetic and supports hexadecimal, binary, and octal literals, digit separators, bitwise operators, and shifts.

## Control flow

```kern
fn main() {
    var total = 0
    for value in 1..=3 {
        total += value
    }
    defer print("done")
    print(total)
}
```

A range ending in `..` excludes its upper endpoint. `..=` includes it. `for` also iterates vectors and supported CLR enumerable values. `defer` runs on scope exit in reverse registration order.

```kern
import System

fn main() {
    var result = try {
        throw new FormatException()
    } catch e: FormatException when true {
        42
    } finally {
        print("finished")
    }
    print(result)
}
```

`match` supports constants, type patterns, guards, and a wildcard. Match arms must be exhaustive.

## Types and constructors

```kern
public class Counter {
    private value: i32
    public Counter(value: i32) { self.value = value }
    public fn read(): i32 { return self.value }
}

fn main() {
    var counter = new Counter(42)
    print(counter.read())
}
```

Members default to private, and declarations at the top level default to internal. A constructor uses the type name. A parameterless public constructor is synthesized when no constructor is declared. Structs, enums, interfaces, generics, properties, and indexers are also available.

## Lambdas and arrays

```kern
import System.Collections.Generic
import System.Linq

fn main() {
    var values = new List<i64>()
    values.Add(1)
    values.Add(2)
    for value in values.Where(fn(x) => x % 2 == 0) {
        print(value)
    }

    var matrix = new i32[2, 3]
    matrix[1, 2] = 42
    print(matrix[1, 2])
}
```

A lambda parameter can omit its type when a target delegate supplies it. Otherwise write the parameter type, as in `fn(x: i64) => x + 1`. Lambdas can capture supported local variables. See [Types](../reference/types.md), [Expressions](../reference/expressions-and-operators.md), and [CLR Interop](clr-interop.md).

## Generics and interfaces

A generic declaration can constrain its type parameters with `where`. A class can implement more than one interface.

```kern
interface IProducer<T> {
    fn produce(): T
}

class IntProducer: IProducer<i32> {
    public fn produce(): i32 { return 77 }
}

fn identity<T>(value: T): T { return value }

fn main() {
    var producer: IProducer<i32> = new IntProducer()
    print(producer.produce())
    print(identity<i32>(9))
}
```

Interfaces support `out` and `in` type parameters when their uses satisfy the variance rules. See [generics.kern](../../tests/HelloWorld/generics.kern) for generic classes, structs, and `class`, `struct`, and `new` constraints.

## Nullable values and references

A type followed by `?` can hold `null`. The compiler narrows supported local variables after a null comparison.

```kern
fn describe(text: string?): string {
    if text == null { return "empty" }
    return text
}

fn main() {
    print(describe(null))
    print(describe("ready"))
}
```

`ref` can pass a writable variable to a function. `out` provides an output value and `in` provides a read-only reference.

```kern
fn fill(value: out i64) { value = 42 }

fn main() {
    fill(out var result)
    print(result)
}
```

Reference lifetimes and const access are checked by the binder. See [refs.kern](../../tests/HelloWorld/refs.kern) and [constness.kern](../../tests/HelloWorld/constness.kern) for additional examples.
