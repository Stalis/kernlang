namespace Kern.Compiler;

public sealed partial class KernParser(ITokenStream tokens) : Parser(tokens)
{
    private const int MaxBlockDepth = 256;
    private const int MaxArrayDepth = 32;

    public CompilationUnitSyntax Parse()
    {
        ModuleDeclarationSyntax? module = null;
        if (Peek() is { Kind: TokenKind.Keyword, Text: "module" } moduleKeyword)
        {
            Read();
            module = new ModuleDeclarationSyntax(moduleKeyword, ParseName(Expect(TokenKind.Identifier)));
            TryRead(TokenKind.Semicolon);
        }

        var imports = new List<ImportSyntax>();
        while (Peek() is { Kind: TokenKind.Keyword, Text: "import" } importKeyword)
        {
            Read();
            var target = ParseName(Expect(TokenKind.Identifier));
            Token? alias = TryRead(TokenKind.Keyword, "as") ? Expect(TokenKind.Identifier) : null;
            TryRead(TokenKind.Semicolon);
            imports.Add(new ImportSyntax(importKeyword, target, alias));
        }

        var functions = new List<FunctionSyntax>();
        var aggregates = new List<AggregateSyntax>();
        var enums = new List<EnumSyntax>();
        var interfaces = new List<InterfaceSyntax>();
        while (!IsEnd)
        {
            if (Peek() is { Kind: TokenKind.Keyword, Text: "module" })
                throw Unexpected("a top-level declaration ('module' must appear first and only once)");
            if (Peek() is { Kind: TokenKind.Keyword, Text: "import" })
                throw Unexpected("a top-level declaration ('import' must appear before declarations)");
            var attributes = ParseAttributes();
            var visibility = ParseVisibility(topLevel: true) ?? MemberVisibility.Internal;
            var modifiers = ParseModifiers(DeclarationModifiers.Extern);
            if (Peek() is { Kind: TokenKind.Keyword, Text: "class" } cls)
                throw Error(cls, "User-defined 'class' declarations are not supported; use 'struct', 'enum', or 'interface'.");
            if (Peek() is { Kind: TokenKind.Keyword, Text: "ref" } refKw)
                throw Error(refKw, "'ref struct' declarations are not supported; use 'struct'.");
            if (TryRead(TokenKind.Keyword, "struct"))
            {
                CheckModifiers(modifiers, DeclarationModifiers.None);
                aggregates.Add(ParseAggregate(true, false, visibility, modifiers, attributes));
            }
            else if (TryRead(TokenKind.Keyword, "enum"))
            {
                CheckModifiers(modifiers, DeclarationModifiers.None);
                enums.Add(ParseEnum() with { Visibility = visibility, Attributes = attributes });
            }
            else if (TryRead(TokenKind.Keyword, "interface"))
            {
                CheckModifiers(modifiers, DeclarationModifiers.None);
                interfaces.Add(ParseInterface() with { Visibility = visibility, Attributes = attributes });
            }
            else
                functions.Add(ParseFunction(visibility, modifiers, attributes));
        }

        return new CompilationUnitSyntax(functions, aggregates, enums, interfaces, module, imports);
    }

    private IReadOnlyList<TypeConstraintSyntax> ParseWhereConstraints()
    {
        var result = new List<TypeConstraintSyntax>();
        while (TryRead(TokenKind.Keyword, "where"))
        {
            var typeParam = Expect(TokenKind.Identifier);
            Expect(TokenKind.Colon, ":");
            var items = new List<ConstraintItemSyntax>();
            do
            {
                if (Peek() is { Kind: TokenKind.Keyword, Text: "class" } cls)
                {
                    Read();
                    items.Add(new ConstraintItemSyntax(ConstraintKind.Class, cls, null));
                }
                else if (Peek() is { Kind: TokenKind.Keyword, Text: "struct" } str)
                {
                    Read();
                    items.Add(new ConstraintItemSyntax(ConstraintKind.Struct, str, null));
                }
                else if (Peek() is { Kind: TokenKind.Keyword, Text: "new" } nw)
                {
                    Read();
                    if (TryRead(TokenKind.LeftParenthesis))
                        Expect(TokenKind.RightParenthesis, ")");
                    items.Add(new ConstraintItemSyntax(ConstraintKind.New, nw, null));
                }
                else
                {
                    var type = ParseType();
                    items.Add(new ConstraintItemSyntax(ConstraintKind.Type, type.Name.First, type));
                }
            }
            while (TryRead(TokenKind.Comma) && CanStartConstraint());
            result.Add(new TypeConstraintSyntax(typeParam, items));
        }
        return result;
    }

    private IReadOnlyList<TypeSyntax> ParseTypeArguments(int depth = 0) => ParseTypeArguments(out _, depth);

    private IReadOnlyList<TypeSyntax> ParseTypeArguments(out Token closing, int depth)
    {
        Expect(TokenKind.Operator, "<");
        var args = new List<TypeSyntax>();
        do
        {
            if (IsConstGenericArgumentStart())
            {
                var expr = ParseExpression(minimumPrecedence: 8, depth: depth + 1);
                args.Add(new TypeSyntax(new QualifiedName(expr.Token, []), 0) { ConstExpression = expr });
            }
            else
            {
                args.Add(ParseType(depth));
            }
        }
        while (TryRead(TokenKind.Comma) && !CanReadTypeClose);
        closing = ReadTypeClose();
        return args;
    }

    private bool IsConstGenericArgumentStart() => Peek() is
        { Kind: TokenKind.LiteralNumber or TokenKind.LiteralString or TokenKind.LiteralChar } or
        { Kind: TokenKind.Keyword, Text: "true" or "false" or "comptime" } or
        { Kind: TokenKind.Operator, Text: "-" or "+" or "!" or "~" };

