using Kern.Compiler;

using var source = new StringReader("a\0\r\nb\rc\nd");
new LexerProbe(source).CheckNavigation();

using var tokenSource = new StringReader("xy");
ITokenStream tokens = new LexerProbe(tokenSource);
Check.Equal("x", tokens.Peek()?.Text);
Check.Equal("x", tokens.Peek()?.Text);
Check.Equal(false, tokens.IsEnd());
Check.Equal("x", tokens.Read()?.Text);
Check.Equal("y", tokens.Read()?.Text);
Check.Equal(true, tokens.IsEnd());
Check.Equal<Token?>(null, tokens.Read());

const string whitespace = " \t\r\n\u00A0";
using (var input = new StringReader(whitespace + "_имя2"))
{
    var lexer = new KernLexer(input);
    var trivia = lexer.Read()!.Value;
    Check.Equal(TokenKind.Whitespace, trivia.Kind);
    Check.Equal(whitespace, trivia.Text);
    Check.Equal(new SourcePosition(1, 1), trivia.Position);
    Check.Equal(new SourcePosition(2, 2), lexer.Peek()?.Position);
    ExpectToken(lexer, TokenKind.Identifier, "_имя2");
    Check.Equal(true, lexer.IsEnd());
    Check.Equal(new SourcePosition(2, 7), lexer.Peek()?.Position);
    ExpectToken(lexer, TokenKind.EOF, "");
}

ExpectTokens("comptime fn fn2(x: [Buffer<T>; 2], y: i32) { if x<=1 { return 2.5e-3 } }",
    (TokenKind.Keyword, "comptime"), (TokenKind.Keyword, "fn"), (TokenKind.Identifier, "fn2"),
    (TokenKind.LeftParenthesis, "("), (TokenKind.Identifier, "x"), (TokenKind.Colon, ":"),
    (TokenKind.LeftBracket, "["), (TokenKind.Identifier, "Buffer"), (TokenKind.Operator, "<"),
    (TokenKind.Identifier, "T"), (TokenKind.Operator, ">"), (TokenKind.Semicolon, ";"),
    (TokenKind.LiteralNumber, "2"), (TokenKind.RightBracket, "]"), (TokenKind.Comma, ","),
    (TokenKind.Identifier, "y"), (TokenKind.Colon, ":"), (TokenKind.Identifier, "i32"),
    (TokenKind.RightParenthesis, ")"), (TokenKind.LeftBrace, "{"), (TokenKind.Keyword, "if"),
    (TokenKind.Identifier, "x"), (TokenKind.Operator, "<="), (TokenKind.LiteralNumber, "1"),
    (TokenKind.LeftBrace, "{"), (TokenKind.Keyword, "return"), (TokenKind.LiteralNumber, "2.5e-3"),
    (TokenKind.RightBrace, "}"), (TokenKind.RightBrace, "}"));
ExpectTokens("1.member 12e+ / /*a\r\nb*/ // note\r\n\"a\\\"b\" '\\n' 'x'",
    (TokenKind.LiteralNumber, "1"), (TokenKind.Dot, "."), (TokenKind.Identifier, "member"),
    (TokenKind.BadToken, "12e+"),
    (TokenKind.Operator, "/"), (TokenKind.Comment, "/*a\r\nb*/"), (TokenKind.Comment, "// note"),
    (TokenKind.LiteralString, "\"a\\\"b\""), (TokenKind.LiteralChar, "'\\n'"),
    (TokenKind.LiteralChar, "'x'"));
ExpectTokens("@ '' 'ab' \"bad\\q\" \"open\r\nnext /* open",
    (TokenKind.At, "@"), (TokenKind.BadToken, "''"), (TokenKind.BadToken, "'ab'"),
    (TokenKind.BadToken, "\"bad\\q\""), (TokenKind.BadToken, "\"open"),
    (TokenKind.Identifier, "next"), (TokenKind.BadToken, "/* open"));
ExpectTokens("");
ExpectTokens("\"\\", (TokenKind.BadToken, "\"\\"));
ExpectTokens("// at EOF", (TokenKind.Comment, "// at EOF"));
ExpectTokens("var var2", (TokenKind.Keyword, "var"), (TokenKind.Identifier, "var2"));
ExpectTokens("true||false&&!flag==false != true >= <= >", (TokenKind.Keyword, "true"), (TokenKind.Operator, "||"),
    (TokenKind.Keyword, "false"), (TokenKind.Operator, "&&"), (TokenKind.Operator, "!"), (TokenKind.Identifier, "flag"),
    (TokenKind.Operator, "=="), (TokenKind.Keyword, "false"), (TokenKind.Operator, "!="), (TokenKind.Keyword, "true"),
    (TokenKind.Operator, ">="), (TokenKind.Operator, "<="), (TokenKind.Operator, ">"));

