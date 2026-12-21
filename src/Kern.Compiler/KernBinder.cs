using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Text;

namespace Kern.Compiler;

public sealed class KernBinder
{
    private readonly Dictionary<string, BoundRoutine> functions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AggregateScope> aggregates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BoundEnum> enums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BoundInterface> interfaces = new(StringComparer.Ordinal);
    private readonly Dictionary<PrimitiveTypeCode, MethodInfo> printMethods = new();

    private readonly IReadOnlyList<Assembly> references;
    private readonly bool targetReferences;

    private KernBinder(IReadOnlyList<Assembly> references, bool targetReferences = false) { this.references = references; this.targetReferences = targetReferences; }

    public static BoundProgram Bind(CompilationUnitSyntax syntax, bool library = false) => Bind(syntax, library, null);

    internal static BoundProgram Bind(CompilationUnitSyntax syntax, bool library, IReadOnlyList<Assembly>? references, bool targetReferences = false) =>
        new KernBinder(references ?? [], targetReferences).BindProgram(syntax, library);

    private BoundProgram BindProgram(CompilationUnitSyntax syntax, bool library)
    {
        var declaredAggregates = new BoundAggregate[syntax.Aggregates.Count];
        for (var i = 0; i < declaredAggregates.Length; i++)
        {
            var declaration = syntax.Aggregates[i];
            var name = declaration.Name;
            var type = new BoundAggregate(name.Text, BoundSpan.From(name), declaration.IsStruct);
            if (!aggregates.TryAdd(name.Text, new AggregateScope(type)))
                throw Error(name, $"Duplicate {(type.IsStruct ? "struct" : "class")} '{name.Text}'.");
            declaredAggregates[i] = type;
        }

        var declaredEnums = new BoundEnum[syntax.Enums.Count];
        for (var i = 0; i < declaredEnums.Length; i++)
            declaredEnums[i] = BindEnum(syntax.Enums[i]);

        var declaredInterfaces = new BoundInterface[syntax.Interfaces.Count];
        for (var i = 0; i < declaredInterfaces.Length; i++)
        {
            var name = syntax.Interfaces[i].Name;
            var contract = new BoundInterface(name.Text);
            if (aggregates.ContainsKey(name.Text) || enums.ContainsKey(name.Text) || !interfaces.TryAdd(name.Text, contract))
                throw Error(name, $"Duplicate type '{name.Text}'.");
            declaredInterfaces[i] = contract;
        }
        for (var i = 0; i < declaredInterfaces.Length; i++)
            BindInterface(syntax.Interfaces[i], declaredInterfaces[i]);

        var declaredFunctions = new BoundRoutine[syntax.Functions.Count];
        for (var i = 0; i < declaredFunctions.Length; i++)
        {
            var function = syntax.Functions[i];
            var name = function.Name;
            if (functions.ContainsKey(name.Text))
                throw Error(name, $"Duplicate function '{name.Text}'.");
            if (!library && name.Text == "main" && (function.Parameters.Count != 0 || function.ReturnType is not null))
                throw Error(name, "Entry point 'main' must have no parameters or return type.");

            var result = function.ReturnType is { } annotation ? ResolveType(annotation) : KernType.Void;
            var routine = new BoundRoutine(name.Text, null, BindParameters(function.Parameters, firstArgument: 0),
                result, MemberVisibility.Public, BoundSpan.From(name));
            functions.Add(name.Text, routine);
            declaredFunctions[i] = routine;
        }

        BoundRoutine? entryPoint = null;
        if (!library && !functions.TryGetValue("main", out entryPoint))
            throw new CompilationException("Expected an entry point 'fn main()'.");

        for (var i = 0; i < declaredAggregates.Length; i++)
            BindBases(syntax.Aggregates[i].Bases, declaredAggregates[i]);

        ValidateInheritance(declaredAggregates);
        foreach (var aggregate in syntax.Aggregates)
            BindMembers(aggregate);
        ValidateStructLayouts(declaredAggregates);
        foreach (var type in declaredAggregates)
        {
            ValidateOverrides(type);
            ValidateImplementations(type);
        }

        for (var i = 0; i < declaredFunctions.Length; i++)
            BindBody(declaredFunctions[i], syntax.Functions[i].Body);

        for (var i = 0; i < declaredAggregates.Length; i++)
        {
            var declaration = syntax.Aggregates[i];
            var type = declaredAggregates[i];
            BindBody(type.Constructor, declaration.Constructor?.Body ?? [], declaration.Constructor?.BaseInitializer);
            for (var j = 0; j < type.Methods.Count; j++)
                BindBody(type.Methods[j], declaration.Methods[j].Body);
        }

        return new BoundProgram(entryPoint, declaredFunctions, declaredAggregates, declaredEnums, declaredInterfaces);
    }

    private void BindInterface(InterfaceSyntax declaration, BoundInterface contract)
    {
        var methods = new Dictionary<string, BoundRoutine>(declaration.Methods.Count, StringComparer.Ordinal);
        foreach (var method in declaration.Methods)
        {
            var name = method.Name;
            if (methods.ContainsKey(name.Text))
                throw Error(name, $"Duplicate interface method '{contract.Name}.{name.Text}'.");
            var result = method.ReturnType is { } annotation ? ResolveType(annotation) : KernType.Void;
            methods.Add(name.Text, new BoundRoutine(name.Text, null, BindParameters(method.Parameters, firstArgument: 1),
                result, MemberVisibility.Public, BoundSpan.From(name)) { Interface = contract });
        }
        contract.Methods = methods;
    }

    private void BindBases(IReadOnlyList<Token> bases, BoundAggregate type)
    {
        List<BoundInterface>? contracts = null;
        for (var i = 0; i < bases.Count; i++)
        {
            var name = bases[i];
            if (interfaces.TryGetValue(name.Text, out var contract))
            {
                if (contracts is not null && contracts.Contains(contract))
                    throw Error(name, $"Duplicate interface '{name.Text}' on '{type.Name}'.");
                (contracts ??= []).Add(contract);
            }
            else if (aggregates.TryGetValue(name.Text, out var parent) && !parent.Type.IsStruct)
            {
                if (type.IsStruct)
                    throw Error(name, "A struct cannot inherit another type.");
                if (i != 0)
                    throw Error(name, "A base class must be listed first and cannot be repeated.");
                type.BaseClass = parent.Type;
            }
            else
            {
                throw Error(name, i == 0 && !type.IsStruct ? $"Unknown base class '{name.Text}'." : $"Unknown interface '{name.Text}'.");
            }
        }
        type.Interfaces = contracts ?? [];
    }

