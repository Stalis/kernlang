using System.Globalization;
using System.Reflection.Metadata;
using System.Security.Cryptography;
using System.Text;

namespace Kern.Compiler;

public abstract record ComptimeValue(KernType Type)
{
    public abstract string ToMangleKey();
    public abstract object? ToClrKeyObject();
    public abstract BoundExpression ToBoundExpression(BoundSpan span);
    public abstract ComptimeValue CloneIfMutable();
}

public sealed record ComptimeBool(bool Value) : ComptimeValue(KernType.Boolean)
{
    public override string ToMangleKey() => Value ? "true" : "false";
    public override object? ToClrKeyObject() => Value;
    public override BoundExpression ToBoundExpression(BoundSpan span) => new BoundInteger(Value ? 1 : 0, KernType.Boolean, span);
    public override ComptimeValue CloneIfMutable() => this;
}

public sealed record ComptimeInt(long Value, KernType IntType) : ComptimeValue(IntType)
{
    public override string ToMangleKey() => Value < 0 ? $"n{-Value}" : Value.ToString(CultureInfo.InvariantCulture);
    public override object? ToClrKeyObject() => Value;
    public override BoundExpression ToBoundExpression(BoundSpan span) => new BoundInteger(Value, IntType, span);
    public override ComptimeValue CloneIfMutable() => this;
}

public sealed record ComptimeFloat(double Value, KernType FloatType) : ComptimeValue(FloatType)
{
    public override string ToMangleKey() => Value.ToString("R", CultureInfo.InvariantCulture).Replace('.', '_').Replace('-', 'n');
    public override object? ToClrKeyObject() => Value;
    public override BoundExpression ToBoundExpression(BoundSpan span) => new BoundReal(Value, FloatType, span);
    public override ComptimeValue CloneIfMutable() => this;
}

public sealed record ComptimeChar(char Value) : ComptimeValue(new KernType(PrimitiveTypeCode.Char))
{
    public override string ToMangleKey() => $"c{(int)Value}";
    public override object? ToClrKeyObject() => Value;
    public override BoundExpression ToBoundExpression(BoundSpan span) => new BoundInteger(Value, Type, span);
    public override ComptimeValue CloneIfMutable() => this;
}

public sealed record ComptimeString(string Value) : ComptimeValue(KernType.String)
{
    public override string ToMangleKey()
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Value)))[..8];
        return $"s{Value.Length}_{hash}";
    }

    public override object? ToClrKeyObject() => Value;
    public override BoundExpression ToBoundExpression(BoundSpan span) => new BoundString(Value, span);
    public override ComptimeValue CloneIfMutable() => this;
}

public sealed record ComptimeEnum(KernType EnumType, long RawValue) : ComptimeValue(EnumType)
{
    public override string ToMangleKey() => RawValue < 0 ? $"en{-RawValue}" : $"e{RawValue}";
    public override object? ToClrKeyObject() => (EnumType, RawValue);
    public override BoundExpression ToBoundExpression(BoundSpan span) =>
        new BoundConversion(new BoundInteger(RawValue, new KernType(PrimitiveTypeCode.Int64), span), EnumType, ConversionKind.IntToEnum, span);
    public override ComptimeValue CloneIfMutable() => this;
}

public sealed record ComptimeNull(KernType NullType) : ComptimeValue(NullType)
{
    public override string ToMangleKey() => "null";
    public override object? ToClrKeyObject() => null;
    public override BoundExpression ToBoundExpression(BoundSpan span) => new BoundNull(NullType, span);
    public override ComptimeValue CloneIfMutable() => this;
}

public sealed record ComptimeStruct(KernType StructType, BoundAggregate Aggregate, Dictionary<BoundField, ComptimeValue> Fields)
    : ComptimeValue(StructType)
{
    public override string ToMangleKey() => throw new InvalidOperationException("Struct values cannot be used as const generic keys.");
    public override object? ToClrKeyObject() => throw new InvalidOperationException("Struct values cannot be used as const generic keys.");

    public override BoundExpression ToBoundExpression(BoundSpan span)
    {
        var inits = Fields.Select(kv => new BoundFieldInit(kv.Key, kv.Value.ToBoundExpression(span), span)).ToArray();
        return new BoundStructLiteral(StructType, Aggregate, inits, span);
    }

    public override ComptimeValue CloneIfMutable()
    {
        var copy = new Dictionary<BoundField, ComptimeValue>(Fields.Count);
        foreach (var (field, value) in Fields)
            copy[field] = value.CloneIfMutable();
        return new ComptimeStruct(StructType, Aggregate, copy);
    }
}

