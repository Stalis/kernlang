# Grammar

This document gives the complete EBNF grammar implemented by [`KernParser`](../../src/Kern.Compiler/KernParser.cs) and [`Parser`](../../src/Kern.Compiler/Parser.cs) (commit `935e98a`, version `0.1.5`).

---

## 1. Notation

* `=` defines a production.
* `|` separates alternatives.
* `[ ... ]` denotes zero or one occurrence (optional).
* `{ ... }` denotes zero or more occurrences (repetition).
* `( ... )` groups elements.
* `"..."` denotes an exact literal token text (keyword, operator, punctuation, or contextual identifier).
* `IDENTIFIER`, `NUMBER`, `STRING`, `CHAR` correspond to `TokenKind.Identifier`, `LiteralNumber`, `LiteralString`, and `LiteralChar`.
* `Whitespace` and `Comment` tokens are skipped between all grammar symbols by `Parser.Peek()`.

---

## 2. Compilation Units and Top-Level Declarations

```ebnf
CompilationUnit = [ ModuleDecl ] { ImportDecl } { TopLevelDecl } EOF ;

ModuleDecl      = "module" QualifiedName [ ";" ] ;
ImportDecl      = "import" QualifiedName [ "as" IDENTIFIER ] [ ";" ] ;

TopLevelDecl    = ClassDecl
                | StructDecl
                | RefStructDecl
                | EnumDecl
                | InterfaceDecl
                | FunctionDecl ;

QualifiedName   = IDENTIFIER { "." IDENTIFIER } ;
```

Ordering constraints enforced by `KernParser.Parse()`:

* `module` must appear **first** and **at most once**.
* `import` must appear **before** any type or function declaration.
* Trailing `;` after `module` and `import` is optional.

### 2.1 Functions and Extension Methods

```ebnf
FunctionDecl    = [ "const" ] "fn" [ Receiver ] IDENTIFIER
                  [ TypeParams ] ParameterList [ ":" Type ] { WhereClause } Block ;

Receiver        = "(" ( "self" | IDENTIFIER ) ":" Type ")" ;
ParameterList   = "(" [ Parameter { "," Parameter } ] ")" ;
Parameter       = IDENTIFIER ":" Type ;
```

### 2.2 Classes, Structs, and `ref struct`

```ebnf
ClassDecl       = "class" AggregateTail ;
StructDecl      = "struct" AggregateTail ;
RefStructDecl   = "ref" "struct" AggregateTail ;

AggregateTail   = IDENTIFIER [ TypeParams ] [ ":" Type { "," Type } ]
                  { WhereClause } "{" { AggregateMember } "}" ;

AggregateMember = Visibility ( MethodMember | FieldMember )
                | ConstructorMember ;

Visibility      = [ "public" | "protected" ] ;
MethodMember    = [ "virtual" | "override" ] [ "const" ] "fn" IDENTIFIER
                  [ TypeParams ] ParameterList [ ":" Type ] { WhereClause } Block ;
FieldMember     = IDENTIFIER ":" Type [ ";" ] ;
ConstructorMember = "init" ParameterList [ BaseInit ] Block ;
BaseInit        = ":" "base" ArgumentList ;
```

Notice:

