using System.Reflection;
using System.Reflection.Metadata;

namespace Kern.Compiler;

public sealed partial class KernBinder
{
    private KernType TupleType(IReadOnlyList<KernType> elements, Token token)
    {
        foreach (var element in elements)
            RejectByRefOrByRefLikeTypeArg(element, token);
        if (elements.Count <= 7)
        {
            var definition = FindClrType($"System.ValueTuple`{elements.Count}", token)
                ?? throw Error(token, "Cannot resolve System.ValueTuple.");
            return new KernType(default, clrType: definition, genericArguments: elements.ToArray());
        }

        var rest = TupleType(elements.Skip(7).ToArray(), token);
        var longTuple = FindClrType("System.ValueTuple`8", token)
            ?? throw Error(token, "Cannot resolve System.ValueTuple.");
        return new KernType(default, clrType: longTuple, genericArguments: elements.Take(7).Append(rest).ToArray());
    }

    private BoundExpression BindTuple(TupleSyntax tuple, RoutineScope scope, int depth, KernType? expected)
    {
        var targets = expected is { ClrType.FullName: { } name } type && name.StartsWith("System.ValueTuple`", StringComparison.Ordinal)
            ? FlattenTuple(type).ToArray() : [];
        var items = tuple.Elements.Select((element, i) => BindExpression(element, scope, depth + 1,
            targets.Length == tuple.Elements.Count ? targets[i] : null)).ToArray();
        return BuildTuple(items, tuple.Token);
    }

    private static IEnumerable<KernType> FlattenTuple(KernType tuple) =>
        tuple.GenericArguments.Count == 8
            ? tuple.GenericArguments.Take(7).Concat(FlattenTuple(tuple.GenericArguments[7]))
            : tuple.GenericArguments;

    private BoundExpression BuildTuple(IReadOnlyList<BoundExpression> items, Token token, bool range = false)
    {
        var type = TupleType(items.Select(item => item.Type).ToArray(), token);
        var typeDefinition = type.ClrType!;
        var values = items.Count <= 7 ? items : items.Take(7).Append(BuildTuple(items.Skip(7).ToArray(), token)).ToArray();
        return new BoundNewClr(typeDefinition.GetConstructors().Single(ctor => ctor.GetParameters().Length == values.Count),
            typeDefinition, values, range ? type.AsRange : type, BoundSpan.From(token));
    }

    private static BoundExpression TupleItem(BoundExpression tuple, int index)
    {
        if (index >= 7)
            return TupleItem(ReadTupleField(tuple, "Rest", 7), index - 7);
        return ReadTupleField(tuple, $"Item{index + 1}", index);
    }

    private static BoundExpression ReadTupleField(BoundExpression tuple, string name, int index)
    {
        var definition = tuple.Type.ClrType!;
        return new BoundClrFieldPlace(definition.GetField(name)!, definition, tuple, tuple.Type.GenericArguments[index], tuple.Span);
    }

    private static BoundVariable DeclareLocal(Token name, KernType type, RoutineScope scope, bool readOnly = false)
    {
        if (scope.Names.Find(name.Text) is not null)
            throw Error(name, $"Duplicate variable '{name.Text}'.");
        var local = new BoundVariable(name.Text, type, scope.Locals.Count, false, BoundSpan.From(name))
        {
            IsReadOnlyBinding = readOnly,
        };
        scope.Locals.Add(local);
        scope.Names.Variables.Add(local.Name, local);
        return local;
    }

