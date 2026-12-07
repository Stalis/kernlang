using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;

namespace Kern.Compiler;

public sealed class KernIlEmitter : IlEmitter
{
    private readonly Dictionary<string, MethodDefinitionHandle> methods = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ClassSymbol> classes = new(StringComparer.Ordinal);
    private readonly Dictionary<MethodInfo, MemberReferenceHandle> methodReferences = new();
    private readonly Dictionary<PrimitiveTypeCode, MemberReferenceHandle> printMethods = new();

    private KernIlEmitter(string assemblyName) : base(assemblyName) { }

    public static BlobBuilder Emit(CompilationUnitSyntax unit, string assemblyName) =>
        new KernIlEmitter(assemblyName).Emit(unit);

    private BlobBuilder Emit(CompilationUnitSyntax unit)
    {
        // MethodDef handles follow the order in which the methods below are defined, including forward calls.
        foreach (var function in unit.Functions)
        {
            var handle = MetadataTokens.MethodDefinitionHandle(methods.Count + 1);
            if (!methods.TryAdd(function.Name.Text, handle))
                throw Error(function.Name, $"Duplicate function '{function.Name.Text}'.");
        }

        if (!methods.TryGetValue("main", out var entryPoint))
            throw new CompilationException("Expected an entry point 'fn main()'.");

        // TypeDef and MethodDef rows are reserved in declaration order for forward references.
        var nextMethodRow = methods.Count + 1;
        foreach (var declaration in unit.Classes)
        {
            var name = declaration.Name.Text;
            if (classes.ContainsKey(name))
                throw Error(declaration.Name, $"Duplicate class '{name}'.");

            var constructor = MetadataTokens.MethodDefinitionHandle(nextMethodRow);
            nextMethodRow += 1 + declaration.Methods.Count;
            classes.Add(name, new ClassSymbol(declaration, GetNextTypeDefinition(classes.Count), constructor));
        }

        foreach (var declaration in unit.Classes)
        {
            if (declaration.BaseName is not { } baseName)
                continue;

            if (!classes.TryGetValue(baseName.Text, out var baseClass))
                throw Error(baseName, $"Unknown base class '{baseName.Text}'.");

            classes[declaration.Name.Text].BaseClass = baseClass;
        }

        ValidateInheritance(unit.Classes);

        var firstFieldRow = 1;
        foreach (var declaration in unit.Classes)
        {
            var type = classes[declaration.Name.Text];
            DefineClass(type.Name, type.Constructor, MetadataTokens.FieldDefinitionHandle(firstFieldRow),
                type.BaseClass?.Definition ?? default);
            firstFieldRow += declaration.Fields.Count;
        }

        foreach (var declaration in unit.Classes)
        {
            var owner = classes[declaration.Name.Text];
            owner.Parameters = BindParameters(declaration.Constructor?.Parameters ?? []);
            foreach (var field in declaration.Fields)
            {
                var name = field.Name.Text;
                if (owner.Fields.ContainsKey(name))
                    throw Error(field.Name, $"Duplicate field '{owner.Name}.{name}'.");

                var type = ResolveType(field.Type);
                var access = field.Visibility switch
                {
                    MemberVisibility.Public => FieldAttributes.Public,
                    MemberVisibility.Protected => FieldAttributes.Family,
                    _ => FieldAttributes.Private,
                };
                var handle = DefineField(name, type.Slot, access);
                owner.Fields.Add(name, new FieldSymbol(type, handle, field.Visibility));
            }

            var methodRow = MetadataTokens.GetRowNumber(owner.Constructor) + 1;
            foreach (var method in declaration.Methods)
            {
                var name = method.Name.Text;
                if (owner.Methods.ContainsKey(name))
                    throw Error(method.Name, $"Duplicate method '{owner.Name}.{name}'.");

                var result = method.ReturnType is { } annotation ? ResolveType(annotation) : (KernValue?)null;
                owner.Methods.Add(name, new MethodSymbol(MetadataTokens.MethodDefinitionHandle(methodRow++),
                    BindParameters(method.Parameters), result, method.Visibility));
            }
        }

        foreach (var function in unit.Functions)
            EmitBody(function.Name, function.Body);

        foreach (var declaration in unit.Classes)
        {
            var owner = classes[declaration.Name.Text];
            EmitBody(declaration.Name, declaration.Constructor?.Body ?? [], owner);
            foreach (var method in declaration.Methods)
                EmitBody(method.Name, method.Body, owner, owner.Methods[method.Name.Text]);
        }

        return BuildExecutable(entryPoint);
    }