    private bool TryParseExpressionTypeArguments(out IReadOnlyList<TypeSyntax>? args, bool requireDot = false)
    {
        args = null;
        if (Peek() is not { Kind: TokenKind.Operator, Text: "<" })
            return false;

        Mark();
        try
        {
            var parsed = ParseTypeArguments(out var closing, 0);
            var next = Peek();
            if (requireDot ? next is { Kind: TokenKind.Dot } : CanFollowGenericName(next, closing))
            {
                Commit();
                args = parsed;
                return true;
            }
        }
        catch (ParseException)
        {
            // A comparison can start with the same tokens as type arguments.
        }
        Rewind();
        return false;
    }

    private static bool CanFollowGenericName(Token? next, Token closing) =>
        next is null or { Kind: TokenKind.EOF or TokenKind.LeftParenthesis or TokenKind.Dot or TokenKind.Comma or
            TokenKind.Semicolon or TokenKind.RightParenthesis or TokenKind.RightBracket or TokenKind.LeftBrace or
            TokenKind.RightBrace or TokenKind.FatArrow } or
        { Kind: TokenKind.Keyword, Text: "var" or "const" or "return" or "throw" or "defer" or "if" or "while" or
            "for" or "break" or "continue" or "when" or "as" or "is" } ||
        (next is { Kind: TokenKind.Identifier or TokenKind.Keyword } token && token.Position.Line > closing.Position.Line);

    private EnumSyntax ParseEnum()
    {
        var name = Expect(TokenKind.Identifier);
        TypeSyntax? underlying = null;
        if (Peek() is { Kind: TokenKind.Colon } colon)
        {
            Read();
            underlying = ParseType();
        }
        Expect(TokenKind.LeftBrace, "{");
        var members = new List<EnumMemberSyntax>();
        while (!TryRead(TokenKind.RightBrace))
        {
            var member = Expect(TokenKind.Identifier);
            Token? value = null;
            var negative = false;
            if (TryRead(TokenKind.Operator, "="))
            {
                negative = TryRead(TokenKind.Operator, "-");
                value = Expect(TokenKind.LiteralNumber);
            }
            members.Add(new EnumMemberSyntax(member, value, negative));
            if (!TryRead(TokenKind.Comma))
            {
                Expect(TokenKind.RightBrace, "}");
                break;
            }
        }
        return new EnumSyntax(name, members) { UnderlyingType = underlying };
    }

    private IReadOnlyList<StatementSyntax> ParseBody(int depth = 0)
    {
        Expect(TokenKind.LeftBrace, "{");

        var body = new List<StatementSyntax>();
        while (!TryRead(TokenKind.RightBrace))
        {
            if (IsEnd)
                throw Unexpected("'}'");

            body.Add(ParseStatement(depth));
            TryRead(TokenKind.Semicolon);
        }

        return body;
    }

    private BlockSyntax ParseBlock(int depth)
    {
        var start = Peek() ?? throw Unexpected("'{'");
        return new BlockSyntax(start, ParseBody(depth + 1));
    }

    private StatementSyntax ParseStatement(int depth, bool allowValue = false)
    {
        if (depth >= MaxBlockDepth)
            throw Unexpected("a statement within the block nesting limit");

        if (Peek() is { Kind: TokenKind.LeftBrace })
            return ParseBlock(depth);
        if (Peek() is { Kind: TokenKind.Keyword, Text: "if" or "while" } control)
        {
            Read();
            var condition = ParseExpression(depth: depth + 1);
            var body = ParseBlock(depth);
            if (control.Text == "while")
                return new WhileSyntax(control, condition, body);

            StatementSyntax? alternative = null;
            if (TryRead(TokenKind.Keyword, "else"))
                alternative = Peek() is { Kind: TokenKind.Keyword, Text: "if" } ? ParseStatement(depth + 1) : ParseBlock(depth);
            return new IfSyntax(control, condition, body, alternative);
        }

        if (Peek() is { Kind: TokenKind.Keyword, Text: "for" } loop)
        {
            Read();
            var item = Expect(TokenKind.Identifier);
            Expect(TokenKind.Keyword, "in");
            return new ForSyntax(loop, item, ParseExpression(depth: depth + 1), ParseBlock(depth));
        }

        if (Peek() is { Kind: TokenKind.Keyword, Text: "break" or "continue" } jump)
        {
            Read();
            return new LoopJumpSyntax(jump, IsBreak: jump.Text == "break");
        }

        if (Peek() is { Kind: TokenKind.Keyword, Text: "defer" } defer)
        {
            Read();
            var body = Peek() is { Kind: TokenKind.LeftBrace } ? ParseBlock(depth)
                : new BlockSyntax(Peek() ?? throw Unexpected("a deferred statement"), [ParseStatement(depth + 1)]);
            return new DeferSyntax(defer, body);
        }

        if (Peek() is { Kind: TokenKind.Keyword, Text: "return" or "throw" } keyword)
        {
            Read();
            var value = Peek() is { } next && next.Position.Line == keyword.Position.Line &&
                next.Kind is not (TokenKind.Semicolon or TokenKind.RightBrace or TokenKind.EOF)
                ? ParseExpression(depth: depth + 1) : null;
            if (keyword.Text == "return")
                return new ReturnSyntax(keyword, value);
            return new ThrowSyntax(keyword, value);
        }

        if (Peek() is { Kind: TokenKind.Keyword, Text: "var" or "const" } variable)
        {
            Read();
            var isConst = variable.Text == "const";
            if (Peek() is { Kind: TokenKind.LeftParenthesis })
            {
                var names = ParseParenthesizedList(() => Expect(TokenKind.Identifier));
                if (names.Count < 2)
                    throw Error(variable, "A destructuring declaration requires at least two names.");
                Expect(TokenKind.Operator, "=");
                return new DestructureSyntax(variable, names, ParseExpression(depth: depth + 1));
            }
            var name = Expect(TokenKind.Identifier);
            TypeSyntax? type = TryRead(TokenKind.Colon) ? ParseType() : null;
            Expect(TokenKind.Operator, "=");
            return new VariableSyntax(name, type, ParseExpression(depth: depth + 1)) { IsConst = isConst };
        }

        ExpressionSyntax target;
        if (allowValue || Peek() is { Kind: TokenKind.Keyword, Text: "try" or "match" or "comptime" } or { Kind: TokenKind.LeftParenthesis })
            target = ParseExpression(depth: depth + 1);
        else
        {
            target = TryRead(TokenKind.Keyword, "new")
                ? ParseNew(depth)
                : ParseNamedExpression(TryReadSelf(out var self) ? self : Expect(TokenKind.Identifier), depth);
            target = ParsePostfix(target, depth);
        }
        if (Peek() is { Kind: TokenKind.Operator, Text: "=" or "+=" or "-=" or "*=" or "/=" or "%=" or
            "&=" or "|=" or "^=" or "<<=" or ">>=" } assignment)
        {
            Read();
            return new AssignmentSyntax(target, ParseExpression(depth: depth + 1)) { Operator = assignment };
        }
        if (allowValue)
            return new ExpressionStatementSyntax(target);
        if (target is InvocationSyntax call)
            return new CallStatementSyntax(call);
        if (target is TrySyntax or MatchSyntax or ComptimeAssertSyntax or ComptimeBlockSyntax or ComptimeExpressionSyntax)
            return new ExpressionStatementSyntax(target);
        throw Unexpected("'='");
    }

