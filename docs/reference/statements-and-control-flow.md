# Statements and Control Flow

Blocks contain local declarations, assignments, calls, control-flow statements, and nested blocks. Semicolons are optional in ordinary statement lists. Trailing commas are accepted in supported lists.

```kern
fn main() {
    var total = 0
    for value in 1..=3 {
        total += value
    }
    defer print("finished")
    print(total)
}
```

`var` declares a local variable. `const` prevents rebinding and supplies a const view. Assignments include `=`, `+=`, `-=`, `*=`, `/=`, `%=`, bitwise compound assignments, and shift assignments. Receivers and indexes of compound assignment targets are evaluated once.

Control flow includes `if`/`else`, `while`, `for item in source`, `break`, `continue`, and `return`. A return followed by a token on a later line has no value. `for` supports ranges, vectors, and CLR `IEnumerable<T>` or `IEnumerable`. The source is evaluated once. An enumerator implementing `IDisposable` is disposed when control leaves the loop.

`defer` accepts a statement or block and runs registered cleanup in last-in-first-out order when the enclosing scope exits. Control transfers out of an enclosing routine or loop are forbidden from inside a deferred body.

`try`, `catch`, `catch e: Type when condition`, `finally`, and `throw` support exception handling. Bare `throw` rethrows the active exception inside a catch. `try` can also produce a value from the final expression of its body and handlers. `finally` cannot return or jump to an enclosing loop. CLR filter and finally regions preserve cleanup on exceptions and transfers.

`match` may appear in a statement or value position. `if value is Type name` binds the pattern variable on the true path. See [expressions](expressions-and-operators.md) for exhaustiveness.
