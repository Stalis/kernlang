# Expressions and Operators

Expressions include literals, names, member and index access, calls, `new`, casts, tuples, lambdas, ranges, `is`, `match`, and `try`. `print` accepts one argument.

From lowest to highest, binary precedence is `||`, `&&`, `|`, `^`, `&`, equality, comparisons and `is`, ranges, shifts, addition/subtraction, and multiplication/division/remainder. Unary operators and `as` bind above binary operators. Use parentheses when combining unary `+`, `-`, `!`, or `ref` directly with `as`, for example `(-x) as i64` or `-(x as i64)`.

Integer `+`, `-`, `*`, and narrowing conversions are checked. Numeric operands normally require matching types. `&`, `|`, `^`, `~`, `<<`, and `>>` operate on integers; shift counts use `i32`. `&&` and `||` short-circuit. User-defined operators map to CLR `op_*` methods.

`a..b` excludes its upper bound, while `a..=b` includes it. The endpoints have matching integer types. A descending range is empty. `match` checks arms in order and supports constants, type patterns, guards, and `_`. It must be exhaustive. Unguarded `true` and `false` cover `bool`. All declared enum values cover an enum; an unmatched runtime enum value throws `InvalidOperationException`. Other open value sets require a wildcard.

Lambdas use `fn(x: i32) => x + 1` or a block body. Parameter types can come from a target delegate, including a contextual call argument. Without a target delegate, parameter types must be written explicitly. Referenced locals can be captured. The binder rejects captures of managed references and byref-like values. Method groups can carry explicit generic arguments, for example `var f: () -> i32 = identity<i32>`.

For examples of new syntax, see [phase2.kern](../../tests/HelloWorld/phase2.kern) and [phase3.kern](../../tests/HelloWorld/phase3.kern).