    private bool TryReadSelf(out Token self)
    {
        if (Peek() is { Kind: TokenKind.Keyword, Text: "self" } token)
        {
            Read();
            self = token;
            return true;
        }

        self = default;
        return false;
    }

    private ExpressionSyntax ParseNamedExpression(Token first, int depth)
    {
        var name = ParseName(first);
        if (TryParseExpressionTypeArguments(out var typeArgs))
        {
            if (Peek() is { Kind: TokenKind.LeftParenthesis })
                return new CallSyntax(name, ParseArguments(depth), typeArgs);
            if (first.Text != "self" && CanStartStructLiteral())
                return ParseStructLiteral(new TypeSyntax(name, 0) { TypeArguments = typeArgs }, depth);
            return new GenericNameSyntax(name, typeArgs!);
        }
        if (Peek() is { Kind: TokenKind.LeftParenthesis })
            return ParseCall(name, depth);
        if (first.Text != "self" && CanStartStructLiteral())
            return ParseStructLiteral(new TypeSyntax(name, 0), depth);
        return new NameSyntax(name);
    }

    private bool CanStartStructLiteral()
    {
        if (Peek() is not { Kind: TokenKind.LeftBrace })
            return false;
        Mark();
        Read(); // '{'
        var result = Peek() is { Kind: TokenKind.RightBrace }
            || (Peek() is { Kind: TokenKind.Identifier } && Read() is not null && Peek() is { Kind: TokenKind.Colon });
        Rewind();
        return result;
    }

    private StructLiteralSyntax ParseStructLiteral(TypeSyntax type, int depth)
    {
        var open = Expect(TokenKind.LeftBrace, "{");
        var fields = new List<FieldInitializerSyntax>();
        while (!TryRead(TokenKind.RightBrace))
        {
            var field = Expect(TokenKind.Identifier);
            Expect(TokenKind.Colon, ":");
            var value = ParseExpression(depth: depth + 1);
            fields.Add(new FieldInitializerSyntax(field, value));
            if (!TryRead(TokenKind.Comma))
            {
                Expect(TokenKind.RightBrace, "}");
                break;
            }
        }
        return new StructLiteralSyntax(open, type, fields);
    }

    private QualifiedName ParseName(Token first)
    {
        if (!TryRead(TokenKind.Dot))
            return new QualifiedName(first, []);

        var suffix = new List<Token>();
        do
        {
            suffix.Add(Expect(TokenKind.Identifier));
        }
        while (TryRead(TokenKind.Dot));

        return new QualifiedName(first, suffix);
    }

    private CallSyntax ParseCall(QualifiedName callee, int depth = 0) => new(callee, ParseArguments(depth));

    private TypeSyntax ParseType() => ParseType(0);

