namespace Kern.Compiler;

public sealed partial class KernParser
{
    private static ParseException Error(Token token, string message) =>
        new(token.Position, $"{SourceLocations.Format(token.Position)}{message}");

    private MemberVisibility? ParseVisibility(bool topLevel = false)
    {
        if (Peek() is not { Kind: TokenKind.Keyword, Text: "public" or "private" or "protected" or "internal" } token)
            return null;
        if (topLevel && token.Text is "private" or "protected")
            throw Error(token, "Top-level declarations accept only public or internal visibility.");
        Read();
        return token.Text switch
        {
            "public" => MemberVisibility.Public,
            "private" => MemberVisibility.Private,
            "protected" => MemberVisibility.Protected,
            _ => MemberVisibility.Internal,
        };
    }

    private DeclarationModifiers ParseModifiers(DeclarationModifiers permitted)
    {
        var result = DeclarationModifiers.None;
        while (Peek() is { Kind: TokenKind.Keyword } token)
        {
            var modifier = token.Text switch
            {
                "static" => DeclarationModifiers.Static,
                "abstract" => DeclarationModifiers.Abstract,
                "sealed" => DeclarationModifiers.Sealed,
                "readonly" => DeclarationModifiers.Readonly,
                "extern" => DeclarationModifiers.Extern,
                _ => DeclarationModifiers.None,
            };
            if (modifier == DeclarationModifiers.None)
                return result;
            if ((permitted & modifier) == 0 || (result & modifier) != 0)
                throw Error(token, $"Unexpected modifier '{token.Text}'.");
            Read();
            result |= modifier;
        }
        return result;
    }

    private void CheckModifiers(DeclarationModifiers modifiers, DeclarationModifiers permitted)
    {
        if ((modifiers & ~permitted) != 0)
            throw Unexpected("a declaration compatible with its modifiers");
    }

    private IReadOnlyList<AttributeSyntax> ParseAttributes()
    {
        if (Peek() is not { Kind: TokenKind.At })
            return [];
        var attributes = new List<AttributeSyntax>();
        while (Peek() is { Kind: TokenKind.At } at)
        {
            Read();
            var name = ParseName(Expect(TokenKind.Identifier));
            attributes.Add(new AttributeSyntax(at, name,
                Peek() is { Kind: TokenKind.LeftParenthesis } ? ParseArguments(0) : []));
        }
        return attributes;
    }

    private (TypeSyntax? Type, IReadOnlyList<AttributeSyntax> Attributes) ParseReturnType()
    {
        if (!TryRead(TokenKind.Colon))
            return (null, []);
        var attributes = ParseAttributes();
        return (ParseType(), attributes);
    }

    private FunctionSyntax ParseFunction(MemberVisibility visibility, DeclarationModifiers modifiers,
        IReadOnlyList<AttributeSyntax> attributes)
    {
        CheckModifiers(modifiers, DeclarationModifiers.Extern);
        var comptimeToken = Peek();
        var isComptime = TryRead(TokenKind.Keyword, "comptime");
        if (isComptime && modifiers.HasFlag(DeclarationModifiers.Extern))
            throw Error(comptimeToken!.Value, "'extern' cannot be combined with 'comptime'.");
        var isConst = TryRead(TokenKind.Keyword, "const");
        Expect(TokenKind.Keyword, "fn");
        ParameterSyntax? receiver = null;
        if (TryRead(TokenKind.LeftParenthesis))
        {
            var nameToken = TryReadSelf(out var self) ? self : Expect(TokenKind.Identifier);
            Expect(TokenKind.Colon, ":");
            receiver = new ParameterSyntax(nameToken, ParseType());
            Expect(TokenKind.RightParenthesis, ")");
        }
        var name = Expect(TokenKind.Identifier);
        var typeParams = ParseOptionalTypeParameters();
        var parameters = ParseParameters();
        var (type, returnAttributes) = ParseReturnType();
        var constraints = ParseWhereConstraints();
        return new FunctionSyntax(name, parameters, type, ParseRoutineBody(modifiers), typeParams, constraints, receiver, isConst)
        {
            IsComptime = isComptime,
            Visibility = visibility,
            Modifiers = modifiers,
            Attributes = attributes,
            ReturnAttributes = returnAttributes,
        };
    }

