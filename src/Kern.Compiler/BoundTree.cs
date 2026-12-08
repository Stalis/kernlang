using System.Reflection;
using System.Reflection.Metadata;

namespace Kern.Compiler;

public readonly record struct BoundSpan(SourcePosition Start, int Length)
{
    internal static BoundSpan From(Token token) => new(token.Position, token.Text.Length);
}

public readonly record struct KernType(PrimitiveTypeCode Primitive, BoundClass? Class = null)
{
    public static readonly KernType Void = new(PrimitiveTypeCode.Void);
    public static readonly KernType Boolean = new(PrimitiveTypeCode.Boolean);
    public bool IsVoid => this == Void;
    public override string ToString() => Class?.Name ?? Primitive.ToString();
}

public sealed record BoundProgram(BoundRoutine EntryPoint, IReadOnlyList<BoundRoutine> Functions, IReadOnlyList<BoundClass> Classes);

public sealed class BoundClass(string name, BoundSpan span)
{
    public string Name { get; } = name;
    public BoundSpan Span { get; } = span;
    public BoundClass? BaseClass { get; internal set; }
    public BoundRoutine Constructor { get; internal set; } = null!;
    public IReadOnlyList<BoundField> Fields { get; internal set; } = [];
    public IReadOnlyList<BoundRoutine> Methods { get; internal set; } = [];
}

public sealed class BoundField(string name, KernType type, MemberVisibility visibility, BoundSpan span)
{
    public string Name { get; } = name;
    public KernType Type { get; } = type;
    public MemberVisibility Visibility { get; } = visibility;
    public BoundSpan Span { get; } = span;
}

public sealed class BoundRoutine(string name, BoundClass? owner, IReadOnlyList<BoundVariable> parameters, KernType result,
    MemberVisibility visibility, BoundSpan span)
{
    public string Name { get; } = name;
    public BoundClass? Owner { get; } = owner;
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

public abstract record BoundStatement(BoundSpan Span);
public sealed record BoundDeclaration(BoundVariable Variable, BoundExpression Value, BoundSpan Span) : BoundStatement(Span);
public sealed record BoundAssignment(BoundPlace Target, BoundExpression Value, BoundSpan Span) : BoundStatement(Span);
public sealed record BoundExpressionStatement(BoundExpression Expression, BoundSpan Span) : BoundStatement(Span);
public sealed record BoundReturn(BoundExpression? Value, BoundSpan Span) : BoundStatement(Span);

public abstract record BoundExpression(KernType Type, BoundSpan Span);
public abstract record BoundPlace(KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundVariablePlace(BoundVariable Variable, BoundSpan Span) : BoundPlace(Variable.Type, Span);
public sealed record BoundFieldPlace(BoundExpression Receiver, BoundField Field, BoundSpan Span) : BoundPlace(Field.Type, Span);
public sealed record BoundSelf(KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundInteger(long Value, KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundReal(double Value, BoundSpan Span) : BoundExpression(new KernType(PrimitiveTypeCode.Double), Span);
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
public sealed record BoundNew(BoundClass Class, IReadOnlyList<BoundExpression> Arguments, BoundSpan Span)
    : BoundExpression(new KernType(default, Class), Span);
public sealed record BoundCall(BoundRoutine Method, BoundExpression? Receiver, IReadOnlyList<BoundExpression> Arguments, BoundSpan Span)
    : BoundExpression(Method.Result, Span);
public sealed record BoundClrCall(MethodInfo Method, Type ReceiverType, BoundExpression? Receiver,
    IReadOnlyList<BoundExpression> Arguments, KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