    private TypeSyntax ParseType(int depth)
    {
        if (depth >= ExpressionSyntax.MaxDepth)
            throw Unexpected("a type within the nesting limit");
        var isByRef = TryRead(TokenKind.Operator, "&");
        var isConst = TryRead(TokenKind.Keyword, "const");

        TypeSyntax type;
        if (Peek() is { Kind: TokenKind.LeftParenthesis } open)
        {
            var types = ParseParenthesizedList(() => ParseType(depth + 1));
            if (TryRead(TokenKind.Arrow))
            {
                TypeSyntax? result = TryRead(TokenKind.Identifier, "void") ? null : ParseType(depth + 1);
                type = new TypeSyntax(new QualifiedName(open, []), 0)
                {
                    FunctionParameters = types,
                    FunctionReturnBox = result is { } r ? new TypeSyntaxBox(r) : null,
                };
            }
            else if (types.Count == 1)
                type = types[0];
            else if (types.Count > 1)
            {
                type = new TypeSyntax(new QualifiedName(open, []), 0) { TupleElements = types };
            }
            else
                throw Unexpected("'->'");
        }
        else
        {
            var name = ParseName(Expect(TokenKind.Identifier));
            var arguments = Peek() is { Kind: TokenKind.Operator, Text: "<" } ? ParseTypeArguments(depth + 1) : null;
            type = new TypeSyntax(name, 0) { TypeArguments = arguments };
        }

        var nullable = TryRead(TokenKind.Question) || type.IsNullable;
        List<ArrayLayerSyntax>? layers = type.ArrayLayers?.ToList();
        if (layers is { Count: > 0 })
            layers[^1] = layers[^1] with { IsNullable = nullable };
        var elementNullable = layers is null ? nullable : type.ElementIsNullable;
        while (Peek() is { Kind: TokenKind.LeftBracket } opening)
        {
            Read();
            layers ??= [];
            if (layers.Count >= MaxArrayDepth)
                throw Unexpected("a type within the array nesting limit");
            ExpressionSyntax? fixedLength = null;
            int rank;
            if (Peek() is not { Kind: TokenKind.RightBracket or TokenKind.Comma })
            {
                fixedLength = ParseExpression(depth: depth + 1);
                Expect(TokenKind.RightBracket, "]");
                rank = 1;
            }
            else
            {
                rank = ParseArrayRank();
            }
            nullable = TryRead(TokenKind.Question);
            layers.Add(new ArrayLayerSyntax(rank, nullable, fixedLength));
        }

        return type with
        {
            ArrayDepth = layers?.Count ?? 0, IsNullable = nullable,
            ElementIsNullable = layers is not null && elementNullable,
            ArrayLayers = layers, IsConst = isConst || type.IsConst, IsByRef = isByRef || type.IsByRef,
        };
    }

    private int ParseArrayRank()
    {
        var rank = 1;
        while (TryRead(TokenKind.Comma))
            rank++;
        Expect(TokenKind.RightBracket, "]");
        return rank;
    }

    private ExpressionSyntax ParseNew(int depth)
    {
        var name = ParseName(Expect(TokenKind.Identifier));
        IReadOnlyList<TypeSyntax>? typeArgs = null;
        if (Peek() is { Kind: TokenKind.Operator, Text: "<" })
            typeArgs = ParseTypeArguments();
        if (!TryRead(TokenKind.LeftBracket))
            return new NewSyntax(name, ParseArguments(depth), typeArgs);

        var lengths = ParseSubscripts(depth);
        var ranks = new List<int> { lengths.Count };
        while (Peek() is { Kind: TokenKind.LeftBracket } opening)
        {
            Read();
            if (Peek() is not { Kind: TokenKind.RightBracket or TokenKind.Comma })
                return ParseIndex(BuildArray(), opening, depth);
            if (ranks.Count >= MaxArrayDepth)
                throw Unexpected("a type within the array nesting limit");
            var rank = ParseArrayRank();
            ranks.Add(rank);
        }
        return BuildArray();

        NewArraySyntax BuildArray() => new(name, ranks.Count, lengths[0], typeArgs)
        {
            Lengths = lengths, Ranks = ranks,
        };
    }

    private IndexSyntax ParseIndex(ExpressionSyntax receiver, Token opening, int depth)
    {
        var indices = ParseSubscripts(depth);
        return new IndexSyntax(receiver, opening, indices[0]) { Indices = indices };
    }

    private IReadOnlyList<ExpressionSyntax> ParseSubscripts(int depth)
    {
        var items = new List<ExpressionSyntax>();
        do
            items.Add(ParseExpression(depth: depth + 1));
        while (TryRead(TokenKind.Comma) && Peek() is not { Kind: TokenKind.RightBracket });
        Expect(TokenKind.RightBracket, "]");
        return items;
    }

    private ExpressionSyntax ParsePostfix(ExpressionSyntax receiver, int depth)
    {
        while (Peek() is { Kind: TokenKind.Dot or TokenKind.LeftBracket or TokenKind.LeftParenthesis } postfix)
        {
            if (postfix.Kind == TokenKind.LeftParenthesis)
            {
                receiver = new InvokeSyntax(receiver, postfix, ParseArguments(depth));
                continue;
            }
            Read();
            if (postfix.Kind == TokenKind.LeftBracket)
            {
                receiver = ParseIndex(receiver, postfix, depth);
                continue;
            }

            var member = Expect(TokenKind.Identifier);
            IReadOnlyList<TypeSyntax>? typeArgs = null;
            if (TryParseExpressionTypeArguments(out var parsedArgs))
                typeArgs = parsedArgs;
            receiver = Peek() is { Kind: TokenKind.LeftParenthesis }
                ? new MemberCallSyntax(receiver, member, ParseArguments(depth), typeArgs)
                : new FieldAccessSyntax(receiver, member) { TypeArguments = typeArgs };
        }

        return receiver;
    }

    private IReadOnlyList<ExpressionSyntax> ParseArguments(int depth) =>
        ParseParenthesizedList(() => ParseArgument(depth + 1));

