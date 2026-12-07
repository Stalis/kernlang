namespace Kern.Compiler;

public abstract class Parser(ITokenStream tokens)
{
    protected bool IsEnd => Peek() is null or { Kind: TokenKind.EOF };

    protected Token? Peek()
    {
        while (tokens.Peek() is { } token)
        {
            if (token.Kind is not (TokenKind.Whitespace or TokenKind.Comment))
                return token;

            tokens.Read();
        }

        return null;
    }

    protected Token? Read()
    {
        Peek();
        return tokens.Read();
    }

    protected bool TryRead(TokenKind kind, string? text = null)
    {
        if (!Matches(Peek(), kind, text))
            return false;

        tokens.Read();
        return true;
    }

    protected Token Expect(TokenKind kind, string? text = null)
    {
        var token = Peek();
        if (!Matches(token, kind, text))
            throw Unexpected(text is null ? kind.ToString() : $"'{text}'");

        tokens.Read();
        return token!.Value;
    }

    protected ParseException Unexpected(string expected)
    {
        var token = Peek();
        var actual = token is null or { Kind: TokenKind.EOF } ? "end of input" : $"'{token.Value.Text}'";
        var position = token?.Position;
        var where = position is null ? "" : $"{position.Line}:{position.Column}: ";
        return new ParseException(position, $"{where}Expected {expected}, found {actual}.");
    }

    private static bool Matches(Token? token, TokenKind kind, string? text) =>
        token is { } actual && actual.Kind == kind && (text is null || actual.Text == text);
}

public sealed class ParseException(SourcePosition? position, string message) : Exception(message)
{
    public SourcePosition? Position { get; } = position;
}
