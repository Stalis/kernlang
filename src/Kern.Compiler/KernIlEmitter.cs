using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Kern.Compiler;

public sealed class KernIlEmitter : IlEmitter
{
    private readonly Dictionary<BoundRoutine, MethodDefinitionHandle> methods = new();
    private readonly Dictionary<BoundAggregate, TypeDefinitionHandle> types = new();
    private readonly Dictionary<BoundEnum, TypeDefinitionHandle> enumTypes = new();
    private readonly Dictionary<BoundInterface, TypeDefinitionHandle> interfaceTypes = new();
    private readonly Dictionary<BoundField, FieldDefinitionHandle> fields = new();
    private readonly Dictionary<MethodInfo, MemberReferenceHandle> methodReferences = new();

    private KernIlEmitter(string assemblyName, bool library) : base(assemblyName, library) { }

    public static BlobBuilder Emit(BoundProgram program, string assemblyName) =>
        new KernIlEmitter(assemblyName, program.EntryPoint is null).EmitProgram(program);

    private BlobBuilder EmitProgram(BoundProgram program)
    {
        var nextMethod = 1;
        foreach (var function in program.Functions)
            methods.Add(function, MetadataTokens.MethodDefinitionHandle(nextMethod++));

        // TypeDef and MethodDef rows follow declaration order, including forward references.
        foreach (var type in program.Aggregates)
        {
            types.Add(type, GetNextTypeDefinition(types.Count));
            methods.Add(type.Constructor, MetadataTokens.MethodDefinitionHandle(nextMethod++));
            foreach (var method in type.Methods)
                methods.Add(method, MetadataTokens.MethodDefinitionHandle(nextMethod++));
        }

        foreach (var type in program.Enums)
            enumTypes.Add(type, GetNextTypeDefinition(types.Count + enumTypes.Count));

        var firstInterfaceMethod = nextMethod;
        foreach (var contract in program.Interfaces)
        {
            interfaceTypes.Add(contract, GetNextTypeDefinition(types.Count + enumTypes.Count + interfaceTypes.Count));
            foreach (var method in contract.Methods.Values)
                methods.Add(method, MetadataTokens.MethodDefinitionHandle(nextMethod++));
        }

        var firstField = 1;
        foreach (var type in program.Aggregates)
        {
            var baseType = type.BaseClass is { } parent ? types[parent] : default;
            DefineAggregate(type.Name, methods[type.Constructor], MetadataTokens.FieldDefinitionHandle(firstField), baseType, type.IsStruct);
            firstField += type.Fields.Count;
        }

        foreach (var type in program.Aggregates)
        {
            foreach (var field in type.Fields)
            {
                var access = field.Visibility switch
                {
                    MemberVisibility.Public => FieldAttributes.Public,
                    MemberVisibility.Protected => FieldAttributes.Family,
                    _ => FieldAttributes.Private,
                };
                fields.Add(field, DefineField(field.Name, ToSlot(field.Type), access));
            }
        }

        foreach (var type in program.Enums)
        {
            DefineEnum(type.Name, enumTypes[type], MetadataTokens.MethodDefinitionHandle(firstInterfaceMethod),
                MetadataTokens.FieldDefinitionHandle(firstField), type.Members);
            firstField += 1 + type.Members.Count;
        }
        var interfaceMethodRow = firstInterfaceMethod;
        foreach (var contract in program.Interfaces)
        {
            DefineInterface(contract.Name, MetadataTokens.MethodDefinitionHandle(interfaceMethodRow),
                MetadataTokens.FieldDefinitionHandle(firstField));
            interfaceMethodRow += contract.Methods.Count;
        }
        foreach (var type in program.Aggregates)
        {
            if (type.Interfaces.Count == 1)
                ImplementInterface(types[type], interfaceTypes[type.Interfaces[0]]);
            else if (type.Interfaces.Count > 1)
            {
                foreach (var contract in type.Interfaces.OrderBy(contract => MetadataTokens.GetRowNumber(interfaceTypes[contract])))
                    ImplementInterface(types[type], interfaceTypes[contract]);
            }
        }

        foreach (var function in program.Functions)
            EmitRoutine(function);
        foreach (var type in program.Aggregates)
        {
            EmitRoutine(type.Constructor);
            foreach (var method in type.Methods)
                EmitRoutine(method);
        }
        foreach (var contract in program.Interfaces)
        {
            foreach (var method in contract.Methods.Values)
                DefineInterfaceMethod(method.Name, GetParameters(method), method.Result.IsVoid ? null : ToSlot(method.Result));
        }

        return BuildAssembly(program.EntryPoint is { } entryPoint ? methods[entryPoint] : default);
    }

