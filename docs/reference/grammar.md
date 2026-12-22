# Grammar

This overview uses the syntax accepted by the current lexer and parser. The parser source in [KernParser.cs](../../src/Kern.Compiler/KernParser.cs), [KernParser.Declarations.cs](../../src/Kern.Compiler/KernParser.Declarations.cs), and [KernParser.ControlFlow.cs](../../src/Kern.Compiler/KernParser.ControlFlow.cs) defines the detailed grammar.

```text
file          = [module] {import} {declaration} ;
module        = "module" qualified-name [";"] ;
import        = "import" qualified-name ["as" identifier] [";"] ;
declaration   = {attribute} [visibility] {modifier}
                (function | class | struct | interface | enum) ;
function      = ["const"] "fn" [receiver] identifier [type-parameters]
                parameters [":" {attribute} type] {where-clause} body ;
constructor   = [visibility] type-name parameters [":" "base" arguments] body ;
static-ctor   = "static" type-name "(" ")" body ;
parameter     = {attribute} identifier ":" [out | in | params] type ["=" expression] ;
type          = [ref] [const] (qualified-name [type-arguments] | function-type | tuple-type)
                ["?"] {array-layer ["?"]} ;
array-layer   = "[" {","} "]" ;
```

Reference parameters can also use `name: ref T`. A method declaration starts with `fn`, including one whose name equals the enclosing type. An `extern fn` and an `abstract fn` have no body. Interface method semicolons are optional.

Statements include blocks, `var` and `const` declarations, tuple destructuring, assignments, calls, `if`/`else`, `while`, `for`/`in`, loop jumps, `return`, `defer`, `throw`, `try`, and `match`. Expressions include unary and binary operations, calls, members, allocation, array indexing, casts, tuples, lambdas, ranges, pattern tests, `match`, and `try`.

A property follows `name: Type` with an accessor block. An indexer begins with `self[parameters]: Type`. A return attribute is placed after the return colon and before the type. A trailing comma is accepted in supported parameter, argument, type, base, constraint, tuple, enum, and match-arm lists.
