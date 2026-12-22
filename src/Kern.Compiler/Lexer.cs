namespace Kern.Compiler;

public enum TokenKind
{
    EOF,
    Whitespace,
    
    Identifier, 
    Keyword,
    
    LiteralNumber,
    LiteralString,
    LiteralChar,
    
    LeftParenthesis,
    RightParenthesis,
    LeftBrace,
    RightBrace,
    LeftBracket,
    RightBracket,
    Comma,
    Colon,
    Semicolon,
    Dot,
    Question,
    Arrow,
    FatArrow,
    At,
    Operator,
    Comment,
    BadToken,
}

public record SourcePosition(int Line, int Column);

public struct Token
{
    public SourcePosition Position;
    public TokenKind Kind;
    public string Text;
}

public interface ITokenStream
{
    Token? Peek();
    Token? Read();
    bool IsEnd();
}

public static class StringReaderExtensions
{
    public static char? PeekChar(this StringReader reader)
    {
        var val = reader.Peek();
        if (val == -1) return null;
        return (char)val;
    }

    public static char? ReadChar(this StringReader reader)
    {
        var val = reader.Read();
        if (val == -1) return null;
        return (char)val;
    }
}

public abstract class Lexer(StringReader reader) : ITokenStream
{
    private readonly StringReader reader = reader ?? throw new ArgumentNullException(nameof(reader));
    private readonly List<char> lookahead = [];
    private int lookaheadStart;
    private int line = 1;
    private int column = 1;
    private bool afterCarriageReturn;
    private Token? nextToken;

    protected int Offset { get; private set; }
    protected SourcePosition Position => new(line, column);
    protected bool IsCharEnd => PeekChar() is null;

    // Offsets and columns count UTF-16 code units; lookahead does not move the logical cursor.
    protected char? PeekChar(int offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        if (offset == 0 && lookahead.Count == 0)
            return reader.PeekChar();

        while (offset >= lookahead.Count - lookaheadStart)
        {
            if (reader.ReadChar() is not char c)
                return null;

            lookahead.Add(c);
        }

        return lookahead[lookaheadStart + offset];
    }

    protected char? ReadChar()
    {
        char? next;
        if (lookahead.Count == 0)
        {
            next = reader.ReadChar();
        }
        else
        {
            next = lookahead[lookaheadStart++];
            if (lookaheadStart >= lookahead.Count - lookaheadStart)
            {
                lookahead.RemoveRange(0, lookaheadStart);
                lookaheadStart = 0;
            }
        }

        if (next is not char c)
            return null;

        Offset++;
        if (c == '\r' || (c == '\n' && !afterCarriageReturn))
        {
            line++;
            column = 1;
        }
        else if (c != '\n')
        {
            column++;
        }

        afterCarriageReturn = c == '\r';
        return c;
    }

    protected bool TryReadChar(char expected)
    {
        if (PeekChar() != expected)
            return false;

        ReadChar();
        return true;
    }

    protected abstract Token? ReadToken();

    public Token? Peek() => nextToken ??= ReadToken();

    public Token? Read()
    {
        var token = Peek();
        nextToken = null;
        return token;
    }

    public bool IsEnd() => Peek() is null or { Kind: TokenKind.EOF };
}