    private IReadOnlyList<StatementSyntax> ParseRoutineBody(DeclarationModifiers modifiers)
    {
        if ((modifiers & (DeclarationModifiers.Abstract | DeclarationModifiers.Extern)) == 0)
            return ParseBody();
        if (Peek() is { Kind: TokenKind.LeftBrace })
            throw Unexpected("a bodyless declaration");
        TryRead(TokenKind.Semicolon);
        return [];
    }

    private AggregateSyntax ParseAggregate(bool isStruct, bool isRefStruct, MemberVisibility visibility,
        DeclarationModifiers modifiers, IReadOnlyList<AttributeSyntax> attributes)
    {
        CheckModifiers(modifiers, isStruct ? DeclarationModifiers.Readonly : DeclarationModifiers.Abstract | DeclarationModifiers.Sealed);
        var name = Expect(TokenKind.Identifier);
        var typeParams = ParseOptionalTypeParameters();
        var bases = ParseBases();
        var constraints = ParseWhereConstraints();
        Expect(TokenKind.LeftBrace, "{");
        var fields = new List<FieldSyntax>();
        var methods = new List<MethodSyntax>();
        var constructors = new List<ConstructorSyntax>();
        var properties = new List<PropertySyntax>();
        ConstructorSyntax? staticConstructor = null;
        while (!TryRead(TokenKind.RightBrace))
        {
            var memberAttributes = ParseAttributes();
            var explicitVisibility = ParseVisibility();
            var access = explicitVisibility ?? MemberVisibility.Private;
            var memberModifiers = ParseModifiers(DeclarationModifiers.Static | DeclarationModifiers.Abstract |
                DeclarationModifiers.Sealed | DeclarationModifiers.Extern);
            var dispatch = TryRead(TokenKind.Keyword, "virtual") ? MethodDispatch.Virtual
                : TryRead(TokenKind.Keyword, "override") ? MethodDispatch.Override : MethodDispatch.NonVirtual;
            var isConst = TryRead(TokenKind.Keyword, "const");
            if (TryRead(TokenKind.Keyword, "fn"))
            {
                methods.Add(ParseMethod(access, dispatch, isConst, memberModifiers, memberAttributes));
                continue;
            }
            if (Peek() is { Kind: TokenKind.Keyword, Text: "operator" } operatorKeyword)
            {
                Read();
                if (!memberModifiers.HasFlag(DeclarationModifiers.Static))
                    throw Error(operatorKeyword, "An operator declaration requires static.");
                var op = Expect(TokenKind.Operator);
                methods.Add(ParseMethodTail(op, access, dispatch, isConst, memberModifiers, memberAttributes) with { IsOperator = true });
                continue;
            }
            if (dispatch != MethodDispatch.NonVirtual)
                throw Unexpected("'fn'");
            if (TryReadSelf(out var self))
            {
                Expect(TokenKind.LeftBracket, "[");
                var indices = new List<ParameterSyntax>();
                do
                    indices.Add(ParseParameter());
                while (TryRead(TokenKind.Comma) && Peek() is not { Kind: TokenKind.RightBracket });
                Expect(TokenKind.RightBracket, "]");
                Expect(TokenKind.Colon, ":");
                properties.Add(ParseProperty(self, ParseType(), access, indices, memberModifiers, memberAttributes));
                continue;
            }

            if (Peek() is { Kind: TokenKind.Keyword, Text: "init" } old)
                throw Error(old, $"Use '{name.Text}(...)' to declare a constructor.");
            var member = Expect(TokenKind.Identifier);
            if (Peek() is { Kind: TokenKind.LeftParenthesis })
            {
                if (member.Text != name.Text)
                    throw Error(member, $"A constructor must be named '{name.Text}'.");
                if (isConst)
                    throw Error(member, "A constructor cannot be const.");
                CheckModifiers(memberModifiers, DeclarationModifiers.Static);
                var ctor = ParseConstructor(member, access, memberModifiers, memberAttributes);
                if (memberModifiers == DeclarationModifiers.Static)
                {
                    if (explicitVisibility is not null || staticConstructor is not null)
                        throw Error(member, "A type may declare one static constructor without a visibility modifier.");
                    staticConstructor = ctor;
                }
                else
                    constructors.Add(ctor);
                continue;
            }

            Expect(TokenKind.Colon, ":");
            var type = ParseType();
            if (Peek() is { Kind: TokenKind.LeftBrace })
            {
                if (isConst)
                    throw Error(member, "Use const on a method or field.");
                properties.Add(ParseProperty(member, type, access, [], memberModifiers, memberAttributes));
                continue;
            }

            CheckModifiers(memberModifiers, DeclarationModifiers.Static);
            ExpressionSyntax? initializer = null;
            if (TryRead(TokenKind.Operator, "="))
            {
                initializer = ParseExpression();
            }
            fields.Add(new FieldSyntax(member, type, access)
            {
                Modifiers = memberModifiers, IsConst = isConst, Initializer = initializer, Attributes = memberAttributes,
            });
            TryRead(TokenKind.Semicolon);
        }

        return new AggregateSyntax(name, isStruct, bases, fields, constructors.FirstOrDefault(), methods,
            typeParams, constraints, isRefStruct, constructors)
        {
            Visibility = visibility, Modifiers = modifiers, Attributes = attributes, Properties = properties,
            StaticConstructor = staticConstructor,
        };
    }