    private ExpressionSyntax ParseArgument(int depth)
    {
        var start = Peek() ?? throw Unexpected("an argument");
        Token? name = TryReadNamedPrefix();
        if (Peek() is { Kind: TokenKind.Keyword, Text: "in" or "out" } modifier)
        {
            Read();
            if (modifier.Text == "out")
            {
                if (TryRead(TokenKind.Keyword, "var"))
                    return new ArgumentSyntax(start, name, ArgumentModifier.OutVariable, null, Expect(TokenKind.Identifier));
                if (TryRead(TokenKind.Identifier, "_"))
                    return new ArgumentSyntax(start, name, ArgumentModifier.OutDiscard, null, null);
            }
            return new ArgumentSyntax(start, name, modifier.Text == "out" ? ArgumentModifier.Out : ArgumentModifier.In,
                ParseExpression(depth: depth), null);
        }

        var value = ParseExpression(depth: depth);
        return name is null ? value : new ArgumentSyntax(start, name, ArgumentModifier.None, value, null);
    }

    private Token? TryReadNamedPrefix()
    {
        if (Peek() is not { Kind: TokenKind.Identifier } name)
            return null;
        Mark();
        Read();
        if (TryRead(TokenKind.Colon))
        {
            Commit();
            return name;
        }
        Rewind();
        return null;
    }

    private const int CastPrecedence = 12;

    private ExpressionSyntax ParseExpression(int minimumPrecedence = 1, int depth = 0)
    {
        if (depth >= ExpressionSyntax.MaxDepth)
            throw Unexpected("an expression within the nesting limit");

        var forbidCast = false;
        var grouped = false;
        var token = Peek() ?? throw Unexpected("an expression");
        ExpressionSyntax left;
        if (token is { Kind: TokenKind.Operator, Text: "&" })
        {
            Read();
            left = new RefSyntax(token, ParseExpression(CastPrecedence + 1, depth + 1));
            forbidCast = true;
        }
        else if (token is { Kind: TokenKind.Operator, Text: "+" or "-" or "!" or "~" })
        {
            Read();
            forbidCast = token.Text != "~";
            left = new UnarySyntax(token, ParseExpression(CastPrecedence + 1, depth + 1));
        }
        else if (token.Kind == TokenKind.LeftParenthesis)
        {
            var elements = ParseParenthesizedList(() => ParseExpression(depth: depth + 1));
            if (elements.Count == 0)
                throw Error(token, "Expected an expression inside parentheses.");
            grouped = true;
            if (elements.Count == 1)
                left = elements[0];
            else
            {
                left = new TupleSyntax(token, elements);
            }
        }
        else if (TryRead(TokenKind.Keyword, "new"))
            left = ParseNew(depth);
        else if (token is { Kind: TokenKind.Keyword, Text: "comptime" })
        {
            Read();
            if (Peek() is { Kind: TokenKind.LeftBrace })
                left = new ComptimeBlockSyntax(token, ParseValueBlock(depth + 1));
            else if (Peek() is { Kind: TokenKind.Identifier, Text: "assert" })
            {
                var assertTok = Read();
                left = new ComptimeAssertSyntax(token, ParseArguments(depth + 1));
            }
            else
                left = new ComptimeExpressionSyntax(token, ParseExpression(CastPrecedence, depth + 1));
        }
        else if (token is { Kind: TokenKind.Keyword, Text: "try" or "match" or "fn" })
        {
            Read();
            left = token.Text switch
            {
                "try" => ParseTry(token, depth + 1),
                "match" => ParseMatch(token, depth + 1),
                _ => ParseLambda(token, depth + 1),
            };
        }
        else if (token is { Kind: TokenKind.Identifier } or { Kind: TokenKind.Keyword, Text: "self" })
        {
            Read();
            left = ParseNamedExpression(token, depth);
        }
        else if (token.Kind is TokenKind.LiteralNumber or TokenKind.LiteralString or TokenKind.LiteralChar ||
            token is { Kind: TokenKind.Keyword, Text: "true" or "false" or "null" })
        {
            Read();
            left = new AtomSyntax(token);
        }
        else
            throw Unexpected("an expression");

        left = ParsePostfix(left, depth);

        while (Peek() is { } op)
        {
            if (op is { Kind: TokenKind.Keyword, Text: "as" })
            {
                if (CastPrecedence < minimumPrecedence)
                    break;
                if (forbidCast)
                    throw Error(op, "Use parentheses when combining a unary operator with 'as'.");
                Read();
                left = ParsePostfix(new CastSyntax(left, op, ParseType()), depth);
                continue;
            }

            var precedence = op switch
            {
                { Kind: TokenKind.Keyword, Text: "is" } => 7,
                { Kind: TokenKind.Operator } => op.Text switch
                {
                    "||" => 1, "&&" => 2, "|" => 3, "^" => 4, "&" => 5,
                    "==" or "!=" => 6, "<" or "<=" or ">" or ">=" => 7,
                    ".." or "..=" => 8, "<<" or ">>" => 9, "+" or "-" => 10,
                    "*" or "/" or "%" => 11,
                    _ => 0,
                },
                _ => 0,
            };
            if (precedence < minimumPrecedence)
                break;

            Read();
            if (op.Text == "is")
            {
                var type = ParseType();
                Token? name = Peek() is { Kind: TokenKind.Identifier } candidate && candidate.Position.Line == op.Position.Line
                    ? Read() : null;
                left = new IsPatternSyntax(left, op, type, name);
            }
            else
            {
                if (op.Text is ".." or "..=")
                {
                    if (left is RangeSyntax && !grouped)
                        throw Error(op, "Use parentheses to combine range operators.");
                    left = new RangeSyntax(left, op, ParseExpression(precedence + 1, depth + 1));
                }
                else
                {
                    left = new BinarySyntax(left, op, ParseExpression(precedence + 1, depth + 1));
                }
            }
            grouped = false;
            forbidCast = false;
        }

        return left;
    }


}

