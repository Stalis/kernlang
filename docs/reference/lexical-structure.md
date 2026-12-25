# Lexical Structure

The lexer reads Unicode source text and reports line and column positions in UTF-16 code units. Whitespace and comments are trivia. CR, LF, and CRLF advance the line count. Identifiers begin with a letter or `_` and continue with letters, digits, or underscores.

## Comments and literals

`//` starts a line comment. `/* ... */` delimits a block comment. Strings use double quotes and characters use single quotes. Supported escapes are `\\`, `\'`, `\"`, `\0`, `\n`, `\r`, and `\t`. Unterminated comments and literals, invalid escapes, and character literals with more than one character produce bad tokens.

Integers support decimal, `0x` hexadecimal, `0b` binary, and `0o` octal notation. Underscores separate digits. Decimal floating-point literals support a fractional part and exponent. Supported suffixes are `u` for `u64`, `i64`, `f` for `f32`, `d` for `f64`, and `m` for `System.Decimal`. A leading minus is a unary operator. A decimal point belongs to a number only when followed by a digit, so `1..=3` is a range.

## Keywords and punctuation

```text
abstract as base break catch class comptime const continue defer else enum
extern false finally fn for if import in init interface internal is match
module new null operator out params private protected public readonly ref
return sealed self static struct throw true try var virtual override when where while
```

`comptime` marks compile-time evaluated functions (see [limitations](limitations-and-quirks.md) for current restrictions). `init` remains a keyword for diagnostics but is not constructor syntax. `get` and `set` are identifiers interpreted as accessors in a property. Operators include arithmetic, comparisons, logical and bitwise operators, shifts, compound assignments, `..`, and `..=`. The lexer recognizes `->`, `=>`, `@`, braces, brackets, parentheses, commas, colons, semicolons, dots, and question marks. The parser splits `>>` when closing nested generic arguments.

See [expressions](expressions-and-operators.md) for precedence and [grammar](grammar.md) for syntactic forms.