    private BoundParameter[] BindParameters(IReadOnlyList<ParameterSyntax> parameters)
    {
        if (parameters.Count == 0)
            return [];

        var result = new BoundParameter[parameters.Count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            if (!names.Add(parameter.Name.Text))
                throw Error(parameter.Name, $"Duplicate parameter '{parameter.Name.Text}'.");

            result[i] = new BoundParameter(parameter.Name.Text, ResolveType(parameter.Type));
        }

        return result;
    }

    private void ValidateInheritance(IReadOnlyList<ClassSyntax> declarations)
    {
        if (declarations.Count == 0)
            return;

        var complete = new Dictionary<ClassSymbol, bool>();
        foreach (var declaration in declarations)
        {
            var root = classes[declaration.Name.Text];
            ClassSymbol? type = root;
            while (type is not null && complete.TryAdd(type, false))
                type = type.BaseClass;

            if (type is not null && !complete[type])
                throw Error(declaration.Name, $"Inheritance cycle involving '{type.Name}'.");

            for (type = root; type is not null && !complete[type]; type = type.BaseClass)
                complete[type] = true;
        }
    }

    private void EmitBody(Token name, IReadOnlyList<StatementSyntax> statements, ClassSymbol? owner = null, MethodSymbol? method = null)
    {
        var il = new InstructionEncoder(new BlobBuilder());
        var locals = new MethodLocals(owner);
        var maxStack = 0;
        var constructor = owner is not null && method is null;
        var resultType = method?.Result;
        var boundParameters = method?.Parameters ?? owner?.Parameters ?? [];
        ParameterSlot[] parameters = boundParameters.Length == 0 ? [] : new ParameterSlot[boundParameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = boundParameters[i];
            locals.Named.Add(parameter.Name, new Local(i + 1, parameter.Type, IsParameter: true));
            parameters[i] = new ParameterSlot(parameter.Name, parameter.Type.Slot);
        }

        if (owner is not null && method is null)
        {
            var initializer = owner.Declaration.Constructor?.BaseInitializer;
            var baseClass = owner.BaseClass;
            if (initializer is not null && baseClass is null)
                throw Error(initializer.Keyword, "'base' requires a base class.");

            il.LoadArgument(0);
            maxStack = baseClass is null ? 1 : EmitKernArguments(il, baseClass.Parameters, initializer?.Arguments ?? [],
                initializer?.Keyword ?? owner.Declaration.Name, locals, depth: 0, receiverSlots: 1, className: baseClass.Name);
            CallBaseConstructor(il, baseClass?.Constructor ?? default);
        }

        locals.SelfInitialized = true;

        foreach (var statement in statements)
        {
            int stack;
            switch (statement)
            {
                case VariableSyntax variable:
                {
                    if (locals.Named.ContainsKey(variable.Name.Text))
                        throw Error(variable.Name, $"Duplicate variable '{variable.Name.Text}'.");

                    var expected = variable.Type is { } annotation ? ResolveType(annotation) : (KernValue?)null;
                    var value = EmitExpression(il, variable.Initializer, locals, int32Literals: expected?.Primitive == PrimitiveTypeCode.Int32);
                    if (expected is { } type)
                        RequireType(variable.Name, type, value.Type);

                    var localType = expected ?? value.Type;
                    var slot = locals.Allocate(localType);
                    locals.Named.Add(variable.Name.Text, new Local(slot, localType));
                    il.StoreLocal(slot);
                    stack = value.Stack;
                    break;
                }
                case AssignmentSyntax assignment:
                    stack = EmitAssignment(il, assignment, locals);
                    break;
                case CallStatementSyntax statementCall:
                    stack = EmitCall(il, statementCall.Call, locals);
                    break;
                case ReturnSyntax exit:
                    stack = EmitReturn(il, exit, resultType, locals);
                    break;
                default:
                    throw new CompilationException("Unsupported statement.");
            }

            maxStack = Math.Max(maxStack, stack);
        }

        if (resultType.HasValue && (statements.Count == 0 || statements[^1] is not ReturnSyntax))
            throw Error(name, $"Method '{name.Text}' must return a value.");

        il.OpCode(ILOpCode.Ret);
        var attributes = method?.Visibility switch
        {
            MemberVisibility.Protected => MethodAttributes.Family,
            MemberVisibility.Private => MethodAttributes.Private,
            _ => MethodAttributes.Public,
        };
        if (constructor)
            attributes |= MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;
        attributes |= owner is null ? MethodAttributes.Static : MethodAttributes.HideBySig;

        DefineMethod(constructor ? ".ctor" : name.Text, il, maxStack, locals.Types, attributes, parameters, resultType?.Slot);
    }