    private MethodSyntax ParseMethod(MemberVisibility access, MethodDispatch dispatch, bool isConst,
        DeclarationModifiers modifiers, IReadOnlyList<AttributeSyntax> attributes)
    {
        var name = ParseName(Expect(TokenKind.Identifier));
        TypeSyntax? explicitInterface = null;
        var method = name.First;
        if (TryParseExpressionTypeArguments(out var arguments, requireDot: true))
        {
            explicitInterface = new TypeSyntax(name, 0) { TypeArguments = arguments };
            Expect(TokenKind.Dot);
            method = Expect(TokenKind.Identifier);
        }
        else if (name.IsQualified)
        {
            explicitInterface = new TypeSyntax(new QualifiedName(name.First, name.Suffix.Take(name.Suffix.Count - 1).ToArray()), 0);
            method = name.Suffix[^1];
        }
        return ParseMethodTail(method, access, dispatch, isConst, modifiers, attributes) with
        {
            ExplicitInterface = explicitInterface,
        };
    }

    private MethodSyntax ParseMethodTail(Token method, MemberVisibility access, MethodDispatch dispatch, bool isConst,
        DeclarationModifiers modifiers, IReadOnlyList<AttributeSyntax> attributes)
    {
        var typeParams = ParseOptionalTypeParameters();
        var parameters = ParseParameters();
        var (type, returnAttributes) = ParseReturnType();
        var constraints = ParseWhereConstraints();
        return new MethodSyntax(method, parameters, type, access, dispatch, ParseRoutineBody(modifiers),
            typeParams, constraints, isConst)
        {
            Modifiers = modifiers, Attributes = attributes, ReturnAttributes = returnAttributes,
        };
    }

    private ConstructorSyntax ParseConstructor(Token name, MemberVisibility access, DeclarationModifiers modifiers,
        IReadOnlyList<AttributeSyntax> attributes)
    {
        var parameters = ParseParameters();
        BaseInitializerSyntax? initializer = null;
        if (TryRead(TokenKind.Colon))
            initializer = new BaseInitializerSyntax(Expect(TokenKind.Keyword, "base"), ParseArguments(0));
        if (modifiers == DeclarationModifiers.Static && (parameters.Count > 0 || initializer is not null))
            throw Error(name, "A static constructor cannot have parameters or a base initializer.");
        return new ConstructorSyntax(parameters, initializer, ParseBody())
        {
            Name = name, Visibility = access, Attributes = attributes,
        };
    }

    private PropertySyntax ParseProperty(Token name, TypeSyntax type, MemberVisibility access,
        IReadOnlyList<ParameterSyntax> indexParameters, DeclarationModifiers modifiers, IReadOnlyList<AttributeSyntax> attributes)
    {
        Expect(TokenKind.LeftBrace, "{");
        var accessors = new List<AccessorSyntax>();
        do
        {
            var visibility = ParseVisibility();
            var accessor = Expect(TokenKind.Identifier);
            if (accessor.Text is not ("get" or "set") || accessors.Any(item => item.Keyword.Text == accessor.Text))
                throw Error(accessor, "Expected a single get or set accessor.");
            var body = TryRead(TokenKind.Semicolon) ? null : ParseBlock(0);
            accessors.Add(new AccessorSyntax(accessor, visibility, body));
        }
        while (!TryRead(TokenKind.RightBrace));
        return new PropertySyntax(name, type, access, accessors, indexParameters, modifiers, attributes);
    }

