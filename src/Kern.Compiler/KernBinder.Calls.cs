using System.Reflection;
using System.Reflection.Metadata;

namespace Kern.Compiler;

public sealed partial class KernBinder
{
    private sealed record PreboundArgumentSyntax(Token Token, BoundExpression Value) : ExpressionSyntax(Token);
    private sealed record ShapedArguments(BoundExpression[] Arguments, int[] Ranks, int Defaults, bool Expanded);

    private BoundExpression BindDefaultValue(ExpressionSyntax expression, KernType type, Token parameter, FileContext file)
    {
        if (type.IsByRef)
            throw Error(parameter, "A reference parameter cannot have a default value.");
        var scope = new RoutineScope(new BoundRoutine("<default>", null, [], type, MemberVisibility.Private, BoundSpan.From(parameter)), file);
        var value = FoldConstant(BindExpression(expression, scope, expectedType: type), parameter);
        if (value is not (BoundInteger or BoundReal or BoundString or BoundDecimal or BoundNull))
            throw Error(parameter, "A parameter default must be a compile-time constant.");
        return RequireType(parameter, type, value, "Default parameter value");
    }

    private static void CheckOutParameters(RoutineScope scope, BoundSpan span)
    {
        if (scope.Routine.Parameters.FirstOrDefault(parameter =>
            parameter.ParameterModifier == ParameterModifier.Out && scope.Unassigned.Contains(parameter)) is { } unset)
            throw Error(span, $"Out parameter '{unset.Name}' must be assigned before returning.");
    }

    private (BoundRoutine Routine, BoundExpression[] Arguments, KernType ReturnType, IReadOnlyList<KernType>? TypeArgs)
        BindShapedKernCall(IReadOnlyList<BoundRoutine> candidates, IReadOnlyList<ExpressionSyntax> arguments,
            IReadOnlyList<KernType> explicitTypes, BoundSpan site, RoutineScope scope, int depth,
            IReadOnlyDictionary<BoundTypeParameter, KernType> ownerMap, string name)
    {
        var selected = SelectShapedCandidate(candidates, candidate => BindCandidate(candidate).Shape, scope, site, name);
        var result = BindCandidate(selected);
        return (selected, result.Shape.Arguments, selected.Result.Substitute(result.Map), result.Types);

        (ShapedArguments Shape, IReadOnlyDictionary<BoundTypeParameter, KernType> Map, KernType[]? Types) BindCandidate(BoundRoutine candidate)
        {
            var map = new Dictionary<BoundTypeParameter, KernType>(ownerMap);
            if (explicitTypes.Count > 0)
            {
                if (candidate.TypeParameters.Count != explicitTypes.Count)
                    throw Error(site, "Incorrect number of explicit type arguments.");
                for (var i = 0; i < explicitTypes.Count; i++)
                    map[candidate.TypeParameters[i]] = explicitTypes[i];
            }
            else if (candidate.TypeParameters.Count > 0)
            {
                var slots = MapArguments(candidate.Parameters, arguments, site);
                for (var i = 0; i < arguments.Count; i++)
                {
                    if (arguments[i] is LambdaSyntax or ArgumentSyntax || IsNullLiteral(arguments[i]))
                        continue;
                    var type = candidate.Parameters[slots[i]].Type;
                    if (type.TypeParameter is not null || type.IsGenericInstance || type.ArrayDepth > 0)
                        TryInferTypeArgs(type, BindExpression(arguments[i], scope, depth + 1).Type, map);
                }
            }
            KernType[]? resolved = null;
            if (candidate.TypeParameters.Count > 0)
            {
                resolved = candidate.TypeParameters.Select(parameter => map.TryGetValue(parameter, out var actual)
                    ? actual : throw Error(site, $"Could not infer type argument for '{parameter.Name}'.")).ToArray();
                for (var i = 0; i < resolved.Length; i++)
                    ValidateKernTypeConstraints(candidate.TypeParameters[i], resolved[i], site.Start);
            }
            var parameters = candidate.Parameters.Select(parameter => parameter with { Type = parameter.Type.Substitute(map) }).ToArray();
            return (ShapeCall(parameters, arguments, scope, site, depth), map, resolved);
        }
    }