    private int EmitReturn(InstructionEncoder il, ReturnSyntax exit, KernValue? resultType, MethodLocals locals)
    {
        if (exit.Value is null)
        {
            if (resultType.HasValue)
                throw Error(exit.Keyword, "Expected a return value.");
            return 0;
        }

        if (resultType is not { } expected)
            throw Error(exit.Keyword, "Cannot return a value from a void member.");

        var value = EmitExpression(il, exit.Value, locals, int32Literals: expected.Primitive == PrimitiveTypeCode.Int32);
        if (!IsAssignable(expected, value.Type))
            throw Error(exit.Value.Token, $"Return value requires {expected}, found {value.Type}.");

        return value.Stack;
    }

    private int EmitAssignment(InstructionEncoder il, AssignmentSyntax assignment, MethodLocals locals)
    {
        if (assignment.Target is NameSyntax { Name.IsQualified: false } variable)
        {
            if (variable.Token.Text == "self")
                throw Error(variable.Token, "Cannot assign to 'self'.");

            var local = FindLocal(variable.Token, locals);
            if (local.IsParameter)
                throw Error(variable.Token, $"Cannot assign to parameter '{variable.Token.Text}'.");

            var value = EmitExpression(il, assignment.Value, locals, int32Literals: local.Type.Primitive == PrimitiveTypeCode.Int32);
            RequireType(variable.Token, local.Type, value.Type);
            il.StoreLocal(local.Slot);
            return value.Stack;
        }

        var token = assignment.Target.Token;
        KernValue receiver;
        int receiverStack;
        if (assignment.Target is NameSyntax path)
        {
            receiver = EmitName(il, path.Name, locals, path.Name.Suffix.Count - 1);
            receiverStack = 1;
            token = path.Name.Suffix[^1];
        }
        else if (assignment.Target is FieldAccessSyntax access)
        {
            (receiver, receiverStack) = EmitExpression(il, access.Receiver, locals);
        }
        else
        {
            throw Error(token, "Expected a variable or field as assignment target.");
        }

        var field = ResolveField(receiver, token, locals.Owner);
        var fieldValue = EmitExpression(il, assignment.Value, locals, int32Literals: field.Type.Primitive == PrimitiveTypeCode.Int32);
        RequireType(token, field.Type, fieldValue.Type, subject: "Field");
        il.OpCode(ILOpCode.Stfld);
        il.Token(field.Handle);
        return Math.Max(receiverStack, 1 + fieldValue.Stack);
    }