ExpectTokens("0xDE_AD 0b10_01u 0o71i64 1_000 2.5e+1f 2d 19.99m 1..2 3..=4 1.ToString",
    (TokenKind.LiteralNumber, "0xDE_AD"), (TokenKind.LiteralNumber, "0b10_01u"),
    (TokenKind.LiteralNumber, "0o71i64"), (TokenKind.LiteralNumber, "1_000"), (TokenKind.LiteralNumber, "2.5e+1f"),
    (TokenKind.LiteralNumber, "2d"), (TokenKind.LiteralNumber, "19.99m"), (TokenKind.LiteralNumber, "1"),
    (TokenKind.Operator, ".."), (TokenKind.LiteralNumber, "2"), (TokenKind.LiteralNumber, "3"),
    (TokenKind.Operator, "..="), (TokenKind.LiteralNumber, "4"), (TokenKind.LiteralNumber, "1"),
    (TokenKind.Dot, "."), (TokenKind.Identifier, "ToString"));
foreach (var bad in new[] { "0x", "0x_1", "0b102", "0o8", "12__3", "12_", "1.5i64", "1e_3", "1foo" })
    ExpectTokens(bad, (TokenKind.BadToken, bad));
ExpectTokens("<<= >>= << >> += -= *= /= %= &= |= ^= & | ^ ~ => -> @",
    (TokenKind.Operator, "<<="), (TokenKind.Operator, ">>="), (TokenKind.Operator, "<<"), (TokenKind.Operator, ">>"),
    (TokenKind.Operator, "+="), (TokenKind.Operator, "-="), (TokenKind.Operator, "*="), (TokenKind.Operator, "/="),
    (TokenKind.Operator, "%="), (TokenKind.Operator, "&="), (TokenKind.Operator, "|="), (TokenKind.Operator, "^="),
    (TokenKind.Operator, "&"), (TokenKind.Operator, "|"), (TokenKind.Operator, "^"), (TokenKind.Operator, "~"),
    (TokenKind.FatArrow, "=>"), (TokenKind.Arrow, "->"), (TokenKind.At, "@"));

Console.WriteLine("Lexer checks passed.");

static void ExpectToken(ITokenStream lexer, TokenKind kind, string text)
{
    var token = lexer.Read() ?? throw new InvalidOperationException($"Expected {kind} token.");
    Check.Equal(kind, token.Kind);
    Check.Equal(text, token.Text);
}

static void ExpectTokens(string source, params (TokenKind Kind, string Text)[] expected)
{
    using var reader = new StringReader(source);
    ITokenStream lexer = new KernLexer(reader);
    foreach (var (kind, text) in expected)
    {
        while (lexer.Peek()?.Kind == TokenKind.Whitespace)
            lexer.Read();

        Check.Equal(false, lexer.IsEnd());
        ExpectToken(lexer, kind, text);
    }

    while (lexer.Peek()?.Kind == TokenKind.Whitespace)
        lexer.Read();

    Check.Equal(true, lexer.IsEnd());
    ExpectToken(lexer, TokenKind.EOF, "");
    Check.Equal(true, lexer.IsEnd());
}

sealed class LexerProbe(StringReader reader) : Lexer(reader)
{
    public void CheckNavigation()
    {
        Check.Equal(false, IsCharEnd);
        Check.Equal<char?>(null, PeekChar(100));
        Check.Equal<char?>('\n', PeekChar(3));
        Check.Equal(0, Offset);
        Check.Equal(new SourcePosition(1, 1), Position);
        Check.Equal(false, TryReadChar('z'));
        (char Character, int Line, int Column)[] steps =
        [
            ('a', 1, 2), ('\0', 1, 3), ('\r', 2, 1), ('\n', 2, 1),
            ('b', 2, 2), ('\r', 3, 1), ('c', 3, 2), ('\n', 4, 1), ('d', 4, 2),
        ];
        for (var i = 0; i < steps.Length; i++)
        {
            var (character, line, column) = steps[i];
            Check.Equal<char?>(character, PeekChar());
            Check.Equal(true, TryReadChar(character));
            Check.Equal(i + 1, Offset);
            Check.Equal(new SourcePosition(line, column), Position);
        }

        Check.Equal(true, IsCharEnd);
        Check.Equal<char?>(null, ReadChar());
        Check.Equal(steps.Length, Offset);
        Check.Equal(new SourcePosition(4, 2), Position);
    }

    protected override Token? ReadToken()
    {
        var start = Position;
        return ReadChar() is char c
            ? new Token { Kind = TokenKind.Identifier, Text = c.ToString(), Position = start }
            : null;
    }
}

static class Check
{
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}
