using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Kern.Compiler;

public sealed partial class KernIlEmitter
{
    private (StatementContext Context, LoopLabels? Loop, int Depth)? statementSite;

    private enum OperandKind { Value, Address, ArrayInteger }
    private readonly record struct Operand(BoundExpression Expression, OperandKind Kind = OperandKind.Value);

    private int EmitOperands(InstructionEncoder il, IEnumerable<Operand> operands, List<SlotType> locals)
    {
        var inputs = operands.ToArray();
        var spill = inputs.Skip(1).Any(input => HasProtectedExpression(input.Expression));
        var stack = 0;
        var slots = spill ? new int[inputs.Length] : [];
        for (var i = 0; i < inputs.Length; i++)
        {
            var input = inputs[i];
            var depth = input.Kind switch
            {
                OperandKind.Address => EmitStructReceiver(il, input.Expression, locals),
                OperandKind.ArrayInteger => EmitArrayInteger(il, input.Expression, locals),
                _ => EmitExpression(il, input.Expression, locals),
            };
            stack = Math.Max(stack, (spill ? 0 : i) + depth);
            if (spill)
            {
                var type = input.Kind switch
                {
                    OperandKind.Address => input.Expression.Type.AsByRef,
                    OperandKind.ArrayInteger => new KernType(PrimitiveTypeCode.Int32),
                    _ => input.Expression.Type,
                };
                slots[i] = AddTemporary(locals, type);
                il.StoreLocal(slots[i]);
            }
        }
        foreach (var slot in slots)
            il.LoadLocal(slot);
        return Math.Max(stack, slots.Length);
    }

    private int AddTemporary(List<SlotType> locals, KernType type)
    {
        var ordinal = locals.Count;
        locals.Add(ToSlot(type));
        return ordinal;
    }

    private static bool HasProtectedExpression(BoundExpression? expression) => expression switch
    {
        BoundTry => true,
        BoundBinary binary => HasProtectedExpression(binary.Left) || HasProtectedExpression(binary.Right),
        BoundBox box => HasProtectedExpression(box.Value),
        BoundConversion conversion => HasProtectedExpression(conversion.Operand),
        BoundNegation negation => HasProtectedExpression(negation.Operand),
        BoundBitwiseNot inverted => HasProtectedExpression(inverted.Operand),
        BoundLogicalNot not => HasProtectedExpression(not.Operand),
        BoundRef reference => HasProtectedExpression(reference.Place),
        BoundDeref dereference => HasProtectedExpression(dereference.Reference),
        BoundFieldPlace field => HasProtectedExpression(field.Receiver),
        BoundClrFieldPlace field => HasProtectedExpression(field.Receiver),
        BoundIndex index => HasProtectedExpression(index.Receiver) || HasProtectedExpression(index.Index),
        BoundMultiIndex index => HasProtectedExpression(index.Receiver) || index.Indices.Any(HasProtectedExpression),
        BoundNewArray array => HasProtectedExpression(array.Length),
        BoundNewRectangularArray array => array.Lengths.Any(HasProtectedExpression),
        BoundArrayLength length => HasProtectedExpression(length.Receiver),
        BoundArrayLiteral array => array.Elements.Any(HasProtectedExpression),
        BoundTypeTest test => HasProtectedExpression(test.Value),
        BoundMatch match => HasProtectedExpression(match.Subject.Value) || match.Arms.Any(arm =>
            HasProtectedExpression(arm.Test) || HasProtectedExpression(arm.Guard) || HasProtectedExpression(arm.Value)),
        BoundSequence sequence => HasProtectedExpression(sequence.Value) || sequence.Locals.Any(local => HasProtectedExpression(local.Value)),
        BoundNew creation => creation.Arguments.Any(HasProtectedExpression),
        BoundNewClr creation => creation.Arguments.Any(HasProtectedExpression),
        BoundCall call => HasProtectedExpression(call.Receiver) || call.Arguments.Any(HasProtectedExpression),
        BoundClrCall call => HasProtectedExpression(call.Receiver) || call.Arguments.Any(HasProtectedExpression),
        BoundDelegateCreate create => HasProtectedExpression(create.Receiver),
        BoundDelegateInvoke invoke => HasProtectedExpression(invoke.Target) || invoke.Arguments.Any(HasProtectedExpression),
        _ => false,
    };