public sealed record CompilationUnitSyntax(IReadOnlyList<FunctionSyntax> Functions, IReadOnlyList<AggregateSyntax> Aggregates,
    IReadOnlyList<EnumSyntax> Enums, IReadOnlyList<InterfaceSyntax> Interfaces,
    ModuleDeclarationSyntax? Module = null, IReadOnlyList<ImportSyntax>? Imports = null);

public sealed record ModuleDeclarationSyntax(Token Keyword, QualifiedName Name);
public sealed record ImportSyntax(Token Keyword, QualifiedName Target, Token? Alias);
public enum ConstraintKind { Class, Struct, New, Type }
public sealed record ConstraintItemSyntax(ConstraintKind Kind, Token Token, TypeSyntax? Type);
public sealed record TypeConstraintSyntax(Token TypeParameter, IReadOnlyList<ConstraintItemSyntax> Constraints);

public sealed record FunctionSyntax(Token Name, IReadOnlyList<ParameterSyntax> Parameters, TypeSyntax? ReturnType,
    IReadOnlyList<StatementSyntax> Body, IReadOnlyList<Token>? TypeParameters = null,
    IReadOnlyList<TypeConstraintSyntax>? Constraints = null, ParameterSyntax? Receiver = null, bool IsConst = false)
{
    public bool IsComptime { get; init; }
    public MemberVisibility Visibility { get; init; } = MemberVisibility.Internal;
    public DeclarationModifiers Modifiers { get; init; }
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
    public IReadOnlyList<AttributeSyntax> ReturnAttributes { get; init; } = [];
    public IReadOnlyList<GenericParameterSyntax> GenericParameters { get; init; } = [];
}

public sealed record AggregateSyntax(Token Name, bool IsStruct, IReadOnlyList<TypeSyntax> Bases, IReadOnlyList<FieldSyntax> Fields,
    ConstructorSyntax? Constructor, IReadOnlyList<MethodSyntax> Methods,
    IReadOnlyList<Token>? TypeParameters = null, IReadOnlyList<TypeConstraintSyntax>? Constraints = null,
    bool IsRefStruct = false, IReadOnlyList<ConstructorSyntax>? Constructors = null)
{
    public MemberVisibility Visibility { get; init; } = MemberVisibility.Internal;
    public DeclarationModifiers Modifiers { get; init; }
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
    public IReadOnlyList<PropertySyntax> Properties { get; init; } = [];
    public ConstructorSyntax? StaticConstructor { get; init; }
    public IReadOnlyList<GenericParameterSyntax> GenericParameters { get; init; } = [];
}

public sealed record EnumSyntax(Token Name, IReadOnlyList<EnumMemberSyntax> Members)
{
    public MemberVisibility Visibility { get; init; } = MemberVisibility.Internal;
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
    public TypeSyntax? UnderlyingType { get; init; }
}

public sealed record EnumMemberSyntax(Token Name, Token? Value, bool Negative);
public sealed record InterfaceSyntax(Token Name, IReadOnlyList<InterfaceMethodSyntax> Methods,
    IReadOnlyList<Token>? TypeParameters = null, IReadOnlyList<TypeConstraintSyntax>? Constraints = null)
{
    public MemberVisibility Visibility { get; init; } = MemberVisibility.Internal;
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
    public IReadOnlyList<GenericParameterSyntax> GenericParameters { get; init; } = [];
    public IReadOnlyList<TypeSyntax> Bases { get; init; } = [];
}

public sealed record InterfaceMethodSyntax(Token Name, IReadOnlyList<ParameterSyntax> Parameters, TypeSyntax? ReturnType,
    IReadOnlyList<Token>? TypeParameters = null, IReadOnlyList<TypeConstraintSyntax>? Constraints = null, bool IsConst = false)
{
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
    public IReadOnlyList<AttributeSyntax> ReturnAttributes { get; init; } = [];
}

public sealed record MethodSyntax(Token Name, IReadOnlyList<ParameterSyntax> Parameters, TypeSyntax? ReturnType,
    MemberVisibility Visibility, MethodDispatch Dispatch, IReadOnlyList<StatementSyntax> Body,
    IReadOnlyList<Token>? TypeParameters = null, IReadOnlyList<TypeConstraintSyntax>? Constraints = null, bool IsConst = false)
{
    public DeclarationModifiers Modifiers { get; init; }
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
    public IReadOnlyList<AttributeSyntax> ReturnAttributes { get; init; } = [];
    public TypeSyntax? ExplicitInterface { get; init; }
    public bool IsOperator { get; init; }
}

public sealed record ConstructorSyntax(IReadOnlyList<ParameterSyntax> Parameters, BaseInitializerSyntax? BaseInitializer,
    IReadOnlyList<StatementSyntax> Body)
{
    public Token? Name { get; init; }
    public MemberVisibility Visibility { get; init; } = MemberVisibility.Private;
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
}

public enum ParameterModifier { None, Ref, Out, In, Params }
public enum ArgumentModifier { None, Out, In, OutVariable, OutDiscard }
public enum Variance { Invariant, In, Out }

[Flags]
public enum DeclarationModifiers { None = 0, Static = 1, Abstract = 2, Sealed = 4, Readonly = 8, Extern = 16 }

public sealed record ParameterSyntax(Token Name, TypeSyntax Type)
{
    public ParameterModifier Modifier { get; init; }
    public ExpressionSyntax? Default { get; init; }
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
}
public sealed record GenericParameterSyntax(Token Name, Variance Variance, bool IsConst = false, TypeSyntax? ValueType = null);
public sealed record AttributeSyntax(Token At, QualifiedName Name, IReadOnlyList<ExpressionSyntax> Arguments);
public sealed record AccessorSyntax(Token Keyword, MemberVisibility? Visibility, BlockSyntax? Body);
public sealed record PropertySyntax(Token Name, TypeSyntax Type, MemberVisibility Visibility, IReadOnlyList<AccessorSyntax> Accessors,
    IReadOnlyList<ParameterSyntax> IndexParameters, DeclarationModifiers Modifiers, IReadOnlyList<AttributeSyntax> Attributes);