    private KernValue EmitName(InstructionEncoder il, QualifiedName name, MethodLocals locals, int fieldCount)
    {
        KernValue value;
        if (name.First.Text == "self")
        {
            var owner = locals.Owner ?? throw Error(name.First, "'self' is only available in an instance member.");
            if (!locals.SelfInitialized)
                throw Error(name.First, "'self' is not available in base constructor arguments.");

            il.LoadArgument(0);
            value = new KernValue(default, owner);
        }
        else
        {
            var local = FindLocal(name.First, locals);
            LoadNamed(il, local);
            value = local.Type;
        }

        for (var i = 0; i < fieldCount; i++)
            value = LoadField(il, value, name.Suffix[i], locals.Owner);

        return value;
    }

    private static KernValue LoadField(InstructionEncoder il, KernValue receiver, Token name, ClassSymbol? owner)
    {
        var field = ResolveField(receiver, name, owner);
        il.OpCode(ILOpCode.Ldfld);
        il.Token(field.Handle);
        return field.Type;
    }

    private static FieldSymbol ResolveField(KernValue receiver, Token name, ClassSymbol? owner)
    {
        for (var type = receiver.Class; type is not null; type = type.BaseClass)
        {
            if (!type.Fields.TryGetValue(name.Text, out var field))
                continue;

            CheckAccess(name, "Field", field.Visibility, type, receiver.Class, owner);

            return field;
        }

        throw Error(name, $"Type '{receiver}' has no field '{name.Text}'.");
    }

    private static void CheckAccess(Token name, string member, MemberVisibility visibility, ClassSymbol declaring,
        ClassSymbol? receiver, ClassSymbol? owner)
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

    private int EmitCall(InstructionEncoder il, InvocationSyntax call, MethodLocals locals)
    {
        if (call is not CallSyntax { Callee.IsQualified: false } named)
        {
            var result = EmitInvocation(il, call, locals, depth: 0);
            if (result.Type.HasValue)
                il.OpCode(ILOpCode.Pop);

            return result.Stack;
        }

        var callee = named.Callee.First;
        if (methods.TryGetValue(callee.Text, out var function))
        {
            if (call.Arguments.Count != 0)
                throw Error(callee, $"Function '{callee.Text}' takes no arguments.");

            il.Call(function);
            return 0;
        }

        if (callee.Text != "print")
            throw Error(callee, $"Unknown function '{callee.Text}'.");
        if (call.Arguments.Count != 1)
            throw Error(callee, "'print' takes exactly one argument.");

        var value = EmitExpression(il, call.Arguments[0], locals);
        var type = ClrArgument(value.Type, call.Arguments[0].Token);
        if (!printMethods.TryGetValue(type, out var writeLine))
        {
            writeLine = BindMethod(typeof(Console), nameof(Console.WriteLine), [type], callee).Reference;
            printMethods.Add(type, writeLine);
        }

        il.Call(writeLine);
        return value.Stack;
    }

    private (KernValue? Type, int Stack) EmitInvocation(InstructionEncoder il, InvocationSyntax call,
        MethodLocals locals, int depth)
    {
        if (call is NewSyntax creation)
        {
            var className = creation.ClassName;
            if (className.IsQualified || !classes.TryGetValue(className.First.Text, out var classType))
                throw Error(creation.Token, $"Unknown Kern class '{className}'.");
            var stack = EmitKernArguments(il, classType.Parameters, creation.Arguments, creation.Token, locals, depth,
                receiverSlots: 0, className: classType.Name);

            il.OpCode(ILOpCode.Newobj);
            il.Token(classType.Constructor);
            return (new KernValue(default, classType), Math.Max(1, stack));
        }

        if (call is MemberCallSyntax member)
        {
            var receiverValue = EmitExpression(il, member.Receiver, locals, depth + 1);
            return EmitReceiverCall(il, member, member.Method, receiverValue.Type, locals, depth, receiverValue.Stack);
        }

        var name = ((CallSyntax)call).Callee;
        var self = name.First.Text == "self";
        var methodName = name.Suffix[^1];
        if (locals.Named.TryGetValue(name.First.Text, out var receiver) || self)
        {
            if (!self && name.Suffix.Count == 1)
            {
                var address = ClrReceiverType(receiver.Type).IsValueType;
                LoadNamed(il, receiver, address);
                return EmitReceiverCall(il, call, methodName, receiver.Type, locals, depth, 1, address);
            }

            var value = EmitName(il, name, locals, name.Suffix.Count - 1);
            return EmitReceiverCall(il, call, methodName, value, locals, depth, 1);
        }

        var typeName = name.Suffix.Count == 1
            ? name.First.Text
            : name.First.Text + "." + string.Join(".", name.Suffix.Take(name.Suffix.Count - 1).Select(static part => part.Text));
        var type = FindClrType(typeName) ?? throw Error(name.First, $"Unknown .NET type '{typeName}'.");
        return EmitBoundCall(il, call, type, methodName.Text, locals, depth, null);
    }

