using System.Text;

namespace Kern.Compiler;

public class KernLexer(StringReader reader) : Lexer(reader)
{
    protected override Token? ReadToken()
    {
        var start = Position;
        if (PeekChar() is not char first)
            return new Token { Kind = TokenKind.EOF, Position = start, Text = string.Empty };

        var (kind, text) = first switch
        {
            _ when char.IsWhiteSpace(first) => (TokenKind.Whitespace, ReadRun(char.IsWhiteSpace)),
            _ when first == '_' || char.IsLetter(first) => ReadWord(),
            _ when char.IsAsciiDigit(first) => (TokenKind.LiteralNumber, ReadNumber()),
            '"' or '\'' => ReadQuoted(first),
            '/' when PeekChar(1) == '/' => (TokenKind.Comment, ReadRun(c => c is not ('\r' or '\n'))),
            '/' when PeekChar(1) == '*' => ReadBlockComment(),
            _ => ReadSymbol(first),
        };

        return new Token { Kind = kind, Position = start, Text = text };
    }

    private (TokenKind, string) ReadWord()
    {
        var text = ReadRun(c => c == '_' || char.IsLetterOrDigit(c));
        var kind = text is "comptime" or "fn" or "if" or "return" or "struct" or "class" or "const" or "self" or "var"
            or "init" or "new" or "base" or "public" or "protected" or "true" or "false"
            or "else" or "while" or "break" or "continue" or "defer" or "enum" or "interface"
            or "virtual" or "override" or "null" or "as" or "module" or "import" or "where" or "ref"
            ? TokenKind.Keyword
            : TokenKind.Identifier;
        return (kind, text);
    }

    private string ReadNumber()
    {
        var text = new StringBuilder();
        TakeWhile(text, char.IsAsciiDigit);
        if (PeekChar() == '.' && IsDigitAt(1))
        {
            Take(text);
            TakeWhile(text, char.IsAsciiDigit);
        }

        if (PeekChar() is 'e' or 'E')
        {
            var hasSign = PeekChar(1) is '+' or '-';
            if (IsDigitAt(hasSign ? 2 : 1))
            {
                Take(text);
                if (hasSign)
                    Take(text);
                TakeWhile(text, char.IsAsciiDigit);
            }
        }

        return text.ToString();
    }

    private bool IsDigitAt(int offset) => PeekChar(offset) is char c && char.IsAsciiDigit(c);

    private (TokenKind, string) ReadQuoted(char quote)
    {
        var text = new StringBuilder();
        Take(text);
        var count = 0;
        var valid = true;
        while (PeekChar() is char c && c is not ('\r' or '\n'))
        {
            Take(text);
            if (c == quote)
            {
                var kind = !valid || (quote == '\'' && count != 1)
                    ? TokenKind.BadToken
                    : quote == '\'' ? TokenKind.LiteralChar : TokenKind.LiteralString;
                return (kind, text.ToString());
            }

            count++;
            if (c == '\\')
            {
                if (PeekChar() is not char escape || escape is '\r' or '\n')
                    break;

                Take(text);
                valid &= escape is '\\' or '\'' or '"' or '0' or 'n' or 'r' or 't';
            }
        }

        return (TokenKind.BadToken, text.ToString());
    }

    private (TokenKind, string) ReadBlockComment()
    {
        var text = new StringBuilder();
        Take(text);
        Take(text);
        while (PeekChar() is char c)
        {
            Take(text);
            if (c == '*' && TryReadChar('/'))
                return (TokenKind.Comment, text.Append('/').ToString());
        }

        return (TokenKind.BadToken, text.ToString());
    }

    private (TokenKind, string) ReadSymbol(char first)
    {
        ReadChar();
        var kind = first switch
        {
            '(' => TokenKind.LeftParenthesis,
            ')' => TokenKind.RightParenthesis,
            '{' => TokenKind.LeftBrace,
            '}' => TokenKind.RightBrace,
            '[' => TokenKind.LeftBracket,
            ']' => TokenKind.RightBracket,
            ',' => TokenKind.Comma,
            ':' => TokenKind.Colon,
            ';' => TokenKind.Semicolon,
            '.' => TokenKind.Dot,
            '?' => TokenKind.Question,
            '+' or '-' or '*' or '/' or '%' or '=' or '!' or '<' or '>' or '&' or '|' or '^' or '~' => TokenKind.Operator,
            _ => TokenKind.BadToken,
        };

        if (first == '-' && PeekChar() == '>')
        {
            ReadChar();
            return (TokenKind.Arrow, "->");
        }

        if (PeekChar() is char second &&
            ((second == '=' && first is ('=' or '!' or '<' or '>')) ||
             (second == first && first is ('&' or '|'))))
        {
            ReadChar();
            return (kind, $"{first}{second}");
        }

        return (kind, first.ToString());
    }

    private string ReadRun(Func<char, bool> matches)
    {
        var text = new StringBuilder();
        TakeWhile(text, matches);
        return text.ToString();
    }

    private void TakeWhile(StringBuilder text, Func<char, bool> matches)
    {
        while (PeekChar() is char c && matches(c))
            Take(text);
    }

    private void Take(StringBuilder text) => text.Append(ReadChar()!.Value);
}