public sealed record BaseInitializerSyntax(Token Keyword, IReadOnlyList<ExpressionSyntax> Arguments);
public sealed record FieldSyntax(Token Name, TypeSyntax Type, MemberVisibility Visibility)
{
    public DeclarationModifiers Modifiers { get; init; }
    public bool IsConst { get; init; }
    public ExpressionSyntax? Initializer { get; init; }
    public IReadOnlyList<AttributeSyntax> Attributes { get; init; } = [];
}
public enum MemberVisibility { Private, Protected, Public, Internal }
public enum MethodDispatch { NonVirtual, Virtual, Override }

public abstract record StatementSyntax;
public sealed record CallStatementSyntax(InvocationSyntax Call) : StatementSyntax;
public sealed record VariableSyntax(Token Name, TypeSyntax? Type, ExpressionSyntax Initializer) : StatementSyntax
{
    public bool IsConst { get; init; }
}
public sealed record DestructureSyntax(Token Keyword, IReadOnlyList<Token> Names, ExpressionSyntax Initializer) : StatementSyntax;
public sealed record ForSyntax(Token Keyword, Token Item, ExpressionSyntax Source, BlockSyntax Body) : StatementSyntax;
public sealed record ThrowSyntax(Token Keyword, ExpressionSyntax? Value) : StatementSyntax;
public sealed record ExpressionStatementSyntax(ExpressionSyntax Expression) : StatementSyntax;
public sealed record AssignmentSyntax(ExpressionSyntax Target, ExpressionSyntax Value) : StatementSyntax
{
    public Token? Operator { get; init; }
}
public sealed record ReturnSyntax(Token Keyword, ExpressionSyntax? Value) : StatementSyntax;
public sealed record BlockSyntax(Token OpenBrace, IReadOnlyList<StatementSyntax> Statements) : StatementSyntax;
public sealed record IfSyntax(Token Keyword, ExpressionSyntax Condition, BlockSyntax Body, StatementSyntax? Alternative) : StatementSyntax;
public sealed record WhileSyntax(Token Keyword, ExpressionSyntax Condition, BlockSyntax Body) : StatementSyntax;
public sealed record LoopJumpSyntax(Token Keyword, bool IsBreak) : StatementSyntax;
public sealed record DeferSyntax(Token Keyword, BlockSyntax Body) : StatementSyntax;

public abstract record ExpressionSyntax(Token Token)
{
    internal const int MaxDepth = 256;
}

public sealed record ComptimeExpressionSyntax(Token Keyword, ExpressionSyntax Expression) : ExpressionSyntax(Keyword);
public sealed record ComptimeBlockSyntax(Token Keyword, ValueBlockSyntax Body) : ExpressionSyntax(Keyword);
public sealed record ComptimeAssertSyntax(Token Keyword, IReadOnlyList<ExpressionSyntax> Arguments) : ExpressionSyntax(Keyword);
public sealed record FieldInitializerSyntax(Token Name, ExpressionSyntax Value);
public sealed record StructLiteralSyntax(Token OpenBrace, TypeSyntax Type, IReadOnlyList<FieldInitializerSyntax> Fields)
    : ExpressionSyntax(OpenBrace);
public sealed record AtomSyntax(Token Token) : ExpressionSyntax(Token);
public sealed record NameSyntax(QualifiedName Name) : ExpressionSyntax(Name.First);
public sealed record GenericNameSyntax(QualifiedName Name, IReadOnlyList<TypeSyntax> TypeArguments) : ExpressionSyntax(Name.First);
public sealed record FieldAccessSyntax(ExpressionSyntax Receiver, Token Field) : ExpressionSyntax(Field)
{
    public IReadOnlyList<TypeSyntax>? TypeArguments { get; init; }
}
public sealed record IndexSyntax(ExpressionSyntax Receiver, Token Opening, ExpressionSyntax Index) : ExpressionSyntax(Opening)
{
    public IReadOnlyList<ExpressionSyntax> Indices { get; init; } = [Index];
}
public sealed record NewArraySyntax(QualifiedName Element, int ArrayDepth, ExpressionSyntax Length,
    IReadOnlyList<TypeSyntax>? TypeArguments = null) : ExpressionSyntax(Element.First)
{
    public IReadOnlyList<ExpressionSyntax> Lengths { get; init; } = [Length];
    public IReadOnlyList<int> Ranks { get; init; } = [];
}
public abstract record InvocationSyntax(Token Token, IReadOnlyList<ExpressionSyntax> Arguments) : ExpressionSyntax(Token);
public sealed record CallSyntax(QualifiedName Callee, IReadOnlyList<ExpressionSyntax> Arguments,
    IReadOnlyList<TypeSyntax>? TypeArguments = null) : InvocationSyntax(Callee.First, Arguments);
public sealed record NewSyntax(QualifiedName ClassName, IReadOnlyList<ExpressionSyntax> Arguments,
    IReadOnlyList<TypeSyntax>? TypeArguments = null) : InvocationSyntax(ClassName.First, Arguments);
public sealed record MemberCallSyntax(ExpressionSyntax Receiver, Token Method, IReadOnlyList<ExpressionSyntax> Arguments,
    IReadOnlyList<TypeSyntax>? TypeArguments = null) : InvocationSyntax(Method, Arguments);