    private void EmitRoutine(BoundRoutine routine)
    {
        var il = new InstructionEncoder(new BlobBuilder(), new ControlFlowBuilder());
        var locals = new List<SlotType>(routine.Locals.Count);
        foreach (var variable in routine.Locals)
            locals.Add(ToSlot(variable.Type));

        var parameters = GetParameters(routine);

        var maxStack = 0;
        if (routine.IsConstructor)
        {
            il.LoadArgument(0);
            if (routine.Owner is { IsStruct: true } valueType)
            {
                il.OpCode(ILOpCode.Initobj);
                il.Token(types[valueType]);
                maxStack = 1;
            }
            else
            {
                maxStack = EmitArguments(il, routine.BaseArguments, locals, 1);
                var parent = routine.Owner!.BaseClass;
                CallBaseConstructor(il, parent is null ? default : methods[parent.Constructor]);
            }
        }

        var result = routine.Result.IsVoid ? (SlotType?)null : ToSlot(routine.Result);
        var context = new StatementContext(locals, result);
        maxStack = Math.Max(maxStack, EmitStatements(il, routine.Body, context, null, 0));
        if (context.ReturnLabel is { } returnLabel)
        {
            il.MarkLabel(returnLabel);
            if (context.ReturnSlot is { } slot)
                il.LoadLocal(slot);
            il.OpCode(ILOpCode.Ret);
        }
        else if (FallsThrough(routine.Body))
        {
            il.OpCode(ILOpCode.Ret);
        }

        var attributes = routine.Visibility switch
        {
            MemberVisibility.Protected => MethodAttributes.Family,
            MemberVisibility.Private => MethodAttributes.Private,
            _ => MethodAttributes.Public,
        };
        if (routine.IsConstructor)
            attributes |= MethodAttributes.SpecialName | MethodAttributes.RTSpecialName;
        attributes |= routine.Owner is null ? MethodAttributes.Static : MethodAttributes.HideBySig;
        attributes |= routine.Dispatch switch
        {
            MethodDispatch.Virtual => MethodAttributes.Virtual | MethodAttributes.NewSlot,
            MethodDispatch.Override => MethodAttributes.Virtual,
            // An implicit interface implementation needs a CLR slot without becoming overridable in Kern.
            _ when routine.ImplementsInterfaceMethod => MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Final,
            _ => 0,
        };

        DefineMethod(routine.Name, il, maxStack, locals, attributes, parameters, result);
    }

