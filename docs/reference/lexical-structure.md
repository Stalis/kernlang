# Lexical Structure

This document specifies how Kern source text is segmented into tokens by [`KernLexer`](../../src/Kern.Compiler/KernLexer.cs) and its base stream [`Lexer`](../../src/Kern.Compiler/Lexer.cs) (commit `935e98a`, version `0.1.5`).

---

## 1. Source Text and Positions

Kern source files are read as sequences of UTF-16 code units (`System.Char` via `StringReader`).

* **Positions** are represented by `SourcePosition(int Line, int Column)`, both **1-based**.
* **Offsets and columns** count **UTF-16 code units**, not Unicode scalar values or grapheme clusters.
* **Line terminators** recognized by `Lexer.ReadChar()` are:
  * `\r` (carriage return, U+000D)
  * `\n` (line feed, U+000A)
  * `\r\n` (CR+LF pair, treated as a **single** line terminator)
* Each line terminator increments `Line` by 1 and resets `Column` to 1.
* When compiled from files, [`FileTokenStream`](../../src/Kern.Compiler/SourceLocations.cs) wraps positions as `FilePosition(Line, Column, Path)` so diagnostics format as:
  ```text
  <path>(<line>,<column>): error KERN0001: <message>
  ```
  Without a file path, positions format as `<line>:<column>: `.

---

## 2. Token Kinds

The `TokenKind` enumeration in [`Lexer.cs`](../../src/Kern.Compiler/Lexer.cs) defines **22** token kinds:

| `TokenKind` | Description | Produced by |
| --- | --- | --- |
| `EOF` | End of input (empty `Text`) | `KernLexer.ReadToken` |
| `Whitespace` | Maximal run of `char.IsWhiteSpace` characters | Skipped by `Parser.Peek` |
| `Comment` | Line comment (`//...`) or closed block comment (`/*...*/`) | Skipped by `Parser.Peek` |
| `Identifier` | Non-keyword word | `ReadWord` |
| `Keyword` | One of the 31 reserved keywords | `ReadWord` |
| `LiteralNumber` | Decimal integer or floating-point literal | `ReadNumber` |
| `LiteralString` | Double-quoted string literal `"..."` | `ReadQuoted` |
| `LiteralChar` | Single-quoted character literal `'...'` | `ReadQuoted` |
| `LeftParenthesis` | `(` | `ReadSymbol` |
| `RightParenthesis` | `)` | `ReadSymbol` |
| `LeftBrace` | `{` | `ReadSymbol` |
| `RightBrace` | `}` | `ReadSymbol` |
| `LeftBracket` | `[` | `ReadSymbol` |
| `RightBracket` | `]` | `ReadSymbol` |
| `Comma` | `,` | `ReadSymbol` |
| `Colon` | `:` | `ReadSymbol` |
| `Semicolon` | `;` | `ReadSymbol` |
| `Dot` | `.` | `ReadSymbol` |
| `Question` | `?` | `ReadSymbol` |
| `Arrow` | `->` | `ReadSymbol` |
| `Operator` | Single- or two-character operator token | `ReadSymbol` |
| `BadToken` | Unrecognized character, invalid escape, malformed char literal, or unterminated string/char/block comment | `ReadQuoted`, `ReadBlockComment`, `ReadSymbol` |

`Lexer.Peek()` and `Lexer.Read()` always return an `EOF` token (never `null`) once the input is exhausted.

---

## 3. Whitespace and Comments

### 3.1 Whitespace

Any maximal contiguous run of characters matching `System.Char.IsWhiteSpace(c)` (including spaces, tabs, `\r`, `\n`, and Unicode whitespace characters) produces a single `TokenKind.Whitespace` token.

### 3.2 Comments

Two comment forms are recognized:

1. **Line comments:** start with `//` and continue through the last character before `\r`, `\n`, or end of input. The line terminator itself is **not** part of the comment token.
2. **Block comments:** start with `/*` and end at the first `*/`. Block comments **do not nest**. If end of input is reached before `*/`, the lexer returns `TokenKind.BadToken` containing the consumed text.