    private void ValidateOverrides(BoundAggregate type)
    {
        foreach (var method in type.Methods)
        {
            if (method.Dispatch != MethodDispatch.Override)
                continue;

            var inherited = FindMethod(type.BaseClass, method.Name);
            if (inherited is null || inherited.Dispatch == MethodDispatch.NonVirtual)
                throw Error(method.Span, $"Method '{type.Name}.{method.Name}' has no virtual base method to override.");
            if (method.Visibility != inherited.Visibility || !SameSignature(method, inherited))
                throw Error(method.Span, $"Override '{type.Name}.{method.Name}' must keep the signature and visibility of '{inherited.Owner!.Name}.{inherited.Name}'.");
        }
    }

    private void ValidateImplementations(BoundAggregate type)
    {
        foreach (var contract in type.Interfaces)
        {
            foreach (var signature in contract.Methods.Values)
            {
                var method = FindMethod(type, signature.Name);
                if (method is null)
                    throw Error(type.Span, $"Type '{type.Name}' does not implement '{contract.Name}.{signature.Name}'.");
                if (method.Visibility != MemberVisibility.Public || !SameSignature(method, signature))
                    throw Error(method.Span, $"Method '{method.Owner!.Name}.{method.Name}' must be public and match '{contract.Name}.{signature.Name}'.");
                method.ImplementsInterfaceMethod = true;
            }
        }
    }

    private static bool SameSignature(BoundRoutine method, BoundRoutine signature)
    {
        if (method.Result != signature.Result || method.Parameters.Count != signature.Parameters.Count)
            return false;
        for (var i = 0; i < method.Parameters.Count; i++)
        {
            if (method.Parameters[i].Type != signature.Parameters[i].Type)
                return false;
        }
        return true;
    }

    private BoundEnum BindEnum(EnumSyntax declaration)
    {
        var name = declaration.Name;
        if (aggregates.ContainsKey(name.Text) || enums.ContainsKey(name.Text))
            throw Error(name, $"Duplicate type '{name.Text}'.");

        var members = new Dictionary<string, int>(declaration.Members.Count, StringComparer.Ordinal);
        long next = 0;
        foreach (var member in declaration.Members)
        {
            var memberName = member.Name.Text;
            if (memberName == "value__")
                throw Error(member.Name, "'value__' is reserved for the enum storage field.");

            var value = next;
            if (member.Value is { } literal)
            {
                if (!long.TryParse(literal.Text, NumberStyles.None, CultureInfo.InvariantCulture, out value))
                    throw Error(literal, "Expected an Int32 enum value.");
                if (member.Negative)
                    value = -value;
            }
            if (value is < int.MinValue or > int.MaxValue)
                throw Error(member.Value ?? member.Name, "Enum value is out of range for Int32.");
            if (!members.TryAdd(memberName, (int)value))
                throw Error(member.Name, $"Duplicate enum member '{name.Text}.{memberName}'.");
            next = value + 1;
        }
        var type = new BoundEnum(name.Text, members);
        enums.Add(type.Name, type);
        return type;
    }

    private void BindMembers(AggregateSyntax declaration)
    {
        var scope = aggregates[declaration.Name.Text];
        var type = scope.Type;
        type.Constructor = new BoundRoutine(".ctor", type, BindParameters(declaration.Constructor?.Parameters ?? [], firstArgument: 1),
            KernType.Void, MemberVisibility.Public, type.Span);

        var fields = new BoundField[declaration.Fields.Count];
        for (var i = 0; i < fields.Length; i++)
        {
            var field = declaration.Fields[i];
            if (type.IsStruct && field.Visibility == MemberVisibility.Protected)
                throw Error(field.Name, "A struct field cannot be protected.");
            var name = field.Name.Text;
            if (scope.Fields.ContainsKey(name))
                throw Error(field.Name, $"Duplicate field '{type.Name}.{name}'.");
            var symbol = new BoundField(name, ResolveType(field.Type), field.Visibility, BoundSpan.From(field.Name));
            scope.Fields.Add(name, symbol);
            fields[i] = symbol;
        }
        type.Fields = fields;

        var methods = new BoundRoutine[declaration.Methods.Count];
        for (var i = 0; i < methods.Length; i++)
        {
            var method = declaration.Methods[i];
            if (method.Dispatch != MethodDispatch.NonVirtual && (type.IsStruct || method.Visibility == MemberVisibility.Private))
            {
                var modifier = method.Dispatch == MethodDispatch.Virtual ? "virtual" : "override";
                throw Error(method.Name, $"'{modifier}' requires a public or protected class method.");
            }
            if (type.IsStruct && method.Visibility == MemberVisibility.Protected)
                throw Error(method.Name, "A struct method cannot be protected.");
            var name = method.Name.Text;
            if (scope.Methods.ContainsKey(name))
                throw Error(method.Name, $"Duplicate method '{type.Name}.{name}'.");
            var result = method.ReturnType is { } annotation ? ResolveType(annotation) : KernType.Void;
            var symbol = new BoundRoutine(name, type, BindParameters(method.Parameters, firstArgument: 1),
                result, method.Visibility, BoundSpan.From(method.Name)) { Dispatch = method.Dispatch };
            scope.Methods.Add(name, symbol);
            methods[i] = symbol;
        }
        type.Methods = methods;
    }

    private BoundVariable[] BindParameters(IReadOnlyList<ParameterSyntax> parameters, int firstArgument)
    {
        if (parameters.Count == 0)
            return [];

        var result = new BoundVariable[parameters.Count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            if (!names.Add(parameter.Name.Text))
                throw Error(parameter.Name, $"Duplicate parameter '{parameter.Name.Text}'.");
            result[i] = new BoundVariable(parameter.Name.Text, ResolveType(parameter.Type), firstArgument + i, true, BoundSpan.From(parameter.Name));
        }
        return result;
    }

    private static void ValidateInheritance(IReadOnlyList<BoundAggregate> declarations)
    {
        var complete = new Dictionary<BoundAggregate, bool>();
        foreach (var root in declarations)
        {
            if (root.IsStruct)
                continue;
            BoundAggregate? type = root;
            while (type is not null && complete.TryAdd(type, false))
                type = type.BaseClass;

            if (type is not null && !complete[type])
                throw Error(root.Span, $"Inheritance cycle involving '{type.Name}'.");

            for (type = root; type is not null && !complete[type]; type = type.BaseClass)
                complete[type] = true;
        }
    }

