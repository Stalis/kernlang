# Language Tour

This tour introduces Kern's implemented features progressively. Every example is drawn from [`tests/HelloWorld/`](../../tests/HelloWorld/) (verbatim or lightly trimmed for brevity) and matches compiler version **`0.1.5`** (commit `935e98a`, target **`net8.0`**).

For formal rules, see the [Language Reference](../README.md#language-reference). For unimplemented features and verified quirks, see [Limitations and Quirks](../reference/limitations-and-quirks.md).

## Variables, Literals, and Arithmetic

Use `var` to declare local variables. Types may be annotated explicitly (`name: type`) or inferred from the initializer. Unannotated integer literals default to `i64`; floating-point literals default to `f64`.

From [`tests/HelloWorld/variables.kern`](../../tests/HelloWorld/variables.kern):

```kern
fn main() {
    var n: i64 = 2 + 3 * 4
    print(n)
    n = (n - 2) / 3 % 3
    print(n)
    print(20 - 5 - 3)
    print(-n * +2)
    print(-9223372036854775808)
    var message: string = "from local"
    print(message)
    var ch = '!'
    print(ch)
    report()
    print(1 + (2 + (3 + (4 + (5 + (6 + (7 + (8 + (9 + 10)))))))))
}

fn report() {
    var n: f64 = 2.5
    n = n * 2.0
    print(n)
}
```

Output: `14`, `1`, `12`, `-2`, `-9223372036854775808`, `from local`, `!`, `5`, `55`.

Integer arithmetic is **checked** at runtime (overflow throws `OverflowException`). Semicolons are optional between statements on separate lines and required only to separate multiple statements on one line.

## Numeric Types, Casts, and Enums

Kern exposes fixed-width signed and unsigned integers (`i8`–`i64`, `u8`–`u64`), floats (`f32`, `f64`), and `Int32`-backed `enum` types. There is **no implicit numeric widening** and no mixed-type arithmetic: convert explicitly with `as`.

From [`tests/HelloWorld/numbers.kern`](../../tests/HelloWorld/numbers.kern):

```kern
enum Status { Idle = 0, Running = 5 }

fn main() {
    var a: i8 = -128
    var b: u8 = 255
    var c: i16 = -32768
    var d: u16 = 65535
    var e: i32 = 42
    var f: u32 = 4294967295
    var g: i64 = -9223372036854775808
    var h: u64 = 18446744073709551615
    var s: f32 = 1.5
    var dbl: f64 = 2.25

    var widened: i64 = e as i64
    var narrowed: i8 = e as i8
    var uval: u8 = 10
    var urem: u8 = (25 as u8) % uval
    print(widened)
    print(narrowed)
    print(urem)
    print((10 as u32) > (2 as u32))
    print((s as f64) + dbl == 3.75)

    var st = Status.Running
    var code: i32 = st as i32
    var back: Status = code as Status
    print(code)
    print(back == Status.Running)
}
```

Output (abbreviated to the conversion and enum lines): `42`, `42`, `5`, `True`, `True`, `5`, `True`.

For full primitive mappings (including `bool`, `char`, `string`, and `object`), see [Types](../reference/types.md).

## Operators and Short-Circuit Logic

Boolean operators (`!`, `&&`, `||`) short-circuit as expected. Comparisons follow standard value/ordinal semantics, including IEEE-754 `NaN` behavior.

From [`tests/HelloWorld/operators.kern`](../../tests/HelloWorld/operators.kern):

```kern
fn main() {
    var ok: bool = !false && 2 + 3 * 4 == 14 || false
    print(ok)
    print(" Kern ".Trim() == "Kern")
    print("Kern" == "kern")
    print("Kern" != "kern")

    print(trace("left", false) && trace("skipped-and", true))
    print(true || trace("skipped-or", false))
    print(true && trace("and", true))
    print(false || trace("or", true))

    var nan = 0.0 / 0.0
    print(nan <= 0.0)
    print(nan >= 0.0)
    print(nan != nan)
}

fn trace(label: string, value: Boolean): bool {
    print(label)
    return value
}
```

Note that `trace("skipped-and", true)` and `trace("skipped-or", false)` never execute, and `nan != nan` evaluates to `True`.

> **Limitation:** Bitwise operators (`&`, `|`, `^`, `~`) are recognized by the lexer but are not parsed in v0.1.5; shift operators (`<<`, `>>`) are neither tokenized as shift operators nor parsed. See [Expressions and Operators](../reference/expressions-and-operators.md).

## Control Flow

Kern supports `if` / `else if` / `else`, `while`, `break`, `continue`, lexical block scoping, and `return`.

From [`tests/HelloWorld/control-flow.kern`](../../tests/HelloWorld/control-flow.kern):

```kern
fn main() {
    print(factorial(5))
    print(factorial(0))
    classify(-1)
    classify(0)
    classify(1)
    while false { print("unreachable at runtime") }

    var row = 0
    while row < 3 {
        row = row + 1
        if row == 3 { break }
        var col = 0
        while true {
            col = col + 1
            if col == 1 { continue }
            print(row * 10 + col)
            break
        }
    }

    { var local = 7; print(local) }
    { var local = 8; print(local) }
    print(fromLoop())
}

fn factorial(n: i64): i64 {
    if n <= 1 { return 1 }
    else { return n * factorial(n - 1) }
}

fn classify(n: i64) {
    if n < 0 { print("negative") }
    else if n == 0 { print("zero") }
    else { print("positive") }
}

fn fromLoop(): i64 {
    while true { return 9 }
}
```

Output (omitting the extra `while count < 4` loop in the full file): `120`, `1`, `negative`, `zero`, `positive`, `12`, `22`, `7`, `8`, `9`.

> **Limitation:** `for`, `foreach`, `switch`/`match`, and `try`/`catch`/`throw` are not implemented in v0.1.5.

## Functions and Evaluation Order

Functions omit the return type for `void`. Arguments are evaluated left to right, and non-`void` return values may be discarded. CLR type names (`Int32`, `System.String`) can be used interchangeably with Kern aliases (`i32`, `string`).

From [`tests/HelloWorld/functions.kern`](../../tests/HelloWorld/functions.kern):

```kern
fn main() {
    print(combine(trace("left", 4), trace("right", 3)))
    trace("discarded", 0)
    print(hex(42))
    print(answer().value)
    log(identity(answer()).value)
}

fn combine(a: Int32, b: Int32): Int32 {
    return a * 10 + b
}

fn trace(label: string, value: Int32): Int32 {
    print(label)
    return value
}

fn hex(value: Int32): System.String {
    return value.ToString("X")
}

fn answer(): Box {
    return new Box(42)
}

fn identity(box: Box): Box {
    return box
}

fn log(value: Int32) {
    print(value)
    return
}

class Box {
    public value: Int32
    init(value: Int32) { self.value = value }
}
```

Output: `left`, `right`, `43`, `discarded`, `2A`, `42`, `42`.

## Overloads and Extension Methods

Free functions and methods can be overloaded by parameter types. Extension methods use the syntax `fn (self: T) name(...)` and can extend both Kern types and CLR types such as `string`. Instance methods take precedence over extension methods with the same signature.

From [`tests/HelloWorld/overloads.kern`](../../tests/HelloWorld/overloads.kern):

```kern
fn describe(x: i32): string { return "i32" }
fn describe(x: string): string { return "string" }
fn describe(x: i64): string { return "i64" }

class Printer {
    public fn show(): string { return "instance" }
    public fn tag(x: i32): string { return "int" }
    public fn tag(x: string): string { return "str" }
}

fn (self: Printer) show(): string { return "extension" }
fn (self: string) shout(): string { return self.ToUpperInvariant() }
fn (self: string) repeatTwice(): string { return System.String.Concat(self, self) }

fn main() {
    var a: i32 = 1
    var b: i64 = 2
    print(describe(a))
    print(describe(b))
    print(describe("hi"))

    var p = new Printer()
    print(p.show())
    print(p.tag(a))
    print(p.tag("x"))

    print("kern".shout())
    print("ab".repeatTwice())
}
```

Output: `i32`, `i64`, `string`, `instance`, `int`, `str`, `KERN`, `abab`.

## Classes, Constructors, and Visibility

Classes are reference types with single inheritance. Constructors are named `init(...)` and chain to base constructors with `: base(...)`. Fields and methods default to **private** visibility unless marked `public` or `protected`. Uninitialized fields start at their CLR default value (`0`, `false`, `null`).

From [`tests/HelloWorld/constructors.kern`](../../tests/HelloWorld/constructors.kern):

```kern
class Caption: Base {
    public rendering: String
    init(prefix: String, count: Int32, tag: Badge): base(prefix.Trim(), count + 1) {
        self.rendering = String.Concat(self.name, ":", count.ToString("X"), tag.text)
    }
}

class Base {
    protected name: String
    public count: Int32
    init(name: String, count: Int32) {
        self.name = name
        self.count = count
        print("base")
    }
}

class Badge {
    public text: String
    init(text: String) {
        self.text = text
    }
}

fn main() {
    var caption = new Caption(" kern ", 2 * 3, new Badge("!"))
    print(caption.rendering)
    print(caption.count)
}
```

Output: `base`, `kern:6!`, `7`.

A class without an explicit `init` gets a default parameterless constructor (for example `class Empty {}` in [`tests/HelloWorld/classes.kern`](../../tests/HelloWorld/classes.kern)). See also [`tests/HelloWorld/fields.kern`](../../tests/HelloWorld/fields.kern), [`tests/HelloWorld/methods.kern`](../../tests/HelloWorld/methods.kern), and [`tests/HelloWorld/protected.kern`](../../tests/HelloWorld/protected.kern).

## Virtual Methods and Interfaces

Use `virtual` and `override` for polymorphic dispatch. Declaring a method with the same name without `override` hides the base method, and declaring `virtual` without `override` starts a new virtual slot.

From [`tests/HelloWorld/virtual-methods.kern`](../../tests/HelloWorld/virtual-methods.kern):

```kern
interface Reader { fn read(offset: i64): i64; }

class Leaf: Middle {
    public override fn read(offset: i64): i64 { return offset + 30 }
    protected override fn hook(): i64 { return 90 }
}
class Base: Reader {
    public virtual fn read(offset: i64): i64 { return offset + 10 }
    protected virtual fn hook(): i64 { return 70 }
    public fn runHook(): i64 { return self.hook() }
}
class Middle: Base {
    public override fn read(offset: i64): i64 { return offset + 20 }
}
class Hidden: Middle {
    public fn read(offset: i64): i64 { return offset + 40 }
}
class NewSlot: Middle {
    public virtual fn read(offset: i64): i64 { return offset + 50 }
}
class NewSlotLeaf: NewSlot {
    public override fn read(offset: i64): i64 { return offset + 60 }
}

fn main() {
    var root: Base = new Leaf()
    print(root.read(1))
    var contract: Reader = root
    print(contract.read(2))
    print(root.runHook())

    var hidden = new Hidden()
    print(hidden.read(3))
    root = hidden
    print(root.read(4))

    var slot: NewSlot = new NewSlotLeaf()
    print(slot.read(5))
    root = slot
    print(root.read(6))
    contract = slot
    print(contract.read(7))
}
```

Output: `31`, `32`, `90`, `43`, `24`, `65`, `26`, `27`.

Notice the dispatch distinction: `hidden.read(3)` calls `Hidden.read` (`43`), while calling through `root: Base` dispatches to `Middle.read` (`24`). Likewise, `slot` starts a new slot (`65` via `NewSlot`), leaving `Base` and `Reader` bound to `Middle.read` (`26`, `27`).

Both classes and structs can implement multiple interfaces (from [`tests/HelloWorld/interfaces.kern`](../../tests/HelloWorld/interfaces.kern)):

```kern
interface Read { fn get(): i64; }
interface Add { fn add(delta: i64): i64; }
interface Marker {}

class Base {
    public fn get(): i64 { return 2 }
}
class Named: Base, Add, Read, Marker {
    public fn add(delta: i64): i64 { return delta + 10 }
}

struct Count: Read, Add {
    public value: i64
    init(value: i64) { self.value = value }
    public fn get(): i64 { return self.value }
    public fn add(delta: i64): i64 {
        self.value = self.value + delta
        return self.value
    }
}
```

Converting a `struct` to an interface boxes a copy of its value, so mutations through the interface reference do not affect the original local variable.

## Value Types (`struct` and `enum`)

Structs are copied by value on assignment and when passed to functions. Mutating a field on a struct inside a class field or array element mutates the storage directly, whereas mutating a copy leaves the original untouched.

From [`tests/HelloWorld/value-types.kern`](../../tests/HelloWorld/value-types.kern):

```kern
struct Wrapper {
    public point: Point
    public state: State
}

class Holder {
    public wrapper: Wrapper
}

struct Point {
    public x: i64
    init(value: i64) { self.x = value }
    public fn bump(delta: i64): i64 {
        self.x = self.x + delta
        return self.x
    }
    public fn copy(): Point { return self }
}

enum State { Initial, Started = 10, Ready, ReadyAlias = 11, Failed = -1 }

fn main() {
    var original = new Point(3)
    var copy = original
    copy.x = 9
    print(original.x)
    print(copy.bump(2))
    print(copy.x)
    print(change(copy))
    print(copy.x)
    print(original.copy().bump(20))
    print(original.x)

    var holder = new Holder()
    holder.wrapper.point.x = 30
    print(holder.wrapper.point.bump(2))
    print(holder.wrapper.point.x)
    var wrapped = holder.wrapper
    wrapped.point.x = 51
    print(holder.wrapper.point.x)
    print(wrapped.point.x)
    print(holder.wrapper.state == State.Initial)
    holder.wrapper.state = getState(State.Ready)
    print(holder.wrapper.state == State.ReadyAlias)
    print(holder.wrapper.state != State.Failed)
}

fn change(point: Point): i64 { return point.bump(1) }
fn getState(state: State): State { return state }
```

Output: `3`, `11`, `11`, `12`, `11`, `23`, `3`, `32`, `32`, `32`, `51`, `True`, `True`, `True`.

## Arrays

Kern supports single-dimensional zero-based arrays (`T[]`) and jagged arrays (`T[][]`). Arrays are reference types with a `.Length` property. Struct elements can be mutated in place through an array index.

From [`tests/HelloWorld/arrays.kern`](../../tests/HelloWorld/arrays.kern):

```kern
struct Point {
    public x: i64
    public fn bump() { self.x = self.x + 1 }
}

fn main() {
    var size = 2
    var values: i64[] = new i64[size + 1]
    print(values.Length)
    values[trace("index", 0)] = trace("value", 42)
    print(values[0])

    var alias = setFirst(values)
    print(alias[0])
    print(values[0])

    var points = new Point[1]
    points[0].x = 5
    points[0].bump()
    print(points[0].x)

    var rows = new i64[2][]
    rows[0] = values
    print(rows[0].Length)
    print(rows[0][0])
}

fn setFirst(items: i64[]): i64[] {
    items[0] = 7
    return items
}

fn trace(label: string, value: i64): i64 {
    print(label)
    return value
}
```

Output: `3`, `index`, `value`, `42`, `7`, `7`, `6`, `3`, `7`.

> **Limitation:** Multi-dimensional arrays (`T[,]`) are not supported. Use jagged arrays (`T[][]`).

## Generics and Constraints

Classes, structs, interfaces, and functions may declare generic type parameters. Kern supports `where T: class`, `where T: struct`, `where T: new` (or `new()`), and type constraints. Generic CLR types such as `System.Collections.Generic.List<Int32>` work directly.

From [`tests/HelloWorld/generics.kern`](../../tests/HelloWorld/generics.kern):

```kern
import System.Collections.Generic

class Box<T> {
    public value: T
    init(value: T) { self.value = value }
    public fn get(): T { return self.value }
}

struct Pair<T, U> {
    public first: T
    public second: U
    init(first: T, second: U) {
        self.first = first
        self.second = second
    }
}

interface IProducer<T> {
    fn produce(): T;
}

class IntProducer: IProducer<i32> {
    public fn produce(): i32 { return 77 }
}

class RefBox<T> where T: class {
    public item: T
    init(item: T) { self.item = item }
}

class ValBox<T> where T: struct {
    public item: T
    init(item: T) { self.item = item }
}

class Creator<T> where T: new {
    public item: T
    init() { self.item = new T() }
}

class Defaultable {
    public value: i32
    init() { self.value = 55 }
}

fn identity<T>(value: T): T { return value }

fn main() {
    var list = new List<Int32>()
    list.Add(10)
    list.Add(20)
    list.Add(12)
    print(list.Count)
    print(list[0] + list[1] + list[2])

    var box = new Box<i32>(42)
    print(box.get())
    var pair = new Pair<i32, string>(7, "ok")
    print(pair.first)
    print(pair.second)

    var prod: IProducer<i32> = new IntProducer()
    print(prod.produce())

    print(identity<i32>(9))
    print(identity("hi"))

    var rbox = new RefBox<string>("ref")
    var vbox = new ValBox<i32>(11)
    var creator = new Creator<Defaultable>()
    print(rbox.item)
    print(vbox.item)
    print(creator.item.value)
}
```

Output: `3`, `42`, `7`, `ok`, `77`, `9`, `hi`, `ref`, `11`, `55`.

Generic variance (`in`/`out`) is not supported. See [Limitations and Quirks](../reference/limitations-and-quirks.md) for known constraint-checking edge cases.

## Nullability and Flow Narrowing

Reference types are non-nullable by default; append `?` to allow `null` (for example `string?`). On value types, `T?` maps to `System.Nullable<T>`. Checking `x != null` or `x == null` narrows the type on the corresponding branch.

From [`tests/HelloWorld/nullability.kern`](../../tests/HelloWorld/nullability.kern):

```kern
fn describe(text: string?): string {
    if text != null {
        return text
    }
    return "empty"
}

fn lengthOrZero(text: string?): i32 {
    if text == null {
        return 0
    }
    return text.Length
}

fn main() {
    var s: string? = null
    print(describe(s))
    print(lengthOrZero(s))

    s = "Kern"
    print(s != null && s.Length == 4)
    var forced: string = s as string
    print(forced.Length)

    var n: i32? = null
    print(n.HasValue)
    print(n.GetValueOrDefault())
    print(n.GetValueOrDefault(99))
    n = 7
    print(n.HasValue)
    print(n.Value)
    if n != null {
        var unwrapped: i32 = n
        print(unwrapped)
    }

    var boxed: object = 123 as i32
    var unboxed: i32 = boxed as i32
    print(unboxed)
}
```

Output: `empty`, `0`, `True`, `4`, `False`, `0`, `99`, `True`, `7`, `7`, `123`.

Use `as` for explicit downcasts, unboxing, and unwrapping nullable references (checked at runtime).

## `defer`

`defer { ... }` registers a block to run when its enclosing block or loop iteration exits—whether normally, via `break`/`continue`, or via `return`. Multiple defers in the same scope execute in **LIFO** order. They lower to CLR `try`/`finally`.

From [`tests/HelloWorld/defer.kern`](../../tests/HelloWorld/defer.kern):

```kern
fn main() {
    if false { defer { print("never registered") } }
    {
        var message = "original"
        defer { print(message) }
        defer { print("inner") }
        message = "changed"
    }
    print(snapshot())

    var i = 0
    while i < 4 {
        i = i + 1
        defer { print(i) }
        if i == 1 { print("tick"); continue }
        if i == 2 { break }
    }

    {
        defer {
            defer { print("done") }
            while true { print(4); break }
        }
    }
}

fn snapshot(): i64 {
    var value = 10
    defer { value = 90; print("returned") }
    return value
}
```

Output: `inner`, `changed`, `returned`, `10`, `tick`, `1`, `2`, `4`, `done`.

Two important details shown above:

- Deferred blocks observe the **current** value of locals when they run (`"changed"`, not `"original"`).
- A `return` expression is evaluated **before** deferred blocks execute (`snapshot()` returns `10`, even though `defer` sets `value = 90`).

## Function Types and Delegates

Function types use `(T1, T2) -> R` (or `() -> void`) and lower directly to `System.Func<...>` / `System.Action<...>`. Free functions and bound instance methods convert directly to matching function types or CLR delegates.

From [`tests/HelloWorld/delegates.kern`](../../tests/HelloWorld/delegates.kern):

```kern
fn doubleValue(x: i32): i32 { return x * 2 }

class Multiplier {
    public factor: i32
    init(factor: i32) { self.factor = factor }
    public fn scale(x: i32): i32 { return self.factor * x }
}

fn apply(op: (i32) -> i32, value: i32): i32 {
    return op(value)
}

fn notify() {
    print("notified")
}

fn runAction(act: () -> void) {
    act()
}

fn main() {
    var f: (i32) -> i32 = doubleValue
    print(f(21))
    print(apply(doubleValue, 5))

    var m = new Multiplier(3)
    var g: System.Func<Int32, Int32> = m.scale
    print(g(14))
    print(apply(m.scale, 4))

    var a: () -> void = notify
    runAction(a)
}
```

Output: `42`, `10`, `42`, `12`, `notified`.

> **Limitation:** Lambdas / anonymous functions are not implemented in v0.1.5.

## References (`ref`) and `ref struct`

Kern supports `ref` parameters, `ref` locals, `ref` return values (such as references to array elements or class fields), and stack-only `ref struct` types (emitted with `IsByRefLikeAttribute`). The binder tracks `Local` vs `Caller` reference lifetimes to prevent escaping references to local variables.

From [`tests/HelloWorld/refs.kern`](../../tests/HelloWorld/refs.kern):

```kern
fn swap(a: ref i32, b: ref i32) {
    var tmp: i32 = a
    a = b
    b = tmp
}

fn firstElement(items: i32[]): ref i32 {
    return ref items[0]
}

class Holder {
    public count: i32
    init(count: i32) { self.count = count }
}

fn countRef(h: Holder): ref i32 {
    return ref h.count
}

ref struct Cursor {
    public pos: i32
    init(pos: i32) { self.pos = pos }
    public fn next(): i32 {
        self.pos = self.pos + 1
        return self.pos
    }
}

fn main() {
    var x: i32 = 10
    var y: i32 = 20
    swap(ref x, ref y)
    print(x)
    print(y)

    var r: ref i32 = ref x
    r = 99
    print(x)

    var arr = new i32[2]
    arr[0] = 5
    var elemRef: ref i32 = firstElement(arr)
    elemRef = 42
    print(arr[0])

    var h = new Holder(1)
    var hRef: ref i32 = countRef(h)
    hRef = 77
    print(h.count)

    var c = new Cursor(0)
    print(c.next())
    print(c.next())
}
```

Output: `20`, `10`, `99`, `42`, `77`, `1`, `2`.

## Constness (`const`)

Mark methods `const fn` and parameters `const T` to prevent mutating the receiver or parameter state through that binding. Local variables and freshly allocated objects created inside a `const fn` remain mutable.

From [`tests/HelloWorld/constness.kern`](../../tests/HelloWorld/constness.kern):

```kern
class Child {
    public value: i32
    init(value: i32) { self.value = value }
    public const fn read(): i32 { return self.value }
    public fn mutate(v: i32) { self.value = v }
}

class Parent {
    public child: Child
    init(v: i32) { self.child = new Child(v) }

    public const fn inspect(): i32 {
        var local: i32 = 0
        local = local + 1
        var temp = new Child(10)
        temp.value = 20
        return self.child.read() + local + temp.value
    }
}

struct Counter {
    public n: i32
    init(n: i32) { self.n = n }
    public const fn get(): i32 { return self.n }
}

fn readOnly(p: const Parent): i32 {
    return p.inspect()
}

fn main() {
    var p = new Parent(21)
    print(readOnly(p))
    var c = new Counter(5)
    print(c.get())
    p.child.mutate(42)
    print(p.child.read())
}
```

Output: `42`, `5`, `42`.

## What Is Not in v0.1.5 Yet

To avoid surprises, note the main features **not** currently implemented:

- `comptime` (reserved keyword in lexer, not parsed).
- Bitwise and shift operators (`&`, `|`, `^`, `~`, `<<`, `>>`).
- `for`, `foreach`, `switch`/`match`, `try`/`catch`/`throw`.
- Lambdas / closures.
- User-defined properties, events, indexers, or operator overloads.
- Static fields or methods on Kern classes/structs (use top-level functions in a `module` instead).
- Multi-dimensional arrays, generic variance, and PDB debug symbols.

See [Limitations and Quirks](../reference/limitations-and-quirks.md) for the complete list.

## Next Steps

- [CLR Interop Guide](clr-interop.md) — Use .NET libraries, `ProjectReference`, `PackageReference`, and export Kern APIs to C# and F#.
- [Declarations and Modules](../reference/declarations-and-modules.md) — Learn how `module` and `import [as]` organize multi-file programs.
- [Semantics and Interop](../reference/semantics-and-interop.md) — Deep dive into overload scoring, `const` rules, `ref` lifetimes, and nullability metadata.