    private (KernValue? Type, int Stack) EmitReceiverCall(InstructionEncoder il, InvocationSyntax call, Token name,
        KernValue receiver, MethodLocals locals, int depth, int receiverStack, bool address = false)
    {
        for (var type = receiver.Class; type is not null; type = type.BaseClass)
        {
            if (!type.Methods.TryGetValue(name.Text, out var method))
                continue;

            CheckAccess(name, "Method", method.Visibility, type, receiver.Class, locals.Owner);
            var stack = EmitKernArguments(il, method.Parameters, call.Arguments, name, locals, depth,
                receiverSlots: 1, className: type.Name, methodName: name.Text);
            CallVirtual(il, method.Handle);
            return (method.Result, Math.Max(receiverStack, stack));
        }

        var clrType = ClrReceiverType(receiver);
        if (!address && clrType.IsValueType)
        {
            var slot = locals.Allocate(receiver);
            il.StoreLocal(slot);
            il.LoadLocalAddress(slot);
        }

        return EmitBoundCall(il, call, clrType, name.Text, locals, depth, receiverStack);
    }

    private int EmitKernArguments(InstructionEncoder il, BoundParameter[] parameters, IReadOnlyList<ExpressionSyntax> arguments,
        Token site, MethodLocals locals, int depth, int receiverSlots, string className, string? methodName = null)
    {
        if (arguments.Count != parameters.Length)
        {
            var detail = parameters.Length == 0 ? "takes no arguments" : $"expects {parameters.Length} argument(s), got {arguments.Count}";
            var target = methodName is null ? $"Constructor for '{className}'" : $"Method '{className}.{methodName}'";
            throw Error(site, $"{target} {detail}.");
        }

        var stack = receiverSlots;
        for (var i = 0; i < arguments.Count; i++)
        {
            var parameter = parameters[i];
            var argument = arguments[i];
            var value = EmitExpression(il, argument, locals, depth + 1, int32Literals: parameter.Type.Primitive == PrimitiveTypeCode.Int32);
            if (!IsAssignable(parameter.Type, value.Type))
                throw Error(argument.Token, $"Argument '{parameter.Name}' requires {parameter.Type}, found {value.Type}.");

            stack = Math.Max(stack, receiverSlots + i + value.Stack);
        }

        return stack;
    }

    private static void LoadNamed(InstructionEncoder il, Local local, bool address = false)
    {
        if (local.IsParameter)
        {
            if (address)
                il.LoadArgumentAddress(local.Slot);
            else
                il.LoadArgument(local.Slot);
        }
        else if (address)
            il.LoadLocalAddress(local.Slot);
        else
            il.LoadLocal(local.Slot);
    }