    private static void ValidateStructLayouts(IReadOnlyList<BoundAggregate> declarations)
    {
        var complete = new Dictionary<BoundAggregate, bool>();
        var path = new Stack<(BoundAggregate Type, int NextField)>();
        foreach (var root in declarations)
        {
            if (!root.IsStruct || !complete.TryAdd(root, false))
                continue;
            path.Push((root, 0));
            while (path.TryPop(out var frame))
            {
                var (type, index) = frame;
                for (; index < type.Fields.Count; index++)
                {
                    var field = type.Fields[index];
                    if (field.Type.Aggregate is not { IsStruct: true } nested)
                        continue;
                    if (complete.TryAdd(nested, false))
                    {
                        path.Push((type, index + 1));
                        path.Push((nested, 0));
                        break;
                    }
                    if (!complete[nested])
                        throw Error(field.Span, $"Field '{type.Name}.{field.Name}' creates a recursive struct layout.");
                }
                if (index == type.Fields.Count)
                    complete[type] = true;
            }
        }
    }

    private void BindBody(BoundRoutine routine, IReadOnlyList<StatementSyntax> statements, BaseInitializerSyntax? initializer = null)
    {
        var scope = new RoutineScope(routine);
        foreach (var parameter in routine.Parameters)
            scope.Names.Variables.Add(parameter.Name, parameter);

        if (routine.IsConstructor)
        {
            var owner = routine.Owner!;
            if (initializer is not null && owner.BaseClass is null)
                throw Error(initializer.Keyword, "'base' requires a base class.");

            if (owner.BaseClass is { } parent)
            {
                var span = initializer is not null ? BoundSpan.From(initializer.Keyword) : routine.Span;
                routine.BaseArguments = BindKernArguments(parent.Constructor, initializer?.Arguments ?? [], span, scope, 0);
            }
        }

        scope.SelfAvailable = true;
        var body = BindStatements(statements, scope);
        if (!routine.Result.IsVoid && (body.Count == 0 || body[^1].FallsThrough))
            throw Error(routine.Span, $"{(routine.Owner is null ? "Function" : "Method")} '{routine.Name}' must return a value.");

        routine.Body = body;
        routine.Locals = scope.Locals;
    }

    private IReadOnlyList<BoundStatement> BindStatements(IReadOnlyList<StatementSyntax> statements, RoutineScope scope)
    {
        if (statements.Count == 0)
            return [];

        var body = new BoundStatement[statements.Count];
        for (var i = 0; i < body.Length; i++)
        {
            var statement = BindStatement(statements[i], scope);
            if (i > 0 && !body[i - 1].FallsThrough)
                throw Error(statement.Span, "Unreachable statement.");
            body[i] = statement;
        }
        return body;
    }

    private BoundBlock BindBlock(BlockSyntax block, RoutineScope scope)
    {
        var parent = scope.Names;
        scope.Names = new NameScope(parent);
        var statements = BindStatements(block.Statements, scope);
        scope.Names = parent;
        return new BoundBlock(statements, BoundSpan.From(block.OpenBrace));
    }

    private BoundExpression BindCondition(Token keyword, ExpressionSyntax condition, RoutineScope scope)
    {
        var expression = BindExpression(condition, scope);
        if (expression.Type != KernType.Boolean)
            throw Error(expression.Span, $"'{keyword.Text}' condition requires Boolean, found {expression.Type}.");
        return expression;
    }

    private BoundStatement BindStatement(StatementSyntax statement, RoutineScope scope)
    {
        switch (statement)
        {
            case VariableSyntax variable:
            {
                if (scope.Names.Find(variable.Name.Text) is not null)
                    throw Error(variable.Name, $"Duplicate variable '{variable.Name.Text}'.");

                var expected = variable.Type is { } annotation ? ResolveType(annotation) : (KernType?)null;
                var value = BindExpression(variable.Initializer, scope, int32Literals: expected?.Primitive == PrimitiveTypeCode.Int32);
                if (expected is { } type)
                    value = RequireType(variable.Name, type, value, "Variable");

                var span = BoundSpan.From(variable.Name);
                var symbol = new BoundVariable(variable.Name.Text, expected ?? value.Type, scope.Locals.Count, false, span);
                scope.Names.Variables.Add(symbol.Name, symbol);
                scope.Locals.Add(symbol);
                return new BoundDeclaration(symbol, value, span);
            }
            case AssignmentSyntax assignment:
                return BindAssignment(assignment, scope);
            case CallStatementSyntax statementCall:
                var call = BindInvocation(statementCall.Call, scope, 0);
                return new BoundExpressionStatement(call, call.Span);
            case ReturnSyntax exit:
                return BindReturn(exit, scope);
            case BlockSyntax block:
                return BindBlock(block, scope);
            case IfSyntax branch:
                return new BoundIf(BindCondition(branch.Keyword, branch.Condition, scope), BindBlock(branch.Body, scope),
                    branch.Alternative is { } alternative ? BindStatement(alternative, scope) : null, BoundSpan.From(branch.Keyword));
            case WhileSyntax loop:
                var condition = BindCondition(loop.Keyword, loop.Condition, scope);
                scope.LoopDepth++;
                var body = BindBlock(loop.Body, scope);
                scope.LoopDepth--;
                return new BoundWhile(condition, body, BoundSpan.From(loop.Keyword));
            case LoopJumpSyntax jump:
                if (scope.LoopDepth == 0)
                    throw Error(jump.Keyword, $"'{jump.Keyword.Text}' is only allowed inside a loop.");
                return new BoundLoopJump(jump.IsBreak, BoundSpan.From(jump.Keyword));
            case DeferSyntax deferred:
                var outerLoopDepth = scope.LoopDepth;
                scope.LoopDepth = 0;
                scope.DeferDepth++;
                var cleanup = BindBlock(deferred.Body, scope);
                scope.DeferDepth--;
                scope.LoopDepth = outerLoopDepth;
                return new BoundDefer(cleanup, BoundSpan.From(deferred.Keyword));
            default:
                throw new CompilationException("Unsupported statement.");
        }
    }