    private T SelectShapedCandidate<T>(IReadOnlyList<T> candidates, Func<T, ShapedArguments> bind, RoutineScope scope,
        BoundSpan site, string name) where T : class
    {
        T? best = null;
        ShapedArguments? bestShape = null;
        CompilationException? firstFailure = null;
        var ambiguous = false;
        foreach (var candidate in candidates)
        {
            var saved = SaveCandidateState(scope);
            try
            {
                var shape = bind(candidate);
                var comparison = bestShape is null ? -1 : CompareRanks(shape.Ranks, bestShape.Ranks);
                if (comparison == 0 && bestShape is not null)
                {
                    comparison = shape.Expanded.CompareTo(bestShape.Expanded);
                    if (comparison == 0)
                        comparison = shape.Defaults.CompareTo(bestShape.Defaults);
                }
                if (comparison < 0)
                {
                    best = candidate;
                    bestShape = shape;
                    ambiguous = false;
                }
                else if (comparison == 0)
                    ambiguous = true;
            }
            catch (CompilationException error)
            {
                firstFailure ??= error;
            }
            finally
            {
                saved();
            }
        }
        if (ambiguous)
            throw Error(site, $"Ambiguous overload for '{name}'.");
        return best ?? throw firstFailure ?? Error(site, $"No supported overload for '{name}'.");
    }

    private Action SaveCandidateState(RoutineScope scope)
    {
        var names = scope.Names.Variables.Keys.ToHashSet(StringComparer.Ordinal);
        var localCount = scope.Locals.Count;
        var captures = new HashSet<BoundVariable>(scope.Captures);
        var unassigned = new HashSet<BoundVariable>(scope.Unassigned);
        var narrowed = new HashSet<BoundVariable>(scope.NarrowedNonNull);
        var lambdas = scope.Routine.Owner?.LambdaMethods ?? scope.File.Module.Lambdas;
        var lambdaCount = lambdas.Count;
        return () =>
        {
            foreach (var key in scope.Names.Variables.Keys.Where(key => !names.Contains(key)).ToArray())
                scope.Names.Variables.Remove(key);
            scope.Locals.RemoveRange(localCount, scope.Locals.Count - localCount);
            scope.Captures.Clear();
            scope.Captures.UnionWith(captures);
            scope.Unassigned = unassigned;
            scope.NarrowedNonNull = narrowed;
            lambdas.RemoveRange(lambdaCount, lambdas.Count - lambdaCount);
        };
    }