    private (KernValue? Type, int Stack) EmitBoundCall(InstructionEncoder il, InvocationSyntax call,
        Type type, string methodName, MethodLocals locals, int depth, int? receiverStack)
    {
        var count = call.Arguments.Count;
        Span<PrimitiveTypeCode> signature = count <= 16 ? stackalloc PrimitiveTypeCode[count] : new PrimitiveTypeCode[count];
        var instance = receiverStack.HasValue;
        var receiverSlots = instance ? 1 : 0;
        var stack = receiverStack ?? 0;
        for (var i = 0; i < count; i++)
        {
            var argument = EmitExpression(il, call.Arguments[i], locals, depth + 1);
            signature[i] = ClrArgument(argument.Type, call.Arguments[i].Token);
            stack = Math.Max(stack, receiverSlots + i + argument.Stack);
        }

        var method = BindMethod(type, methodName, signature, call.Token, instance);
        var byAddress = instance && type.IsValueType;
        if (instance && (!byAddress || method.Virtual))
            CallVirtual(il, method.Reference, byAddress ? type : null);
        else
            il.Call(method.Reference);

        return (method.Result is { } result ? new KernValue(result) : null, Math.Max(stack, method.Result.HasValue ? 1 : 0));
    }

    private (MemberReferenceHandle Reference, PrimitiveTypeCode? Result, bool Virtual) BindMethod(Type type, string name,
        ReadOnlySpan<PrimitiveTypeCode> signature, Token site, bool instance = false)
    {
        MethodInfo? match = null;
        PrimitiveTypeCode? result = null;
        var flags = BindingFlags.Public | (instance ? BindingFlags.Instance : BindingFlags.Static | BindingFlags.FlattenHierarchy);
        foreach (var member in type.GetMember(name, MemberTypes.Method, flags))
        {
            var method = (MethodInfo)member;
            if (method.IsGenericMethod || method.IsAbstract || !method.DeclaringType!.IsPublic ||
                (method.CallingConvention & CallingConventions.VarArgs) != 0)
                continue;

            var candidateResult = ClrValueType(method.ReturnType);
            if ((candidateResult is null && method.ReturnType != typeof(void)) || !Matches(method, signature))
                continue;

            if (match is not null)
                throw Error(site, $"Ambiguous {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}'.");

            match = method;
            result = candidateResult;
        }

        if (match is null)
            throw Error(site, $"No supported {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}' matches the argument types.");

        if (!methodReferences.TryGetValue(match, out var reference))
        {
            reference = ReferenceMethod(match, result, signature);
            methodReferences.Add(match, reference);
        }

        return (reference, result, match.IsVirtual);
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

    private (KernValue Type, int Stack) EmitExpression(InstructionEncoder il, ExpressionSyntax expression,
        MethodLocals locals, int depth = 0, bool int32Literals = false)
    {
        if (depth >= ExpressionSyntax.MaxDepth)
            throw Error(expression.Token, "Expression exceeds the nesting limit.");

        var token = expression.Token;
        switch (expression)
        {
            case NameSyntax name:
                return (EmitName(il, name.Name, locals, name.Name.Suffix.Count), 1);
            case FieldAccessSyntax field:
                var receiver = EmitExpression(il, field.Receiver, locals, depth + 1);
                return (LoadField(il, receiver.Type, field.Field, locals.Owner), receiver.Stack);
            case AtomSyntax:
                return (new KernValue(EmitLiteral(il, token, int32Literals)), 1);
            case CallSyntax { Callee.IsQualified: false } call:
                throw Error(token, $"Call '{call.Callee}' cannot be used as a value.");
            case InvocationSyntax call:
                var result = EmitInvocation(il, call, locals, depth);
                return result.Type is { } type
                    ? (type, result.Stack)
                    : throw Error(token, $"Void call '{(call is CallSyntax named ? named.Callee.ToString() : token.Text)}' cannot be used as a value.");
            case UnarySyntax unary:
                if (token.Text == "-" && unary.Operand is AtomSyntax { Token.Kind: TokenKind.LiteralNumber } number &&
                    ulong.TryParse(number.Token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var magnitude) &&
                    magnitude == (int32Literals ? 1UL << 31 : 1UL << 63))
                {
                    if (int32Literals)
                    {
                        il.LoadConstantI4(int.MinValue);
                        return (new KernValue(PrimitiveTypeCode.Int32), 1);
                    }

                    il.LoadConstantI8(long.MinValue);
                    return (new KernValue(PrimitiveTypeCode.Int64), 1);
                }

                var operand = EmitExpression(il, unary.Operand, locals, depth + 1, int32Literals);
                if (!IsNumeric(operand.Type))
                    throw Error(token, $"Operator '{token.Text}' requires a numeric operand.");
                if (token.Text == "-")
                    il.OpCode(ILOpCode.Neg);
                return operand;
            case BinarySyntax binary:
                var left = EmitExpression(il, binary.Left, locals, depth + 1, int32Literals);
                var right = EmitExpression(il, binary.Right, locals, depth + 1, int32Literals);
                if (!IsNumeric(left.Type) || left.Type != right.Type)
                    throw Error(token, $"Operator '{token.Text}' requires two numbers of the same type.");

                il.OpCode(token.Text switch
                {
                    "+" => ILOpCode.Add,
                    "-" => ILOpCode.Sub,
                    "*" => ILOpCode.Mul,
                    "/" => ILOpCode.Div,
                    "%" => ILOpCode.Rem,
                    _ => throw Error(token, $"Unsupported operator '{token.Text}'."),
                });
                return (left.Type, Math.Max(left.Stack, 1 + right.Stack));
            default:
                throw Error(token, "Unsupported expression.");
        }
    }

    private static bool IsNumeric(KernValue type) =>
        type.Primitive is PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.Double;

    private static PrimitiveTypeCode ClrArgument(KernValue value, Token site) =>
        value.Class is null ? value.Primitive : throw Error(site, $"Kern class '{value}' cannot be passed as a .NET argument.");

    private static Local FindLocal(Token name, MethodLocals locals) =>
        locals.Named.TryGetValue(name.Text, out var local) ? local : throw Error(name, $"Unknown variable '{name.Text}'.");

    private KernValue ResolveType(QualifiedName name)
    {
        if (!name.IsQualified && classes.TryGetValue(name.First.Text, out var type))
            return new KernValue(default, type);

        return new KernValue((name.IsQualified ? null : name.First.Text) switch
        {
            "i64" => PrimitiveTypeCode.Int64,
            "f64" => PrimitiveTypeCode.Double,
            "char" => PrimitiveTypeCode.Char,
            "string" => PrimitiveTypeCode.String,
            _ => ClrValueType(FindClrType(name.ToString())) ?? throw Error(name.First, $"Unknown or unsupported type '{name}'."),
        });
    }

    private static Type? FindClrType(string name)
    {
        if (!name.Contains('.'))
            name = "System." + name;

        // shortcut: reference the core library and console assembly until Kern supports explicit assembly references.
        var type = typeof(object).Assembly.GetType(name) ?? typeof(Console).Assembly.GetType(name);
        return type is { IsPublic: true, ContainsGenericParameters: false } ? type : null;
    }

    private static PrimitiveTypeCode? ClrValueType(Type? type)
    {
        if (type is null || type.IsEnum)
            return null;

        return Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean => PrimitiveTypeCode.Boolean,
            TypeCode.Char => PrimitiveTypeCode.Char,
            TypeCode.Int32 => PrimitiveTypeCode.Int32,
            TypeCode.Int64 => PrimitiveTypeCode.Int64,
            TypeCode.Double => PrimitiveTypeCode.Double,
            TypeCode.String => PrimitiveTypeCode.String,
            _ => null,
        };
    }