    private BoundReturn BindReturn(ReturnSyntax exit, RoutineScope scope)
    {
        if (scope.DeferDepth != 0)
            throw Error(exit.Keyword, "'return' is not allowed inside defer.");

        var expected = scope.Routine.Result;
        var span = BoundSpan.From(exit.Keyword);
        if (exit.Value is null)
        {
            if (!expected.IsVoid)
                throw Error(exit.Keyword, "Expected a return value.");
            return new BoundReturn(null, span);
        }

        if (expected.IsVoid)
            throw Error(exit.Keyword, "Cannot return a value from a void member.");

        var value = BindExpression(exit.Value, scope, int32Literals: expected.Primitive == PrimitiveTypeCode.Int32);
        if (!IsAssignable(expected, value.Type))
            throw Error(exit.Value.Token, $"Return value requires {expected}, found {value.Type}.");
        return new BoundReturn(ConvertAssignable(expected, value), span);
    }

    private BoundStatement BindAssignment(AssignmentSyntax assignment, RoutineScope scope)
    {
        BoundExpression target;
        Token site;
        if (assignment.Target is NameSyntax name)
        {
            if (!name.Name.IsQualified)
            {
                site = name.Token;
                if (site.Text == "self")
                    throw Error(site, "Cannot assign to 'self'.");
                var variable = FindVariable(site, scope);
                if (variable.IsParameter)
                    throw Error(site, $"Cannot assign to parameter '{site.Text}'.");
                target = new BoundVariablePlace(variable, BoundSpan.From(site));
            }
            else
            {
                site = name.Name.Suffix[^1];
                target = BindName(name.Name, scope, name.Name.Suffix.Count, write: true);
            }
        }
        else if (assignment.Target is FieldAccessSyntax field)
        {
            site = field.Field;
            target = BindMember(BindExpression(field.Receiver, scope), site, scope.Routine.Owner, write: true);
        }
        else if (assignment.Target is IndexSyntax index)
        {
            site = index.Opening;
            target = BindIndex(index, scope, 0, write: true);
        }
        else
        {
            throw Error(assignment.Target.Token, "Expected a variable, field, or array element as assignment target.");
        }

        if (target is BoundFieldPlace { Receiver: var structReceiver } && structReceiver.Type.Aggregate is { IsStruct: true } &&
            !BoundPlace.IsWritableStruct(structReceiver))
            throw Error(site, "Cannot assign a field of a temporary or read-only struct.");
        if (target is not BoundPlace place)
            throw Error(site, "Expected a writable assignment target.");

        var value = BindExpression(assignment.Value, scope, int32Literals: target.Type.Primitive == PrimitiveTypeCode.Int32);
        if (place is ClrSetter setter)
        {
            value = RequireType(site, setter.Type, value, "CLR member");
            var call = new BoundClrCall(setter.Method, setter.ReceiverType, setter.Receiver,
                setter.Index is { } offset ? [offset, value] : [value], KernType.Void, setter.Span);
            return new BoundExpressionStatement(call, setter.Span);
        }
        if (target is BoundIndex)
        {
            if (!IsAssignable(target.Type, value.Type))
                throw Error(site, $"Array element requires {target.Type}, found {value.Type}.");
            value = ConvertAssignable(target.Type, value);
        }
        else
        {
            value = RequireType(site, target.Type, value, target is BoundFieldPlace ? "Field" : "Variable");
        }
        return new BoundAssignment(place, value, place.Span);
    }

    private BoundExpression BindName(QualifiedName name, RoutineScope scope, int fieldCount, bool write = false)
    {
        BoundExpression value;
        var start = 0;
        var span = BoundSpan.From(name.First);
        if (name.First.Text == "self")
        {
            var owner = scope.Routine.Owner ?? throw Error(name.First, "'self' is only available in an instance member.");
            if (!scope.SelfAvailable)
                throw Error(name.First, "'self' is not available in base constructor arguments.");
            value = new BoundSelf(new KernType(default, owner), span);
        }
        else
        {
            var variable = scope.Names.Find(name.First.Text);
            if (variable is null && fieldCount > 0 && enums.TryGetValue(name.First.Text, out var type))
            {
                var member = name.Suffix[0];
                if (!type.Members.TryGetValue(member.Text, out var constant))
                    throw Error(member, $"Enum '{type.Name}' has no member '{member.Text}'.");
                value = new BoundInteger(constant, new KernType(default, Enum: type), BoundSpan.From(member));
                start = 1;
            }
            else if (variable is null && BindStaticProperty(name, fieldCount, write, out start) is { } property)
            {
                value = property;
            }
            else
            {
                value = new BoundVariablePlace(variable ?? throw Error(name.First, $"Unknown variable '{name.First.Text}'."), span);
            }
        }

        for (var i = start; i < fieldCount; i++)
            value = BindMember(value, name.Suffix[i], scope.Routine.Owner, write && i == fieldCount - 1);
        return value;
    }

    private BoundExpression BindMember(BoundExpression receiver, Token name, BoundAggregate? owner, bool write = false)
    {
        if (receiver.Type.ArrayDepth != 0 && name.Text == "Length")
            return write ? throw Error(name, "Array length is read-only.") : new BoundArrayLength(receiver, BoundSpan.From(name));

        if (receiver.Type.Primitive != default)
        {
            var type = ClrReceiverType(receiver.Type, name);
            var members = type.GetMember(name.Text, MemberTypes.Property, BindingFlags.Public | BindingFlags.Instance);
            if (BindClrProperty(members, type, receiver, null, name, write) is { } property)
                return property;
        }
        return BindField(receiver, name, owner);
    }

    private BoundExpression? BindStaticProperty(QualifiedName name, int fieldCount, bool write, out int consumed)
    {
        for (var i = 0; i < fieldCount; i++)
        {
            if (FindClrType(ClrTypePrefix(name, i), name.First) is not { } type)
                continue;
            var member = name.Suffix[i];
            var members = type.GetMember(member.Text, MemberTypes.Property,
                BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy);
            if (BindClrProperty(members, type, null, null, member, write && i == fieldCount - 1) is { } property)
            {
                consumed = i + 1;
                return property;
            }
        }
        consumed = 0;
        return null;
    }

    private static string ClrTypePrefix(QualifiedName name, int suffixCount) => suffixCount == 0 ? name.First.Text
        : name.First.Text + "." + string.Join(".", name.Suffix.Take(suffixCount).Select(static part => part.Text));