* The parser enforces the order: `visibility` (`public` | `protected`), then `dispatch` (`virtual` | `override`), then `const`, then `fn`.
* If `virtual`, `override`, or `const` appears, `fn` **must** follow.
* See [`public init()` / `protected init()` quirk](#61-visibility-modifiers-on-init) below for the exact branch order in `ParseAggregate()`.

### 2.3 Interfaces

```ebnf
InterfaceDecl   = "interface" IDENTIFIER [ TypeParams ] { WhereClause }
                  "{" { InterfaceMethod } "}" ;

InterfaceMethod = [ "const" ] "fn" IDENTIFIER [ TypeParams ] ParameterList
                  [ ":" Type ] { WhereClause } ";" ;
```

The trailing `;` on each interface method is **mandatory** (`Expect(TokenKind.Semicolon, ";")`). Visibility modifiers (`public`/`protected`) and `virtual`/`override` are not accepted inside interfaces.

### 2.4 Enums

```ebnf
EnumDecl        = "enum" IDENTIFIER "{" [ EnumMember { "," EnumMember } [ "," ] ] "}" ;
EnumMember      = IDENTIFIER [ "=" [ "-" ] NUMBER ] ;
```

`ParseEnum()` accepts any `LiteralNumber` token syntactically; non-integer or out-of-`Int32` values are rejected during binding (see [Declarations and Modules](declarations-and-modules.md#6-enums)).

### 2.5 Generic Parameters and `where` Constraints

```ebnf
TypeParams      = "<" IDENTIFIER { "," IDENTIFIER } ">" ;
TypeArgs        = "<" Type { "," Type } ">" ;

WhereClause     = "where" IDENTIFIER ":" ConstraintItem { "," ConstraintItem } ;
ConstraintItem  = "class"
                | "struct"
                | "new" [ "(" ")" ]
                | Type ;
```

Multiple `where` clauses are allowed on a single declaration. Both `new` and `new()` are accepted syntactically.

---

## 3. Types

```ebnf
Type            = [ "ref" ] [ "const" ] ( FunctionType | NamedType ) ;

FunctionType    = "(" [ Type { "," Type } ] ")" "->" ( "void" | Type ) [ "?" ] ;

NamedType       = QualifiedName [ TypeArgs ] [ "?" ] { "[" "]" [ "?" ] } ;
```

Modifier order and parser rules:

* `ref` **must** precede `const` (`ref const T` is valid; `const ref T` is a syntax error).
* In `FunctionType`, `"void"` is matched as contextual identifier `TokenKind.Identifier` with text `"void"`.
* There is **no** parenthesized type syntax `(T)`; `(` always begins a `FunctionType` and requires `->`.
* See [Function-type `?` greediness](#63-function-type-return--greediness) and [Nested nullable arrays](#64-nested-nullable-array-modifiers) below.

---

## 4. Statements

```ebnf
Block           = "{" { Statement [ ";" ] } "}" ;

Statement       = Block
                | IfStmt
                | WhileStmt
                | BreakStmt
                | ContinueStmt
                | DeferStmt
                | ReturnStmt
                | VarStmt
                | ExprOrAssignStmt ;

IfStmt          = "if" Expr Block [ "else" ( IfStmt | Block ) ] ;
WhileStmt       = "while" Expr Block ;
BreakStmt       = "break" ;
ContinueStmt    = "continue" ;
DeferStmt       = "defer" Block ;
ReturnStmt      = "return" [ Expr ] ; (* see §6.2 for exact stop condition *)
VarStmt         = "var" IDENTIFIER [ ":" Type ] "=" Expr ;

ExprOrAssignStmt = CallOrNewTarget                  (* must end as InvocationSyntax *)
                 | AssignTarget "=" Expr ;
```

In `ExprOrAssignStmt`, `KernParser.ParseStatement()` parses:

1. `target = "new" NewTail` or `target = NamedExpr` (starting with `self` or `IDENTIFIER`), followed by `Postfix`.
2. If the resulting AST node is an `InvocationSyntax` (`CallSyntax`, `NewSyntax`, `MemberCallSyntax`, or `InvokeSyntax`), it forms a `CallStatementSyntax`.
3. Otherwise, the parser **requires** `"="` followed by `Expr` to form an `AssignmentSyntax` (semantic validation further restricts valid assignment targets; see [Statements and Control Flow](statements-and-control-flow.md)).

Bare non-call expressions (such as `x + 1` or `123`) and parenthesized call targets (such as `(f)()`) are **not** valid statement starts.

---

## 5. Expressions

Expressions are parsed by precedence climbing in `KernParser.ParseExpression()` (`minimumPrecedence = 1`):

| Precedence | Operators / Forms | Associativity | Notes |
| --- | --- | --- | --- |
| 7 | `ref Expr`, `+ Expr`, `- Expr`, `! Expr` | Right (prefix) | Operand parsed at precedence 7 |
| 7 | `Expr as Type` | Left (postfix-like) | Followed immediately by `Postfix` |
| 6 | `*`, `/`, `%` | Left | |
| 5 | `+`, `-` | Left | |
| 4 | `<`, `<=`, `>`, `>=` | Left | |
| 3 | `==`, `!=` | Left | |
| 2 | `&&` | Left | |
| 1 | `\|\|` | Left | |

```ebnf
Expr            = OrExpr ;
OrExpr          = AndExpr { "||" AndExpr } ;
AndExpr         = EqExpr { "&&" EqExpr } ;
EqExpr          = RelExpr { ( "==" | "!=" ) RelExpr } ;
RelExpr         = AddExpr { ( "<" | "<=" | ">" | ">=" ) AddExpr } ;
AddExpr         = MulExpr { ( "+" | "-" ) MulExpr } ;
MulExpr         = UnaryOrCast { ( "*" | "/" | "%" ) UnaryOrCast } ;

UnaryOrCast     = ( "ref" | "+" | "-" | "!" ) UnaryOrCast
                | Primary { Postfix } { "as" Type { Postfix } } ;

Primary         = "(" Expr ")"
                | "new" NewExpr
                | ( "self" | IDENTIFIER ) NamedExprTail
                | NUMBER | STRING | CHAR | "true" | "false" | "null" ;

NamedExprTail   = { "." IDENTIFIER } [ TypeArgsForExpr ] [ ArgumentList ] ;
NewExpr         = QualifiedName [ TypeArgs ] ( ArgumentList | "[" Expr "]" { "[" "]" } ) ;

Postfix         = "." IDENTIFIER [ TypeArgsForExpr ] [ ArgumentList ]
                | "[" Expr "]"
                | ArgumentList ;

ArgumentList    = "(" [ Expr { "," Expr } ] ")" ;
```

### 5.1 Disambiguating `<` (Generic Arguments vs. Less-Than)

`KernParser.TryParseExpressionTypeArguments()` uses parser backtracking (`Mark()` / `Rewind()` / `Commit()`):

* When `<` follows an identifier/qualified name in expression position (or member access), the parser speculatively tries to parse `TypeArgs`.
* The speculative parse is **committed only** if the closing `>` is immediately followed by `(` or `.`.
* Otherwise, the parser rewinds and treats `<` as the binary less-than operator.

> **Implication:** Explicit `<T>` arguments in expression position only commit when immediately followed by `(` or `.`, so neither `var f: () -> i32 = identity<i32>` nor `var g: () -> i32 = obj.Method<i32>` parses as a `GenericNameSyntax` for delegate conversion; the parser rewinds and treats `<` as less-than. See [`LQ-Q14`](limitations-and-quirks.md#lq-q14-expression-position-t-arguments-require-trailing--or-).

### 5.2 `new` Array Syntax

In `NewExpr`:

* Only the **first** bracket pair accepts a length expression: `new i32[n][]`.
* Subsequent `[]` pairs must be empty.
* If a subsequent `[` is **not** immediately followed by `]`, `ParseNew()` stops array creation and parses `[Expr]` as an **indexing** expression on the newly created array: `new i32[n][0]` parses as `(new i32[n])[0]`.
* Nullable element types cannot be written inside `new` (e.g., `new string?[n]` is a syntax error because `ParseNew()` parses `QualifiedName` and optional `TypeArgs`, not `?`).

---

## 6. Documented Syntax Quirks

### 6.1 Visibility Modifiers on `init`

In `KernParser.ParseAggregate()`:

```csharp
else if (visibility != MemberVisibility.Private || Peek() is { Kind: TokenKind.Identifier })
{
    var field = Expect(TokenKind.Identifier);
    ...
}
else if (TryRead(TokenKind.Keyword, "init"))
{
    constructors.Add(ParseConstructor());
}
```

Because `visibility != MemberVisibility.Private` enters the field branch unconditionally, `public init()` and `protected init()` fail to parse with `Expected Identifier, found 'init'.` Constructors **must** be written simply as `init(...) { ... }` with no visibility keyword; the binder always assigns them `MemberVisibility.Public`.

### 6.2 `return` Without Automatic Semicolon Insertion

In `KernParser.ParseStatement()`:

```csharp
var value = IsEnd || Peek() is { Kind: TokenKind.Semicolon or TokenKind.RightBrace }
    ? null
    : ParseExpression();
```

Because newlines are discarded whitespace, a bare `return` followed on the next line by a statement starting with an identifier or `new` (without `;` or `}`) consumes that next line as the return expression:

```kern
fn example() {
    return
    print(1)   // parsed as: return print(1)
}
```

Always terminate a bare `return` with `;` unless it is immediately followed by `}`.

### 6.3 Function-Type Return `?` Greediness

In `ParseType()`:

```csharp
TypeSyntax? retType = null;
if (!TryRead(TokenKind.Identifier, "void"))
    retType = ParseType();
var fnNullable = TryRead(TokenKind.Question);
```

* For `() -> i32?`, the recursive call `ParseType()` consumes `?`, so it parses as a **non-nullable** function returning `i32?`.
* For `() -> void?`, `"void"` is consumed before `fnNullable`, so it parses as a **nullable** function returning `void`.
* There is **no** syntax to write a nullable function type with a non-`void` return value (such as `(() -> i32)?`) directly in Kern source. See [Limitations and Quirks](limitations-and-quirks.md).

### 6.4 Nested Nullable Array Modifiers

In `ParseType()`, the loop over `[]` repeatedly overwrites the single `arrayNullable` boolean:

```csharp
while (Peek() is { Kind: TokenKind.LeftBracket })
{
    ...
    arrayNullable = TryRead(TokenKind.Question);
}
```

`TypeSyntax` and `KernType` store only two nullability flags: `ElementIsNullable` (leaf element) and `IsNullable` (outermost array). Intermediate `?` modifiers in multi-dimensional jagged arrays such as `i32[]?[]` are **silently discarded**.

### 6.5 Semicolons and Trailing Commas

| Context | Semicolon `;` | Trailing comma `,` |
| --- | --- | --- |
| `module` / `import` | Optional | Not applicable |
| Aggregate fields | Optional | Not applicable |
| Statements inside `{ ... }` | Optional (except bare `return` before a non-`}` line) | Not applicable |
| Interface methods | **Required** | Not applicable |
| Top-level functions, types, methods, constructors | **Forbidden** | Not applicable |
| `enum` members | Not applicable | **Allowed** |
| Parameters, arguments, type params/args, base lists, `where` items, function-type params | Not applicable | **Forbidden** |

---

## 7. Parser Nesting Limits

`KernParser` enforces three hard-coded recursion limits to prevent stack overflow:

| Limit | Constant | Value | Location |
| --- | --- | --- | --- |
| Block nesting depth | `KernParser.MaxBlockDepth` | `256` | `ParseStatement` |
| Array nesting depth (`[]`) | `KernParser.MaxArrayDepth` | `32` | `ParseType`, `ParseNew` |
| Expression nesting depth | `ExpressionSyntax.MaxDepth` | `256` | `ParseExpression` |

---

## Related Documents

* [Lexical Structure](lexical-structure.md)
* [Types](types.md)
* [Declarations and Modules](declarations-and-modules.md)
* [Expressions and Operators](expressions-and-operators.md)
* [Statements and Control Flow](statements-and-control-flow.md)
* [Limitations and Quirks](limitations-and-quirks.md)