    private int EmitTry(InstructionEncoder il, BoundTry expression, List<SlotType> locals)
    {
        var (context, loop, depth) = statementSite ?? throw new InvalidOperationException("Missing exception emission context.");
        var result = expression.Type.IsVoid ? (int?)null : AddTemporary(locals, expression.Type);
        var flow = il.ControlFlowBuilder!;
        var end = il.DefineLabel();
        var tryStart = il.DefineLabel();
        var tryEnd = il.DefineLabel();
        var innerDepth = depth + (expression.Finally is null ? 0 : 1) + (expression.Catches.Count == 0 ? 0 : 1);

        il.OpCode(ILOpCode.Nop);
        il.MarkLabel(tryStart);
        var stack = EmitTryBody(il, expression.Body, result, end, context, loop, innerDepth);
        il.MarkLabel(tryEnd);
        foreach (var handler in expression.Catches)
        {
            var handlerStart = il.DefineLabel();
            var handlerEnd = il.DefineLabel();
            LabelHandle filterStart = default;
            if (handler.Filter is { } filter)
            {
                filterStart = il.DefineLabel();
                il.MarkLabel(filterStart);
                il.OpCode(ILOpCode.Isinst);
                il.Token(GetTypeToken(handler.Type));
                var caught = AddTemporary(locals, handler.Type);
                il.StoreLocal(caught);
                il.LoadLocal(caught);
                var notHandled = il.DefineLabel();
                var endFilter = il.DefineLabel();
                il.Branch(ILOpCode.Brfalse, notHandled);
                if (handler.Variable is { } variable)
                {
                    il.LoadLocal(caught);
                    StoreBoundVariable(il, variable, locals, introduce: true);
                }
                var filterSite = statementSite;
                statementSite = (context, null, innerDepth);
                stack = Math.Max(stack, EmitExpression(il, filter, locals));
                statementSite = filterSite;
                il.Branch(ILOpCode.Br, endFilter);
                il.MarkLabel(notHandled);
                il.LoadConstantI4(0);
                il.MarkLabel(endFilter);
                il.OpCode(ILOpCode.Endfilter);
            }
            il.MarkLabel(handlerStart);
            if (handler.Variable is { } binding)
            {
                if (!filterStart.IsNil)
                {
                    il.OpCode(ILOpCode.Castclass);
                    il.Token(GetTypeToken(handler.Type));
                }
                StoreBoundVariable(il, binding, locals, introduce: filterStart.IsNil);
            }
            else
                il.OpCode(ILOpCode.Pop);
            stack = Math.Max(stack, EmitTryBody(il, handler.Body, result, end, context, loop, innerDepth));
            il.MarkLabel(handlerEnd);
            if (filterStart.IsNil)
                flow.AddCatchRegion(tryStart, tryEnd, handlerStart, handlerEnd, GetTypeToken(handler.Type));
            else
                flow.AddFilterRegion(tryStart, tryEnd, handlerStart, handlerEnd, filterStart);
        }

        if (expression.Finally is { } cleanup)
        {
            var finallyStart = il.DefineLabel();
            il.MarkLabel(finallyStart);
            stack = Math.Max(stack, EmitStatements(il, cleanup.Statements, context, null, depth + 1));
            il.OpCode(ILOpCode.Endfinally);
            flow.AddFinallyRegion(tryStart, finallyStart, finallyStart, end);
        }

        il.MarkLabel(end);
        if (result is { } resultSlot)
            il.LoadLocal(resultSlot);
        return Math.Max(stack, 2);
    }

    private int EmitTryBody(InstructionEncoder il, BoundValueBlock block, int? result, LabelHandle end,
        StatementContext context, LoopLabels? loop, int depth)
    {
        IReadOnlyList<BoundStatement> statements = block.Block.Statements;
        if (block.Value is { } value)
        {
            BoundStatement tail = result is { } slot
                ? new BoundDeclaration(new BoundVariable("<try-result>", value.Type, slot, false, value.Span), value, value.Span)
                : new BoundExpressionStatement(value, value.Span);
            statements = statements.Append(tail).ToArray();
        }
        var setup = 0;
        if (!ReferenceEquals(statements, block.Block.Statements) && lexicalFrames.TryGetValue(block.Block.Statements, out var frame))
        {
            AllocateFrame(il, frame);
            setup = 1;
        }
        var stack = Math.Max(setup, EmitStatements(il, statements, context, loop, depth));
        if (FallsThrough(statements))
            il.Branch(ILOpCode.Leave, end);
        return stack;
    }

    private int EmitRectangularCreation(InstructionEncoder il, BoundNewRectangularArray array, List<SlotType> locals)
    {
        var stack = EmitOperands(il, array.Lengths.Select(length => new Operand(length, OperandKind.ArrayInteger)), locals);
        if (array.Type.ArrayRank == 1)
        {
            il.OpCode(ILOpCode.Newarr);
            il.Token(GetTypeToken(array.Type.ElementType));
        }
        else
        {
            il.OpCode(ILOpCode.Newobj);
            il.Token(ArrayMember(array.Type, ".ctor", null));
        }
        return Math.Max(stack, 1);
    }

    private MemberReferenceHandle ArrayMember(KernType array, string name, KernType? result)
    {
        var parameters = Enumerable.Range(0, array.ArrayRank).Select(_ =>
            new ParameterSlot("", new SlotType(PrimitiveTypeCode.Int32, default)));
        if (name == "Set")
            parameters = parameters.Append(new ParameterSlot("", ToSlot(array.ElementType)));
        return ReferenceMemberOnTypeSpec(ToSlot(array), name, true, 0, parameters.ToArray(),
            result is { } type ? ToSlot(type) : null);
    }

    private int EmitRectangularIndex(InstructionEncoder il, BoundMultiIndex index, List<SlotType> locals, bool address = false,
        BoundExpression? value = null)
    {
        var inputs = new[] { new Operand(index.Receiver) }.Concat(index.Indices.Select(i => new Operand(i, OperandKind.ArrayInteger)));
        if (value is not null)
            inputs = inputs.Append(new Operand(value));
        var stack = EmitOperands(il, inputs, locals);
        var name = value is not null ? "Set" : address ? "Address" : "Get";
        il.Call(ArrayMember(index.Receiver.Type, name, value is not null ? null : address ? index.Type.AsByRef : index.Type));
        return stack;
    }
}