    private BoundExpression BindIndex(IndexSyntax index, RoutineScope scope, int depth, bool write = false)
    {
        var receiver = BindExpression(index.Receiver, scope, depth + 1);
        if (receiver.Type.ArrayDepth != 0)
        {
            var offset = BindArrayInteger(index.Index, scope, depth, "index");
            return new BoundIndex(receiver, offset, BoundSpan.From(index.Opening));
        }

        if (receiver.Type.Primitive != default)
        {
            var type = ClrReceiverType(receiver.Type, index.Opening);
            var members = type.GetDefaultMembers();
            if (members.Length != 0)
            {
                var offset = BindExpression(index.Index, scope, depth + 1, int32Literals: true);
                if (BindClrProperty(members, type, receiver, offset, index.Opening, write) is { } property)
                    return property;
                throw Error(index.Opening, $"No supported CLR indexer on '{type.FullName}' accepts {offset.Type}.");
            }
        }
        throw Error(index.Opening, $"Cannot index a value of type {receiver.Type}.");
    }

    private static BoundExpression? BindClrProperty(MemberInfo[] members, Type type, BoundExpression? receiver,
        BoundExpression? index, Token site, bool write)
    {
        string Subject() => index is null ? $"CLR property '{type.FullName}.{site.Text}'" : $"CLR indexer on '{type.FullName}'";
        PropertyInfo? match = null;
        foreach (var member in members)
        {
            if (member is not PropertyInfo property || !property.DeclaringType!.IsPublic)
                continue;
            var parameters = property.GetIndexParameters();
            if (index is null ? parameters.Length != 0
                : parameters.Length != 1 || (ClrValueType(parameters[0].ParameterType) is not { } code || new KernType(code) != index.Type))
                continue;
            if ((property.GetGetMethod() ?? property.GetSetMethod()) is not { } accessor ||
                accessor.IsStatic != (receiver is null))
                continue;
            if (match is not null)
                throw Error(site, $"Ambiguous {Subject()}.");
            match = property;
        }
        if (match is null)
            return null;

        var method = write ? match.GetSetMethod() : match.GetGetMethod();
        if (method is null)
            throw Error(site, $"{Subject()} is {(write ? "read-only" : "write-only")}.");
        if (method.IsAbstract || ClrValueType(match.PropertyType) is not { } primitive)
            throw Error(site, $"{Subject()} has an unsupported signature.");

        var result = new KernType(primitive);
        var span = BoundSpan.From(site);
        if (write)
            return new ClrSetter(method, type, receiver, index, result, span);
        return new BoundClrCall(method, type, receiver, index is null ? [] : [index], result, span);
    }

    private BoundExpression BindArrayInteger(ExpressionSyntax syntax, RoutineScope scope, int depth, string subject)
    {
        var value = BindExpression(syntax, scope, depth + 1);
        if (value.Type.Primitive is not (PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int64))
            throw Error(syntax.Token, $"Array {subject} requires Int32 or Int64, found {value.Type}.");
        return value;
    }

    private BoundFieldPlace BindField(BoundExpression receiver, Token name, BoundAggregate? owner)
    {
        for (var type = receiver.Type.Aggregate; type is not null; type = type.BaseClass)
        {
            if (!aggregates[type.Name].Fields.TryGetValue(name.Text, out var field))
                continue;
            CheckAccess(name, "Field", field.Visibility, type, receiver.Type.Aggregate, owner);
            return new BoundFieldPlace(receiver, field, BoundSpan.From(name));
        }
        throw Error(name, $"Type '{receiver.Type}' has no field '{name.Text}'.");
    }

    private static void CheckAccess(Token name, string member, MemberVisibility visibility, BoundAggregate declaring,
        BoundAggregate? receiver, BoundAggregate? owner)
    {
        if (visibility == MemberVisibility.Private && declaring != owner)
            throw Error(name, $"{member} '{declaring.Name}.{name.Text}' is private.");
        if (visibility != MemberVisibility.Protected)
            return;

        if (owner is null || !IsSameOrDerived(owner, declaring))
            throw Error(name, $"{member} '{declaring.Name}.{name.Text}' is protected.");
        if (!IsSameOrDerived(receiver, owner))
            throw Error(name, $"Protected {member.ToLowerInvariant()} '{declaring.Name}.{name.Text}' requires a receiver of type '{owner.Name}' or a subclass.");
    }

    private BoundExpression BindInvocation(InvocationSyntax call, RoutineScope scope, int depth)
    {
        var span = BoundSpan.From(call.Token);
        if (call is NewSyntax creation)
        {
            var className = creation.ClassName;
            if (!className.IsQualified && interfaces.ContainsKey(className.First.Text))
                throw Error(creation.Token, $"Cannot instantiate interface '{className}'.");
            if (className.IsQualified || !aggregates.TryGetValue(className.First.Text, out var type))
                throw Error(creation.Token, $"Unknown Kern class '{className}'.");
            return new BoundNew(type.Type, BindKernArguments(type.Type.Constructor, call.Arguments, span, scope, depth), span);
        }

        if (call is MemberCallSyntax member)
            return BindInstanceCall(call, member.Method, BindExpression(member.Receiver, scope, depth + 1), scope, depth);

        var name = ((CallSyntax)call).Callee;
        if (!name.IsQualified)
        {
            if (functions.TryGetValue(name.First.Text, out var function))
                return new BoundCall(function, null, BindKernArguments(function, call.Arguments, span, scope, depth), span);

            if (name.First.Text != "print")
                throw Error(name.First, $"Unknown function '{name.First.Text}'.");
            if (call.Arguments.Count != 1)
                throw Error(name.First, "'print' takes exactly one argument.");

            var argument = BindExpression(call.Arguments[0], scope);
            var code = ClrArgument(argument.Type, call.Arguments[0].Token);
            if (!printMethods.TryGetValue(code, out var method))
            {
                var console = FindClrType("System.Console", name.First)
                    ?? throw Error(name.First, "Missing .NET type 'System.Console'.");
                method = BindClrMethod(console, nameof(Console.WriteLine), [code], name.First, instance: false).Method;
                printMethods.Add(code, method);
            }
            return new BoundClrCall(method, method.DeclaringType!, null, [argument], KernType.Void, span);
        }

        var methodName = name.Suffix[^1];
        if (scope.Names.Find(name.First.Text) is not null || name.First.Text == "self")
            return BindInstanceCall(call, methodName, BindName(name, scope, name.Suffix.Count - 1), scope, depth);

        var receiverParts = name.Suffix.Count - 1;
        var typeName = ClrTypePrefix(name, receiverParts);
        if (FindClrType(typeName, name.First) is { } clrType)
            return BindClrCall(call, methodName.Text, clrType, null, scope, depth);
        if (BindStaticProperty(name, receiverParts, write: false, out var consumed) is { } receiver)
        {
            for (var i = consumed; i < receiverParts; i++)
                receiver = BindMember(receiver, name.Suffix[i], scope.Routine.Owner);
            return BindInstanceCall(call, methodName, receiver, scope, depth);
        }
        throw Error(name.First, $"Unknown .NET type '{typeName}'.");
    }