public sealed record ComptimeArray(KernType ArrayType, ComptimeValue[] Elements) : ComptimeValue(ArrayType)
{
    public override string ToMangleKey() => throw new InvalidOperationException("Array values cannot be used as const generic keys.");
    public override object? ToClrKeyObject() => throw new InvalidOperationException("Array values cannot be used as const generic keys.");

    public override BoundExpression ToBoundExpression(BoundSpan span) =>
        new BoundArrayLiteral(ArrayType, Elements.Select(e => e.ToBoundExpression(span)).ToArray(), span);

    public override ComptimeValue CloneIfMutable()
    {
        var copy = new ComptimeValue[Elements.Length];
        for (var i = 0; i < Elements.Length; i++)
            copy[i] = Elements[i].CloneIfMutable();
        return new ComptimeArray(ArrayType, copy);
    }
}

public sealed class ComptimeException(string message) : Exception(message);

public sealed class ComptimeEvaluator
{
    public const int DefaultMaxSteps = 100_000;
    public const int DefaultMaxDepth = 64;

    private readonly int maxSteps;
    private readonly int maxDepth;
    private readonly IReadOnlyDictionary<BoundVariable, ComptimeValue>? ambientConstants;
    private int steps;
    private int callDepth;

    public ComptimeEvaluator(int maxSteps = DefaultMaxSteps, int maxDepth = DefaultMaxDepth,
        IReadOnlyDictionary<BoundVariable, ComptimeValue>? ambientConstants = null)
    {
        this.maxSteps = maxSteps;
        this.maxDepth = maxDepth;
        this.ambientConstants = ambientConstants;
    }

    private enum FlowSignal { None, Return, Break, Continue }

    private sealed class Frame
    {
        public Dictionary<BoundVariable, ComptimeValue> Locals { get; } = [];
        public ComptimeValue? Self { get; set; }
        public ComptimeValue? ReturnValue { get; set; }
        public FlowSignal Signal { get; set; }
        public Stack<List<BoundBlock>> DeferScopes { get; } = new();
    }

    public static bool IsValidConstGenericType(KernType type) =>
        type.IsBoolean || type.IsInteger || type.Primitive == PrimitiveTypeCode.Char ||
        type.Primitive == PrimitiveTypeCode.String || type.IsEnum;

    public ComptimeValue EvaluateCall(BoundCall call)
    {
        if (call.Method.Body.Count == 0)
            throw new ComptimeException($"comptime function '{call.Method.Name}' has no body.");
        var frame = new Frame();
        var args = new ComptimeValue[call.Arguments.Count];
        for (var i = 0; i < call.Arguments.Count; i++)
            args[i] = EvalExpression(call.Arguments[i], frame).CloneIfMutable();
        var receiver = call.Receiver is null ? null : EvalExpression(call.Receiver, frame);
        return InvokeRoutine(call.Method, receiver, args);
    }

    public ComptimeValue EvaluateExpression(BoundExpression expression)
    {
        var frame = new Frame();
        return EvalExpression(expression, frame);
    }

    private ComptimeValue InvokeRoutine(BoundRoutine routine, ComptimeValue? receiver, ComptimeValue[] args)
    {
        if (routine.Body.Count == 0)
            throw new ComptimeException($"Function '{routine.Name}' cannot be evaluated at compile time (no body).");
        if (++callDepth > maxDepth)
            throw new ComptimeException($"comptime recursion depth limit ({maxDepth}) exceeded.");
        try
        {
            var frame = new Frame { Self = receiver };
            for (var i = 0; i < routine.Parameters.Count && i < args.Length; i++)
                frame.Locals[routine.Parameters[i]] = args[i].CloneIfMutable();
            ExecBlockStatements(routine.Body, frame);
            if (!routine.Result.IsVoid && frame.ReturnValue is null)
                throw new ComptimeException($"comptime function '{routine.Name}' exited without returning a value.");
            return frame.ReturnValue ?? new ComptimeNull(KernType.Void);
        }
        finally
        {
            callDepth--;
        }
    }

    private void Tick()
    {
        if (++steps > maxSteps)
            throw new ComptimeException($"comptime step limit ({maxSteps}) exceeded.");
    }

