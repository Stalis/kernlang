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
    private readonly Dictionary<BoundModule, (string? Namespace, string TypeName, bool IsPublic)> moduleTypes = new();
    private readonly string assemblyName;
    private readonly bool library;

    private KernIlEmitter(string assemblyName, bool library) : base(assemblyName, library, customDefaultModule: true)
    {
        this.assemblyName = assemblyName;
        this.library = library;
    }

    public static BlobBuilder Emit(BoundProgram program, string assemblyName) =>
        new KernIlEmitter(assemblyName, program.EntryPoint is null).EmitProgram(program);

    private BlobBuilder EmitProgram(BoundProgram program)
    {
        var modules = program.Modules.Count > 0
            ? program.Modules
            : [new BoundModule(null, program.Functions, program.Aggregates, program.Enums, program.Interfaces)];

        // Reserve TypeDef and MethodDef rows in exact emission order, including forward references.
        var nextType = 0;
        var nextMethod = 1;
        foreach (var module in modules)
        {
            var typeName = module.Name is null
                ? (library ? assemblyName : "<KernProgram>")
                : (module.Aggregates.Any(t => t.Name == "Module") ||
                   module.Enums.Any(t => t.Name == "Module") ||
                   module.Interfaces.Any(t => t.Name == "Module") ? "__Module" : "Module");
            var ns = module.Name is null ? (library ? "Kern" : null) : module.Name;
            var isPublic = module.Name is not null || library;
            moduleTypes.Add(module, (ns, typeName, isPublic));
            nextType++;
            foreach (var function in module.Functions)
                methods.Add(function, MetadataTokens.MethodDefinitionHandle(nextMethod++));
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                types.Add(type, GetNextTypeDefinition(nextType++));
                methods.Add(type.Constructor, MetadataTokens.MethodDefinitionHandle(nextMethod++));
                foreach (var method in type.Methods)
                    methods.Add(method, MetadataTokens.MethodDefinitionHandle(nextMethod++));
            }
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Enums)
                enumTypes.Add(type, GetNextTypeDefinition(nextType++));
        }

        var firstInterfaceMethod = nextMethod;
        foreach (var module in modules)
        {
            foreach (var contract in module.Interfaces)
            {
                interfaceTypes.Add(contract, GetNextTypeDefinition(nextType++));
                foreach (var method in contract.Methods.Values)
                    methods.Add(method, MetadataTokens.MethodDefinitionHandle(nextMethod++));
            }
        }

        // Emit TypeDefs: module static classes first (matching reserved row order).
        var methodCursor = 1;
        var firstField = 1;
        foreach (var module in modules)
        {
            var (ns, typeName, isPublic) = moduleTypes[module];
            DefineStaticClass(ns, typeName, isPublic, MetadataTokens.MethodDefinitionHandle(methodCursor),
                MetadataTokens.FieldDefinitionHandle(firstField));
            methodCursor += module.Functions.Count;
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                EntityHandle baseHandle = type.BaseClass is { } parent
                    ? types[parent]
                    : type.ClrBaseClass is { } clrParent ? ReferenceType(clrParent) : default;
                DefineAggregate(type.Name, methods[type.Constructor], MetadataTokens.FieldDefinitionHandle(firstField),
                    baseHandle, type.IsStruct, type.Namespace);
                firstField += type.Fields.Count;
            }
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                foreach (var field in type.Fields)
                {
                    var access = field.Visibility switch
                    {
                        MemberVisibility.Public => FieldAttributes.Public,
                        MemberVisibility.Protected => FieldAttributes.Family,
                        _ => FieldAttributes.Private,
                    };
                    var handle = DefineField(field.Name, ToSlot(field.Type), access);
                    fields.Add(field, handle);
                    EmitNullableMetadata(handle, field.Type);
                }
            }
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Enums)
            {
                DefineEnum(type.Name, enumTypes[type], MetadataTokens.MethodDefinitionHandle(firstInterfaceMethod),
                    MetadataTokens.FieldDefinitionHandle(firstField), type.Members, type.Namespace);
                firstField += 1 + type.Members.Count;
            }
        }

        var interfaceMethodRow = firstInterfaceMethod;
        foreach (var module in modules)
        {
            foreach (var contract in module.Interfaces)
            {
                DefineInterface(contract.Name, MetadataTokens.MethodDefinitionHandle(interfaceMethodRow),
                    MetadataTokens.FieldDefinitionHandle(firstField), contract.Namespace);
                interfaceMethodRow += contract.Methods.Count;
            }
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                var impls = new List<EntityHandle>(type.Interfaces.Count + type.ClrInterfaces.Count);
                foreach (var contract in type.Interfaces)
                    impls.Add(interfaceTypes[contract]);
                foreach (var clrContract in type.ClrInterfaces)
                    impls.Add(ReferenceType(clrContract));

                foreach (var handle in impls.OrderBy(CodedIndex.TypeDefOrRefOrSpec))
                    ImplementInterface(types[type], handle);
            }
        }

        foreach (var module in modules)
        {
            foreach (var function in module.Functions)
                EmitRoutine(function);
        }

        foreach (var module in modules)
        {
            foreach (var type in module.Aggregates)
            {
                EmitRoutine(type.Constructor);
                foreach (var method in type.Methods)
                    EmitRoutine(method);
            }
        }

        foreach (var module in modules)
        {
            foreach (var contract in module.Interfaces)
            {
                foreach (var method in contract.Methods.Values)
                {
                    var (_, retParam, paramHandles) = DefineInterfaceMethod(method.Name, GetParameters(method),
                        method.Result.IsVoid ? null : ToSlot(method.Result));
                    EmitRoutineNullableMetadata(method, retParam, paramHandles);
                }
            }
        }

        return BuildAssembly(program.EntryPoint is { } entryPoint ? methods[entryPoint] : default);
    }

    private void EmitNullableMetadata(EntityHandle target, KernType type)
    {
        if (type.IsVoid || (type.IsValueType && type.ArrayDepth == 0))
            return;

        if (type.ArrayDepth == 0)
        {
            RecordNullableAttribute(target, [type.IsNullable ? (byte)2 : (byte)1]);
            return;
        }

        var flags = new byte[type.ArrayDepth + 1];
        flags[0] = type.IsNullable ? (byte)2 : (byte)1;
        for (var i = 1; i < type.ArrayDepth; i++)
            flags[i] = 1;
        var leaf = type.LeafType;
        flags[type.ArrayDepth] = leaf.IsValueType ? (byte)0 : (leaf.IsNullable ? (byte)2 : (byte)1);
        RecordNullableAttribute(target, flags);
    }

    private void EmitRoutineNullableMetadata(BoundRoutine routine, ParameterHandle retParam, ParameterHandle[] paramHandles)
    {
        if (!routine.Result.IsVoid)
            EmitNullableMetadata(retParam, routine.Result);
        for (var i = 0; i < routine.Parameters.Count; i++)
            EmitNullableMetadata(paramHandles[i], routine.Parameters[i].Type);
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
                EntityHandle baseCtor = parent is not null
                    ? methods[parent.Constructor]
                    : routine.BaseClrConstructor is { } clrCtor ? ReferenceConstructor(clrCtor) : default;
                CallBaseConstructor(il, baseCtor);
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
            _ when routine.ImplementsInterfaceMethod || routine.ImplementsClrInterfaceMethod
                => MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.Final,
            _ => 0,
        };

        var (_, retParam, paramHandles) = DefineMethod(routine.Name, il, maxStack, locals, attributes, parameters, result);
        EmitRoutineNullableMetadata(routine, retParam, paramHandles);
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
                var receiverStack = IsValueTypeReceiver(field.Receiver.Type)
                    ? EmitStructReceiver(il, field.Receiver, locals)
                    : EmitExpression(il, field.Receiver, locals);
                var fieldStack = EmitExpression(il, assignment.Value, locals);
                il.OpCode(ILOpCode.Stfld);
                il.Token(fields[field.Field]);
                return Math.Max(receiverStack, 1 + fieldStack);
            case BoundAssignment { Target: BoundClrFieldPlace clrField } assignment:
                if (clrField.Receiver is null)
                {
                    var staticValStack = EmitExpression(il, assignment.Value, locals);
                    il.OpCode(ILOpCode.Stsfld);
                    il.Token(ReferenceField(clrField.Field));
                    return staticValStack;
                }
                var clrReceiverStack = IsValueTypeReceiver(clrField.Receiver.Type)
                    ? EmitStructReceiver(il, clrField.Receiver, locals)
                    : EmitExpression(il, clrField.Receiver, locals);
                var clrFieldStack = EmitExpression(il, assignment.Value, locals);
                il.OpCode(ILOpCode.Stfld);
                il.Token(ReferenceField(clrField.Field));
                return Math.Max(clrReceiverStack, 1 + clrFieldStack);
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
            case BoundClrFieldPlace clrField:
                return EmitClrField(il, clrField, locals);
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
            case BoundNull nullExpr:
                if (nullExpr.Type.IsNullableValueType)
                {
                    var slot = locals.Count;
                    locals.Add(ToSlot(nullExpr.Type));
                    il.LoadLocalAddress(slot);
                    il.OpCode(ILOpCode.Initobj);
                    il.Token(GetTypeToken(nullExpr.Type));
                    il.LoadLocal(slot);
                }
                else
                {
                    il.OpCode(ILOpCode.Ldnull);
                }
                return 1;
            case BoundInteger integer:
                if (integer.Type.Primitive == PrimitiveTypeCode.Int64)
                    il.LoadConstantI8(integer.Value);
                else if (integer.Type.Primitive == PrimitiveTypeCode.UInt64)
                    il.LoadConstantI8(integer.Value);
                else
                    il.LoadConstantI4(unchecked((int)integer.Value));
                return 1;
            case BoundReal real:
                if (real.Type.Primitive == PrimitiveTypeCode.Single)
                    il.LoadConstantR4((float)real.Value);
                else
                    il.LoadConstantR8(real.Value);
                return 1;
            case BoundString text:
                LoadString(il, text.Value);
                return 1;
            case BoundNegation negation:
                return EmitNegation(il, negation, locals);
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
            case BoundNewClr clrCreation:
                if (clrCreation.Constructor is null)
                {
                    var slot = locals.Count;
                    locals.Add(ToSlot(clrCreation.Type));
                    il.LoadLocalAddress(slot);
                    il.OpCode(ILOpCode.Initobj);
                    il.Token(ReferenceType(clrCreation.TargetType));
                    il.LoadLocal(slot);
                    return 1;
                }
                var clrCreationStack = EmitArguments(il, clrCreation.Arguments, locals, 0);
                il.OpCode(ILOpCode.Newobj);
                il.Token(ReferenceConstructor(clrCreation.Constructor));
                return Math.Max(1, clrCreationStack);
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
            case BoundConversion conversion:
                return EmitConversion(il, conversion, locals);
            case BoundClrCall clrCall:
                return EmitClrCall(il, clrCall, locals);
            default:
                throw new InvalidOperationException("Unknown bound expression.");
        }
    }

    private int EmitNegation(InstructionEncoder il, BoundNegation negation, List<SlotType> locals)
    {
        var primitive = negation.Operand.Type.Primitive;
        if (primitive is PrimitiveTypeCode.Single or PrimitiveTypeCode.Double)
        {
            var floatStack = EmitExpression(il, negation.Operand, locals);
            il.OpCode(ILOpCode.Neg);
            if (primitive == PrimitiveTypeCode.Single)
                il.OpCode(ILOpCode.Conv_r4);
            return floatStack;
        }

        // Checked integer negation: 0 - operand throws OverflowException on MinValue.
        var slot = locals.Count;
        locals.Add(ToSlot(negation.Operand.Type));
        var stack = EmitExpression(il, negation.Operand, locals);
        il.StoreLocal(slot);
        if (primitive == PrimitiveTypeCode.Int64)
            il.LoadConstantI8(0);
        else
            il.LoadConstantI4(0);
        il.LoadLocal(slot);
        il.OpCode(ILOpCode.Sub_ovf);
        EmitSubWordCheck(il, primitive);
        return Math.Max(stack, 2);
    }

    private int EmitConversion(InstructionEncoder il, BoundConversion conversion, List<SlotType> locals)
    {
        var source = conversion.Operand.Type;
        var target = conversion.TargetType;
        switch (conversion.Kind)
        {
            case ConversionKind.Identity:
                return EmitExpression(il, conversion.Operand, locals);
            case ConversionKind.Box:
                var boxStack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(ILOpCode.Box);
                il.Token(GetTypeToken(source));
                return boxStack;
            case ConversionKind.Unbox:
                var unboxStack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(ILOpCode.Unbox_any);
                il.Token(GetTypeToken(target));
                return unboxStack;
            case ConversionKind.ReferenceCast:
                var castStack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(ILOpCode.Castclass);
                il.Token(GetTypeToken(target));
                return castStack;
            case ConversionKind.NullCheck:
                var checkStack = EmitExpression(il, conversion.Operand, locals);
                EmitNullCheck(il);
                return Math.Max(checkStack, 2);
            case ConversionKind.NullCheckAndCast:
                var ccStack = EmitExpression(il, conversion.Operand, locals);
                EmitNullCheck(il);
                if (target.IsValueType)
                {
                    il.OpCode(ILOpCode.Unbox_any);
                    il.Token(GetTypeToken(target));
                }
                else
                {
                    il.OpCode(ILOpCode.Castclass);
                    il.Token(GetTypeToken(target));
                }
                return Math.Max(ccStack, 2);
            case ConversionKind.NullableWrap:
                var wrapStack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(ILOpCode.Newobj);
                il.Token(ReferenceNullableConstructor(ToSlot(conversion.Operand.Type)));
                return Math.Max(1, wrapStack);
            case ConversionKind.NullableUnwrap:
                var unwrapStack = EmitStructReceiver(il, conversion.Operand, locals);
                il.Call(ReferenceNullableValue(ToSlot(target)));
                return Math.Max(1, unwrapStack);
            case ConversionKind.NumericChecked:
            case ConversionKind.EnumToInt:
            case ConversionKind.IntToEnum:
            {
                var stack = EmitExpression(il, conversion.Operand, locals);
                var srcPrim = GetIntegralOrFloatPrimitive(source);
                var dstPrim = GetIntegralOrFloatPrimitive(target);
                EmitNumericConversion(il, srcPrim, dstPrim);
                return stack;
            }
            case ConversionKind.NumericToFloat:
            {
                var stack = EmitExpression(il, conversion.Operand, locals);
                var srcUnsigned = source.IsUnsignedInteger || IsUnsignedClrEnum(source);
                if (srcUnsigned)
                    il.OpCode(ILOpCode.Conv_r_un);
                il.OpCode(target.Primitive == PrimitiveTypeCode.Single ? ILOpCode.Conv_r4 : ILOpCode.Conv_r8);
                return stack;
            }
            case ConversionKind.FloatToFloat:
            {
                var stack = EmitExpression(il, conversion.Operand, locals);
                il.OpCode(target.Primitive == PrimitiveTypeCode.Single ? ILOpCode.Conv_r4 : ILOpCode.Conv_r8);
                return stack;
            }
            default:
                throw new InvalidOperationException($"Unsupported conversion kind '{conversion.Kind}'.");
        }
    }

    private void EmitNullCheck(InstructionEncoder il)
    {
        var ok = il.DefineLabel();
        il.OpCode(ILOpCode.Dup);
        il.Branch(ILOpCode.Brtrue, ok);
        il.OpCode(ILOpCode.Pop);
        var nreCtor = typeof(NullReferenceException).GetConstructor(Type.EmptyTypes)!;
        il.OpCode(ILOpCode.Newobj);
        il.Token(ReferenceConstructor(nreCtor));
        il.OpCode(ILOpCode.Throw);
        il.MarkLabel(ok);
    }

    private static PrimitiveTypeCode GetIntegralOrFloatPrimitive(KernType type)
    {
        if (type.Primitive != default)
            return type.Primitive;
        if (type.Enum is not null)
            return PrimitiveTypeCode.Int32;
        if (type.ClrType is { IsEnum: true } enumType)
            return enumType.GetEnumUnderlyingType().FullName switch
            {
                "System.SByte" => PrimitiveTypeCode.SByte,
                "System.Byte" => PrimitiveTypeCode.Byte,
                "System.Int16" => PrimitiveTypeCode.Int16,
                "System.UInt16" => PrimitiveTypeCode.UInt16,
                "System.Int32" => PrimitiveTypeCode.Int32,
                "System.UInt32" => PrimitiveTypeCode.UInt32,
                "System.Int64" => PrimitiveTypeCode.Int64,
                "System.UInt64" => PrimitiveTypeCode.UInt64,
                _ => PrimitiveTypeCode.Int32,
            };
        return PrimitiveTypeCode.Int32;
    }

    private static bool IsUnsignedClrEnum(KernType type) =>
        type.ClrType is { IsEnum: true } enumType &&
        enumType.GetEnumUnderlyingType().FullName is "System.Byte" or "System.UInt16" or "System.UInt32" or "System.UInt64";

    private static void EmitNumericConversion(InstructionEncoder il, PrimitiveTypeCode source, PrimitiveTypeCode target)
    {
        var srcUnsigned = source is PrimitiveTypeCode.Byte or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt64;
        if (source == target)
            return;
        il.OpCode((target, srcUnsigned) switch
        {
            (PrimitiveTypeCode.SByte, true) => ILOpCode.Conv_ovf_i1_un,
            (PrimitiveTypeCode.SByte, false) => ILOpCode.Conv_ovf_i1,
            (PrimitiveTypeCode.Byte, true) => ILOpCode.Conv_ovf_u1_un,
            (PrimitiveTypeCode.Byte, false) => ILOpCode.Conv_ovf_u1,
            (PrimitiveTypeCode.Int16, true) => ILOpCode.Conv_ovf_i2_un,
            (PrimitiveTypeCode.Int16, false) => ILOpCode.Conv_ovf_i2,
            (PrimitiveTypeCode.UInt16, true) => ILOpCode.Conv_ovf_u2_un,
            (PrimitiveTypeCode.UInt16, false) => ILOpCode.Conv_ovf_u2,
            (PrimitiveTypeCode.Int32, true) => ILOpCode.Conv_ovf_i4_un,
            (PrimitiveTypeCode.Int32, false) => ILOpCode.Conv_ovf_i4,
            (PrimitiveTypeCode.UInt32, true) => ILOpCode.Conv_ovf_u4_un,
            (PrimitiveTypeCode.UInt32, false) => ILOpCode.Conv_ovf_u4,
            (PrimitiveTypeCode.Int64, true) => ILOpCode.Conv_ovf_i8_un,
            (PrimitiveTypeCode.Int64, false) => ILOpCode.Conv_ovf_i8,
            (PrimitiveTypeCode.UInt64, true) => ILOpCode.Conv_ovf_u8_un,
            (PrimitiveTypeCode.UInt64, false) => ILOpCode.Conv_ovf_u8,
            _ => throw new InvalidOperationException($"Unsupported numeric conversion {source} -> {target}."),
        });
    }

    private static void EmitSubWordCheck(InstructionEncoder il, PrimitiveTypeCode primitive)
    {
        switch (primitive)
        {
            case PrimitiveTypeCode.SByte: il.OpCode(ILOpCode.Conv_ovf_i1); break;
            case PrimitiveTypeCode.Byte: il.OpCode(ILOpCode.Conv_ovf_u1_un); break;
            case PrimitiveTypeCode.Int16: il.OpCode(ILOpCode.Conv_ovf_i2); break;
            case PrimitiveTypeCode.UInt16: il.OpCode(ILOpCode.Conv_ovf_u2_un); break;
            case PrimitiveTypeCode.Single: il.OpCode(ILOpCode.Conv_r4); break;
        }
    }

    private int EmitBinary(InstructionEncoder il, BoundBinary binary, List<SlotType> locals)
    {
        var op = binary.Operator;
        if (op is BoundBinaryOperator.Equal or BoundBinaryOperator.NotEqual)
        {
            if (binary.Left.Type.IsNullableValueType && binary.Right is BoundNull)
                return EmitNullableNullCheck(il, binary.Left, op == BoundBinaryOperator.Equal, locals);
            if (binary.Right.Type.IsNullableValueType && binary.Left is BoundNull)
                return EmitNullableNullCheck(il, binary.Right, op == BoundBinaryOperator.Equal, locals);
            if (binary.Left.Type.IsNullableValueType && binary.Right.Type.IsNullableValueType)
                return EmitNullableEquality(il, binary.Left, binary.Right, op == BoundBinaryOperator.Equal, locals);
        }

        var leftStack = EmitExpression(il, binary.Left, locals);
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
        var operandType = binary.Left.Type;
        var floating = operandType.IsFloatingPoint;
        var unsigned = operandType.IsUnsignedInteger || IsUnsignedClrEnum(operandType);

        var opcode = op switch
        {
            BoundBinaryOperator.Add => floating ? ILOpCode.Add : unsigned ? ILOpCode.Add_ovf_un : ILOpCode.Add_ovf,
            BoundBinaryOperator.Subtract => floating ? ILOpCode.Sub : unsigned ? ILOpCode.Sub_ovf_un : ILOpCode.Sub_ovf,
            BoundBinaryOperator.Multiply => floating ? ILOpCode.Mul : unsigned ? ILOpCode.Mul_ovf_un : ILOpCode.Mul_ovf,
            BoundBinaryOperator.Divide => unsigned ? ILOpCode.Div_un : ILOpCode.Div,
            BoundBinaryOperator.Remainder => unsigned ? ILOpCode.Rem_un : ILOpCode.Rem,
            BoundBinaryOperator.Equal or BoundBinaryOperator.NotEqual => ILOpCode.Ceq,
            BoundBinaryOperator.Less => unsigned ? ILOpCode.Clt_un : ILOpCode.Clt,
            BoundBinaryOperator.Greater => unsigned ? ILOpCode.Cgt_un : ILOpCode.Cgt,
            // Inverted floating-point comparisons must also reject unordered operands; unsigned uses *_un.
            BoundBinaryOperator.LessOrEqual => floating || unsigned ? ILOpCode.Cgt_un : ILOpCode.Cgt,
            BoundBinaryOperator.GreaterOrEqual => floating || unsigned ? ILOpCode.Clt_un : ILOpCode.Clt,
            _ => throw new InvalidOperationException("Unknown bound binary operator."),
        };
        il.OpCode(opcode);

        if (op is BoundBinaryOperator.Add or BoundBinaryOperator.Subtract or BoundBinaryOperator.Multiply or BoundBinaryOperator.Divide)
            EmitSubWordCheck(il, operandType.Primitive);
        if (op is BoundBinaryOperator.NotEqual or BoundBinaryOperator.LessOrEqual or BoundBinaryOperator.GreaterOrEqual)
            EmitLogicalNot(il);
        return Math.Max(leftStack, 1 + rightStack);
    }

    private int EmitNullableNullCheck(InstructionEncoder il, BoundExpression value, bool isEqualNull, List<SlotType> locals)
    {
        var stack = EmitStructReceiver(il, value, locals);
        il.Call(ReferenceNullableHasValue(ToSlot(value.Type.NonNullable)));
        if (isEqualNull)
            EmitLogicalNot(il);
        return Math.Max(stack, 2);
    }

    private int EmitNullableEquality(InstructionEncoder il, BoundExpression left, BoundExpression right, bool isEqual, List<SlotType> locals)
    {
        var inner = ToSlot(left.Type.NonNullable);
        var nullableSlot = ToSlot(left.Type);
        var leftSlot = locals.Count;
        locals.Add(nullableSlot);
        var rightSlot = locals.Count;
        locals.Add(nullableSlot);
        var stack = EmitExpression(il, left, locals);
        il.StoreLocal(leftSlot);
        stack = Math.Max(stack, EmitExpression(il, right, locals));
        il.StoreLocal(rightSlot);

        var returnFalse = il.DefineLabel();
        var returnTrue = il.DefineLabel();
        var end = il.DefineLabel();

        il.LoadLocalAddress(leftSlot);
        il.Call(ReferenceNullableHasValue(inner));
        il.LoadLocalAddress(rightSlot);
        il.Call(ReferenceNullableHasValue(inner));
        il.Branch(ILOpCode.Bne_un, returnFalse);

        il.LoadLocalAddress(leftSlot);
        il.Call(ReferenceNullableHasValue(inner));
        il.Branch(ILOpCode.Brfalse, returnTrue);

        il.LoadLocalAddress(leftSlot);
        il.Call(ReferenceNullableGetValueOrDefault(inner, withDefault: false));
        il.LoadLocalAddress(rightSlot);
        il.Call(ReferenceNullableGetValueOrDefault(inner, withDefault: false));
        il.OpCode(ILOpCode.Ceq);
        if (!isEqual)
            EmitLogicalNot(il);
        il.Branch(ILOpCode.Br, end);

        il.MarkLabel(returnFalse);
        il.LoadConstantI4(isEqual ? 0 : 1);
        il.Branch(ILOpCode.Br, end);

        il.MarkLabel(returnTrue);
        il.LoadConstantI4(isEqual ? 1 : 0);

        il.MarkLabel(end);
        return Math.Max(stack, 2);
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
        else if (expression.Type.Primitive == PrimitiveTypeCode.UInt32)
            il.OpCode(ILOpCode.Conv_ovf_i4_un);
        else if (expression.Type.Primitive == PrimitiveTypeCode.UInt64)
            il.OpCode(ILOpCode.Conv_ovf_i4_un);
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

    private static bool IsValueTypeReceiver(KernType type) => type.IsValueType;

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
                case BoundClrFieldPlace clrField:
                    return EmitClrField(il, clrField, locals, address: true);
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
        while (field.Receiver is BoundFieldPlace parent && (!address || parent.Type.IsValueType))
        {
            (suffix ??= []).Add(field.Field);
            field = parent;
        }

        var stack = address && field.Receiver.Type.IsValueType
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

    private int EmitClrField(InstructionEncoder il, BoundClrFieldPlace field, List<SlotType> locals, bool address = false)
    {
        if (field.Field.IsLiteral && !address)
        {
            var raw = field.Field.GetRawConstantValue();
            switch (raw)
            {
                case null: il.OpCode(ILOpCode.Ldnull); return 1;
                case string s: LoadString(il, s); return 1;
                case bool b: il.LoadConstantI4(b ? 1 : 0); return 1;
                case char c: il.LoadConstantI4(c); return 1;
                case sbyte v: il.LoadConstantI4(v); return 1;
                case byte v: il.LoadConstantI4(v); return 1;
                case short v: il.LoadConstantI4(v); return 1;
                case ushort v: il.LoadConstantI4(v); return 1;
                case int v: il.LoadConstantI4(v); return 1;
                case uint v: il.LoadConstantI4(unchecked((int)v)); return 1;
                case long v: il.LoadConstantI8(v); return 1;
                case ulong v: il.LoadConstantI8(unchecked((long)v)); return 1;
                case float v: il.LoadConstantR4(v); return 1;
                case double v: il.LoadConstantR8(v); return 1;
            }
        }

        var token = ReferenceField(field.Field);
        if (field.Receiver is null)
        {
            il.OpCode(address ? ILOpCode.Ldsflda : ILOpCode.Ldsfld);
            il.Token(token);
            return 1;
        }

        var stack = field.Receiver.Type.IsValueType
            ? EmitStructReceiver(il, field.Receiver, locals)
            : EmitExpression(il, field.Receiver, locals);
        il.OpCode(address ? ILOpCode.Ldflda : ILOpCode.Ldfld);
        il.Token(token);
        return stack;
    }

    private int EmitClrCall(InstructionEncoder il, BoundClrCall call, List<SlotType> locals)
    {
        var isNullableReceiver = call.Receiver is not null && call.Receiver.Type.IsNullableValueType;
        var byAddress = call.Receiver is not null && (call.ReceiverType.IsValueType || isNullableReceiver);
        var stack = EmitCallInputs(il, call.Receiver, call.Arguments, locals, byAddress);

        if (isNullableReceiver)
        {
            var inner = ToSlot(call.Receiver!.Type.NonNullable);
            var memberRef = call.Method.Name switch
            {
                "get_HasValue" => ReferenceNullableHasValue(inner),
                "get_Value" => ReferenceNullableValue(inner),
                "GetValueOrDefault" => ReferenceNullableGetValueOrDefault(inner, call.Arguments.Count == 1),
                _ => throw new InvalidOperationException($"Unsupported Nullable<T> member '{call.Method.Name}'."),
            };
            il.Call(memberRef);
            return Math.Max(stack, call.Type.IsVoid ? 0 : 1);
        }

        var reference = ReferenceMethod(call.Method);
        if (!call.IsNonVirtual && call.Receiver is not null && (!byAddress || call.Method.IsVirtual))
            CallVirtual(il, reference, byAddress ? ReferenceType(call.ReceiverType) : default);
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
        if (byAddress)
        {
            stack = EmitStructReceiver(il, receiver, locals);
        }
        else
        {
            stack = EmitExpression(il, receiver, locals);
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

    private EntityHandle GetTypeToken(KernType type) => GetSlotToken(ToSlot(type));

    private SlotType ToSlot(KernType type)
    {
        var leaf = type.LeafType;
        var isNullableValue = type.ArrayDepth == 0 ? type.IsNullableValueType : leaf.IsNullableValueType;
        if (leaf.Aggregate is { } aggregate)
            return new SlotType(default, types[aggregate], aggregate.IsStruct, type.ArrayDepth, isNullableValue);
        if (leaf.Enum is { } enumType)
            return new SlotType(default, enumTypes[enumType], IsValueType: true, type.ArrayDepth, isNullableValue);
        if (leaf.Interface is { } contract)
            return new SlotType(default, interfaceTypes[contract], IsValueType: false, type.ArrayDepth, IsNullableValueType: false);
        if (leaf.ClrType is { } clrType)
            return new SlotType(default, ReferenceType(clrType), clrType.IsValueType, type.ArrayDepth, isNullableValue);
        return new SlotType(leaf.Primitive, default, IsValueType: leaf.IsValueType, type.ArrayDepth, isNullableValue);
    }
}