    private IReadOnlyList<BoundStatement> BindDestructureItems(DestructureSyntax syntax, RoutineScope scope)
    {
        var expression = BindExpression(syntax.Initializer, scope);
        if (expression.Type.IsRange || expression.Type.ClrType?.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) != true ||
            FlattenTuple(expression.Type).Count() != syntax.Names.Count)
            throw Error(syntax.Keyword, $"Expected a tuple with {syntax.Names.Count} elements.");
        var span = BoundSpan.From(syntax.Keyword);
        var temp = NewTemporary(scope, expression.Type, span);
        var place = new BoundVariablePlace(temp, span);
        var statements = new List<BoundStatement> { new BoundDeclaration(temp, expression, span) };
        for (var i = 0; i < syntax.Names.Count; i++)
        {
            var value = TupleItem(place, i);
            var isConst = syntax.Keyword.Text == "const";
            var symbol = DeclareLocal(syntax.Names[i], isConst ? value.Type.AsConst : value.Type, scope, isConst);
            statements.Add(new BoundDeclaration(symbol, value, symbol.Span));
        }
        return statements;
    }

    private BoundStatement BindDestructure(DestructureSyntax syntax, RoutineScope scope) =>
        new BoundBlock(BindDestructureItems(syntax, scope), BoundSpan.From(syntax.Keyword));

    private BoundExpression BindRange(RangeSyntax syntax, RoutineScope scope, int depth)
    {
        var left = BindExpression(syntax.Start, scope, depth + 1);
        var right = BindExpression(syntax.End, scope, depth + 1, left.Type.IsInteger ? left.Type : null);
        if (IsNumericLiteral(syntax.Start) && right.Type.IsInteger && left.Type != right.Type)
            left = BindExpression(syntax.Start, scope, depth + 1, right.Type);
        if (!left.Type.IsInteger || left.Type != right.Type)
            throw Error(syntax.Operator, "A range requires matching integer endpoints.");
        return BuildTuple([left, right, new BoundInteger(syntax.Operator.Text == "..=" ? 1 : 0, KernType.Boolean, left.Span)],
            syntax.Operator, range: true);
    }

    private BoundStatement BindFor(ForSyntax syntax, RoutineScope scope)
    {
        var source = BindExpression(syntax.Source, scope);
        var span = BoundSpan.From(syntax.Keyword);
        var input = NewTemporary(scope, source.Type, span);
        var place = new BoundVariablePlace(input, span);
        var setup = new List<BoundStatement> { new BoundDeclaration(input, source, span) };
        var entry = new List<BoundStatement>();
        BoundExpression value;
        BoundExpression condition;
        if (source.Type.IsRange)
        {
            var lower = TupleItem(place, 0);
            var upper = TupleItem(place, 1);
            var inclusive = TupleItem(place, 2);
            var cursor = NewTemporary(scope, lower.Type, span);
            var live = NewTemporary(scope, KernType.Boolean, span);
            var current = new BoundVariablePlace(cursor, span);
            var active = new BoundVariablePlace(live, span);
            var below = Compare(current, BoundBinaryOperator.Less, upper);
            var equal = Compare(current, BoundBinaryOperator.Equal, upper);
            setup.Add(new BoundDeclaration(cursor, lower, span));
            setup.Add(new BoundDeclaration(live,
                Compare(below, BoundBinaryOperator.LogicalOr, Compare(inclusive, BoundBinaryOperator.LogicalAnd, equal)), span));
            value = current;
            condition = active;
            entry.Add(new BoundIf(equal,
                new BoundBlock([new BoundAssignment(active, new BoundInteger(0, KernType.Boolean, span), span)], span),
                new BoundBlock([
                    new BoundAssignment(current, Increment(current), span),
                    new BoundAssignment(active, Compare(
                        Compare(current, BoundBinaryOperator.Less, upper), BoundBinaryOperator.LogicalOr,
                        Compare(inclusive, BoundBinaryOperator.LogicalAnd, Compare(current, BoundBinaryOperator.Equal, upper))), span),
                ], span), span));
        }
        else if (source.Type is { ArrayRank: 1, IsNullable: false })
        {
            var index = NewTemporary(scope, new KernType(PrimitiveTypeCode.Int64), span);
            var position = new BoundVariablePlace(index, span);
            setup.Add(new BoundDeclaration(index, new BoundInteger(0, index.Type, span), span));
            value = new BoundIndex(place, position, span);
            condition = Compare(position, BoundBinaryOperator.Less, new BoundArrayLength(place, span));
            entry.Add(new BoundAssignment(position, Increment(position), span));
        }
        else
        {
            (condition, value) = BindEnumerator(source.Type, place, setup, scope, syntax.Keyword);
        }

        var oldNames = scope.Names;
        var before = new HashSet<BoundVariable>(scope.NarrowedNonNull);
        var assigned = new HashSet<BoundVariable>();
        CollectAssignedVariables(syntax.Body, scope, assigned);
        scope.NarrowedNonNull.ExceptWith(assigned);
        scope.Names = new NameScope(oldNames);
        var beforeLoop = new HashSet<BoundVariable>(scope.Unassigned);
        scope.LoopDepth++;
        var item = DeclareLocal(syntax.Item, value.Type, scope, readOnly: true);
        var body = BindBlock(syntax.Body, scope);
        scope.LoopDepth--;
        scope.Unassigned.UnionWith(beforeLoop);
        scope.Names = oldNames;
        scope.NarrowedNonNull = before;
        scope.NarrowedNonNull.ExceptWith(assigned);
        var statements = new List<BoundStatement> { new BoundDeclaration(item, value, span) };
        statements.AddRange(entry);
        statements.Add(body);
        setup.Add(new BoundWhile(condition, new BoundBlock(statements, span), span));
        return new BoundBlock(setup, span);
    }

    private static BoundBinary Compare(BoundExpression left, BoundBinaryOperator op, BoundExpression right) =>
        new(left, op, right, KernType.Boolean, left.Span);

    private static BoundBinary Increment(BoundExpression value) =>
        new(value, BoundBinaryOperator.Add, new BoundInteger(1, value.Type, value.Span), value.Type, value.Span);

    private (BoundExpression Condition, BoundExpression Value) BindEnumerator(KernType source, BoundExpression place,
        List<BoundStatement> setup, RoutineScope scope, Token site)
    {
        if (source.IsNullable || source.ArrayDepth != 0)
            throw Error(site, $"Cannot enumerate '{source}'.");
        var span = BoundSpan.From(site);
        var genericEnumerable = FindClrType("System.Collections.Generic.IEnumerable`1", site)!;
        var enumerable = FindClrType("System.Collections.IEnumerable", site)!;
        var enumerator = FindClrType("System.Collections.IEnumerator", site)!;
        var disposable = FindClrType("System.IDisposable", site)!;
        var candidates = new List<KernType>();

        if (source.ClrType is { } clr)
        {
            var map = BuildClrGenericMap(clr, source.GenericArguments);
            foreach (var contract in clr.GetInterfaces().Prepend(clr))
                if (KernType.SameClrType(contract, genericEnumerable) &&
                    TryImportClrTypeWithMap(contract, false, false, map, out var imported, out _))
                    candidates.Add(imported);
        }
        if (source.Aggregate is { } aggregate)
            candidates.AddRange(aggregate.ClrInterfaceTypes.Where(contract => KernType.SameClrType(contract.ClrType, genericEnumerable))
                .Select(contract => contract.Substitute(BuildTypeMap(aggregate.TypeParameters, source.GenericArguments))));
        var generic = candidates.Distinct().ToArray();
        if (generic.Length > 1)
            throw Error(site, "The source implements more than one IEnumerable<T>.");
        var enumerableType = generic.Length == 1 ? generic[0] : new KernType(default, clrType: enumerable);
        if (generic.Length == 0 && !IsAssignable(enumerableType, source))
            throw Error(site, $"'{source}' does not implement IEnumerable.");
        var enumeratorType = generic.Length == 1
            ? new KernType(default, clrType: FindClrType("System.Collections.Generic.IEnumerator`1", site),
                genericArguments: generic[0].GenericArguments.ToArray())
            : new KernType(default, clrType: enumerator);
        var receiver = new BoundConversion(place, enumerableType, source.IsValueType ? ConversionKind.Box : ConversionKind.ReferenceCast, span);
        var get = enumerableType.ClrType!.GetMethods().Single(method => method.Name == "GetEnumerator");
        var iterator = NewTemporary(scope, enumeratorType, span);
        setup.Add(new BoundDeclaration(iterator, new BoundClrCall(get, enumerableType.ClrType!, receiver, [], enumeratorType, span), span));
        var iteratorPlace = new BoundVariablePlace(iterator, span);
        var disposeType = new KernType(default, clrType: disposable);
        var disposeLocal = NewTemporary(scope, disposeType, span);
        var test = new BoundTypeTest(iteratorPlace, disposeType, disposeLocal, span);
        var dispose = new BoundClrCall(disposable.GetMethod("Dispose")!, disposable, new BoundVariablePlace(disposeLocal, span), [], KernType.Void, span);
        setup.Add(new BoundDefer(new BoundBlock([
            new BoundIf(test, new BoundBlock([new BoundExpressionStatement(dispose, span)], span), null, span),
        ], span), span));
        var nonGenericEnumerator = new KernType(default, clrType: enumerator);
        var moveReceiver = new BoundConversion(iteratorPlace, nonGenericEnumerator, ConversionKind.ReferenceCast, span);
        var move = new BoundClrCall(enumerator.GetMethod("MoveNext")!, enumerator, moveReceiver, [], KernType.Boolean, span);
        var current = enumeratorType.ClrType!.GetProperty("Current")!.GetMethod!;
        return (move, new BoundClrCall(current, enumeratorType.ClrType!, iteratorPlace, [],
            generic.Length == 1 ? generic[0].GenericArguments[0] : KernType.Object.AsNullable, span));
    }

    private BoundThrow BindThrow(ThrowSyntax syntax, RoutineScope scope)
    {
        var span = BoundSpan.From(syntax.Keyword);
        if (syntax.Value is null && !scope.InCatch)
            throw Error(syntax.Keyword, "Bare throw is only valid inside a catch handler.");
        var value = syntax.Value is { } expression ? BindExpression(expression, scope) : null;
        if (value is not null && !IsAssignable(ExceptionType(syntax.Keyword), value.Type))
            throw Error(syntax.Keyword, $"Cannot throw '{value.Type}'.");
        return new BoundThrow(value, span);
    }

    private KernType ExceptionType(Token token) => new(default, clrType: FindClrType("System.Exception", token));

    private BoundTry BindTry(TrySyntax syntax, RoutineScope scope, KernType? expected)
    {
        var span = BoundSpan.From(syntax.Keyword);
        var body = BindValueBlock(syntax.Body, scope, expected);
        var catches = new List<BoundCatch>();
        var catchesAll = false;
        var savedNames = scope.Names;
        var savedCatch = scope.InCatch;
        foreach (var handler in syntax.Catches)
        {
            if (catchesAll)
                throw Error(handler.Keyword, "Unreachable catch after an unfiltered catch-all.");
            var type = handler.Type is { } annotation ? ResolveType(annotation, scope.File) : ExceptionType(handler.Keyword);
            if (!IsAssignable(ExceptionType(handler.Keyword), type))
                throw Error(handler.Keyword, $"Catch type '{type}' must derive from System.Exception.");
            scope.Names = new NameScope(savedNames);
            var variable = handler.Name is { } name ? DeclareLocal(name, type, scope, readOnly: true) : null;
            var filter = handler.Guard is { } guard ? BindCondition(handler.Keyword, guard, scope) : null;
            if (filter is null && catches.Any(prior => prior.Filter is null && IsAssignable(prior.Type, type)))
                throw Error(handler.Keyword, $"Catch type '{type}' is already handled.");
            scope.InCatch = true;
            var handlerBody = BindValueBlock(handler.Body, scope, expected);
            catches.Add(new BoundCatch(type, variable, filter, handlerBody));
            catchesAll = filter is null && (handler.Type is null || type == ExceptionType(handler.Keyword));
        }
        scope.Names = savedNames;
        scope.InCatch = savedCatch;
        BoundBlock? cleanup = null;
        if (syntax.Finally is { } block)
        {
            var savedLoop = scope.LoopDepth;
            scope.LoopDepth = 0;
            scope.DeferDepth++;
            cleanup = BindBlock(block, scope);
            scope.DeferDepth--;
            scope.LoopDepth = savedLoop;
        }
        var result = expected ?? body.Value?.Type ?? catches.Select(handler => handler.Body.Value?.Type)
            .FirstOrDefault(type => type is not null) ?? KernType.Void;
        body = ConvertValueBlock(body, result, syntax.Keyword);
        for (var i = 0; i < catches.Count; i++)
            catches[i] = catches[i] with { Body = ConvertValueBlock(catches[i].Body, result, syntax.Keyword) };
        return new BoundTry(body, catches, cleanup, result, span);
    }

    private BoundValueBlock BindValueBlock(ValueBlockSyntax syntax, RoutineScope scope, KernType? expected)
    {
        var names = scope.Names;
        var before = new HashSet<BoundVariable>(scope.NarrowedNonNull);
        scope.Names = new NameScope(names);
        var statements = BindStatements(syntax.Block.Statements, scope);
        var block = new BoundBlock(statements, BoundSpan.From(syntax.Block.OpenBrace));
        var value = syntax.Value is { } expr ? BindBranchValue(expr, scope, 0, expected) : null;
        if (value is not null && !block.FallsThrough)
            throw Error(syntax.Value!.Token, "Unreachable block value.");
        scope.Names = names;
        scope.NarrowedNonNull = before;
        return new BoundValueBlock(block, value);
    }

    private static BoundValueBlock ConvertValueBlock(BoundValueBlock block, KernType result, Token site)
    {
        if (result.IsVoid)
            return block;
        if (block.Value is { } value)
            return block with { Value = RequireType(site, result, value, "Block value") };
        if (block.Block.FallsThrough)
            throw Error(site, $"Expected a block value of type '{result}'.");
        return block;
    }

    private BoundExpression BindBranchValue(ExpressionSyntax expression, RoutineScope scope, int depth, KernType? expected) =>
        expected is { IsVoid: true } && expression is InvocationSyntax call
            ? BindInvocation(call, scope, depth)
            : BindExpression(expression, scope, depth, expected is { IsVoid: true } ? null : expected);

    private static NameScope WithTruePatternBindings(NameScope names, BoundExpression condition)
    {
        var bindings = TruePatternBindings(condition).ToArray();
        if (bindings.Length == 0)
            return names;
        var scope = new NameScope(names);
        foreach (var variable in bindings)
            scope.Variables.Add(variable.Name, variable);
        return scope;
    }

    private static IEnumerable<BoundVariable> TruePatternBindings(BoundExpression condition) => condition switch
    {
        BoundTypeTest { Variable: { } variable } => [variable],
        BoundBinary { Operator: BoundBinaryOperator.LogicalAnd } and =>
            TruePatternBindings(and.Left).Concat(TruePatternBindings(and.Right)),
        _ => [],
    };

    private BoundTypeTest BindTypeTest(IsPatternSyntax pattern, RoutineScope scope, int depth)
    {
        var value = BindExpression(pattern.Value, scope, depth + 1);
        var type = ResolveType(pattern.Type, scope.File);
        ValidatePatternType(value.Type, type, pattern.Keyword);
        BoundVariable? variable = null;
        if (pattern.Name is { } name)
        {
            if (scope.Names.Find(name.Text) is not null)
                throw Error(name, $"Duplicate variable '{name.Text}'.");
            variable = new BoundVariable(name.Text, type, scope.Locals.Count, false, BoundSpan.From(name));
            scope.Locals.Add(variable);
        }
        return new BoundTypeTest(value, type, variable, BoundSpan.From(pattern.Keyword));
    }

    private static void ValidatePatternType(KernType input, KernType target, Token site)
    {
        if (target.IsNullable || target.IsByRef || target.IsByRefLike ||
            input.IsByRef || input.IsByRefLike || (!IsAssignable(input.NonNullable, target) && !IsAssignable(target, input.NonNullable) &&
                input.Interface is null && target.Interface is null && input.ClrType is not { IsInterface: true } &&
                target.ClrType is not { IsInterface: true }))
            throw Error(site, $"Cannot match '{input}' against '{target}'.");
    }

    private static long ConstantBits(object constant) => constant is ulong number
        ? unchecked((long)number) : Convert.ToInt64(constant);

    private static BoundExpression FoldPatternConstant(BoundExpression value) => value switch
    {
        BoundNegation { Operand: BoundInteger integer } => integer with { Value = -integer.Value },
        BoundClrFieldPlace { Field.IsLiteral: true, Type.IsEnum: true } field =>
            new BoundInteger(ConstantBits(field.Field.GetRawConstantValue()!), field.Type, field.Span),
        _ => value,
    };

    private BoundMatch BindMatch(MatchSyntax syntax, RoutineScope scope, int depth, KernType? expected)
    {
        var span = BoundSpan.From(syntax.Keyword);
        var subject = BindExpression(syntax.Subject, scope, depth + 1);
        var local = NewTemporary(scope, subject.Type, span);
        var place = new BoundVariablePlace(local, span);
        var arms = new List<BoundMatchArm>();
        var covered = new HashSet<long>();
        var names = scope.Names;
        var wildcard = false;
        foreach (var arm in syntax.Arms)
        {
            if (wildcard)
                throw Error(arm.Pattern.Token, "Unreachable match arm.");
            scope.Names = new NameScope(names);
            BoundExpression test;
            switch (arm.Pattern)
            {
                case WildcardPatternSyntax:
                    wildcard = arm.Guard is null;
                    test = new BoundInteger(1, KernType.Boolean, span);
                    break;
                case TypePatternSyntax pattern:
                    var type = ResolveType(pattern.Type, scope.File);
                    ValidatePatternType(subject.Type, type, pattern.Name);
                    var binding = DeclareLocal(pattern.Name, type, scope);
                    test = new BoundTypeTest(place, type, binding, span);
                    break;
                case ConstantPatternSyntax constant:
                    var operand = FoldPatternConstant(BindExpression(constant.Value, scope, depth + 1, subject.Type));
                    operand = RequireType(constant.Token, subject.Type, operand, "Match pattern");
                    if (operand is not (BoundInteger or BoundString or BoundNull))
                        throw Error(constant.Token, "Expected a constant match pattern.");
                    if (arm.Guard is null && operand is BoundInteger number && !covered.Add(number.Value))
                        throw Error(constant.Token, "Duplicate match pattern.");
                    if (operand is BoundString)
                    {
                        var stringType = FindClrType("System.String", constant.Token)!;
                        var equals = stringType.GetMethod("Equals", [stringType, stringType])!;
                        test = new BoundClrCall(equals, stringType, null, [place, operand], KernType.Boolean, span);
                    }
                    else
                        test = Compare(place, BoundBinaryOperator.Equal, operand);
                    break;
                default:
                    throw Error(arm.Pattern.Token, "Unsupported match pattern.");
            }
            var guard = arm.Guard is { } predicate ? BindCondition(syntax.Keyword, predicate, scope) : null;
            arms.Add(new BoundMatchArm(test, guard, BindBranchValue(arm.Result, scope, depth + 1, expected)));
        }
        scope.Names = names;
        if (!wildcard)
        {
            var coversEnum = subject.Type.Enum is { } enumeration && enumeration.Members.Values.All(covered.Contains) ||
                subject.Type.ClrType is { IsEnum: true } clrEnum && clrEnum.GetFields(BindingFlags.Public | BindingFlags.Static)
                    .All(field => covered.Contains(ConstantBits(field.GetRawConstantValue()!)));
            if (!coversEnum && (subject.Type != KernType.Boolean || !covered.Contains(0) || !covered.Contains(1)))
                throw Error(syntax.Keyword, "Match is not exhaustive.");
        }
        var result = expected ?? arms[0].Value.Type;
        if (!result.IsVoid)
            for (var i = 0; i < arms.Count; i++)
                arms[i] = arms[i] with { Value = RequireType(syntax.Keyword, result, arms[i].Value, "Match arm") };
        return new BoundMatch(new BoundDeclaration(local, subject, span), arms, result, span);
    }
}