    private void ExecBlockStatements(IReadOnlyList<BoundStatement> statements, Frame frame)
    {
        var defers = new List<BoundBlock>();
        frame.DeferScopes.Push(defers);
        try
        {
            foreach (var stmt in statements)
            {
                Tick();
                ExecStatement(stmt, frame);
                if (frame.Signal != FlowSignal.None)
                    break;
            }
        }
        finally
        {
            frame.DeferScopes.Pop();
            var savedSignal = frame.Signal;
            var savedReturn = frame.ReturnValue;
            frame.Signal = FlowSignal.None;
            for (var i = defers.Count - 1; i >= 0; i--)
                ExecBlockStatements(defers[i].Statements, frame);
            frame.Signal = savedSignal;
            frame.ReturnValue = savedReturn;
        }
    }

    private void ExecStatement(BoundStatement stmt, Frame frame)
    {
        switch (stmt)
        {
            case BoundDeclaration decl:
                frame.Locals[decl.Variable] = EvalExpression(decl.Value, frame).CloneIfMutable();
                break;
            case BoundAssignment assign:
            {
                var value = EvalExpression(assign.Value, frame).CloneIfMutable();
                AssignPlace(assign.Target, value, frame);
                break;
            }
            case BoundExpressionStatement exprStmt:
                _ = EvalExpression(exprStmt.Expression, frame);
                break;
            case BoundReturn ret:
                frame.ReturnValue = ret.Value is null ? null : EvalExpression(ret.Value, frame).CloneIfMutable();
                frame.Signal = FlowSignal.Return;
                break;
            case BoundBlock block:
                ExecBlockStatements(block.Statements, frame);
                break;
            case BoundIf branch:
                if (ToBool(EvalExpression(branch.Condition, frame)))
                    ExecBlockStatements(branch.Body.Statements, frame);
                else if (branch.Alternative is not null)
                    ExecStatement(branch.Alternative, frame);
                break;
            case BoundWhile loop:
                while (ToBool(EvalExpression(loop.Condition, frame)))
                {
                    Tick();
                    ExecBlockStatements(loop.Body.Statements, frame);
                    if (frame.Signal == FlowSignal.Break)
                    {
                        frame.Signal = FlowSignal.None;
                        break;
                    }
                    if (frame.Signal == FlowSignal.Continue)
                    {
                        frame.Signal = FlowSignal.None;
                        continue;
                    }
                    if (frame.Signal == FlowSignal.Return)
                        break;
                }
                break;
            case BoundLoopJump jump:
                frame.Signal = jump.IsBreak ? FlowSignal.Break : FlowSignal.Continue;
                break;
            case BoundDefer defer:
                frame.DeferScopes.Peek().Add(defer.Body);
                break;
            default:
                throw new ComptimeException($"Unsupported statement '{stmt.GetType().Name}' in comptime evaluation.");
        }
    }

    private void AssignPlace(BoundPlace place, ComptimeValue value, Frame frame)
    {
        switch (place)
        {
            case BoundVariablePlace vp:
                frame.Locals[vp.Variable] = value;
                break;
            case BoundFieldPlace fp:
            {
                var target = EvalExpression(fp.Receiver, frame);
                if (target is ComptimeStruct s)
                    s.Fields[fp.Field] = value;
                else
                    throw new ComptimeException($"Cannot assign field '{fp.Field.Name}' on non-struct comptime value.");
                break;
            }
            case BoundIndex idx:
            {
                var recv = EvalExpression(idx.Receiver, frame);
                var index = ToLong(EvalExpression(idx.Index, frame));
                if (recv is not ComptimeArray arr)
                    throw new ComptimeException("Cannot index non-array comptime value.");
                if (index < 0 || index >= arr.Elements.Length)
                    throw new ComptimeException($"comptime array index {index} out of bounds (length {arr.Elements.Length}).");
                arr.Elements[index] = value;
                break;
            }
            default:
                throw new ComptimeException($"Unsupported assignment target '{place.GetType().Name}' in comptime evaluation.");
        }
    }

