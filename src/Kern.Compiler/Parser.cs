namespace Kern.Compiler;

public abstract class Parser(ITokenStream tokens)
{
    private readonly List<Token> replay = [];
    private int replayIndex;
    private readonly Stack<(int Index, Token? Remainder)> marks = [];
    private Token? remainder;

    protected bool IsEnd => Peek() is null or { Kind: TokenKind.EOF };

    protected void Mark()
    {
        marks.Push((replayIndex, remainder));
    }

    protected void Rewind()
    {
        (replayIndex, remainder) = marks.Pop();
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
        if (remainder is { } partial)
            return partial;
        return replayIndex < replay.Count ? replay[replayIndex] : tokens.Peek();
    }

    private Token? RawRead()
    {
        if (remainder is { } partial)
        {
            remainder = null;
            return partial;
        }
        if (replayIndex < replay.Count)
        {
            var buffered = replay[replayIndex++];
            if (replayIndex == replay.Count && marks.Count == 0)
            {
                replay.Clear();
                replayIndex = 0;
            }
            return buffered;
        }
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

    protected bool CanReadTypeClose =>
        Peek() is { Kind: TokenKind.Operator } token && token.Text.StartsWith('>');

    protected Token ReadTypeClose()
    {
        if (!CanReadTypeClose)
            throw Unexpected("'>'");
        var token = Read()!.Value;
        if (token.Text.Length > 1)
        {
            remainder = new Token
            {
                Kind = TokenKind.Operator,
                Text = token.Text[1..],
                Position = token.Position with { Column = token.Position.Column + 1 },
            };
        }
        token.Text = ">";
        return token;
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