public sealed record InvokeSyntax(ExpressionSyntax Target, Token OpenParen, IReadOnlyList<ExpressionSyntax> Arguments)
    : InvocationSyntax(OpenParen, Arguments);
public sealed record UnarySyntax(Token Token, ExpressionSyntax Operand) : ExpressionSyntax(Token);
public sealed record RefSyntax(Token Keyword, ExpressionSyntax Operand) : ExpressionSyntax(Keyword);
public sealed record BinarySyntax(ExpressionSyntax Left, Token Token, ExpressionSyntax Right) : ExpressionSyntax(Token);
public sealed record CastSyntax(ExpressionSyntax Operand, Token Keyword, TypeSyntax TargetType) : ExpressionSyntax(Keyword);

public sealed record ArgumentSyntax(Token Token, Token? Name, ArgumentModifier Modifier, ExpressionSyntax? Value, Token? OutName)
    : ExpressionSyntax(Token);
public sealed record TupleSyntax(Token Token, IReadOnlyList<ExpressionSyntax> Elements) : ExpressionSyntax(Token);
public sealed record RangeSyntax(ExpressionSyntax Start, Token Operator, ExpressionSyntax End) : ExpressionSyntax(Operator);
public sealed record IsPatternSyntax(ExpressionSyntax Value, Token Keyword, TypeSyntax Type, Token? Name) : ExpressionSyntax(Keyword);
public sealed record LambdaParameterSyntax(Token Name, TypeSyntax? Type);
public sealed record LambdaSyntax(Token Keyword, IReadOnlyList<LambdaParameterSyntax> Parameters, TypeSyntax? ReturnType,
    BlockSyntax? Body, ExpressionSyntax? ExpressionBody) : ExpressionSyntax(Keyword);
public abstract record MatchPatternSyntax(Token Token);
public sealed record WildcardPatternSyntax(Token Wildcard) : MatchPatternSyntax(Wildcard);
public sealed record ConstantPatternSyntax(ExpressionSyntax Value) : MatchPatternSyntax(Value.Token);
public sealed record TypePatternSyntax(Token Name, TypeSyntax Type) : MatchPatternSyntax(Name);
public sealed record MatchArmSyntax(MatchPatternSyntax Pattern, ExpressionSyntax? Guard, ExpressionSyntax Result);
public sealed record MatchSyntax(Token Keyword, ExpressionSyntax Subject, IReadOnlyList<MatchArmSyntax> Arms)
    : ExpressionSyntax(Keyword);
public sealed record ValueBlockSyntax(BlockSyntax Block, ExpressionSyntax? Value);
public sealed record CatchSyntax(Token Keyword, Token? Name, TypeSyntax? Type, ExpressionSyntax? Guard, ValueBlockSyntax Body);
public sealed record TrySyntax(Token Keyword, ValueBlockSyntax Body, IReadOnlyList<CatchSyntax> Catches, BlockSyntax? Finally)
    : ExpressionSyntax(Keyword);

public sealed record ArrayLayerSyntax(int Rank, bool IsNullable, ExpressionSyntax? FixedLength = null);
public sealed record TypeSyntaxBox(TypeSyntax Value);

public readonly record struct TypeSyntax(QualifiedName Name, int ArrayDepth, bool IsNullable = false, bool ElementIsNullable = false)
{
    public ExpressionSyntax? ConstExpression { get; init; }
    public bool IsConstArg => ConstExpression is not null;
    public IReadOnlyList<TypeSyntax>? TypeArguments { get; init; }
    public IReadOnlyList<ArrayLayerSyntax>? ArrayLayers { get; init; }
    public IReadOnlyList<TypeSyntax>? TupleElements { get; init; }
    public bool IsConst { get; init; }
    public bool IsByRef { get; init; }
    public IReadOnlyList<TypeSyntax>? FunctionParameters { get; init; }
    public TypeSyntaxBox? FunctionReturnBox { get; init; }
    public TypeSyntax? FunctionReturn => FunctionReturnBox?.Value;
    public bool IsFunctionType => FunctionParameters is not null;

    public override string ToString()
    {
        var prefix = (IsByRef ? "&" : "") + (IsConst ? "const " : "");
        string text;
        if (FunctionParameters is { } fnParams)
        {
            var args = string.Join(", ", fnParams);
            var ret = FunctionReturn?.ToString() ?? "void";
            text = $"({args}) -> {ret}";
            if (IsNullable || ArrayDepth > 0)
                text = "(" + text + ")";
        }
        else if (TupleElements is { } elements)
        {
            text = "(" + string.Join(", ", elements) + ")";
        }
        else
        {
            text = Name.ToString();
            if (TypeArguments is { Count: > 0 } typeArgs)
                text += "<" + string.Join(", ", typeArgs) + ">";
        }
        if (ArrayDepth == 0)
            return prefix + (IsNullable ? text + "?" : text);
        if (ElementIsNullable)
            text += "?";
        if (ArrayLayers is { } layers)
            return prefix + text + string.Concat(layers.Select(layer =>
                "[" + new string(',', layer.Rank - 1) + "]" + (layer.IsNullable ? "?" : "")));
        text += string.Concat(Enumerable.Repeat("[]", ArrayDepth));
        return prefix + (IsNullable ? text + "?" : text);
    }
}

public sealed record QualifiedName(Token First, IReadOnlyList<Token> Suffix)
{
    public bool IsQualified => Suffix.Count != 0;

    public override string ToString() =>
        IsQualified ? string.Join(".", Suffix.Prepend(First).Select(static part => part.Text)) : First.Text;
}