    private BoundExpression BindInstanceCall(InvocationSyntax call, Token name, BoundExpression receiver, RoutineScope scope, int depth)
    {
        var span = BoundSpan.From(name);
        if (receiver.Type.Interface is { } contract)
        {
            if (!contract.Methods.TryGetValue(name.Text, out var signature))
                throw Error(name, $"Type '{contract.Name}' has no method '{name.Text}'.");
            return new BoundCall(signature, receiver, BindKernArguments(signature, call.Arguments, span, scope, depth), span);
        }

        if (FindMethod(receiver.Type.Aggregate, name.Text) is { } method)
        {
            CheckAccess(name, "Method", method.Visibility, method.Owner!, receiver.Type.Aggregate, scope.Routine.Owner);
            return new BoundCall(method, receiver, BindKernArguments(method, call.Arguments, span, scope, depth), span);
        }

        if (receiver.Type.Aggregate is { IsStruct: true } || receiver.Type.Enum is not null || receiver.Type.ArrayDepth != 0)
            throw Error(name, $"Type '{receiver.Type}' has no method '{name.Text}'.");

        return BindClrCall(call, name.Text, ClrReceiverType(receiver.Type, name), receiver, scope, depth);
    }

    private BoundRoutine? FindMethod(BoundAggregate? type, string name)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (aggregates[type.Name].Methods.TryGetValue(name, out var method))
                return method;
        }
        return null;
    }

    private BoundExpression[] BindKernArguments(BoundRoutine routine, IReadOnlyList<ExpressionSyntax> arguments,
        BoundSpan site, RoutineScope scope, int depth)
    {
        var parameters = routine.Parameters;
        if (arguments.Count != parameters.Count)
        {
            var detail = parameters.Count == 0 ? "takes no arguments" : $"expects {parameters.Count} argument(s), got {arguments.Count}";
            var target = routine.Interface is { } contract ? $"Method '{contract.Name}.{routine.Name}'"
                : routine.Owner is null ? $"Function '{routine.Name}'"
                : routine.IsConstructor ? $"Constructor for '{routine.Owner.Name}'" : $"Method '{routine.Owner.Name}.{routine.Name}'";
            throw Error(site, $"{target} {detail}.");
        }

        if (arguments.Count == 0)
            return [];
        var bound = new BoundExpression[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            var parameter = parameters[i];
            var argument = arguments[i];
            var value = BindExpression(argument, scope, depth + 1, int32Literals: parameter.Type.Primitive == PrimitiveTypeCode.Int32);
            if (!IsAssignable(parameter.Type, value.Type))
                throw Error(argument.Token, $"Argument '{parameter.Name}' requires {parameter.Type}, found {value.Type}.");
            bound[i] = ConvertAssignable(parameter.Type, value);
        }
        return bound;
    }

    private BoundClrCall BindClrCall(InvocationSyntax call, string name, Type type, BoundExpression? receiver, RoutineScope scope, int depth)
    {
        var count = call.Arguments.Count;
        BoundExpression[] arguments = count == 0 ? [] : new BoundExpression[count];
        Span<PrimitiveTypeCode> signature = count <= 16 ? stackalloc PrimitiveTypeCode[count] : new PrimitiveTypeCode[count];
        for (var i = 0; i < count; i++)
        {
            var syntax = call.Arguments[i];
            arguments[i] = BindExpression(syntax, scope, depth + 1);
            signature[i] = ClrArgument(arguments[i].Type, syntax.Token);
        }
        var (method, result) = BindClrMethod(type, name, signature, call.Token, instance: receiver is not null);
        return new BoundClrCall(method, type, receiver, arguments, result, BoundSpan.From(call.Token));
    }

    private static (MethodInfo Method, KernType Result) BindClrMethod(Type type, string name, ReadOnlySpan<PrimitiveTypeCode> signature,
        Token site, bool instance)
    {
        MethodInfo? match = null;
        var result = KernType.Void;
        var flags = BindingFlags.Public | (instance ? BindingFlags.Instance : BindingFlags.Static | BindingFlags.FlattenHierarchy);
        foreach (var member in type.GetMember(name, MemberTypes.Method, flags))
        {
            var method = (MethodInfo)member;
            if (method.IsGenericMethod || method.IsAbstract || !method.DeclaringType!.IsPublic ||
                (method.CallingConvention & CallingConventions.VarArgs) != 0)
                continue;

            var candidateResult = ClrValueType(method.ReturnType);
            if ((candidateResult is null && !IsClrVoid(method.ReturnType)) || !Matches(method, signature))
                continue;
            if (match is not null)
                throw Error(site, $"Ambiguous {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}'.");

            match = method;
            result = candidateResult is { } code ? new KernType(code) : KernType.Void;
        }
        if (match is null)
            throw Error(site, $"No supported {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}' matches the argument types.");
        return (match, result);
    }

    private static bool Matches(MethodInfo method, ReadOnlySpan<PrimitiveTypeCode> signature)
    {
        var parameters = method.GetParameters();
        if (parameters.Length != signature.Length)
            return false;
        for (var i = 0; i < parameters.Length; i++)
        {
            if (ClrValueType(parameters[i].ParameterType) != signature[i])
                return false;
        }
        return true;
    }

    private BoundExpression BindExpression(ExpressionSyntax expression, RoutineScope scope, int depth = 0, bool int32Literals = false)
    {
        var token = expression.Token;
        if (depth >= ExpressionSyntax.MaxDepth)
            throw Error(token, "Expression exceeds the nesting limit.");

        var span = BoundSpan.From(token);
        switch (expression)
        {
            case NameSyntax name:
                return BindName(name.Name, scope, name.Name.Suffix.Count);
            case FieldAccessSyntax field:
                return BindMember(BindExpression(field.Receiver, scope, depth + 1), field.Field, scope.Routine.Owner);
            case IndexSyntax index:
                return BindIndex(index, scope, depth);
            case NewArraySyntax array:
                var type = ResolveTypeName(array.Element).WithArrayDepth(array.ArrayDepth);
                return new BoundNewArray(type, BindArrayInteger(array.Length, scope, depth, "length"), span);
            case AtomSyntax:
                return BindLiteral(token, span, int32Literals);
            case InvocationSyntax call:
                var invocation = BindInvocation(call, scope, depth);
                return !invocation.Type.IsVoid ? invocation
                    : throw Error(token, $"Void call '{(call is CallSyntax named ? named.Callee.ToString() : token.Text)}' cannot be used as a value.");
            case UnarySyntax unary:
                if (token.Text == "-" && unary.Operand is AtomSyntax { Token.Kind: TokenKind.LiteralNumber } number &&
                    ulong.TryParse(number.Token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var magnitude) &&
                    magnitude == (int32Literals ? 1UL << 31 : 1UL << 63))
                {
                    return int32Literals ? new BoundInteger(int.MinValue, new KernType(PrimitiveTypeCode.Int32), span)
                        : new BoundInteger(long.MinValue, new KernType(PrimitiveTypeCode.Int64), span);
                }

                var operand = BindExpression(unary.Operand, scope, depth + 1, int32Literals);
                if (token.Text == "!")
                {
                    if (operand.Type != KernType.Boolean)
                        throw Error(token, "Operator '!' requires a Boolean operand.");
                    return new BoundLogicalNot(operand, span);
                }
                if (!IsNumeric(operand.Type))
                    throw Error(token, $"Operator '{token.Text}' requires a numeric operand.");
                return token.Text == "-" ? new BoundNegation(operand, span) : operand;
            case BinarySyntax binary:
                return BindBinary(binary, scope, depth, int32Literals);
            default:
                throw Error(token, "Unsupported expression.");
        }
    }

    private BoundExpression BindBinary(BinarySyntax binary, RoutineScope scope, int depth, bool int32Literals)
    {
        var token = binary.Token;
        var span = BoundSpan.From(token);
        var left = BindExpression(binary.Left, scope, depth + 1, int32Literals);
        var right = BindExpression(binary.Right, scope, depth + 1, int32Literals);
        var sameType = left.Type == right.Type;
        var numeric = sameType && IsNumeric(left.Type);
        var chars = sameType && left.Type.Primitive == PrimitiveTypeCode.Char;
        var booleans = sameType && left.Type == KernType.Boolean;

        switch (token.Text)
        {
            case "&&" or "||":
                if (!booleans)
                    throw Error(token, $"Operator '{token.Text}' requires two Boolean operands.");
                return new BoundBinary(left, token.Text == "&&" ? BoundBinaryOperator.LogicalAnd : BoundBinaryOperator.LogicalOr,
                    right, KernType.Boolean, span);
            case "==" or "!=":
                var equal = token.Text == "==";
                if (sameType && left.Type.Primitive == PrimitiveTypeCode.String)
                {
                    var stringType = ClrReceiverType(left.Type, token);
                    var (method, result) = BindClrMethod(stringType, nameof(string.Equals),
                        [PrimitiveTypeCode.String, PrimitiveTypeCode.String], token, instance: false);
                    var call = new BoundClrCall(method, stringType, null, [left, right], result, span);
                    return equal ? call : new BoundLogicalNot(call, span);
                }
                if (!numeric && !chars && !booleans && !(sameType && left.Type.Enum is not null))
                    throw Error(token, $"Operator '{token.Text}' requires matching numeric, Char, Boolean, String, or enum types.");
                return new BoundBinary(left, equal ? BoundBinaryOperator.Equal : BoundBinaryOperator.NotEqual,
                    right, KernType.Boolean, span);
            case "<" or "<=" or ">" or ">=":
                if (!numeric && !chars)
                    throw Error(token, $"Operator '{token.Text}' requires matching numeric or Char types.");
                var relation = token.Text switch
                {
                    "<" => BoundBinaryOperator.Less,
                    "<=" => BoundBinaryOperator.LessOrEqual,
                    ">" => BoundBinaryOperator.Greater,
                    _ => BoundBinaryOperator.GreaterOrEqual,
                };
                return new BoundBinary(left, relation, right, KernType.Boolean, span);
        }

        if (!numeric)
            throw Error(token, $"Operator '{token.Text}' requires two numbers of the same type.");
        var arithmetic = token.Text switch
        {
            "+" => BoundBinaryOperator.Add,
            "-" => BoundBinaryOperator.Subtract,
            "*" => BoundBinaryOperator.Multiply,
            "/" => BoundBinaryOperator.Divide,
            "%" => BoundBinaryOperator.Remainder,
            _ => throw Error(token, $"Unsupported operator '{token.Text}'."),
        };
        return new BoundBinary(left, arithmetic, right, left.Type, span);
    }

    private static bool IsNumeric(KernType type) =>
        type.Primitive is PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.Double;

    private static PrimitiveTypeCode ClrArgument(KernType value, Token site) =>
        value.Aggregate is null && value.Enum is null && value.Interface is null && value.ArrayDepth == 0 ? value.Primitive
            : throw Error(site, $"Kern type '{value}' cannot be passed as a .NET argument.");

    private static BoundVariable FindVariable(Token name, RoutineScope scope) =>
        scope.Names.Find(name.Text) ?? throw Error(name, $"Unknown variable '{name.Text}'.");

    private KernType ResolveType(TypeSyntax type) => ResolveTypeName(type.Name).WithArrayDepth(type.ArrayDepth);

    private KernType ResolveTypeName(QualifiedName name)
    {
        if (!name.IsQualified && aggregates.TryGetValue(name.First.Text, out var type))
            return new KernType(default, type.Type);
        if (!name.IsQualified && enums.TryGetValue(name.First.Text, out var enumType))
            return new KernType(default, Enum: enumType);
        if (!name.IsQualified && interfaces.TryGetValue(name.First.Text, out var interfaceType))
            return new KernType(default, Interface: interfaceType);

        return new KernType((name.IsQualified ? null : name.First.Text) switch
        {
            "i64" => PrimitiveTypeCode.Int64,
            "f64" => PrimitiveTypeCode.Double,
            "bool" => PrimitiveTypeCode.Boolean,
            "char" => PrimitiveTypeCode.Char,
            "string" => PrimitiveTypeCode.String,
            _ => ClrValueType(FindClrType(name.ToString(), name.First)) ?? throw Error(name.First, $"Unknown or unsupported type '{name}'."),
        });
    }

    private Type? FindClrType(string name, Token site)
    {
        var systemName = name.Contains('.') ? name : "System." + name;
        var match = targetReferences ? null : typeof(object).Assembly.GetType(systemName) ?? typeof(Console).Assembly.GetType(systemName);
        if (!IsSupportedClrType(match))
            match = null;
        foreach (var assembly in references)
        {
            var candidate = assembly.GetType(targetReferences ? systemName : name);
            // A forwarded type belongs to its defining assembly, not the forwarding reference.
            if (!IsSupportedClrType(candidate) || (!targetReferences && candidate!.Assembly != assembly))
                continue;
            if (match is not null && match != candidate)
                throw Error(site, $"Ambiguous .NET type '{name}' in '{match.Assembly.FullName}' and '{assembly.FullName}'.");
            match = candidate;
        }
        return match;
    }

    private static bool IsSupportedClrType(Type? type) => type is { IsPublic: true, ContainsGenericParameters: false };

    // Runtime and metadata-only Type objects cannot be compared across contexts.
    private static bool IsCoreAssembly(Type type) =>
        type.Assembly == typeof(object).Assembly || type.Assembly.FullName == typeof(object).Assembly.FullName ||
        (type.Assembly.GetName().Name == "System.Runtime" && type.Assembly.GetName().GetPublicKeyToken() is { Length: > 0 } token && Convert.ToHexString(token) == "B03F5F7F11D50A3A");

    private static bool IsClrVoid(Type type) => type.FullName == "System.Void" && IsCoreAssembly(type);

    private static PrimitiveTypeCode? ClrValueType(Type? type) => type is not null && IsCoreAssembly(type) ? type.FullName switch
    {
        "System.Boolean" => PrimitiveTypeCode.Boolean,
        "System.Char" => PrimitiveTypeCode.Char,
        "System.Int32" => PrimitiveTypeCode.Int32,
        "System.Int64" => PrimitiveTypeCode.Int64,
        "System.Double" => PrimitiveTypeCode.Double,
        "System.String" => PrimitiveTypeCode.String,
        _ => null,
    } : null;

    private Type ClrReceiverType(KernType type, Token site)
    {
        var runtimeType = type.Aggregate is not null ? typeof(object) : type.ClrPrimitive;
        return targetReferences ? FindClrType(runtimeType.FullName!, site) ?? throw Error(site, $"Missing .NET type '{runtimeType.FullName}'.") : runtimeType;
    }

    private static BoundExpression RequireType(Token name, KernType expected, BoundExpression actual, string subject)
    {
        if (!IsAssignable(expected, actual.Type))
            throw Error(name, $"{subject} '{name.Text}' requires {expected}, found {actual.Type}.");
        return ConvertAssignable(expected, actual);
    }

    private static bool IsAssignable(KernType expected, KernType actual) =>
        expected == actual || (expected.Aggregate is { IsStruct: false } target && IsSameOrDerived(actual.Aggregate, target)) ||
        (expected.Interface is { } contract && Implements(actual.Aggregate, contract));

    private static BoundExpression ConvertAssignable(KernType expected, BoundExpression actual) =>
        expected.Interface is not null && actual.Type.Aggregate is { IsStruct: true } ? new BoundBox(actual, expected) : actual;

    private static bool Implements(BoundAggregate? type, BoundInterface contract)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (type.Interfaces.Contains(contract))
                return true;
        }
        return false;
    }

    private static bool IsSameOrDerived(BoundAggregate? type, BoundAggregate target)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (type == target)
                return true;
        }
        return false;
    }

    private static BoundExpression BindLiteral(Token literal, BoundSpan span, bool int32Literals)
    {
        var text = literal.Text;
        switch (literal.Kind)
        {
            case TokenKind.Keyword when text is "true" or "false":
                return new BoundInteger(text == "true" ? 1 : 0, KernType.Boolean, span);
            case TokenKind.LiteralString:
                return new BoundString(DecodeString(text.AsSpan(1, text.Length - 2)), span);
            case TokenKind.LiteralChar:
                return new BoundInteger(text[1] == '\\' ? DecodeEscape(text[2]) : text[1], new KernType(PrimitiveTypeCode.Char), span);
            case TokenKind.LiteralNumber:
                if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var integer))
                {
                    if (int32Literals && integer > int.MaxValue)
                        throw Error(literal, $"Numeric literal '{text}' is out of range for Int32.");
                    return new BoundInteger(integer, new KernType(int32Literals ? PrimitiveTypeCode.Int32 : PrimitiveTypeCode.Int64), span);
                }
                if ((text.Contains('.') || text.Contains('e') || text.Contains('E')) &&
                    double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
                    return new BoundReal(real, span);
                throw Error(literal, $"Numeric literal '{text}' is out of range.");
            default:
                throw Error(literal, $"Expected a literal, found '{text}'.");
        }
    }

    private static string DecodeString(ReadOnlySpan<char> contents)
    {
        if (!contents.Contains('\\'))
            return new string(contents);

        var result = new StringBuilder();
        for (var i = 0; i < contents.Length; i++)
            result.Append(contents[i] == '\\' ? DecodeEscape(contents[++i]) : contents[i]);
        return result.ToString();
    }

    private static char DecodeEscape(char c) => c switch
    {
        '0' => '\0',
        'n' => '\n',
        'r' => '\r',
        't' => '\t',
        _ => c, // The lexer admits only these escapes and escaped quotes/backslashes.
    };

    private static CompilationException Error(Token token, string message) => Error(BoundSpan.From(token), message);
    private static CompilationException Error(BoundSpan span, string message) =>
        new($"{SourceLocations.Format(span.Start)}{message}");

    private sealed record ClrSetter(MethodInfo Method, Type ReceiverType, BoundExpression? Receiver, BoundExpression? Index,
        KernType Type, BoundSpan Span) : BoundPlace(Type, Span);

    private sealed class AggregateScope(BoundAggregate type)
    {
        public BoundAggregate Type { get; } = type;
        public Dictionary<string, BoundField> Fields { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BoundRoutine> Methods { get; } = new(StringComparer.Ordinal);
    }

    private sealed class RoutineScope(BoundRoutine routine)
    {
        public BoundRoutine Routine { get; } = routine;
        public bool SelfAvailable { get; set; }
        public int LoopDepth { get; set; }
        public int DeferDepth { get; set; }
        public NameScope Names { get; set; } = new(null);
        public List<BoundVariable> Locals { get; } = [];
    }

    private sealed class NameScope(NameScope? parent)
    {
        private NameScope? Parent { get; } = parent;
        public Dictionary<string, BoundVariable> Variables { get; } = new(StringComparer.Ordinal);

        public BoundVariable? Find(string name)
        {
            for (NameScope? scope = this; scope is not null; scope = scope.Parent)
            {
                if (scope.Variables.TryGetValue(name, out var variable))
                    return variable;
            }
            return null;
        }
    }
}

public sealed class CompilationException(string message) : Exception(message);