    private ParameterSlot[] GetParameters(BoundRoutine routine)
    {
        ParameterSlot[] parameters = routine.Parameters.Count == 0 ? [] : new ParameterSlot[routine.Parameters.Count];
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = routine.Parameters[i];
            parameters[i] = new ParameterSlot(parameter.Name, ToSlot(parameter.Type));
        }
        return parameters;
    }

    private readonly record struct LoopLabels(LabelHandle Check, LabelHandle Exit, int ProtectedDepth);

    private sealed class StatementContext(List<SlotType> locals, SlotType? result)
    {
        public List<SlotType> Locals { get; } = locals;
        public LabelHandle? ReturnLabel { get; set; }
        public SlotType? Result { get; } = result;
        public int? ReturnSlot { get; set; }
    }

    private static bool FallsThrough(IReadOnlyList<BoundStatement> statements) =>
        statements.Count == 0 || statements[^1].FallsThrough;

    private int EmitStatements(InstructionEncoder il, IReadOnlyList<BoundStatement> statements, StatementContext context,
        LoopLabels? loop, int protectedDepth)
    {
        var stack = 0;
        List<(LabelHandle TryStart, BoundBlock Cleanup)>? deferred = null;
        foreach (var statement in statements)
        {
            if (statement is BoundDefer registration)
            {
                // A preceding branch may target this offset, but only fallthrough may enter the try region.
                il.OpCode(ILOpCode.Nop);
                var start = il.DefineLabel();
                il.MarkLabel(start);
                (deferred ??= []).Add((start, registration.Body));
                protectedDepth++;
            }
            else
            {
                stack = Math.Max(stack, EmitStatement(il, statement, context, loop, protectedDepth));
            }
        }

        if (deferred is null)
            return stack;

        var fallsThrough = FallsThrough(statements);
        for (var i = deferred.Count - 1; i >= 0; i--)
        {
            var (tryStart, cleanup) = deferred[i];
            var handlerStart = il.DefineLabel();
            var end = il.DefineLabel();
            if (fallsThrough)
                il.Branch(ILOpCode.Leave, end);
            il.MarkLabel(handlerStart);
            stack = Math.Max(stack, EmitStatements(il, cleanup.Statements, context, null, protectedDepth));
            il.OpCode(ILOpCode.Endfinally);
            il.MarkLabel(end);
            il.ControlFlowBuilder!.AddFinallyRegion(tryStart, handlerStart, handlerStart, end);
            protectedDepth--;
        }
        return stack;
    }

    private int EmitStatement(InstructionEncoder il, BoundStatement statement, StatementContext context, LoopLabels? loop, int protectedDepth)
    {
        var locals = context.Locals;
        switch (statement)
        {
            case BoundDeclaration declaration:
                var initializerStack = EmitExpression(il, declaration.Value, locals);
                il.StoreLocal(declaration.Variable.Ordinal);
                return initializerStack;
            case BoundAssignment { Target: BoundVariablePlace variable } assignment:
                var valueStack = EmitExpression(il, assignment.Value, locals);
                il.StoreLocal(variable.Variable.Ordinal);
                return valueStack;
            case BoundAssignment { Target: BoundFieldPlace field } assignment:
                var receiverStack = field.Receiver.Type.Aggregate is { IsStruct: true }
                    ? EmitStructReceiver(il, field.Receiver, locals)
                    : EmitExpression(il, field.Receiver, locals);
                var fieldStack = EmitExpression(il, assignment.Value, locals);
                il.OpCode(ILOpCode.Stfld);
                il.Token(fields[field.Field]);
                return Math.Max(receiverStack, 1 + fieldStack);
            case BoundAssignment { Target: BoundIndex element } assignment:
                var indexStack = EmitIndexInputs(il, element, locals);
                var elementStack = EmitExpression(il, assignment.Value, locals);
                il.OpCode(ILOpCode.Stelem);
                il.Token(GetTypeToken(element.Type));
                return Math.Max(indexStack, 2 + elementStack);
            case BoundExpressionStatement expression:
                var expressionStack = EmitExpression(il, expression.Expression, locals);
                if (!expression.Expression.Type.IsVoid)
                    il.OpCode(ILOpCode.Pop);
                return expressionStack;
            case BoundReturn exit:
                var returnStack = exit.Value is null ? 0 : EmitExpression(il, exit.Value, locals);
                if (protectedDepth == 0)
                {
                    il.OpCode(ILOpCode.Ret);
                }
                else
                {
                    if (context.Result is { } result)
                    {
                        if (context.ReturnSlot is null)
                        {
                            context.ReturnSlot = locals.Count;
                            locals.Add(result);
                        }
                        il.StoreLocal(context.ReturnSlot.Value);
                    }
                    il.Branch(ILOpCode.Leave, context.ReturnLabel ??= il.DefineLabel());
                }
                return returnStack;
            case BoundBlock block:
                return EmitStatements(il, block.Statements, context, loop, protectedDepth);
            case BoundIf branch:
                return EmitIf(il, branch, context, loop, protectedDepth);
            case BoundWhile cycle:
                return EmitWhile(il, cycle, context, protectedDepth);
            case BoundLoopJump jump:
                var target = loop!.Value;
                il.Branch(protectedDepth == target.ProtectedDepth ? ILOpCode.Br : ILOpCode.Leave,
                    jump.IsBreak ? target.Exit : target.Check);
                return 0;
            default:
                throw new InvalidOperationException("Unknown bound statement.");
        }
    }

    private int EmitIf(InstructionEncoder il, BoundIf branch, StatementContext context, LoopLabels? loop, int protectedDepth)
    {
        var alternate = il.DefineLabel();
        var stack = EmitExpression(il, branch.Condition, context.Locals);
        il.Branch(ILOpCode.Brfalse, alternate);
        stack = Math.Max(stack, EmitStatements(il, branch.Body.Statements, context, loop, protectedDepth));
        var skipAlternative = branch.Alternative is not null && branch.Body.FallsThrough;
        var end = skipAlternative ? il.DefineLabel() : default;
        if (skipAlternative)
            il.Branch(ILOpCode.Br, end);
        il.MarkLabel(alternate);
        if (branch.Alternative is { } alternative)
            stack = Math.Max(stack, EmitStatement(il, alternative, context, loop, protectedDepth));
        if (skipAlternative)
            il.MarkLabel(end);
        return stack;
    }

    private int EmitWhile(InstructionEncoder il, BoundWhile cycle, StatementContext context, int protectedDepth)
    {
        var loop = new LoopLabels(il.DefineLabel(), il.DefineLabel(), protectedDepth);
        il.MarkLabel(loop.Check);
        var stack = 0;
        if (!cycle.IsUnconditional)
        {
            stack = EmitExpression(il, cycle.Condition, context.Locals);
            il.Branch(ILOpCode.Brfalse, loop.Exit);
        }
        stack = Math.Max(stack, EmitStatements(il, cycle.Body.Statements, context, loop, protectedDepth));
        if (cycle.Body.FallsThrough)
            il.Branch(ILOpCode.Br, loop.Check);
        il.MarkLabel(loop.Exit);
        return stack;
    }

    private int EmitExpression(InstructionEncoder il, BoundExpression expression, List<SlotType> locals)
    {
        switch (expression)
        {
            case BoundVariablePlace variable:
                LoadVariable(il, variable.Variable);
                return 1;
            case BoundFieldPlace field:
                return EmitField(il, field, locals);
            case BoundNewArray array:
                var lengthStack = EmitArrayInteger(il, array.Length, locals);
                il.OpCode(ILOpCode.Newarr);
                il.Token(GetTypeToken(array.Type.ElementType));
                return lengthStack;
            case BoundIndex element:
                return EmitIndex(il, element, locals, ILOpCode.Ldelem);
            case BoundArrayLength length:
                var arrayStack = EmitExpression(il, length.Receiver, locals);
                il.OpCode(ILOpCode.Ldlen);
                il.OpCode(ILOpCode.Conv_i8);
                return arrayStack;
            case BoundSelf self:
                il.LoadArgument(0);
                if (self.Type.Aggregate is { IsStruct: true } valueType)
                {
                    il.OpCode(ILOpCode.Ldobj);
                    il.Token(types[valueType]);
                }
                return 1;
            case BoundInteger integer:
                if (integer.Type.Primitive == PrimitiveTypeCode.Int64)
                    il.LoadConstantI8(integer.Value);
                else
                    il.LoadConstantI4((int)integer.Value);
                return 1;
            case BoundReal real:
                il.LoadConstantR8(real.Value);
                return 1;
            case BoundString text:
                LoadString(il, text.Value);
                return 1;
            case BoundNegation negation:
                var operandStack = EmitExpression(il, negation.Operand, locals);
                il.OpCode(ILOpCode.Neg);
                return operandStack;
            case BoundLogicalNot logicalNot:
                var booleanStack = EmitExpression(il, logicalNot.Operand, locals);
                EmitLogicalNot(il);
                return Math.Max(booleanStack, 2);
            case BoundBinary binary:
                return EmitBinary(il, binary, locals);
            case BoundNew creation:
                var creationStack = EmitArguments(il, creation.Arguments, locals, 0);
                il.OpCode(ILOpCode.Newobj);
                il.Token(methods[creation.Aggregate.Constructor]);
                return Math.Max(1, creationStack);
            case BoundCall call:
                var structCall = call.Method.Owner is { IsStruct: true };
                var callStack = call.Receiver is { } receiver && structCall
                    ? Math.Max(EmitStructReceiver(il, receiver, locals), EmitArguments(il, call.Arguments, locals, 1))
                    : EmitCallInputs(il, call.Receiver, call.Arguments, locals);
                if (call.Receiver is null || structCall)
                    il.Call(methods[call.Method]);
                else
                    CallVirtual(il, methods[call.Method]);
                return Math.Max(callStack, call.Type.IsVoid ? 0 : 1);
            case BoundBox boxed:
                var boxStack = EmitExpression(il, boxed.Value, locals);
                il.OpCode(ILOpCode.Box);
                il.Token(GetTypeToken(boxed.Value.Type));
                return boxStack;
            case BoundClrCall clrCall:
                return EmitClrCall(il, clrCall, locals);
            default:
                throw new InvalidOperationException("Unknown bound expression.");
        }
    }

    private int EmitBinary(InstructionEncoder il, BoundBinary binary, List<SlotType> locals)
    {
        var leftStack = EmitExpression(il, binary.Left, locals);
        var op = binary.Operator;
        if (op is BoundBinaryOperator.LogicalAnd or BoundBinaryOperator.LogicalOr)
        {
            var end = il.DefineLabel();
            il.OpCode(ILOpCode.Dup);
            il.Branch(op == BoundBinaryOperator.LogicalAnd ? ILOpCode.Brfalse : ILOpCode.Brtrue, end);
            il.OpCode(ILOpCode.Pop);
            var shortCircuitStack = EmitExpression(il, binary.Right, locals);
            il.MarkLabel(end);
            return Math.Max(2, Math.Max(leftStack, shortCircuitStack));
        }

        var rightStack = EmitExpression(il, binary.Right, locals);
        var floating = binary.Left.Type.Primitive == PrimitiveTypeCode.Double;
        il.OpCode(op switch
        {
            BoundBinaryOperator.Add => ILOpCode.Add,
            BoundBinaryOperator.Subtract => ILOpCode.Sub,
            BoundBinaryOperator.Multiply => ILOpCode.Mul,
            BoundBinaryOperator.Divide => ILOpCode.Div,
            BoundBinaryOperator.Remainder => ILOpCode.Rem,
            BoundBinaryOperator.Equal or BoundBinaryOperator.NotEqual => ILOpCode.Ceq,
            BoundBinaryOperator.Less => ILOpCode.Clt,
            BoundBinaryOperator.Greater => ILOpCode.Cgt,
            // Inverted floating-point comparisons must also reject unordered operands.
            BoundBinaryOperator.LessOrEqual => floating ? ILOpCode.Cgt_un : ILOpCode.Cgt,
            BoundBinaryOperator.GreaterOrEqual => floating ? ILOpCode.Clt_un : ILOpCode.Clt,
            _ => throw new InvalidOperationException("Unknown bound binary operator."),
        });
        if (op is BoundBinaryOperator.NotEqual or BoundBinaryOperator.LessOrEqual or BoundBinaryOperator.GreaterOrEqual)
            EmitLogicalNot(il);
        return Math.Max(leftStack, 1 + rightStack);
    }

    private static void EmitLogicalNot(InstructionEncoder il)
    {
        il.LoadConstantI4(0);
        il.OpCode(ILOpCode.Ceq);
    }

    private int EmitArrayInteger(InstructionEncoder il, BoundExpression expression, List<SlotType> locals)
    {
        var stack = EmitExpression(il, expression, locals);
        if (expression.Type.Primitive == PrimitiveTypeCode.Int64)
            il.OpCode(ILOpCode.Conv_ovf_i4);
        return stack;
    }

    private int EmitIndexInputs(InstructionEncoder il, BoundIndex element, List<SlotType> locals) =>
        Math.Max(EmitExpression(il, element.Receiver, locals), 1 + EmitArrayInteger(il, element.Index, locals));

    private int EmitIndex(InstructionEncoder il, BoundIndex element, List<SlotType> locals, ILOpCode opcode)
    {
        var stack = EmitIndexInputs(il, element, locals);
        il.OpCode(opcode);
        il.Token(GetTypeToken(element.Type));
        return stack;
    }

    private int EmitStructReceiver(InstructionEncoder il, BoundExpression receiver, List<SlotType> locals)
    {
        if (BoundPlace.IsWritableStruct(receiver))
        {
            switch (receiver)
            {
                case BoundSelf:
                    il.LoadArgument(0);
                    return 1;
                case BoundVariablePlace variable:
                    LoadVariable(il, variable.Variable, address: true);
                    return 1;
                case BoundFieldPlace field:
                    return EmitField(il, field, locals, address: true);
                case BoundIndex element:
                    return EmitIndex(il, element, locals, ILOpCode.Ldelema);
            }
        }

        var stack = EmitExpression(il, receiver, locals);
        SpillAddress(il, receiver.Type, locals);
        return stack;
    }

    private int EmitField(InstructionEncoder il, BoundFieldPlace field, List<SlotType> locals, bool address = false)
    {
        // Dotted field paths were bound iteratively and may be deeper than the expression nesting limit.
        List<BoundField>? suffix = null;
        while (field.Receiver is BoundFieldPlace parent && (!address || parent.Type.Aggregate is { IsStruct: true }))
        {
            (suffix ??= []).Add(field.Field);
            field = parent;
        }

        var stack = address && field.Receiver.Type.Aggregate is { IsStruct: true }
            ? EmitStructReceiver(il, field.Receiver, locals)
            : EmitExpression(il, field.Receiver, locals);
        var opcode = address ? ILOpCode.Ldflda : ILOpCode.Ldfld;
        il.OpCode(opcode);
        il.Token(fields[field.Field]);
        if (suffix is not null)
        {
            for (var i = suffix.Count - 1; i >= 0; i--)
            {
                il.OpCode(opcode);
                il.Token(fields[suffix[i]]);
            }
        }
        return stack;
    }

    private int EmitClrCall(InstructionEncoder il, BoundClrCall call, List<SlotType> locals)
    {
        var byAddress = call.Receiver is not null && call.ReceiverType.IsValueType;
        var stack = EmitCallInputs(il, call.Receiver, call.Arguments, locals, byAddress);
        if (!methodReferences.TryGetValue(call.Method, out var reference))
        {
            var count = call.Arguments.Count;
            Span<PrimitiveTypeCode> signature = count <= 16 ? stackalloc PrimitiveTypeCode[count] : new PrimitiveTypeCode[count];
            for (var i = 0; i < count; i++)
                signature[i] = call.Arguments[i].Type.Primitive;
            reference = ReferenceMethod(call.Method, call.Type.IsVoid ? null : call.Type.Primitive, signature);
            methodReferences.Add(call.Method, reference);
        }

        if (call.Receiver is not null && (!byAddress || call.Method.IsVirtual))
            CallVirtual(il, reference, byAddress ? call.ReceiverType : null);
        else
            il.Call(reference);
        return Math.Max(stack, call.Type.IsVoid ? 0 : 1);
    }

    private int EmitCallInputs(InstructionEncoder il, BoundExpression? receiver, IReadOnlyList<BoundExpression> arguments,
        List<SlotType> locals, bool byAddress = false)
    {
        if (receiver is null)
            return EmitArguments(il, arguments, locals, 0);

        int stack;
        if (byAddress && receiver is BoundVariablePlace variable)
        {
            LoadVariable(il, variable.Variable, address: true);
            stack = 1;
        }
        else
        {
            stack = EmitExpression(il, receiver, locals);
            if (byAddress)
                SpillAddress(il, receiver.Type, locals);
        }
        return Math.Max(stack, EmitArguments(il, arguments, locals, 1));
    }

    private void SpillAddress(InstructionEncoder il, KernType type, List<SlotType> locals)
    {
        var slot = locals.Count;
        locals.Add(ToSlot(type));
        il.StoreLocal(slot);
        il.LoadLocalAddress(slot);
    }

    private int EmitArguments(InstructionEncoder il, IReadOnlyList<BoundExpression> arguments, List<SlotType> locals, int stackBase)
    {
        var stack = stackBase;
        for (var i = 0; i < arguments.Count; i++)
            stack = Math.Max(stack, stackBase + i + EmitExpression(il, arguments[i], locals));
        return stack;
    }

    private static void LoadVariable(InstructionEncoder il, BoundVariable variable, bool address = false)
    {
        if (variable.IsParameter)
        {
            if (address)
                il.LoadArgumentAddress(variable.Ordinal);
            else
                il.LoadArgument(variable.Ordinal);
        }
        else if (address)
            il.LoadLocalAddress(variable.Ordinal);
        else
            il.LoadLocal(variable.Ordinal);
    }

    private EntityHandle GetTypeToken(KernType type)
    {
        var slot = ToSlot(type);
        if (slot.ArrayDepth > 0)
            return ReferenceArrayType(slot);
        if (!slot.Definition.IsNil)
            return slot.Definition;
        return ReferenceType(type.ClrPrimitive);
    }

    private SlotType ToSlot(KernType type)
    {
        var leaf = type.LeafType;
        return leaf.Aggregate is { } aggregate
            ? new SlotType(default, types[aggregate], aggregate.IsStruct, type.ArrayDepth)
            : leaf.Enum is { } enumType
                ? new SlotType(default, enumTypes[enumType], IsValueType: true, ArrayDepth: type.ArrayDepth)
                : leaf.Interface is { } contract ? new SlotType(default, interfaceTypes[contract], ArrayDepth: type.ArrayDepth)
                : new SlotType(leaf.Primitive, default, ArrayDepth: type.ArrayDepth);
    }
}
