using System.Text;

namespace Kern.Compiler;

public class KernLexer(StringReader reader) : Lexer(reader)
{
    protected override Token? ReadToken()
    {
        var start = Position;
        if (PeekChar() is not char first)
            return new Token { Kind = TokenKind.EOF, Position = start, Text = string.Empty };

        if (char.IsAsciiDigit(first))
            return ReadNumber(start);

        var (kind, text) = first switch
        {
            _ when char.IsWhiteSpace(first) => (TokenKind.Whitespace, ReadRun(char.IsWhiteSpace)),
            _ when first == '_' || char.IsLetter(first) => ReadWord(),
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
            or "internal" or "private" or "static" or "abstract" or "sealed" or "readonly" or "extern" or "operator"
            or "out" or "in" or "params" or "try" or "catch" or "when" or "finally" or "throw" or "for" or "match" or "is"
            ? TokenKind.Keyword
            : TokenKind.Identifier;
        return (kind, text);
    }

    private Token ReadNumber(SourcePosition start)
    {
        var text = new StringBuilder();
        var radix = PeekChar() == '0' ? PeekChar(1) switch
        {
            'x' or 'X' => 16,
            'b' or 'B' => 2,
            'o' or 'O' => 8,
            _ => 10,
        } : 10;

        if (radix != 10)
        {
            Take(text);
            Take(text);
        }

        bool IsDigit(char c) => radix == 16
            ? char.IsAsciiHexDigit(c)
            : c >= '0' && c < '0' + radix;

        var valid = ReadDigits(text, IsDigit);
        var real = false;
        if (radix == 10 && PeekChar() == '.' && PeekChar(1) is char next && char.IsAsciiDigit(next))
        {
            Take(text);
            valid &= ReadDigits(text, IsDigit);
            real = true;
        }
        if (radix == 10 && PeekChar() is 'e' or 'E')
        {
            Take(text);
            if (PeekChar() is '+' or '-')
                Take(text);
            valid &= ReadDigits(text, IsDigit);
            real = true;
        }

        var suffixStart = text.Length;
        TakeWhile(text, c => c == '_' || char.IsLetterOrDigit(c));
        var literal = text.ToString();
        var suffix = literal[suffixStart..];
        valid &= suffix switch
        {
            "" => true,
            "u" or "i64" => !real,
            "f" or "d" or "m" => radix == 10,
            _ => false,
        };
        return new Token
        {
            Kind = valid ? TokenKind.LiteralNumber : TokenKind.BadToken,
            Position = start,
            Text = literal,
        };
    }

    private bool ReadDigits(StringBuilder text, Func<char, bool> isDigit)
    {
        var hasDigit = false;
        var valid = true;
        var previousWasDigit = false;
        while (PeekChar() is char c && (isDigit(c) || c == '_'))
        {
            if (c == '_')
                valid &= previousWasDigit;
            else
                hasDigit = true;
            previousWasDigit = c != '_';
            Take(text);
        }
        return valid && hasDigit && previousWasDigit;
    }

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
            '@' => TokenKind.At,
            '+' or '-' or '*' or '/' or '%' or '=' or '!' or '<' or '>' or '&' or '|' or '^' or '~' => TokenKind.Operator,
            _ => TokenKind.BadToken,
        };

        if (PeekChar() is char second)
        {
            if (second == '>' && first is '-' or '=')
            {
                ReadChar();
                return first == '-' ? (TokenKind.Arrow, "->") : (TokenKind.FatArrow, "=>");
            }
            if (second == '.' && first == '.')
            {
                ReadChar();
                return (TokenKind.Operator, TryReadChar('=') ? "..=" : "..");
            }
            if (second == first && first is '<' or '>')
            {
                ReadChar();
                var shift = new string(first, 2);
                return (TokenKind.Operator, TryReadChar('=') ? shift + "=" : shift);
            }
            if ((second == '=' && first is '=' or '!' or '<' or '>' or '+' or '-' or '*' or '/' or '%' or '&' or '|' or '^') ||
                (second == first && first is '&' or '|'))
            {
                ReadChar();
                return (kind, $"{first}{second}");
            }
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