    private InterfaceSyntax ParseInterface()
    {
        var name = Expect(TokenKind.Identifier);
        var typeParams = ParseGenericParameters(allowVariance: true);
        var bases = ParseBases();
        var constraints = ParseWhereConstraints();
        Expect(TokenKind.LeftBrace, "{");
        var methods = new List<InterfaceMethodSyntax>();
        while (!TryRead(TokenKind.RightBrace))
        {
            var attributes = ParseAttributes();
            var isConst = TryRead(TokenKind.Keyword, "const");
            Expect(TokenKind.Keyword, "fn");
            var method = Expect(TokenKind.Identifier);
            var methodParams = ParseOptionalTypeParameters();
            var parameters = ParseParameters();
            var (type, returnAttributes) = ParseReturnType();
            var methodConstraints = ParseWhereConstraints();
            TryRead(TokenKind.Semicolon);
            methods.Add(new InterfaceMethodSyntax(method, parameters, type, methodParams, methodConstraints, isConst)
            {
                Attributes = attributes, ReturnAttributes = returnAttributes,
            });
        }
        return new InterfaceSyntax(name, methods, typeParams.Select(parameter => parameter.Name).ToArray(), constraints)
        {
            GenericParameters = typeParams, Bases = bases,
        };
    }

    private IReadOnlyList<TypeSyntax> ParseBases()
    {
        if (!TryRead(TokenKind.Colon))
            return [];
        var bases = new List<TypeSyntax>();
        do
            bases.Add(ParseType());
        while (TryRead(TokenKind.Comma) && Peek() is not
            { Kind: TokenKind.LeftBrace } and not { Kind: TokenKind.Keyword, Text: "where" });
        return bases;
    }

    private IReadOnlyList<Token> ParseOptionalTypeParameters() =>
        ParseGenericParameters(allowVariance: false).Select(parameter => parameter.Name).ToArray();

    private IReadOnlyList<GenericParameterSyntax> ParseGenericParameters(bool allowVariance)
    {
        if (!TryRead(TokenKind.Operator, "<"))
            return [];
        var parameters = new List<GenericParameterSyntax>();
        do
        {
            var variance = Variance.Invariant;
            if (allowVariance && Peek() is { Kind: TokenKind.Keyword, Text: "in" or "out" } token)
            {
                Read();
                variance = token.Text == "in" ? Variance.In : Variance.Out;
            }
            parameters.Add(new GenericParameterSyntax(Expect(TokenKind.Identifier), variance));
        }
        while (TryRead(TokenKind.Comma) && !CanReadTypeClose);
        ReadTypeClose();
        return parameters;
    }

    private bool CanStartConstraint()
    {
        if (Peek() is { Kind: TokenKind.Keyword, Text: "const" })
        {
            Mark();
            Read();
            var canStart = Peek() is not { Kind: TokenKind.Keyword, Text: "fn" };
            Rewind();
            return canStart;
        }
        return Peek() is { Kind: TokenKind.Identifier or TokenKind.LeftParenthesis } or
            { Kind: TokenKind.Keyword, Text: "class" or "struct" or "new" or "ref" };
    }

    private IReadOnlyList<ParameterSyntax> ParseParameters() =>
        ParseParenthesizedList(ParseParameter);

    private ParameterSyntax ParseParameter()
    {
        var attributes = ParseAttributes();
        var name = Expect(TokenKind.Identifier);
        Expect(TokenKind.Colon, ":");
        var modifier = ParameterModifier.None;
        if (Peek() is { Kind: TokenKind.Keyword, Text: "out" or "in" or "params" } token)
        {
            Read();
            modifier = token.Text switch
            {
                "out" => ParameterModifier.Out,
                "in" => ParameterModifier.In,
                _ => ParameterModifier.Params,
            };
        }
        var type = ParseType();
        if (modifier == ParameterModifier.None && type.IsByRef)
            modifier = ParameterModifier.Ref;
        ExpressionSyntax? value = null;
        if (TryRead(TokenKind.Operator, "="))
        {
            value = ParseExpression();
        }
        return new ParameterSyntax(name, type) { Attributes = attributes, Modifier = modifier, Default = value };
    }

    private IReadOnlyList<T> ParseParenthesizedList<T>(Func<T> parse)
    {
        Expect(TokenKind.LeftParenthesis, "(");
        if (TryRead(TokenKind.RightParenthesis))
            return [];
        var values = new List<T>();
        do
        {
            values.Add(parse());
            if (!TryRead(TokenKind.Comma))
                break;
            if (TryRead(TokenKind.RightParenthesis))
                return values;
        }
        while (true);
        Expect(TokenKind.RightParenthesis, ")");
        return values;
    }
}