    private static Type ClrReceiverType(KernValue type) => type.Class is not null ? typeof(object) : type.Primitive switch
    {
        PrimitiveTypeCode.Boolean => typeof(bool),
        PrimitiveTypeCode.Char => typeof(char),
        PrimitiveTypeCode.Int32 => typeof(int),
        PrimitiveTypeCode.Int64 => typeof(long),
        PrimitiveTypeCode.Double => typeof(double),
        PrimitiveTypeCode.String => typeof(string),
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported CLR value type."),
    };

    private static void RequireType(Token name, KernValue expected, KernValue actual, string subject = "Variable")
    {
        if (!IsAssignable(expected, actual))
            throw Error(name, $"{subject} '{name.Text}' requires {expected}, found {actual}.");
    }

    private static bool IsAssignable(KernValue expected, KernValue actual) =>
        expected == actual || (expected.Class is { } target && IsSameOrDerived(actual.Class, target));

    private static bool IsSameOrDerived(ClassSymbol? type, ClassSymbol target)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (type == target)
                return true;
        }

        return false;
    }

    private sealed class ClassSymbol(ClassSyntax declaration, TypeDefinitionHandle definition, MethodDefinitionHandle constructor)
    {
        public ClassSyntax Declaration { get; } = declaration;
        public string Name => Declaration.Name.Text;
        public TypeDefinitionHandle Definition { get; } = definition;
        public MethodDefinitionHandle Constructor { get; } = constructor;
        public ClassSymbol? BaseClass { get; set; }
        public BoundParameter[] Parameters { get; set; } = [];
        public Dictionary<string, FieldSymbol> Fields { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, MethodSymbol> Methods { get; } = new(StringComparer.Ordinal);
    }

    private readonly record struct FieldSymbol(KernValue Type, FieldDefinitionHandle Handle, MemberVisibility Visibility);
    private sealed record MethodSymbol(MethodDefinitionHandle Handle, BoundParameter[] Parameters, KernValue? Result, MemberVisibility Visibility);

    private readonly record struct KernValue(PrimitiveTypeCode Primitive, ClassSymbol? Class = null)
    {
        public SlotType Slot => new(Primitive, Class?.Definition ?? default);

        public override string ToString() => Class?.Name ?? Primitive.ToString();
    }

    private readonly record struct BoundParameter(string Name, KernValue Type);
    private readonly record struct Local(int Slot, KernValue Type, bool IsParameter = false);

    private sealed class MethodLocals(ClassSymbol? owner)
    {
        public ClassSymbol? Owner { get; } = owner;
        public bool SelfInitialized { get; set; }
        public Dictionary<string, Local> Named { get; } = new(StringComparer.Ordinal);
        public List<SlotType> Types { get; } = [];

        public int Allocate(KernValue type)
        {
            var slot = Types.Count;
            Types.Add(type.Slot);
            return slot;
        }
    }

    private PrimitiveTypeCode EmitLiteral(InstructionEncoder il, Token literal, bool int32Literals)
    {
        var text = literal.Text;
        switch (literal.Kind)
        {
            case TokenKind.LiteralString:
                LoadString(il, DecodeString(text.AsSpan(1, text.Length - 2)));
                return PrimitiveTypeCode.String;
            case TokenKind.LiteralChar:
                il.LoadConstantI4(text[1] == '\\' ? DecodeEscape(text[2]) : text[1]);
                return PrimitiveTypeCode.Char;
            case TokenKind.LiteralNumber:
                if (long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var integer))
                {
                    if (int32Literals)
                    {
                        if (integer > int.MaxValue)
                            throw Error(literal, $"Numeric literal '{text}' is out of range for Int32.");

                        il.LoadConstantI4((int)integer);
                        return PrimitiveTypeCode.Int32;
                    }

                    il.LoadConstantI8(integer);
                    return PrimitiveTypeCode.Int64;
                }

                if ((text.Contains('.') || text.Contains('e') || text.Contains('E')) &&
                    double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
                {
                    il.LoadConstantR8(real);
                    return PrimitiveTypeCode.Double;
                }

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

    private static CompilationException Error(Token token, string message) =>
        new($"{token.Position.Line}:{token.Position.Column}: {message}");
}

public sealed class CompilationException(string message) : Exception(message);
