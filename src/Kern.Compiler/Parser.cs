namespace Kern.Compiler;

public abstract class Parser(ITokenStream tokens)
{
    private readonly List<Token> replay = [];
    private int replayIndex;
    private readonly Stack<int> marks = [];

    protected bool IsEnd => Peek() is null or { Kind: TokenKind.EOF };

    protected void Mark()
    {
        marks.Push(replayIndex);
    }

    protected void Rewind()
    {
        replayIndex = marks.Pop();
    }

    protected void Commit()
    {
        marks.Pop();
        if (marks.Count == 0 && replayIndex > 0)
        {
            replay.RemoveRange(0, replayIndex);
            replayIndex = 0;
        }
    }

    private Token? RawPeek()
    {
        if (replayIndex < replay.Count)
            return replay[replayIndex];
        return tokens.Peek();
    }

    private Token? RawRead()
    {
        if (replayIndex < replay.Count)
            return replay[replayIndex++];
        var token = tokens.Read();
        if (token is { } value && marks.Count > 0)
        {
            replay.Add(value);
            replayIndex++;
        }
        return token;
    }

    protected Token? Peek()
    {
        while (RawPeek() is { } token)
        {
            if (token.Kind is not (TokenKind.Whitespace or TokenKind.Comment))
                return token;

            RawRead();
        }

        return null;
    }

    protected Token? Read()
    {
        Peek();
        return RawRead();
    }

    protected bool TryRead(TokenKind kind, string? text = null)
    {
        if (!Matches(Peek(), kind, text))
            return false;

        RawRead();
        return true;
    }

    protected Token Expect(TokenKind kind, string? text = null)
    {
        var token = Peek();
        if (!Matches(token, kind, text))
            throw Unexpected(text is null ? kind.ToString() : $"'{text}'");

        RawRead();
        return token!.Value;
    }

    protected ParseException Unexpected(string expected)
    {
        var token = Peek();
        var actual = token is null or { Kind: TokenKind.EOF } ? "end of input" : $"'{token.Value.Text}'";
        var position = token?.Position;
        var where = position is null ? "" : SourceLocations.Format(position);
        return new ParseException(position, $"{where}Expected {expected}, found {actual}.");
    }

    private static bool Matches(Token? token, TokenKind kind, string? text) =>
        token is { } actual && actual.Kind == kind && (text is null || actual.Text == text);
}

public sealed class ParseException(SourcePosition? position, string message) : Exception(message)
{
    public SourcePosition? Position { get; } = position;
}
