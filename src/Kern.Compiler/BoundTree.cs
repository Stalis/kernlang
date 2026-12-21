using System.Reflection;
using System.Reflection.Metadata;

namespace Kern.Compiler;

public readonly record struct BoundSpan(SourcePosition Start, int Length)
{
    internal static BoundSpan From(Token token) => new(token.Position, token.Text.Length);
}

public readonly struct KernType : IEquatable<KernType>
{
    private readonly PrimitiveTypeCode primitive;
    private readonly BoundAggregate? aggregate;
    private readonly BoundEnum? enumType;
    private readonly BoundInterface? interfaceType;
    private readonly Type? clrType;

    public KernType(PrimitiveTypeCode primitive, BoundAggregate? aggregate = null, BoundEnum? Enum = null,
        BoundInterface? Interface = null, Type? clrType = null)
    {
        this.primitive = primitive;
        this.aggregate = aggregate;
        enumType = Enum;
        interfaceType = Interface;
        this.clrType = clrType;
    }

    public static readonly KernType Void = new(PrimitiveTypeCode.Void);
    public static readonly KernType Boolean = new(PrimitiveTypeCode.Boolean);
    public static readonly KernType Object = new(PrimitiveTypeCode.Object);
    public static readonly KernType String = new(PrimitiveTypeCode.String);

    public int ArrayDepth { get; private init; }
    public bool IsNullable { get; private init; }
    public bool ElementIsNullable { get; private init; }

    public PrimitiveTypeCode Primitive => ArrayDepth == 0 ? primitive : default;
    public BoundAggregate? Aggregate => ArrayDepth == 0 ? aggregate : null;
    public BoundEnum? Enum => ArrayDepth == 0 ? enumType : null;
    public BoundInterface? Interface => ArrayDepth == 0 ? interfaceType : null;
    public Type? ClrType => ArrayDepth == 0 ? clrType : null;
    public bool IsVoid => ArrayDepth == 0 && !IsNullable && primitive == PrimitiveTypeCode.Void && aggregate is null && enumType is null && interfaceType is null && clrType is null;

    public bool IsSignedInteger => ArrayDepth == 0 && !IsNullable &&
        primitive is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int64;
    public bool IsUnsignedInteger => ArrayDepth == 0 && !IsNullable &&
        primitive is PrimitiveTypeCode.Byte or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt64;
    public bool IsInteger => IsSignedInteger || IsUnsignedInteger;
    public bool IsFloatingPoint => ArrayDepth == 0 && !IsNullable &&
        primitive is PrimitiveTypeCode.Single or PrimitiveTypeCode.Double;
    public bool IsNumeric => IsInteger || IsFloatingPoint;

    public bool IsValueType => !IsVoid && ArrayDepth == 0 && (
        aggregate is { IsStruct: true } ||
        enumType is not null ||
        clrType is { IsValueType: true } ||
        primitive is PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Char
            or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte
            or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16
            or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32
            or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64
            or PrimitiveTypeCode.Single or PrimitiveTypeCode.Double);

    public bool IsReferenceType => !IsVoid && !IsValueType;
    public bool IsNullableValueType => IsNullable && IsValueType;
    public bool IsEnum => ArrayDepth == 0 && !IsNullable && (enumType is not null || clrType is { IsEnum: true });

    internal KernType LeafType => this with { ArrayDepth = 0, IsNullable = ElementIsNullable, ElementIsNullable = false };
    internal KernType ElementType => ArrayDepth == 1
        ? this with { ArrayDepth = 0, IsNullable = ElementIsNullable, ElementIsNullable = false }
        : this with { ArrayDepth = ArrayDepth - 1, IsNullable = false };
    internal KernType NonNullable => this with { IsNullable = false };
    internal KernType AsNullable => IsVoid ? this : this with { IsNullable = true };
    internal KernType WithNullability(bool isNullable, bool elementIsNullable = false) =>
        this with { IsNullable = isNullable, ElementIsNullable = elementIsNullable };
    internal KernType WithArrayDepth(int depth, bool isNullable = false, bool elementIsNullable = false) =>
        this with { ArrayDepth = depth, IsNullable = isNullable, ElementIsNullable = depth > 0 && elementIsNullable };

    internal Type ClrPrimitive => Primitive switch
    {
        PrimitiveTypeCode.Boolean => typeof(bool),
        PrimitiveTypeCode.Char => typeof(char),
        PrimitiveTypeCode.SByte => typeof(sbyte),
        PrimitiveTypeCode.Byte => typeof(byte),
        PrimitiveTypeCode.Int16 => typeof(short),
        PrimitiveTypeCode.UInt16 => typeof(ushort),
        PrimitiveTypeCode.Int32 => typeof(int),
        PrimitiveTypeCode.UInt32 => typeof(uint),
        PrimitiveTypeCode.Int64 => typeof(long),
        PrimitiveTypeCode.UInt64 => typeof(ulong),
        PrimitiveTypeCode.Single => typeof(float),
        PrimitiveTypeCode.Double => typeof(double),
        PrimitiveTypeCode.String => typeof(string),
        PrimitiveTypeCode.Object => typeof(object),
        _ => throw new InvalidOperationException("Unsupported CLR primitive type."),
    };

    public bool Equals(KernType other) =>
        primitive == other.primitive &&
        ReferenceEquals(aggregate, other.aggregate) &&
        ReferenceEquals(enumType, other.enumType) &&
        ReferenceEquals(interfaceType, other.interfaceType) &&
        ArrayDepth == other.ArrayDepth &&
        IsNullable == other.IsNullable &&
        ElementIsNullable == other.ElementIsNullable &&
        SameClrType(clrType, other.clrType);

    public override bool Equals(object? obj) => obj is KernType other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(primitive);
        hash.Add(aggregate);
        hash.Add(enumType);
        hash.Add(interfaceType);
        hash.Add(ArrayDepth);
        hash.Add(IsNullable);
        hash.Add(ElementIsNullable);
        if (clrType is not null)
        {
            hash.Add(clrType.Assembly.GetName().Name, StringComparer.Ordinal);
            hash.Add(clrType.FullName, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    public static bool operator ==(KernType left, KernType right) => left.Equals(right);
    public static bool operator !=(KernType left, KernType right) => !left.Equals(right);

    internal static bool SameClrType(Type? left, Type? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null)
            return false;
        return left.FullName == right.FullName &&
            string.Equals(left.Assembly.GetName().Name, right.Assembly.GetName().Name, StringComparison.Ordinal);
    }

    public override string ToString()
    {
        var name = aggregate?.FullName ?? enumType?.FullName ?? interfaceType?.FullName
            ?? clrType?.FullName ?? primitive.ToString();
        if (ArrayDepth > 0)
        {
            if (ElementIsNullable)
                name += "?";
            name += string.Concat(Enumerable.Repeat("[]", ArrayDepth));
        }
        return IsNullable ? name + "?" : name;
    }
}

public sealed record BoundModule(string? Name, IReadOnlyList<BoundRoutine> Functions, IReadOnlyList<BoundAggregate> Aggregates,
    IReadOnlyList<BoundEnum> Enums, IReadOnlyList<BoundInterface> Interfaces);

public sealed record BoundProgram(BoundRoutine? EntryPoint, IReadOnlyList<BoundRoutine> Functions, IReadOnlyList<BoundAggregate> Aggregates,
    IReadOnlyList<BoundEnum> Enums, IReadOnlyList<BoundInterface> Interfaces)
{
    public IReadOnlyList<BoundModule> Modules { get; init; } = [];
}

public sealed class BoundAggregate(string name, BoundSpan span, bool isStruct, string? @namespace = null)
{
    public string Name { get; } = name;
    public string? Namespace { get; } = @namespace;
    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
    public BoundSpan Span { get; } = span;
    public bool IsStruct { get; } = isStruct;
    public BoundAggregate? BaseClass { get; internal set; }
    public Type? ClrBaseClass { get; internal set; }
    public IReadOnlyList<BoundInterface> Interfaces { get; internal set; } = [];
    public IReadOnlyList<Type> ClrInterfaces { get; internal set; } = [];
    public BoundRoutine Constructor { get; internal set; } = null!;
    public IReadOnlyList<BoundField> Fields { get; internal set; } = [];
    public IReadOnlyList<BoundRoutine> Methods { get; internal set; } = [];
}

public sealed class BoundEnum(string name, IReadOnlyDictionary<string, int> members, string? @namespace = null)
{
    public string Name { get; } = name;
    public string? Namespace { get; } = @namespace;
    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
    public IReadOnlyDictionary<string, int> Members { get; } = members;
}

public sealed class BoundInterface(string name, string? @namespace = null)
{
    public string Name { get; } = name;
    public string? Namespace { get; } = @namespace;
    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
    public IReadOnlyDictionary<string, BoundRoutine> Methods { get; internal set; } = null!;
}

public sealed class BoundField(string name, KernType type, MemberVisibility visibility, BoundSpan span)
{
    public string Name { get; } = name;
    public KernType Type { get; } = type;
    public MemberVisibility Visibility { get; } = visibility;
    public BoundSpan Span { get; } = span;
}

public sealed class BoundRoutine(string name, BoundAggregate? owner, IReadOnlyList<BoundVariable> parameters, KernType result,
    MemberVisibility visibility, BoundSpan span)
{
    public string Name { get; } = name;
    public BoundAggregate? Owner { get; } = owner;
    public BoundInterface? Interface { get; internal init; }
    public string? ModuleName { get; internal init; }
    public MethodDispatch Dispatch { get; internal init; }
    internal bool ImplementsInterfaceMethod { get; set; }
    internal MethodInfo? OverridesClrMethod { get; set; }
    internal bool ImplementsClrInterfaceMethod { get; set; }
    internal ConstructorInfo? BaseClrConstructor { get; set; }
    public IReadOnlyList<BoundVariable> Parameters { get; } = parameters;
    public KernType Result { get; } = result;
    public MemberVisibility Visibility { get; } = visibility;
    public BoundSpan Span { get; } = span;
    public bool IsConstructor => Name == ".ctor";
    public IReadOnlyList<BoundVariable> Locals { get; internal set; } = [];
    public IReadOnlyList<BoundExpression> BaseArguments { get; internal set; } = [];
    public IReadOnlyList<BoundStatement> Body { get; internal set; } = [];
}

public sealed record BoundVariable(string Name, KernType Type, int Ordinal, bool IsParameter, BoundSpan Span);

[Flags]
internal enum FlowExit { None = 0, Next = 1, Break = 2 }

public abstract record BoundStatement(BoundSpan Span)
{
    internal virtual FlowExit Exits => FlowExit.Next;
    internal bool FallsThrough => (Exits & FlowExit.Next) != 0;
}
public sealed record BoundDeclaration(BoundVariable Variable, BoundExpression Value, BoundSpan Span) : BoundStatement(Span);
public sealed record BoundAssignment(BoundPlace Target, BoundExpression Value, BoundSpan Span) : BoundStatement(Span);
public sealed record BoundExpressionStatement(BoundExpression Expression, BoundSpan Span) : BoundStatement(Span);
public sealed record BoundReturn(BoundExpression? Value, BoundSpan Span) : BoundStatement(Span)
{
    internal override FlowExit Exits => FlowExit.None;
}

public sealed record BoundBlock(IReadOnlyList<BoundStatement> Statements, BoundSpan Span) : BoundStatement(Span)
{
    internal override FlowExit Exits
    {
        get
        {
            var exits = FlowExit.Next;
            foreach (var statement in Statements)
            {
                if ((exits & FlowExit.Next) == 0)
                    break;
                exits = (exits & ~FlowExit.Next) | statement.Exits;
            }
            return exits;
        }
    }
}

public sealed record BoundIf(BoundExpression Condition, BoundBlock Body, BoundStatement? Alternative, BoundSpan Span)
    : BoundStatement(Span)
{
    internal override FlowExit Exits => Body.Exits | (Alternative?.Exits ?? FlowExit.Next);
}

public sealed record BoundWhile(BoundExpression Condition, BoundBlock Body, BoundSpan Span) : BoundStatement(Span)
{
    internal bool IsUnconditional => Condition is BoundInteger { Value: 1 };
    internal override FlowExit Exits => !IsUnconditional || (Body.Exits & FlowExit.Break) != 0 ? FlowExit.Next : FlowExit.None;
}

public sealed record BoundLoopJump(bool IsBreak, BoundSpan Span) : BoundStatement(Span)
{
    internal override FlowExit Exits => IsBreak ? FlowExit.Break : FlowExit.None;
}

public sealed record BoundDefer(BoundBlock Body, BoundSpan Span) : BoundStatement(Span);

public abstract record BoundExpression(KernType Type, BoundSpan Span);
public abstract record BoundPlace(KernType Type, BoundSpan Span) : BoundExpression(Type, Span)
{
    internal static bool IsWritableStruct(BoundExpression expression)
    {
        while (expression is BoundFieldPlace field)
        {
            if (field.Receiver.Type.Aggregate is not { IsStruct: true } && field.Receiver.Type.ClrType is not { IsValueType: true })
                return true;
            expression = field.Receiver;
        }
        while (expression is BoundClrFieldPlace clrField)
        {
            if (clrField.Receiver is null)
                return true;
            if (clrField.Receiver.Type.Aggregate is not { IsStruct: true } && clrField.Receiver.Type.ClrType is not { IsValueType: true })
                return true;
            expression = clrField.Receiver;
        }
        return expression is BoundSelf or BoundIndex or BoundVariablePlace { Variable.IsParameter: false };
    }
}
public sealed record BoundVariablePlace(BoundVariable Variable, BoundSpan Span) : BoundPlace(Variable.Type, Span);
public sealed record BoundFieldPlace(BoundExpression Receiver, BoundField Field, BoundSpan Span) : BoundPlace(Field.Type, Span);
public sealed record BoundClrFieldPlace(FieldInfo Field, Type ReceiverType, BoundExpression? Receiver, KernType Type, BoundSpan Span)
    : BoundPlace(Type, Span);
public sealed record BoundIndex(BoundExpression Receiver, BoundExpression Index, BoundSpan Span)
    : BoundPlace(Receiver.Type.ElementType, Span);
public sealed record BoundNewArray(KernType Type, BoundExpression Length, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundArrayLength(BoundExpression Receiver, BoundSpan Span)
    : BoundExpression(new KernType(PrimitiveTypeCode.Int64), Span);
public sealed record BoundSelf(KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundNull(KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundInteger(long Value, KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundReal(double Value, KernType Type, BoundSpan Span) : BoundExpression(Type, Span)
{
    public BoundReal(double Value, BoundSpan Span) : this(Value, new KernType(PrimitiveTypeCode.Double), Span) { }
}
public sealed record BoundString(string Value, BoundSpan Span) : BoundExpression(new KernType(PrimitiveTypeCode.String), Span);
public sealed record BoundNegation(BoundExpression Operand, BoundSpan Span) : BoundExpression(Operand.Type, Span);
public sealed record BoundLogicalNot(BoundExpression Operand, BoundSpan Span) : BoundExpression(KernType.Boolean, Span);
public enum BoundBinaryOperator
{
    Add, Subtract, Multiply, Divide, Remainder,
    Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
    LogicalAnd, LogicalOr,
}
public sealed record BoundBinary(BoundExpression Left, BoundBinaryOperator Operator, BoundExpression Right, KernType Type,
    BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundNew(BoundAggregate Aggregate, IReadOnlyList<BoundExpression> Arguments, BoundSpan Span)
    : BoundExpression(new KernType(default, Aggregate), Span);
public sealed record BoundNewClr(ConstructorInfo? Constructor, Type TargetType, IReadOnlyList<BoundExpression> Arguments,
    KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundCall(BoundRoutine Method, BoundExpression? Receiver, IReadOnlyList<BoundExpression> Arguments, BoundSpan Span)
    : BoundExpression(Method.Result, Span);
public sealed record BoundBox(BoundExpression Value, KernType Type) : BoundExpression(Type, Value.Span);
public enum ConversionKind
{
    Identity,
    NumericChecked,
    NumericToFloat,
    FloatToFloat,
    ReferenceCast,
    Box,
    Unbox,
    NullableWrap,
    NullableUnwrap,
    NullCheck,
    NullCheckAndCast,
    EnumToInt,
    IntToEnum,
}
public sealed record BoundConversion(BoundExpression Operand, KernType TargetType, ConversionKind Kind, BoundSpan Span)
    : BoundExpression(TargetType, Span);
public sealed record BoundClrCall(MethodInfo Method, Type ReceiverType, BoundExpression? Receiver,
    IReadOnlyList<BoundExpression> Arguments, KernType Type, BoundSpan Span, bool IsNonVirtual = false) : BoundExpression(Type, Span);