Both `Whitespace` and `Comment` tokens are discarded transparently by `Parser.Peek()`. Kern has no automatic semicolon insertion (ASI); newlines are ordinary whitespace (see [`return` without ASI](grammar.md#62-return-without-automatic-semicolon-insertion)).

---

## 4. Identifiers

An identifier begins with `_` (U+005F) or any character satisfying `char.IsLetter(c)`, followed by zero or more characters satisfying `c == '_' || char.IsLetterOrDigit(c)`.

```ebnf
identifier_start = "_" | unicode_letter ;
identifier_part  = "_" | unicode_letter | unicode_digit ;
identifier       = identifier_start { identifier_part } ;
```

Words are matched case-sensitively against the keyword table below; any non-matching word is emitted as `TokenKind.Identifier`.

### 4.1 Non-Keyword Special Names

The following words are lexed as `TokenKind.Identifier`, not `TokenKind.Keyword`:

* **`void`** — checked contextually only as the return type of a function type: `(T) -> void`.
* **`private`** — **not** a keyword; private visibility is the implicit default on class and struct members.
* **Primitive type names** (`i8`, `u8`, `i16`, `u16`, `i32`, `u32`, `i64`, `u64`, `f32`, `f64`, `bool`, `char`, `string`, `object`) — resolved during binding in [`KernBinder.ResolveTypeName`](types.md#1-primitive-and-core-types).
* **`print`** — not a keyword; resolved as a built-in fallback in `KernBinder.BindInvocation` when no local variable or user function named `print` is in scope.

---

## 5. Keywords

`KernLexer.ReadWord()` recognizes exactly **31** keywords:

| Category | Keywords | Status |
| --- | --- | --- |
| Modules | `module`, `import`, `as` | Active (`as` also used for casts) |
| Declarations | `fn`, `class`, `struct`, `enum`, `interface`, `init`, `where` | Active |
| Modifiers | `public`, `protected`, `virtual`, `override`, `const`, `ref` | Active (`ref` also used in expressions) |
| Statements | `var`, `if`, `else`, `while`, `break`, `continue`, `defer`, `return` | Active |
| Expressions & literals | `self`, `base`, `new`, `true`, `false`, `null` | Active |
| Reserved | `comptime` | **Reserved / unused** in `KernParser` |

> **Implementation note:** `comptime` is tokenized as `TokenKind.Keyword`, so it cannot be used as an identifier, but [`KernParser`](../../src/Kern.Compiler/KernParser.cs) never accepts it in any grammar rule. See [Limitations and Quirks](limitations-and-quirks.md).

---

## 6. Punctuation and Operators

`KernLexer.ReadSymbol()` uses maximal munch only for `->` and the six two-character operators listed below.

### 6.1 Punctuation

| Lexeme | `TokenKind` | Role |
| --- | --- | --- |
| `(` `)` | `LeftParenthesis` `RightParenthesis` | Parameters, arguments, grouping, function types |
| `{` `}` | `LeftBrace` `RightBrace` | Declaration bodies, blocks |
| `[` `]` | `LeftBracket` `RightBracket` | Array types, array allocation, indexing |
| `,` | `Comma` | Separators (trailing comma allowed **only** in `enum`) |
| `:` | `Colon` | Type annotations, bases, constraints, `base(...)` |
| `;` | `Semicolon` | Optional terminators; **required** on interface methods |
| `.` | `Dot` | Qualified names, member access |
| `?` | `Question` | Nullable type suffix |
| `->` | `Arrow` | Function type return separator |

Because `-` followed immediately by `>` always lexes as `Arrow`, there is no tokenization of adjacent `->` as separate `-` and `>` tokens.

### 6.2 Operators

| Lexeme | Category | Status |
| --- | --- | --- |
| `+`, `-`, `*`, `/`, `%` | Arithmetic (unary `+`/`-`, binary) | Active |
| `==`, `!=` | Equality | Active |
| `<`, `<=`, `>`, `>=` | Relational (`<`, `>` also delimit generics) | Active |
| `!`, `&&`, `\|\|` | Logical | Active |
| `=` | Assignment, variable init, enum value | Active |
| `&`, `\|`, `^`, `~` | Bitwise / misc | **Tokenized, unused in `KernParser`** |

> **Implementation note:** The single-character tokens `&`, `|`, `^`, and `~` are emitted as `TokenKind.Operator`, but no parser rule accepts them as unary or binary operators. See [Limitations and Quirks](limitations-and-quirks.md).

---

## 7. Literals

### 7.1 Numeric Literals

Numeric literals consist strictly of ASCII digits (`'0'`–`'9'`). Hexadecimal (`0x`), binary (`0b`), octal (`0o`), digit separators (`_`), and type suffixes (`f`, `u`, `L`) are **not** supported.

```ebnf
digit          = "0" | "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" ;
number_literal = digit { digit }
                 [ "." digit { digit } ]
                 [ ( "e" | "E" ) [ "+" | "-" ] digit { digit } ] ;
```

Lookahead rules:

* A fractional point `.` is consumed **only** when immediately followed by an ASCII digit (`IsDigitAt(1)`). Otherwise it remains `TokenKind.Dot` (e.g., `1.ToString()` lexes as `1`, `.`, `ToString`, `(`, `)`).
* An exponent `e` or `E` (with optional `+`/`-`) is consumed **only** when followed by at least one ASCII digit (`IsDigitAt(hasSign ? 2 : 1)`).
* A leading minus sign `-` is **never** part of a `LiteralNumber` token; it is always lexed as operator `-` followed by `LiteralNumber`. (Negative minimum integer literals and negative enum values are handled in [`KernBinder.BindUnary`](expressions-and-operators.md) and [`KernParser.ParseEnum`](declarations-and-modules.md#6-enums), respectively.)

### 7.2 String and Character Literals

String literals are delimited by double quotes (`"..."`), and character literals by single quotes (`'...'`). Neither may span a line break (`\r` or `\n`).

```ebnf
escape_seq     = "\" ( "\" | "'" | '"' | "0" | "n" | "r" | "t" ) ;
string_literal = '"' { string_char | escape_seq } '"' ;
char_literal   = "'" ( char_unit | escape_seq ) "'" ;
```

Only the following **7** escape sequences are valid:

| Escape | Decoded Character | Code Point |
| --- | --- | --- |
| `\\` | Backslash `\` | `U+005C` |
| `\'` | Single quote `'` | `U+0027` |
| `\"` | Double quote `"` | `U+0022` |
| `\0` | Null character | `U+0000` |
| `\n` | Line feed | `U+000A` |
| `\r` | Carriage return | `U+000D` |
| `\t` | Horizontal tab | `U+0009` |

Unicode escapes (`\uXXXX`), hex escapes (`\xXX`), and other C escapes (`\a`, `\b`, `\f`, `\v`) are **not** supported.

Error handling in `KernLexer.ReadQuoted()`:

* If an unrecognized escape occurs, `valid` becomes `false`; scanning continues to the closing quote on the same line, and the entire literal is returned as `TokenKind.BadToken`.
* If end of input or a line terminator (`\r` or `\n`) is reached before the closing quote (or immediately after `\`), `TokenKind.BadToken` is returned.
* A character literal is valid only when it contains **exact count 1** character or escape sequence; `''` and `'ab'` return `TokenKind.BadToken`.
* Decoding of valid escapes occurs during binding in `KernBinder.DecodeString` / `KernBinder.DecodeEscape`.

---

## 8. Bad Tokens

Any character not matching whitespace, identifier start, ASCII digit, quote, comment opener, punctuation, or operator produces a single-character `TokenKind.BadToken`. Because `Parser` does not filter `BadToken`, the parser fails fast with `Expected ..., found '<text>'.` (see [Diagnostics, Limitations, and Quirks](limitations-and-quirks.md)).

---

## Related Documents

* [Grammar](grammar.md)
* [Types](types.md)
* [Expressions and Operators](expressions-and-operators.md)
* [Limitations and Quirks](limitations-and-quirks.md)