    private ComptimeValue EvalExpression(BoundExpression expr, Frame frame)
    {
        Tick();
        return expr switch
        {
            BoundInteger i when i.Type.IsBoolean => new ComptimeBool(i.Value != 0),
            BoundInteger i when i.Type.Primitive == PrimitiveTypeCode.Char => new ComptimeChar((char)i.Value),
            BoundInteger i => new ComptimeInt(i.Value, i.Type),
            BoundReal r => new ComptimeFloat(r.Value, r.Type),
            BoundString s => new ComptimeString(s.Value),
            BoundNull n => new ComptimeNull(n.Type),
            BoundSelf => frame.Self ?? throw new ComptimeException("'self' is not available in this comptime context."),
            BoundVariablePlace vp => LookupVariable(vp.Variable, frame),
            BoundFieldPlace fp => EvalFieldRead(fp, frame),
            BoundIndex idx => EvalIndexRead(idx, frame),
            BoundArrayLiteral arrLit => new ComptimeArray(arrLit.Type, arrLit.Elements.Select(e => EvalExpression(e, frame).CloneIfMutable()).ToArray()),
            BoundArrayLength len => EvalArrayLength(len, frame),
            BoundNewArray na => EvalNewArray(na, frame),
            BoundStructLiteral sl => EvalStructLiteral(sl, frame),
            BoundSequence seq => EvalSequence(seq, frame),
            BoundMatch m => EvalMatch(m, frame),
            BoundConversion c => EvalConversion(c, frame),
            BoundNegation n => EvalNegation(n, frame),
            BoundLogicalNot n => new ComptimeBool(!ToBool(EvalExpression(n.Operand, frame))),
            BoundBitwiseNot n => new ComptimeInt(~ToLong(EvalExpression(n.Operand, frame)), n.Type),
            BoundBinary b => EvalBinary(b, frame),
            BoundCall call => EvalCall(call, frame),
            _ => throw new ComptimeException($"Unsupported expression '{expr.GetType().Name}' in comptime evaluation."),
        };
    }

    private ComptimeValue LookupVariable(BoundVariable variable, Frame frame)
    {
        if (frame.Locals.TryGetValue(variable, out var value))
            return value;
        if (ambientConstants is not null && ambientConstants.TryGetValue(variable, out var constant))
            return constant;
        throw new ComptimeException($"Variable '{variable.Name}' is not available in comptime evaluation.");
    }

    private ComptimeValue EvalFieldRead(BoundFieldPlace fp, Frame frame)
    {
        var recv = EvalExpression(fp.Receiver, frame);
        if (recv is not ComptimeStruct s)
            throw new ComptimeException($"Cannot read field '{fp.Field.Name}' on non-struct comptime value.");
        return s.Fields.TryGetValue(fp.Field, out var val) ? val : DefaultValue(fp.Type);
    }

    private ComptimeValue EvalIndexRead(BoundIndex idx, Frame frame)
    {
        var recv = EvalExpression(idx.Receiver, frame);
        var index = ToLong(EvalExpression(idx.Index, frame));
        if (recv is not ComptimeArray arr)
            throw new ComptimeException("Cannot index non-array comptime value.");
        if (index < 0 || index >= arr.Elements.Length)
            throw new ComptimeException($"comptime array index {index} out of bounds (length {arr.Elements.Length}).");
        return arr.Elements[index];
    }

    private ComptimeValue EvalArrayLength(BoundArrayLength len, Frame frame)
    {
        var recv = EvalExpression(len.Receiver, frame);
        if (recv is ComptimeArray arr)
            return new ComptimeInt(arr.Elements.Length, len.Type);
        throw new ComptimeException("Cannot read Length of non-array comptime value.");
    }

    private ComptimeValue EvalNewArray(BoundNewArray na, Frame frame)
    {
        var length = ToLong(EvalExpression(na.Length, frame));
        if (length < 0)
            throw new ComptimeException($"Negative comptime array length: {length}.");
        var elements = new ComptimeValue[length];
        var elemType = na.Type.ElementType;
        for (var i = 0; i < elements.Length; i++)
            elements[i] = DefaultValue(elemType);
        return new ComptimeArray(na.Type, elements);
    }

    private ComptimeValue EvalStructLiteral(BoundStructLiteral literal, Frame frame)
    {
        var fields = new Dictionary<BoundField, ComptimeValue>(literal.Fields.Count);
        foreach (var init in literal.Fields)
            fields[init.Field] = EvalExpression(init.Value, frame).CloneIfMutable();
        return new ComptimeStruct(literal.Type, literal.Aggregate, fields);
    }

    private ComptimeValue EvalSequence(BoundSequence seq, Frame frame)
    {
        foreach (var local in seq.Locals)
            frame.Locals[local.Variable] = EvalExpression(local.Value, frame).CloneIfMutable();
        return EvalExpression(seq.Value, frame);
    }