    private static int[] MapArguments(IReadOnlyList<BoundVariable> parameters, IReadOnlyList<ExpressionSyntax> arguments, BoundSpan site)
    {
        var slots = new int[arguments.Count];
        var named = false;
        var next = 0;
        var chosen = new HashSet<int>();
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] is ArgumentSyntax { Name: { } name })
            {
                named = true;
                var index = 0;
                while (index < parameters.Count && parameters[index].Name != name.Text)
                    index++;
                if (index == parameters.Count)
                    throw Error(name, $"Unknown named parameter '{name.Text}'.");
                if (!chosen.Add(index))
                    throw Error(name, $"Parameter '{name.Text}' already has an argument.");
                slots[i] = index;
            }
            else
            {
                if (named)
                    throw Error(arguments[i].Token, "A positional argument cannot follow a named argument.");
                if (next >= parameters.Count)
                    throw Error(site, "Too many arguments.");
                slots[i] = next;
                chosen.Add(next);
                if (parameters[next].ParameterModifier != ParameterModifier.Params)
                    next++;
            }
        }
        return slots;
    }

    private ShapedArguments ShapeCall(IReadOnlyList<BoundVariable> parameters, IReadOnlyList<ExpressionSyntax> syntax,
        RoutineScope scope, BoundSpan site, int depth)
    {
        var slots = MapArguments(parameters, syntax, site);
        var args = new BoundExpression[parameters.Count];
        var evaluated = new BoundExpression[syntax.Count];
        var ranks = new int[syntax.Count];
        var expanded = new List<BoundExpression>();
        var elementSlots = new HashSet<int>();
        var assigned = new List<BoundVariable>();
        var usedExpansion = false;
        for (var i = 0; i < syntax.Count; i++)
        {
            var parameter = parameters[slots[i]];
            var wrapped = syntax[i] as ArgumentSyntax;
            var expression = wrapped?.Value ?? syntax[i];
            KernType expected = parameter.Type;
            if (parameter.ParameterModifier == ParameterModifier.Params && wrapped?.Name is null)
            {
                var single = slots.Count(slot => slot == slots[i]) == 1;
                var arrayArgument = single && IsNormalParamsArgument(expression, expected, scope, depth);
                if (!arrayArgument)
                {
                    expected = expected.ElementType;
                    usedExpansion = true;
                    elementSlots.Add(i);
                }
            }

            BoundExpression argument;
            if (parameter.ParameterModifier is ParameterModifier.Out or ParameterModifier.In)
                argument = BindReferenceArgument(parameter, wrapped, scope, assigned, depth, syntax[i].Token);
            else
            {
                if (wrapped is { Modifier: not ArgumentModifier.None })
                    throw Error(wrapped.Token, $"Parameter '{parameter.Name}' does not accept this reference modifier.");
                argument = BindExpression(expression, scope, depth + 1, expected);
            }
            ranks[i] = RankShapedArgument(expression, argument, expected);
            evaluated[i] = RequireType(syntax[i].Token, expected, argument, "Argument");
        }

        var reordered = slots.Zip(slots.Skip(1)).Any(pair => pair.First > pair.Second);
        var prelude = new List<BoundDeclaration>();
        for (var i = 0; i < evaluated.Length; i++)
        {
            var value = evaluated[i];
            if (reordered)
            {
                var temp = NewTemporary(scope, value.Type, value.Span);
                prelude.Add(new BoundDeclaration(temp, value, value.Span));
                value = new BoundVariablePlace(temp, value.Span);
            }
            if (elementSlots.Contains(i))
                expanded.Add(value);
            else
                args[slots[i]] = value;
        }
        var defaults = 0;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is not null)
                continue;
            if (parameters[i].ParameterModifier == ParameterModifier.Params)
            {
                args[i] = new BoundArrayLiteral(parameters[i].Type, expanded, site);
                usedExpansion = true;
            }
            else
            {
                args[i] = parameters[i].DefaultValue ?? throw Error(site, $"Missing argument '{parameters[i].Name}'.");
                defaults++;
            }
        }
        if (prelude.Count > 0)
            args[0] = new BoundSequence(prelude, args[0], site);
        foreach (var variable in assigned)
        {
            scope.Unassigned.Remove(variable);
            scope.NarrowedNonNull.Remove(variable);
        }
        return new ShapedArguments(args, ranks, defaults, usedExpansion);
    }

    private static int RankShapedArgument(ExpressionSyntax syntax, BoundExpression value, KernType expected)
    {
        var atom = syntax is UnarySyntax { Token.Text: "+" or "-", Operand: AtomSyntax operand } ? operand : syntax as AtomSyntax;
        if (atom is { Token.Kind: TokenKind.LiteralNumber } && ReadNumericParts(atom.Token.Text) is { Suffix.Length: 0 } literal)
        {
            var natural = literal.IsFloating ? PrimitiveTypeCode.Double : PrimitiveTypeCode.Int64;
            if (expected.NonNullable.Primitive != natural)
                return 1;
        }
        return value.Type == expected ? 0 : 1;
    }

    private bool IsNormalParamsArgument(ExpressionSyntax expression, KernType array, RoutineScope scope, int depth)
    {
        var restore = SaveCandidateState(scope);
        try
        {
            return IsAssignable(array, BindExpression(expression, scope, depth + 1, array).Type);
        }
        catch (CompilationException)
        {
            return false;
        }
        finally
        {
            restore();
        }
    }

    private BoundRef BindReferenceArgument(BoundVariable parameter, ArgumentSyntax? arg, RoutineScope scope,
        List<BoundVariable> assigned, int depth, Token site)
    {
        var readOnly = parameter.ParameterModifier == ParameterModifier.In;
        var underlying = parameter.Type.WithoutByRef.WithoutConst;
        BoundPlace place;
        if (!readOnly && arg is { Modifier: ArgumentModifier.OutVariable or ArgumentModifier.OutDiscard })
        {
            var variable = arg.OutName is { } name ? DeclareLocal(name, underlying, scope) : NewTemporary(scope, underlying, BoundSpan.From(site));
            scope.Unassigned.Add(variable);
            place = new BoundVariablePlace(variable, variable.Span);
            assigned.Add(variable);
        }
        else
        {
            if (arg?.Modifier != (readOnly ? ArgumentModifier.In : ArgumentModifier.Out))
                throw Error(site, $"Parameter '{parameter.Name}' requires {(readOnly ? "in" : "out")}.");
            if (!readOnly && arg.Value is NameSyntax { Name.IsQualified: false } named &&
                scope.Names.Find(named.Name.First.Text) is { } variable)
            {
                RegisterLambdaCapture(variable, scope, site);
                place = new BoundVariablePlace(variable, BoundSpan.From(site));
                if (variable.IsReadOnlyBinding || variable.ParameterModifier == ParameterModifier.In || variable.IsParameter && !variable.Type.IsByRef)
                    throw Error(site, "An out argument must be writable.");
                if (variable.Type.IsByRef)
                    place = new BoundDeref(place, place.Span);
                assigned.Add(variable);
            }
            else
            {
                var value = BindExpression(arg.Value!, scope, depth + 1);
                place = value as BoundPlace ?? throw Error(site, "A reference argument requires a place.");
            }
        }
        if (place.Type.WithoutConst != underlying || (!readOnly && place.Type.IsConst))
            throw Error(site, $"Reference argument requires '{underlying}', found '{place.Type}'.");
        return new BoundRef(place, BoundSpan.From(site), parameter.Type);
    }

    private static bool HasParamArray(ParameterInfo parameter) => parameter.CustomAttributes.Any(attribute =>
        attribute.AttributeType.FullName == "System.ParamArrayAttribute");

    private BoundVariable[] ImportClrCallParameters(MethodBase method, Dictionary<Type, KernType>? map, Token site)
    {
        return method.GetParameters().Select((parameter, i) =>
        {
            if (!TryImportClrTypeWithMap(parameter.ParameterType, NullableMetadata.IsParameterNullable(parameter),
                    NullableMetadata.IsArrayElementNullable(parameter), map, out var type, out var reason))
                throw Error(site, $"Unsupported CLR parameter '{parameter.Name}': {reason}.");
            type = NullableMetadata.ApplyArrayLayers(type, parameter);
            var modifier = parameter.IsOut ? ParameterModifier.Out : parameter.IsIn && type.IsByRef ? ParameterModifier.In
                : type.IsByRef ? ParameterModifier.Ref : HasParamArray(parameter) ? ParameterModifier.Params : ParameterModifier.None;
            if (modifier == ParameterModifier.In)
                type = type.AsForcedConst;
            return new BoundVariable(parameter.Name ?? $"arg{i}", type, i, true, BoundSpan.From(site))
            {
                ParameterModifier = modifier,
                DefaultValue = parameter.HasDefaultValue ? ImportClrDefault(parameter.RawDefaultValue, type, site) : null,
            };
        }).ToArray();
    }

    private static BoundExpression ImportClrDefault(object? value, KernType type, Token site)
    {
        var span = BoundSpan.From(site);
        var underlying = type.NonNullable;
        BoundExpression result = value switch
        {
            null when type.IsNullable => new BoundNull(type, span),
            null when type.IsReferenceType => new BoundNull(type.AsNullable, span),
            string text => new BoundString(text, span),
            float single => new BoundReal(single, underlying, span),
            double real => new BoundReal(real, underlying, span),
            decimal money => new BoundDecimal(money, span),
            ulong number => new BoundInteger(unchecked((long)number), underlying, span),
            byte or sbyte or short or ushort or int or uint or long or char or bool =>
                new BoundInteger(Convert.ToInt64(value), underlying, span),
            _ => throw Error(site, "Unsupported CLR parameter default."),
        };
        return type.IsNullable && !result.Type.IsNullable ? ConvertAssignable(type, result) : result;
    }

    private (ShapedArguments Shape, KernType Result, IReadOnlyList<KernType>? TypeArguments) BindClrCallShape(
        MethodInfo method, IReadOnlyList<ExpressionSyntax> arguments, Token site, RoutineScope scope, int depth,
        Dictionary<Type, KernType>? parentMap, IReadOnlyList<KernType> explicitTypes)
    {
        var map = parentMap;
        KernType[]? typeArgs = null;
        if (method.IsGenericMethod)
        {
            if (explicitTypes.Count > 0)
            {
                var generic = method.GetGenericArguments();
                if (generic.Length != explicitTypes.Count)
                    throw Error(site, "Incorrect number of explicit CLR type arguments.");
                map = parentMap is null ? [] : new Dictionary<Type, KernType>(parentMap);
                typeArgs = explicitTypes.ToArray();
                for (var i = 0; i < generic.Length; i++)
                    map[generic[i]] = typeArgs[i];
            }
            else
            {
                var placeholders = method.GetParameters().Select(_ => (BoundExpression)new BoundNull(KernType.Object.AsNullable,
                    BoundSpan.From(site))).ToArray();
                var parameters = method.GetParameters();
                for (var i = 0; i < arguments.Count; i++)
                {
                    var syntax = arguments[i];
                    var slot = syntax is ArgumentSyntax { Name: { } name }
                        ? Array.FindIndex(parameters, parameter => parameter.Name == name.Text) : i;
                    if (slot < 0 || slot >= placeholders.Length)
                        continue;
                    var value = syntax is ArgumentSyntax wrapped ? wrapped.Value : syntax;
                    if (value is not null && value is not LambdaSyntax && !IsNullLiteral(value))
                        placeholders[slot] = BindExpression(value, scope, depth + 1);
                }
                if (!TryInferClrMethodTypeArgs(method, placeholders, parentMap, out map, out typeArgs))
                    throw Error(site, "Could not infer generic CLR method arguments.");
            }
            ValidateClrMethodTypeConstraints(method, typeArgs, site);
        }
        else if (explicitTypes.Count > 0)
            throw Error(site, "The CLR method is not generic.");

        var result = KernType.Void;
        if (!IsClrVoid(method.ReturnType) && !TryImportClrTypeWithMap(method.ReturnType, NullableMetadata.IsReturnNullable(method),
                NullableMetadata.IsArrayElementNullable(method), map, out result, out var reason))
            throw Error(site, $"Unsupported CLR result: {reason}.");
        result = NullableMetadata.ApplyArrayLayers(result, method.ReturnParameter);
        return (ShapeCall(ImportClrCallParameters(method, map, site), arguments, scope, BoundSpan.From(site), depth), result, typeArgs);
    }

    private static void RegisterLambdaCapture(BoundVariable variable, RoutineScope scope, Token site)
    {
        if (scope.LambdaParent is null || scope.Locals.Contains(variable) || scope.Routine.Parameters.Contains(variable))
            return;
        if (variable.Type.IsByRef || variable.Type.IsByRefLike || variable.Type.IsRange)
            throw Error(site, $"Cannot capture '{variable.Name}' of type '{variable.Type}'.");
        if (scope.LambdaParent.Unassigned.Contains(variable))
            throw Error(site, $"Cannot capture unassigned variable '{variable.Name}'.");
        RegisterLambdaCapture(variable, scope.LambdaParent, site);
        scope.Captures.Add(variable);
    }

    private BoundExpression BindLambda(LambdaSyntax syntax, RoutineScope outer, int depth, KernType? expected)
    {
        var span = BoundSpan.From(syntax.Keyword);
        var target = expected is { IsDelegate: true } delegateType ? delegateType.NonNullable : (KernType?)null;
        var signature = target is { } contextual ? ExtractDelegateSignature(contextual, syntax.Keyword) : default;
        if (target is not null && signature.Item1.Length != syntax.Parameters.Count)
            throw Error(syntax.Keyword, "Lambda parameter count does not match the target delegate.");
        var parameters = new BoundVariable[syntax.Parameters.Count];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = syntax.Parameters[i];
            var type = parameter.Type is { } annotation ? ResolveType(annotation, outer.File)
                : target is not null ? signature.Item1[i] : throw Error(parameter.Name, "Lambda parameter requires a type or a target delegate.");
            if (target is not null && signature.Item1[i] != type)
                throw Error(parameter.Name, "Lambda parameter type does not match the target delegate.");
            parameters[i] = new BoundVariable(parameter.Name.Text, type, i, true, BoundSpan.From(parameter.Name));
        }

        var annotatedResult = syntax.ReturnType is { } returnType ? ResolveType(returnType, outer.File) :
            target is not null ? signature.Item2 : (KernType?)null;
        if (target is not null && annotatedResult != signature.Item2)
            throw Error(syntax.Keyword, "Lambda return type does not match the target delegate.");
        var module = outer.File.Module;
        var owner = outer.Routine.Owner;
        var lambdas = owner?.LambdaMethods ?? module.Lambdas;
        var routine = new BoundRoutine($"<lambda{lambdas.Count}>", owner, parameters,
            annotatedResult ?? KernType.Void, MemberVisibility.Private, span)
        {
            ModuleName = module.Name, Modifiers = DeclarationModifiers.Static, TypeParameters = outer.Routine.TypeParameters,
        };
        lambdas.Add(routine);
        var scope = new RoutineScope(routine, outer.File) { LambdaParent = outer, Names = new NameScope(outer.Names) };
        foreach (var parameter in parameters)
            if (!scope.Names.Variables.TryAdd(parameter.Name, parameter))
                throw Error(parameter.Span, $"Duplicate lambda parameter '{parameter.Name}'.");

        if (syntax.ExpressionBody is { } expression)
        {
            var body = BindBranchValue(expression, scope, depth + 1, annotatedResult);
            routine.Result = annotatedResult ?? body.Type;
            routine.Body = routine.Result.IsVoid
                ? [new BoundExpressionStatement(body, body.Span)]
                : [new BoundReturn(RequireType(syntax.Keyword, routine.Result, body, "Lambda result"), body.Span)];
        }
        else
        {
            scope.InferLambdaResult = annotatedResult is null;
            routine.Body = BindStatements(syntax.Body!.Statements, scope);
            if (!routine.Result.IsVoid && (routine.Body.Count == 0 || routine.Body[^1].FallsThrough))
                throw Error(syntax.Keyword, "Lambda must return a value.");
        }
        routine.Locals = scope.Locals;
        if (target is null)
        {
            var takes = parameters.Select(parameter => parameter.Type).ToList();
            if (!routine.Result.IsVoid)
                takes.Add(routine.Result);
            foreach (var type in takes)
                RejectByRefOrByRefLikeTypeArg(type, syntax.Keyword);
            var name = routine.Result.IsVoid
                ? parameters.Length == 0 ? "System.Action" : $"System.Action`{takes.Count}"
                : $"System.Func`{takes.Count}";
            target = new KernType(default, clrType: FindClrType(name, syntax.Keyword) ??
                throw Error(syntax.Keyword, "Lambda arity is outside the supported delegate range."), genericArguments: takes.ToArray());
        }
        if (scope.Captures.Count > 0)
            return new BoundLambda(routine, target.Value, scope.Captures.ToArray(), span);
        var typeArguments = routine.TypeParameters.Select(parameter => new KernType(default, typeParameter: parameter)).ToArray();
        return new BoundDelegateCreate(routine, null, null, target.Value, span, typeArguments)
        {
            StaticOwnerType = owner is { TypeParameters.Count: > 0 }
                ? new KernType(default, owner, genericArguments: owner.TypeParameters.Select(parameter =>
                    new KernType(default, typeParameter: parameter)).ToArray())
                : null,
        };
    }
}
