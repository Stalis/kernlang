namespace Kern.Compiler;

public sealed partial class KernParser
{
    private LambdaSyntax ParseLambda(Token keyword, int depth)
    {
        var parameters = ParseParenthesizedList(() =>
        {
            var name = Expect(TokenKind.Identifier);
            TypeSyntax? type = TryRead(TokenKind.Colon) ? ParseType() : null;
            return new LambdaParameterSyntax(name, type);
        });
        TypeSyntax? result = TryRead(TokenKind.Colon) ? ParseType() : null;
        return TryRead(TokenKind.FatArrow)
            ? new LambdaSyntax(keyword, parameters, result, null, ParseExpression(depth: depth + 1))
            : new LambdaSyntax(keyword, parameters, result, ParseBlock(depth), null);
    }

    private MatchSyntax ParseMatch(Token keyword, int depth)
    {
        var subject = ParseExpression(depth: depth + 1);
        Expect(TokenKind.LeftBrace, "{");
        var arms = new List<MatchArmSyntax>();
        while (!TryRead(TokenKind.RightBrace))
        {
            MatchPatternSyntax pattern;
            if (TryReadNamedPrefix() is { } binding)
                pattern = new TypePatternSyntax(binding, ParseType());
            else if (Peek() is { Kind: TokenKind.Identifier, Text: "_" } wildcard)
            {
                Read();
                pattern = new WildcardPatternSyntax(wildcard);
            }
            else
                pattern = new ConstantPatternSyntax(ParseExpression(depth: depth + 1));

            var guard = TryRead(TokenKind.Keyword, "when") ? ParseExpression(depth: depth + 1) : null;
            Expect(TokenKind.FatArrow, "=>");
            arms.Add(new MatchArmSyntax(pattern, guard, ParseExpression(depth: depth + 1)));
            if (!TryRead(TokenKind.Comma))
            {
                Expect(TokenKind.RightBrace, "}");
                break;
            }
        }
        return new MatchSyntax(keyword, subject, arms);
    }

    private TrySyntax ParseTry(Token keyword, int depth)
    {
        var body = ParseValueBlock(depth);
        var catches = new List<CatchSyntax>();
        while (Peek() is { Kind: TokenKind.Keyword, Text: "catch" } handler)
        {
            Read();
            Token? name = null;
            TypeSyntax? type = null;
            if (Peek() is { Kind: TokenKind.Identifier })
            {
                name = Expect(TokenKind.Identifier);
                Expect(TokenKind.Colon, ":");
                type = ParseType();
            }
            var filter = TryRead(TokenKind.Keyword, "when") ? ParseExpression(depth: depth + 1) : null;
            catches.Add(new CatchSyntax(handler, name, type, filter, ParseValueBlock(depth)));
        }
        var cleanup = TryRead(TokenKind.Keyword, "finally") ? ParseBlock(depth) : null;
        if (catches.Count == 0 && cleanup is null)
            throw Unexpected("'catch' or 'finally'");
        return new TrySyntax(keyword, body, catches, cleanup);
    }

    private ValueBlockSyntax ParseValueBlock(int depth)
    {
        var open = Expect(TokenKind.LeftBrace, "{");
        var statements = new List<StatementSyntax>();
        while (!TryRead(TokenKind.RightBrace))
        {
            if (IsEnd)
                throw Unexpected("'}'");
            var statement = ParseStatement(depth + 1, allowValue: true);
            var terminated = TryRead(TokenKind.Semicolon);
            if (statement is ExpressionStatementSyntax expr)
            {
                if (!terminated && TryRead(TokenKind.RightBrace))
                    return new ValueBlockSyntax(new BlockSyntax(open, statements), expr.Expression);
                if (expr.Expression is InvocationSyntax call)
                    statement = new CallStatementSyntax(call);
                else if (expr.Expression is not (TrySyntax or MatchSyntax))
                    throw Error(expr.Expression.Token, "Only the final expression in a value block can yield a value.");
            }
            statements.Add(statement);
        }
        return new ValueBlockSyntax(new BlockSyntax(open, statements), null);
    }
}