    private ComptimeValue EvalMatch(BoundMatch match, Frame frame)
    {
        frame.Locals[match.Subject.Variable] = EvalExpression(match.Subject.Value, frame).CloneIfMutable();
        foreach (var arm in match.Arms)
        {
            if (ToBool(EvalExpression(arm.Test, frame)) && (arm.Guard is null || ToBool(EvalExpression(arm.Guard, frame))))
                return EvalExpression(arm.Value, frame);
        }
        throw new ComptimeException("comptime match expression did not match any arm.");
    }

    private ComptimeValue EvalCall(BoundCall call, Frame frame)
    {
        var args = new ComptimeValue[call.Arguments.Count];
        for (var i = 0; i < call.Arguments.Count; i++)
            args[i] = EvalExpression(call.Arguments[i], frame).CloneIfMutable();
        var receiver = call.Receiver is null ? null : EvalExpression(call.Receiver, frame);
        return InvokeRoutine(call.Method, receiver, args);
    }

    private ComptimeValue EvalNegation(BoundNegation neg, Frame frame)
    {
        var val = EvalExpression(neg.Operand, frame);
        return val switch
        {
            ComptimeInt i => new ComptimeInt(checked(-i.Value), neg.Type),
            ComptimeFloat f => new ComptimeFloat(-f.Value, neg.Type),
            _ => throw new ComptimeException("Unsupported operand for negation in comptime evaluation."),
        };
    }

    private ComptimeValue EvalConversion(BoundConversion conv, Frame frame)
    {
        var val = EvalExpression(conv.Operand, frame);
        if (conv.TargetType.IsBoolean)
            return new ComptimeBool(ToBool(val));
        if (conv.TargetType.Primitive == PrimitiveTypeCode.Char)
            return new ComptimeChar((char)ToLong(val));
        if (conv.TargetType.IsEnum)
            return new ComptimeEnum(conv.TargetType, ToLong(val));
        if (conv.TargetType.IsInteger)
            return new ComptimeInt(ToLong(val), conv.TargetType);
        if (conv.TargetType.IsFloatingPoint)
            return new ComptimeFloat(ToDouble(val), conv.TargetType);
        if (conv.TargetType.Primitive == PrimitiveTypeCode.String && val is ComptimeString s)
            return s;
        return val;
    }

