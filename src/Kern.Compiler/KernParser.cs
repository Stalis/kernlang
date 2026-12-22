namespace Kern.Compiler;

public sealed class KernParser(ITokenStream tokens) : Parser(tokens)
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
            if (TryRead(TokenKind.Keyword, "class"))
                aggregates.Add(ParseAggregate(isStruct: false, isRefStruct: false));
            else if (TryRead(TokenKind.Keyword, "ref"))
            {
                Expect(TokenKind.Keyword, "struct");
                aggregates.Add(ParseAggregate(isStruct: true, isRefStruct: true));
            }
            else if (TryRead(TokenKind.Keyword, "struct"))
                aggregates.Add(ParseAggregate(isStruct: true, isRefStruct: false));
            else if (TryRead(TokenKind.Keyword, "enum"))
                enums.Add(ParseEnum());
            else if (TryRead(TokenKind.Keyword, "interface"))
                interfaces.Add(ParseInterface());
            else
                functions.Add(ParseFunction());
        }

        return new CompilationUnitSyntax(functions, aggregates, enums, interfaces, module, imports);
    }

    private FunctionSyntax ParseFunction()
    {
        var isConst = TryRead(TokenKind.Keyword, "const");
        Expect(TokenKind.Keyword, "fn");
        ParameterSyntax? receiver = null;
        if (TryRead(TokenKind.LeftParenthesis))
        {
            var recvName = Peek() is { Kind: TokenKind.Keyword, Text: "self" } selfToken ? Read()!.Value : Expect(TokenKind.Identifier);
            Expect(TokenKind.Colon, ":");
            var recvType = ParseType();
            Expect(TokenKind.RightParenthesis, ")");
            receiver = new ParameterSyntax(recvName, recvType);
        }
        var name = Expect(TokenKind.Identifier);
        var typeParams = ParseOptionalTypeParameters();
        var parameters = ParseParameters();
        TypeSyntax? result = TryRead(TokenKind.Colon) ? ParseType() : null;
        var constraints = ParseWhereConstraints();
        return new FunctionSyntax(name, parameters, result, ParseBody(), typeParams, constraints, receiver, isConst);
    }

    private AggregateSyntax ParseAggregate(bool isStruct, bool isRefStruct)
    {
        var name = Expect(TokenKind.Identifier);
        var typeParams = ParseOptionalTypeParameters();
        var bases = new List<TypeSyntax>();
        if (TryRead(TokenKind.Colon))
        {
            do
                bases.Add(ParseType());
            while (TryRead(TokenKind.Comma));
        }
        var constraints = ParseWhereConstraints();
        Expect(TokenKind.LeftBrace, "{");
        var fields = new List<FieldSyntax>();
        var methods = new List<MethodSyntax>();
        var constructors = new List<ConstructorSyntax>();
        while (!TryRead(TokenKind.RightBrace))
        {
            var visibility = TryRead(TokenKind.Keyword, "public") ? MemberVisibility.Public
                : TryRead(TokenKind.Keyword, "protected") ? MemberVisibility.Protected : MemberVisibility.Private;
            var dispatch = TryRead(TokenKind.Keyword, "virtual") ? MethodDispatch.Virtual
                : TryRead(TokenKind.Keyword, "override") ? MethodDispatch.Override : MethodDispatch.NonVirtual;
            var isConst = TryRead(TokenKind.Keyword, "const");
            if ((dispatch != MethodDispatch.NonVirtual || isConst) && Peek() is not { Kind: TokenKind.Keyword, Text: "fn" })
                throw Unexpected("'fn'");
            if (TryRead(TokenKind.Keyword, "fn"))
            {
                var method = Expect(TokenKind.Identifier);
                var methodTypeParams = ParseOptionalTypeParameters();
                var parameters = ParseParameters();
                TypeSyntax? result = TryRead(TokenKind.Colon) ? ParseType() : null;
                var methodConstraints = ParseWhereConstraints();
                methods.Add(new MethodSyntax(method, parameters, result, visibility, dispatch, ParseBody(),
                    methodTypeParams, methodConstraints, isConst));
            }
            else if (visibility != MemberVisibility.Private || Peek() is { Kind: TokenKind.Identifier })
            {
                var field = Expect(TokenKind.Identifier);
                Expect(TokenKind.Colon, ":");
                fields.Add(new FieldSyntax(field, ParseType(), visibility));
                TryRead(TokenKind.Semicolon);
            }
            else if (TryRead(TokenKind.Keyword, "init"))
            {
                constructors.Add(ParseConstructor());
            }
            else
            {
                throw Unexpected("a field, 'fn', 'init', or '}'");
            }
        }

        return new AggregateSyntax(name, isStruct, bases, fields, constructors.FirstOrDefault(), methods,
            typeParams, constraints, isRefStruct, constructors);
    }

    private InterfaceSyntax ParseInterface()
    {
        var name = Expect(TokenKind.Identifier);
        var typeParams = ParseOptionalTypeParameters();
        var constraints = ParseWhereConstraints();
        Expect(TokenKind.LeftBrace, "{");
        var methods = new List<InterfaceMethodSyntax>();
        while (!TryRead(TokenKind.RightBrace))
        {
            var isConst = TryRead(TokenKind.Keyword, "const");
            Expect(TokenKind.Keyword, "fn");
            var method = Expect(TokenKind.Identifier);
            var methodTypeParams = ParseOptionalTypeParameters();
            var parameters = ParseParameters();
            TypeSyntax? result = TryRead(TokenKind.Colon) ? ParseType() : null;
            var methodConstraints = ParseWhereConstraints();
            Expect(TokenKind.Semicolon, ";");
            methods.Add(new InterfaceMethodSyntax(method, parameters, result, methodTypeParams, methodConstraints, isConst));
        }
        return new InterfaceSyntax(name, methods, typeParams, constraints);
    }

    private IReadOnlyList<Token> ParseOptionalTypeParameters()
    {
        if (!TryRead(TokenKind.Operator, "<"))
            return [];
        var list = new List<Token>();
        do
            list.Add(Expect(TokenKind.Identifier));
        while (TryRead(TokenKind.Comma));
        Expect(TokenKind.Operator, ">");
        return list;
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
            while (TryRead(TokenKind.Comma));
            result.Add(new TypeConstraintSyntax(typeParam, items));
        }
        return result;
    }

    private IReadOnlyList<TypeSyntax> ParseTypeArguments()
    {
        Expect(TokenKind.Operator, "<");
        var args = new List<TypeSyntax>();
        do
            args.Add(ParseType());
        while (TryRead(TokenKind.Comma));
        Expect(TokenKind.Operator, ">");
        return args;
    }

    private bool TryParseExpressionTypeArguments(out IReadOnlyList<TypeSyntax>? args)
    {
        args = null;
        if (Peek() is not { Kind: TokenKind.Operator, Text: "<" })
            return false;

        Mark();
        try
        {
            var parsed = ParseTypeArguments();
            if (Peek() is { Kind: TokenKind.LeftParenthesis or TokenKind.Dot })
            {
                Commit();
                args = parsed;
                return true;
            }
            Rewind();
            return false;
        }
        catch (ParseException)
        {
            Rewind();
            return false;
        }
    }

    private EnumSyntax ParseEnum()
    {
        var name = Expect(TokenKind.Identifier);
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
        return new EnumSyntax(name, members);
    }

    private ConstructorSyntax ParseConstructor()
    {
        var parameters = ParseParameters();
        BaseInitializerSyntax? baseInitializer = null;
        if (TryRead(TokenKind.Colon))
            baseInitializer = new BaseInitializerSyntax(Expect(TokenKind.Keyword, "base"), ParseArguments(0));

        return new ConstructorSyntax(parameters, baseInitializer, ParseBody());
    }

    private IReadOnlyList<ParameterSyntax> ParseParameters()
    {
        Expect(TokenKind.LeftParenthesis, "(");
        if (TryRead(TokenKind.RightParenthesis))
            return [];

        var parameters = new List<ParameterSyntax>();
        do
        {
            var name = Expect(TokenKind.Identifier);
            Expect(TokenKind.Colon, ":");
            parameters.Add(new ParameterSyntax(name, ParseType()));
        }
        while (TryRead(TokenKind.Comma));

        Expect(TokenKind.RightParenthesis, ")");
        return parameters;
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

    private StatementSyntax ParseStatement(int depth)
    {
        if (depth >= MaxBlockDepth)
            throw Unexpected("a statement within the block nesting limit");

        if (Peek() is { Kind: TokenKind.LeftBrace })
            return ParseBlock(depth);
        if (Peek() is { Kind: TokenKind.Keyword, Text: "if" or "while" } control)
        {
            Read();
            var condition = ParseExpression();
            var body = ParseBlock(depth);
            if (control.Text == "while")
                return new WhileSyntax(control, condition, body);

            StatementSyntax? alternative = null;
            if (TryRead(TokenKind.Keyword, "else"))
                alternative = Peek() is { Kind: TokenKind.Keyword, Text: "if" } ? ParseStatement(depth + 1) : ParseBlock(depth);
            return new IfSyntax(control, condition, body, alternative);
        }

        if (Peek() is { Kind: TokenKind.Keyword, Text: "break" or "continue" } jump)
        {
            Read();
            return new LoopJumpSyntax(jump, IsBreak: jump.Text == "break");
        }

        if (Peek() is { Kind: TokenKind.Keyword, Text: "defer" } defer)
        {
            Read();
            return new DeferSyntax(defer, ParseBlock(depth));
        }

        if (Peek() is { Kind: TokenKind.Keyword, Text: "return" } keyword)
        {
            Read();
            var value = IsEnd || Peek() is { Kind: TokenKind.Semicolon or TokenKind.RightBrace } ? null : ParseExpression();
            return new ReturnSyntax(keyword, value);
        }

        if (TryRead(TokenKind.Keyword, "var"))
        {
            var name = Expect(TokenKind.Identifier);
            TypeSyntax? type = TryRead(TokenKind.Colon) ? ParseType() : null;
            Expect(TokenKind.Operator, "=");
            return new VariableSyntax(name, type, ParseExpression());
        }

        var target = TryRead(TokenKind.Keyword, "new")
            ? ParseNew(0)
            : ParseNamedExpression(TryReadSelf(out var self) ? self : Expect(TokenKind.Identifier), 0);
        target = ParsePostfix(target, 0);
        if (target is InvocationSyntax call)
            return new CallStatementSyntax(call);

        Expect(TokenKind.Operator, "=");
        return new AssignmentSyntax(target, ParseExpression());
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
            return new GenericNameSyntax(name, typeArgs!);
        }
        return Peek() is { Kind: TokenKind.LeftParenthesis } ? ParseCall(name, depth) : new NameSyntax(name);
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

    private TypeSyntax ParseType()
    {
        var isByRef = TryRead(TokenKind.Keyword, "ref");
        var isConst = TryRead(TokenKind.Keyword, "const");

        if (Peek() is { Kind: TokenKind.LeftParenthesis } open)
        {
            Read();
            var paramTypes = new List<TypeSyntax>();
            if (!TryRead(TokenKind.RightParenthesis))
            {
                do
                    paramTypes.Add(ParseType());
                while (TryRead(TokenKind.Comma));
                Expect(TokenKind.RightParenthesis, ")");
            }
            Expect(TokenKind.Arrow, "->");
            TypeSyntax? retType = null;
            if (!TryRead(TokenKind.Identifier, "void"))
                retType = ParseType();
            var fnNullable = TryRead(TokenKind.Question);
            return new TypeSyntax(new QualifiedName(open, []), 0, fnNullable, false)
            {
                IsConst = isConst,
                IsByRef = isByRef,
                FunctionParameters = paramTypes,
                FunctionReturnBox = retType is { } r ? new TypeSyntaxBox(r) : null,
            };
        }

        var name = ParseName(Expect(TokenKind.Identifier));
        IReadOnlyList<TypeSyntax>? typeArgs = null;
        if (Peek() is { Kind: TokenKind.Operator, Text: "<" })
            typeArgs = ParseTypeArguments();
        var elementNullable = TryRead(TokenKind.Question);
        var arrayDepth = 0;
        var arrayNullable = false;
        while (Peek() is { Kind: TokenKind.LeftBracket })
        {
            if (++arrayDepth > MaxArrayDepth)
                throw Unexpected("a type within the array nesting limit");
            Read();
            Expect(TokenKind.RightBracket, "]");
            arrayNullable = TryRead(TokenKind.Question);
        }
        return arrayDepth == 0
            ? new TypeSyntax(name, 0, elementNullable, false) { TypeArguments = typeArgs, IsConst = isConst, IsByRef = isByRef }
            : new TypeSyntax(name, arrayDepth, arrayNullable, elementNullable) { TypeArguments = typeArgs, IsConst = isConst, IsByRef = isByRef };
    }

    private ExpressionSyntax ParseNew(int depth)
    {
        var name = ParseName(Expect(TokenKind.Identifier));
        IReadOnlyList<TypeSyntax>? typeArgs = null;
        if (Peek() is { Kind: TokenKind.Operator, Text: "<" })
            typeArgs = ParseTypeArguments();
        if (!TryRead(TokenKind.LeftBracket))
            return new NewSyntax(name, ParseArguments(depth), typeArgs);

        var length = ParseExpression(depth: depth + 1);
        Expect(TokenKind.RightBracket, "]");
        var arrayDepth = 1;
        while (Peek() is { Kind: TokenKind.LeftBracket } opening)
        {
            Read();
            if (!TryRead(TokenKind.RightBracket))
                return ParseIndex(new NewArraySyntax(name, arrayDepth, length, typeArgs), opening, depth);
            if (++arrayDepth > MaxArrayDepth)
                throw Unexpected("a type within the array nesting limit");
        }
        return new NewArraySyntax(name, arrayDepth, length, typeArgs);
    }

    private IndexSyntax ParseIndex(ExpressionSyntax receiver, Token opening, int depth)
    {
        var index = ParseExpression(depth: depth + 1);
        Expect(TokenKind.RightBracket, "]");
        return new IndexSyntax(receiver, opening, index);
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
                : new FieldAccessSyntax(receiver, member);
        }

        return receiver;
    }

    private IReadOnlyList<ExpressionSyntax> ParseArguments(int depth)
    {
        Expect(TokenKind.LeftParenthesis, "(");

        if (TryRead(TokenKind.RightParenthesis))
            return [];

        var arguments = new List<ExpressionSyntax>();
        do
        {
            arguments.Add(ParseExpression(depth: depth + 1));
        }
        while (TryRead(TokenKind.Comma));

        Expect(TokenKind.RightParenthesis, ")");

        return arguments;
    }

    private ExpressionSyntax ParseExpression(int minimumPrecedence = 1, int depth = 0)
    {
        if (depth >= ExpressionSyntax.MaxDepth)
            throw Unexpected("an expression within the nesting limit");

        ExpressionSyntax left;
        if (Peek() is { Kind: TokenKind.Keyword, Text: "ref" } refKw)
        {
            Read();
            left = new RefSyntax(refKw, ParseExpression(7, depth + 1));
        }
        else if (Peek() is { Kind: TokenKind.Operator, Text: "+" or "-" or "!" } unary)
        {
            Read();
            left = new UnarySyntax(unary, ParseExpression(7, depth + 1));
        }
        else if (TryRead(TokenKind.LeftParenthesis))
        {
            left = ParseExpression(1, depth + 1);
            Expect(TokenKind.RightParenthesis, ")");
        }
        else if (TryRead(TokenKind.Keyword, "new"))
        {
            left = ParseNew(depth);
        }
        else if (Peek() is { } identifier && (identifier.Kind == TokenKind.Identifier ||
            identifier is { Kind: TokenKind.Keyword, Text: "self" }))
        {
            Read();
            left = ParseNamedExpression(identifier, depth);
        }
        else if (Peek() is { } atom && (atom.Kind is TokenKind.LiteralNumber or TokenKind.LiteralString or TokenKind.LiteralChar ||
            atom is { Kind: TokenKind.Keyword, Text: "true" or "false" or "null" }))
        {
            Read();
            left = new AtomSyntax(atom);
        }
        else
        {
            throw Unexpected("an expression");
        }

        left = ParsePostfix(left, depth);

        while (Peek() is { } op)
        {
            if (op is { Kind: TokenKind.Keyword, Text: "as" })
            {
                if (7 < minimumPrecedence)
                    break;
                Read();
                left = new CastSyntax(left, op, ParseType());
                left = ParsePostfix(left, depth);
                continue;
            }
            if (op.Kind != TokenKind.Operator)
                break;
            var precedence = op.Text switch
            {
                "||" => 1,
                "&&" => 2,
                "==" or "!=" => 3,
                "<" or "<=" or ">" or ">=" => 4,
                "+" or "-" => 5,
                "*" or "/" or "%" => 6,
                _ => 0,
            };
            if (precedence < minimumPrecedence)
                break;

            Read();
            left = new BinarySyntax(left, op, ParseExpression(precedence + 1, depth + 1));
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
    IReadOnlyList<TypeConstraintSyntax>? Constraints = null, ParameterSyntax? Receiver = null, bool IsConst = false);
public sealed record AggregateSyntax(Token Name, bool IsStruct, IReadOnlyList<TypeSyntax> Bases, IReadOnlyList<FieldSyntax> Fields,
    ConstructorSyntax? Constructor, IReadOnlyList<MethodSyntax> Methods,
    IReadOnlyList<Token>? TypeParameters = null, IReadOnlyList<TypeConstraintSyntax>? Constraints = null,
    bool IsRefStruct = false, IReadOnlyList<ConstructorSyntax>? Constructors = null);
public sealed record EnumSyntax(Token Name, IReadOnlyList<EnumMemberSyntax> Members);
public sealed record EnumMemberSyntax(Token Name, Token? Value, bool Negative);
public sealed record InterfaceSyntax(Token Name, IReadOnlyList<InterfaceMethodSyntax> Methods,
    IReadOnlyList<Token>? TypeParameters = null, IReadOnlyList<TypeConstraintSyntax>? Constraints = null);
public sealed record InterfaceMethodSyntax(Token Name, IReadOnlyList<ParameterSyntax> Parameters, TypeSyntax? ReturnType,
    IReadOnlyList<Token>? TypeParameters = null, IReadOnlyList<TypeConstraintSyntax>? Constraints = null, bool IsConst = false);
public sealed record MethodSyntax(Token Name, IReadOnlyList<ParameterSyntax> Parameters, TypeSyntax? ReturnType,
    MemberVisibility Visibility, MethodDispatch Dispatch, IReadOnlyList<StatementSyntax> Body,
    IReadOnlyList<Token>? TypeParameters = null, IReadOnlyList<TypeConstraintSyntax>? Constraints = null, bool IsConst = false);
public sealed record ConstructorSyntax(IReadOnlyList<ParameterSyntax> Parameters, BaseInitializerSyntax? BaseInitializer,
    IReadOnlyList<StatementSyntax> Body);
public sealed record ParameterSyntax(Token Name, TypeSyntax Type);
public sealed record BaseInitializerSyntax(Token Keyword, IReadOnlyList<ExpressionSyntax> Arguments);
public sealed record FieldSyntax(Token Name, TypeSyntax Type, MemberVisibility Visibility);
public enum MemberVisibility { Private, Protected, Public }
public enum MethodDispatch { NonVirtual, Virtual, Override }

public abstract record StatementSyntax;
public sealed record CallStatementSyntax(InvocationSyntax Call) : StatementSyntax;
public sealed record VariableSyntax(Token Name, TypeSyntax? Type, ExpressionSyntax Initializer) : StatementSyntax;
public sealed record AssignmentSyntax(ExpressionSyntax Target, ExpressionSyntax Value) : StatementSyntax;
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

public sealed record AtomSyntax(Token Token) : ExpressionSyntax(Token);
public sealed record NameSyntax(QualifiedName Name) : ExpressionSyntax(Name.First);
public sealed record GenericNameSyntax(QualifiedName Name, IReadOnlyList<TypeSyntax> TypeArguments) : ExpressionSyntax(Name.First);
public sealed record FieldAccessSyntax(ExpressionSyntax Receiver, Token Field) : ExpressionSyntax(Field);
public sealed record IndexSyntax(ExpressionSyntax Receiver, Token Opening, ExpressionSyntax Index) : ExpressionSyntax(Opening);
public sealed record NewArraySyntax(QualifiedName Element, int ArrayDepth, ExpressionSyntax Length,
    IReadOnlyList<TypeSyntax>? TypeArguments = null) : ExpressionSyntax(Element.First);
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

public sealed record TypeSyntaxBox(TypeSyntax Value);

public readonly record struct TypeSyntax(QualifiedName Name, int ArrayDepth, bool IsNullable = false, bool ElementIsNullable = false)
{
    public IReadOnlyList<TypeSyntax>? TypeArguments { get; init; }
    public bool IsConst { get; init; }
    public bool IsByRef { get; init; }
    public IReadOnlyList<TypeSyntax>? FunctionParameters { get; init; }
    public TypeSyntaxBox? FunctionReturnBox { get; init; }
    public TypeSyntax? FunctionReturn => FunctionReturnBox?.Value;
    public bool IsFunctionType => FunctionParameters is not null;

    public override string ToString()
    {
        var prefix = (IsByRef ? "ref " : "") + (IsConst ? "const " : "");
        if (FunctionParameters is { } fnParams)
        {
            var args = string.Join(", ", fnParams);
            var ret = FunctionReturn?.ToString() ?? "void";
            var fnText = $"({args}) -> {ret}";
            return prefix + (IsNullable ? fnText + "?" : fnText);
        }
        var text = Name.ToString();
        if (TypeArguments is { Count: > 0 } typeArgs)
            text += "<" + string.Join(", ", typeArgs) + ">";
        if (ArrayDepth > 0)
        {
            if (ElementIsNullable)
                text += "?";
            text += string.Concat(Enumerable.Repeat("[]", ArrayDepth));
        }
        return prefix + (IsNullable ? text + "?" : text);
    }
}

public sealed record QualifiedName(Token First, IReadOnlyList<Token> Suffix)
{
    public bool IsQualified => Suffix.Count != 0;

    public override string ToString() =>
        IsQualified ? string.Join(".", Suffix.Prepend(First).Select(static part => part.Text)) : First.Text;
}