    private ComptimeValue EvalBinary(BoundBinary b, Frame frame)
    {
        if (b.Operator == BoundBinaryOperator.LogicalAnd)
            return new ComptimeBool(ToBool(EvalExpression(b.Left, frame)) && ToBool(EvalExpression(b.Right, frame)));
        if (b.Operator == BoundBinaryOperator.LogicalOr)
            return new ComptimeBool(ToBool(EvalExpression(b.Left, frame)) || ToBool(EvalExpression(b.Right, frame)));

        var left = EvalExpression(b.Left, frame);
        var right = EvalExpression(b.Right, frame);

        if (b.Operator == BoundBinaryOperator.Add && (left is ComptimeString || right is ComptimeString))
            return new ComptimeString(ToStringValue(left) + ToStringValue(right));

        if (b.Operator is BoundBinaryOperator.Equal or BoundBinaryOperator.NotEqual &&
            left is ComptimeString ls && right is ComptimeString rs)
            return new ComptimeBool(b.Operator == BoundBinaryOperator.Equal ? ls.Value == rs.Value : ls.Value != rs.Value);

        if (left is ComptimeFloat || right is ComptimeFloat)
        {
            var l = ToDouble(left);
            var r = ToDouble(right);
            return b.Operator switch
            {
                BoundBinaryOperator.Add => new ComptimeFloat(l + r, b.Type),
                BoundBinaryOperator.Subtract => new ComptimeFloat(l - r, b.Type),
                BoundBinaryOperator.Multiply => new ComptimeFloat(l * r, b.Type),
                BoundBinaryOperator.Divide => new ComptimeFloat(l / r, b.Type),
                BoundBinaryOperator.Remainder => new ComptimeFloat(l % r, b.Type),
                BoundBinaryOperator.Equal => new ComptimeBool(l == r),
                BoundBinaryOperator.NotEqual => new ComptimeBool(l != r),
                BoundBinaryOperator.Less => new ComptimeBool(l < r),
                BoundBinaryOperator.LessOrEqual => new ComptimeBool(l <= r),
                BoundBinaryOperator.Greater => new ComptimeBool(l > r),
                BoundBinaryOperator.GreaterOrEqual => new ComptimeBool(l >= r),
                _ => throw new ComptimeException($"Unsupported floating-point operator '{b.Operator}' in comptime evaluation."),
            };
        }

        if (b.Operator is BoundBinaryOperator.Equal or BoundBinaryOperator.NotEqual &&
            (left is ComptimeBool || right is ComptimeBool))
            return new ComptimeBool(b.Operator == BoundBinaryOperator.Equal
                ? ToBool(left) == ToBool(right)
                : ToBool(left) != ToBool(right));

        var li = ToLong(left);
        var ri = ToLong(right);
        return b.Operator switch
        {
            BoundBinaryOperator.Add => new ComptimeInt(checked(li + ri), b.Type),
            BoundBinaryOperator.Subtract => new ComptimeInt(checked(li - ri), b.Type),
            BoundBinaryOperator.Multiply => new ComptimeInt(checked(li * ri), b.Type),
            BoundBinaryOperator.Divide => new ComptimeInt(checked(li / ri), b.Type),
            BoundBinaryOperator.Remainder => new ComptimeInt(checked(li % ri), b.Type),
            BoundBinaryOperator.BitwiseAnd => new ComptimeInt(li & ri, b.Type),
            BoundBinaryOperator.BitwiseOr => new ComptimeInt(li | ri, b.Type),
            BoundBinaryOperator.BitwiseXor => new ComptimeInt(li ^ ri, b.Type),
            BoundBinaryOperator.ShiftLeft => new ComptimeInt(li << (int)ri, b.Type),
            BoundBinaryOperator.ShiftRight => new ComptimeInt(li >> (int)ri, b.Type),
            BoundBinaryOperator.Equal => new ComptimeBool(li == ri),
            BoundBinaryOperator.NotEqual => new ComptimeBool(li != ri),
            BoundBinaryOperator.Less => new ComptimeBool(li < ri),
            BoundBinaryOperator.LessOrEqual => new ComptimeBool(li <= ri),
            BoundBinaryOperator.Greater => new ComptimeBool(li > ri),
            BoundBinaryOperator.GreaterOrEqual => new ComptimeBool(li >= ri),
            _ => throw new ComptimeException($"Unsupported operator '{b.Operator}' in comptime evaluation."),
        };
    }

    public static ComptimeValue DefaultValue(KernType type)
    {
        if (type.IsBoolean) return new ComptimeBool(false);
        if (type.Primitive == PrimitiveTypeCode.Char) return new ComptimeChar('\0');
        if (type.IsInteger) return new ComptimeInt(0, type);
        if (type.IsFloatingPoint) return new ComptimeFloat(0.0, type);
        if (type.IsEnum) return new ComptimeEnum(type, 0);
        if (type.Aggregate is { IsStruct: true } agg) return new ComptimeStruct(type, agg, []);
        return new ComptimeNull(type);
    }

    public static bool ToBool(ComptimeValue value) => value switch
    {
        ComptimeBool b => b.Value,
        ComptimeInt i => i.Value != 0,
        _ => throw new ComptimeException($"Expected boolean comptime value, got '{value.Type}'."),
    };

    public static long ToLong(ComptimeValue value) => value switch
    {
        ComptimeInt i => i.Value,
        ComptimeChar c => c.Value,
        ComptimeEnum e => e.RawValue,
        ComptimeBool b => b.Value ? 1 : 0,
        _ => throw new ComptimeException($"Expected integer comptime value, got '{value.Type}'."),
    };

    public static double ToDouble(ComptimeValue value) => value switch
    {
        ComptimeFloat f => f.Value,
        ComptimeInt i => i.Value,
        _ => throw new ComptimeException($"Expected numeric comptime value, got '{value.Type}'."),
    };

    public static string ToStringValue(ComptimeValue value) => value switch
    {
        ComptimeString s => s.Value,
        ComptimeBool b => b.Value ? "true" : "false",
        ComptimeInt i => i.Value.ToString(CultureInfo.InvariantCulture),
        ComptimeFloat f => f.Value.ToString(CultureInfo.InvariantCulture),
        ComptimeChar c => c.Value.ToString(),
        _ => throw new ComptimeException($"Cannot convert comptime value of type '{value.Type}' to string."),
    };
}
