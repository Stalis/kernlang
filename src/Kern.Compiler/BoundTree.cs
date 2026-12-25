using System.Reflection;
using System.Reflection.Metadata;

namespace Kern.Compiler;

public readonly record struct BoundSpan(SourcePosition Start, int Length)
{
    internal static BoundSpan From(Token token) => new(token.Position, token.Text.Length);
}

public sealed record BoundConstParameter(string Name, int Position, KernType ValueType, BoundSpan Span)
{
    public override string ToString() => $"const {Name}: {ValueType}";
}

public sealed class BoundTypeParameter(string name, int position, bool isMethodParameter, BoundSpan span)
{
    public string Name { get; } = name;
    public int Position { get; } = position;
    public bool IsMethodParameter { get; } = isMethodParameter;
    public BoundSpan Span { get; } = span;
    public bool RequireClass { get; internal set; }
    public bool RequireStruct { get; internal set; }
    public bool RequireNew { get; internal set; }
    public Variance Variance { get; internal set; }
    public List<KernType> Constraints { get; } = [];
    public object? Owner { get; internal set; }

    public override string ToString() => Name;
}

public readonly struct KernType : IEquatable<KernType>
{
    private readonly PrimitiveTypeCode primitive;
    private readonly BoundAggregate? aggregate;
    private readonly BoundEnum? enumType;
    private readonly BoundInterface? interfaceType;
    private readonly Type? clrType;
    private readonly BoundTypeParameter? typeParameter;
    private readonly KernType[]? genericArguments;

    public KernType(PrimitiveTypeCode primitive, BoundAggregate? aggregate = null, BoundEnum? Enum = null,
        BoundInterface? Interface = null, Type? clrType = null, BoundTypeParameter? typeParameter = null,
        KernType[]? genericArguments = null)
    {
        this.primitive = primitive;
        this.aggregate = aggregate;
        enumType = Enum;
        interfaceType = Interface;
        this.clrType = clrType;
        this.typeParameter = typeParameter;
        this.genericArguments = genericArguments is { Length: > 0 } ? genericArguments : null;
    }

    public static readonly KernType Void = new(PrimitiveTypeCode.Void);
    public static readonly KernType Boolean = new(PrimitiveTypeCode.Boolean);
    public static readonly KernType Object = new(PrimitiveTypeCode.Object);
    public static readonly KernType String = new(PrimitiveTypeCode.String);

    public int ArrayDepth { get; private init; }
    private IReadOnlyList<ArrayLayerSyntax>? arrayLayers { get; init; }
    public int ArrayRank => ArrayDepth == 0 ? 0 : arrayLayers?[^1].Rank ?? 1;
    public bool IsRange { get; private init; }
    internal bool HasExtendedArrayShape => arrayLayers is not null;
    internal IReadOnlyList<ArrayLayerSyntax> GetArrayLayers()
    {
        var depth = ArrayDepth;
        var nullable = IsNullable;
        var layers = arrayLayers?.ToArray() ?? Enumerable.Range(0, depth).Select(i => new ArrayLayerSyntax(1, false)).ToArray();
        if (depth > 0)
            layers[^1] = layers[^1] with { IsNullable = nullable };
        return layers;
    }
    public bool IsNullable { get; private init; }
    public bool ElementIsNullable { get; private init; }
    public bool IsByRef { get; private init; }
    public bool IsConst { get; private init; }
    public int FixedArrayLength { get; private init; }
    public bool IsFixedArray => FixedArrayLength > 0;
    private ComptimeValue[]? constArguments { get; init; }
    public IReadOnlyList<ComptimeValue> ConstArguments => constArguments ?? [];
    public bool HasConstArguments => constArguments is { Length: > 0 };

    public PrimitiveTypeCode Primitive => ArrayDepth == 0 && !IsByRef ? primitive : default;
    public BoundAggregate? Aggregate => ArrayDepth == 0 && !IsByRef ? aggregate : null;
    public BoundEnum? Enum => ArrayDepth == 0 && !IsByRef ? enumType : null;
    public BoundInterface? Interface => ArrayDepth == 0 && !IsByRef ? interfaceType : null;
    public Type? ClrType => ArrayDepth == 0 && !IsByRef ? clrType : null;
    public BoundTypeParameter? TypeParameter => ArrayDepth == 0 && !IsByRef ? typeParameter : null;
    public IReadOnlyList<KernType> GenericArguments => ArrayDepth == 0 && genericArguments is not null ? genericArguments : [];
    public bool IsGenericInstance => ArrayDepth == 0 && genericArguments is { Length: > 0 };

    public bool IsVoid => ArrayDepth == 0 && !IsNullable && !IsByRef && primitive == PrimitiveTypeCode.Void &&
        aggregate is null && enumType is null && interfaceType is null && clrType is null && typeParameter is null;

    public bool IsBoolean => ArrayDepth == 0 && !IsNullable && !IsByRef && primitive == PrimitiveTypeCode.Boolean;
    public bool IsSignedInteger => ArrayDepth == 0 && !IsNullable && !IsByRef &&
        primitive is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int64;
    public bool IsUnsignedInteger => ArrayDepth == 0 && !IsNullable && !IsByRef &&
        primitive is PrimitiveTypeCode.Byte or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt64;
    public bool IsInteger => IsSignedInteger || IsUnsignedInteger;
    public bool IsFloatingPoint => ArrayDepth == 0 && !IsNullable && !IsByRef &&
        primitive is PrimitiveTypeCode.Single or PrimitiveTypeCode.Double;
    public bool IsNumeric => IsInteger || IsFloatingPoint;

    public bool IsValueType => !IsVoid && !IsByRef && ArrayDepth == 0 && (
        aggregate is { IsStruct: true } ||
        enumType is not null ||
        clrType is { IsValueType: true } ||
        typeParameter is { RequireStruct: true } ||
        primitive is PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Char
            or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte
            or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16
            or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32
            or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64
            or PrimitiveTypeCode.Single or PrimitiveTypeCode.Double
            or PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr);

    public bool IsReferenceType => !IsVoid && !IsByRef && !IsValueType && TypeParameter is null ||
        (TypeParameter is { RequireClass: true } && !IsByRef);
    public bool IsNullableValueType => IsNullable && IsValueType && !IsByRef;
    public bool IsEnum => ArrayDepth == 0 && !IsNullable && !IsByRef && (enumType is not null || clrType is { IsEnum: true });
    public bool IsByRefLike => !IsByRef && ArrayDepth == 0 && (aggregate is { IsRefStruct: true } || clrType is { IsByRefLike: true });
    public bool IsDelegate => !IsByRef && ArrayDepth == 0 && clrType is not null && IsDelegateClrType(clrType);

    internal static bool IsDelegateClrType(Type type)
    {
        try
        {
            for (var current = type.BaseType; current is not null; current = current.BaseType)
            {
                if (current.FullName is "System.MulticastDelegate" or "System.Delegate")
                    return true;
            }
        }
        catch (FileNotFoundException) { }
        catch (FileLoadException) { }
        catch (TypeLoadException) { }
        return false;
    }

    internal KernType LeafType => this with { ArrayDepth = 0, FixedArrayLength = 0, arrayLayers = null, IsNullable = ElementIsNullable, ElementIsNullable = false, IsByRef = false };
    internal KernType ElementType => ArrayDepth <= 1
        ? LeafType
        : LeafType.WithArrayLayers(GetArrayLayers().Take(ArrayDepth - 1).ToArray());
    internal KernType NonNullable => this with { IsNullable = false };
    internal KernType AsNullable => IsVoid ? this : this with { IsNullable = true };
    internal KernType AsByRef => this with { IsByRef = true };
    internal KernType WithoutByRef => this with { IsByRef = false };
    internal KernType AsConst => IsVoid || IsValueType && ArrayDepth == 0 && aggregate is null && clrType is null ? this : this with { IsConst = true };
    internal KernType AsForcedConst => this with { IsConst = true };
    internal KernType WithoutConst => this with { IsConst = false };
    internal KernType WithNullability(bool isNullable, bool elementIsNullable = false) =>
        this with { IsNullable = isNullable, ElementIsNullable = elementIsNullable };
    internal KernType WithArrayDepth(int depth, bool isNullable = false, bool elementIsNullable = false) =>
        this with { ArrayDepth = depth, arrayLayers = null, IsNullable = isNullable, ElementIsNullable = depth > 0 && elementIsNullable };
    internal KernType AsRange => this with { IsRange = true };
    internal KernType WithArrayLayers(IReadOnlyList<ArrayLayerSyntax> layers)
    {
        if (layers.Count == 0)
            return this;
        return this with
        {
            ArrayDepth = layers.Count,
            arrayLayers = layers.Where((layer, i) => layer.Rank != 1 || (i < layers.Count - 1 && layer.IsNullable)).Any()
                ? layers.ToArray() : null,
            IsNullable = layers[^1].IsNullable,
            ElementIsNullable = IsNullable,
        };
    }
    internal KernType WithFixedArrayLength(int length) => this with { FixedArrayLength = length, ArrayDepth = 1 };
    internal KernType WithConstArguments(ComptimeValue[] args) => this with { constArguments = args.Length > 0 ? args : null };

    internal KernType WithGenericArguments(KernType[] args) =>
        new(primitive, aggregate, enumType, interfaceType, clrType, typeParameter, args)
        {
            ArrayDepth = ArrayDepth,
            arrayLayers = arrayLayers,
            IsRange = IsRange,
            IsNullable = IsNullable,
            ElementIsNullable = ElementIsNullable,
            IsByRef = IsByRef,
            IsConst = IsConst,
            FixedArrayLength = FixedArrayLength,
            constArguments = constArguments,
        };

    internal KernType Substitute(IReadOnlyDictionary<BoundTypeParameter, KernType> map)
    {
        if (map.Count == 0)
            return this;
        if (typeParameter is { } tp && map.TryGetValue(tp, out var replacement))
        {
            var result = replacement;
            if (ArrayDepth > 0)
                result = result.LeafType.WithArrayLayers(result.GetArrayLayers().Concat(GetArrayLayers()).ToArray())
                    .WithNullability(IsNullable, result.ArrayDepth == 0 ? result.IsNullable || ElementIsNullable : result.ElementIsNullable);
            else if (IsNullable)
                result = result.AsNullable;
            if (IsByRef)
                result = result.AsByRef;
            if (IsConst)
                result = result.AsConst;
            return result;
        }
        if (genericArguments is { Length: > 0 } args)
        {
            var substituted = new KernType[args.Length];
            var changed = false;
            for (var i = 0; i < args.Length; i++)
            {
                substituted[i] = args[i].Substitute(map);
                changed |= substituted[i] != args[i];
            }
            if (changed)
                return WithGenericArguments(substituted);
        }
        return this;
    }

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
        PrimitiveTypeCode.IntPtr => typeof(IntPtr),
        PrimitiveTypeCode.UIntPtr => typeof(UIntPtr),
        PrimitiveTypeCode.String => typeof(string),
        PrimitiveTypeCode.Object => typeof(object),
        _ => throw new InvalidOperationException("Unsupported CLR primitive type."),
    };

    public bool Equals(KernType other)
    {
        if (primitive != other.primitive ||
            !ReferenceEquals(aggregate, other.aggregate) ||
            !ReferenceEquals(enumType, other.enumType) ||
            !ReferenceEquals(interfaceType, other.interfaceType) ||
            !ReferenceEquals(typeParameter, other.typeParameter) ||
            ArrayDepth != other.ArrayDepth || IsRange != other.IsRange ||
            ((arrayLayers is not null || other.arrayLayers is not null) &&
                !GetArrayLayers().Take(ArrayDepth - 1).SequenceEqual(other.GetArrayLayers().Take(ArrayDepth - 1))) ||
            ArrayRank != other.ArrayRank ||
            IsNullable != other.IsNullable ||
            ElementIsNullable != other.ElementIsNullable ||
            IsByRef != other.IsByRef ||
            IsConst != other.IsConst ||
            FixedArrayLength != other.FixedArrayLength ||
            !SameClrType(clrType, other.clrType))
            return false;

        var leftConstLen = constArguments?.Length ?? 0;
        var rightConstLen = other.constArguments?.Length ?? 0;
        if (leftConstLen != rightConstLen)
            return false;
        for (var i = 0; i < leftConstLen; i++)
        {
            if (!Equals(constArguments![i], other.constArguments![i]))
                return false;
        }

        var leftLen = genericArguments?.Length ?? 0;
        var rightLen = other.genericArguments?.Length ?? 0;
        if (leftLen != rightLen)
            return false;
        for (var i = 0; i < leftLen; i++)
        {
            if (genericArguments![i] != other.genericArguments![i])
                return false;
        }
        return true;
    }

    public override bool Equals(object? obj) => obj is KernType other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(primitive);
        hash.Add(aggregate);
        hash.Add(enumType);
        hash.Add(interfaceType);
        hash.Add(typeParameter);
        hash.Add(ArrayDepth);
        hash.Add(IsRange);
        if (arrayLayers is not null)
        {
            hash.Add(ArrayRank);
            foreach (var layer in arrayLayers.Take(ArrayDepth - 1))
                hash.Add(layer);
        }
        hash.Add(IsNullable);
        hash.Add(ElementIsNullable);
        hash.Add(IsByRef);
        hash.Add(IsConst);
        hash.Add(FixedArrayLength);
        if (constArguments is not null)
        {
            foreach (var c in constArguments)
                hash.Add(c);
        }
        if (clrType is not null)
        {
            hash.Add(clrType.Assembly.GetName().Name, StringComparer.Ordinal);
            hash.Add(clrType.FullName, StringComparer.Ordinal);
        }
        if (genericArguments is not null)
        {
            foreach (var arg in genericArguments)
                hash.Add(arg);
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
        var leftName = left.IsGenericType && !left.IsGenericTypeDefinition ? left.GetGenericTypeDefinition().FullName : left.FullName;
        var rightName = right.IsGenericType && !right.IsGenericTypeDefinition ? right.GetGenericTypeDefinition().FullName : right.FullName;
        return leftName == rightName &&
            string.Equals(left.Assembly.GetName().Name, right.Assembly.GetName().Name, StringComparison.Ordinal);
    }

    public override string ToString()
    {
        if (IsRange)
            return $"range<{genericArguments![0]}>";
        var name = typeParameter?.Name ?? aggregate?.FullName ?? enumType?.FullName ?? interfaceType?.FullName
            ?? (clrType is not null ? FormatClrName(clrType) : primitive.ToString());
        if (genericArguments is { Length: > 0 } args)
            name += "<" + string.Join(", ", args) + (constArguments is { Length: > 0 } cargs ? ", " + string.Join(", ", cargs.Select(c => c.ToMangleKey())) : "") + ">";
        else if (constArguments is { Length: > 0 } cargsOnly)
            name += "<" + string.Join(", ", cargsOnly.Select(c => c.ToMangleKey())) + ">";
        if (ArrayDepth > 0)
        {
            if (ElementIsNullable)
                name += "?";
            var depth = ArrayDepth;
            name += arrayLayers is null ? string.Concat(Enumerable.Repeat("[]", ArrayDepth)) :
                string.Concat(arrayLayers.Select((layer, i) =>
                    "[" + new string(',', layer.Rank - 1) + "]" + (i < depth - 1 && layer.IsNullable ? "?" : "")));
        }
        if (IsNullable)
            name += "?";
        if (IsConst)
            name = "const " + name;
        if (IsByRef)
            name = "ref " + name;
        return name;
    }

    private static string FormatClrName(Type type)
    {
        var full = type.FullName ?? type.Name;
        var tick = full.IndexOf('`');
        return tick >= 0 ? full[..tick] : full;
    }
}

public sealed record BoundModule(string? Name, IReadOnlyList<BoundRoutine> Functions, IReadOnlyList<BoundAggregate> Aggregates,
    IReadOnlyList<BoundEnum> Enums, IReadOnlyList<BoundInterface> Interfaces);

public sealed record BoundProgram(BoundRoutine? EntryPoint, IReadOnlyList<BoundRoutine> Functions, IReadOnlyList<BoundAggregate> Aggregates,
    IReadOnlyList<BoundEnum> Enums, IReadOnlyList<BoundInterface> Interfaces)
{
    public IReadOnlyList<BoundModule> Modules { get; init; } = [];
    public IReadOnlyList<BoundAttributeApplication> Attributes { get; init; } = [];
    public IReadOnlyList<InlineArrayDescriptor> InlineArrays { get; init; } = [];
    public IReadOnlyList<string> TemplateSources { get; init; } = [];
}

public sealed class BoundAggregate(string name, BoundSpan span, bool isStruct, string? @namespace = null, bool isRefStruct = false)
{
    public MemberVisibility Visibility { get; internal init; } = MemberVisibility.Internal;
    public string Name { get; } = name;
    public string? Namespace { get; } = @namespace;
    public bool IsRefStruct { get; } = isRefStruct;
    public IReadOnlyList<BoundTypeParameter> TypeParameters { get; internal set; } = [];
    public IReadOnlyList<BoundConstParameter> ConstParameters { get; internal set; } = [];
    public bool IsValueGenericTemplate => ConstParameters.Count > 0;
    public string ClrName => TypeParameters.Count == 0 ? Name : $"{Name}`{TypeParameters.Count}";
    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
    public BoundSpan Span { get; } = span;
    public bool IsStruct { get; } = isStruct;
    public DeclarationModifiers Modifiers { get; internal init; }
    public BoundAggregate? BaseClass { get; internal set; }
    public KernType? BaseType { get; internal set; }
    public Type? ClrBaseClass { get; internal set; }
    public IReadOnlyList<BoundInterface> Interfaces { get; internal set; } = [];
    public IReadOnlyList<KernType> InterfaceTypes { get; internal set; } = [];
    public IReadOnlyList<Type> ClrInterfaces { get; internal set; } = [];
    public IReadOnlyList<KernType> ClrInterfaceTypes { get; internal set; } = [];
    public BoundRoutine Constructor { get; internal set; } = null!;
    public IReadOnlyList<BoundRoutine> Constructors { get; internal set; } = [];
    public IReadOnlyList<BoundField> Fields { get; internal set; } = [];
    public IReadOnlyList<BoundProperty> Properties { get; internal set; } = [];
    public IReadOnlyList<BoundRoutine> Methods { get; internal set; } = [];
    internal List<BoundRoutine> LambdaMethods { get; } = [];
}

public sealed class BoundEnum(string name, IReadOnlyDictionary<string, long> members, string? @namespace = null)
{
    public MemberVisibility Visibility { get; internal init; } = MemberVisibility.Internal;
    public string Name { get; } = name;
    public string? Namespace { get; } = @namespace;
    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
    public IReadOnlyDictionary<string, long> Members { get; } = members;
    public PrimitiveTypeCode Underlying { get; internal init; } = PrimitiveTypeCode.Int32;
}

public sealed class BoundInterface(string name, string? @namespace = null)
{
    public MemberVisibility Visibility { get; internal init; } = MemberVisibility.Internal;
    public string Name { get; } = name;
    public string? Namespace { get; } = @namespace;
    public IReadOnlyList<BoundTypeParameter> TypeParameters { get; internal set; } = [];
    public IReadOnlyList<BoundConstParameter> ConstParameters { get; internal set; } = [];
    public bool IsValueGenericTemplate => ConstParameters.Count > 0;
    public string ClrName => TypeParameters.Count == 0 ? Name : $"{Name}`{TypeParameters.Count}";
    public string FullName => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
    public IReadOnlyDictionary<string, BoundRoutine> Methods { get; internal set; } = null!;
    public IReadOnlyList<BoundRoutine> AllMethods { get; internal set; } = [];
    public IReadOnlyList<KernType> Bases { get; internal set; } = [];
}

public sealed class BoundField(string name, KernType type, MemberVisibility visibility, BoundSpan span)
{
    public string Name { get; } = name;
    public KernType Type { get; } = type;
    public MemberVisibility Visibility { get; } = visibility;
    public BoundSpan Span { get; } = span;
    public BoundAggregate? Owner { get; internal init; }
    public bool IsStatic { get; internal init; }
    public bool IsInitOnly { get; internal init; }
}

public sealed class BoundRoutine(string name, BoundAggregate? owner, IReadOnlyList<BoundVariable> parameters, KernType result,
    MemberVisibility visibility, BoundSpan span)
{
    public bool IsComptime { get; internal init; }
    public string Name { get; } = name;
    public BoundAggregate? Owner { get; } = owner;
    public BoundInterface? Interface { get; internal init; }
    public string? ModuleName { get; internal init; }
    public bool IsExtension { get; internal init; }
    public bool IsConst { get; internal init; }
    public IReadOnlyList<BoundTypeParameter> TypeParameters { get; internal set; } = [];
    public IReadOnlyList<BoundConstParameter> ConstParameters { get; internal set; } = [];
    public bool IsValueGenericTemplate => ConstParameters.Count > 0;
    public MethodDispatch Dispatch { get; internal init; }
    public DeclarationModifiers Modifiers { get; internal init; }
    public bool IsStatic => Owner is null || Modifiers.HasFlag(DeclarationModifiers.Static);
    public bool IsAbstract => Modifiers.HasFlag(DeclarationModifiers.Abstract);
    public bool IsTypeInitializer => Name == ".cctor";
    public bool IsOperator { get; internal init; }
    public bool IsAutoAccessor { get; internal init; }
    public BoundPInvoke? PInvoke { get; internal set; }
    public KernType? ExplicitInterface { get; internal init; }
    public BoundRoutine? ExplicitKernMethod { get; internal set; }
    public MethodInfo? ExplicitClrMethod { get; internal set; }
    internal bool ImplementsInterfaceMethod { get; set; }
    internal MethodInfo? OverridesClrMethod { get; set; }
    internal bool ImplementsClrInterfaceMethod { get; set; }
    internal ConstructorInfo? BaseClrConstructor { get; set; }
    internal BoundRoutine? BaseConstructor { get; set; }
    public IReadOnlyList<BoundVariable> Parameters { get; } = parameters;
    public KernType Result { get; internal set; } = result;
    public MemberVisibility Visibility { get; } = visibility;
    public BoundSpan Span { get; } = span;
    public bool IsConstructor => Name == ".ctor";
    public IReadOnlyList<BoundVariable> Locals { get; internal set; } = [];
    public IReadOnlyList<BoundExpression> BaseArguments { get; internal set; } = [];
    public IReadOnlyList<BoundStatement> Body { get; internal set; } = [];
}

public sealed record BoundVariable(string Name, KernType Type, int Ordinal, bool IsParameter, BoundSpan Span)
{
    public bool IsReadOnlyBinding { get; init; }
    public ParameterModifier ParameterModifier { get; init; }
    public BoundExpression? DefaultValue { get; init; }
}

[Flags]
internal enum FlowExit { None = 0, Next = 1, Break = 2 }

public abstract record BoundStatement(BoundSpan Span)
{
    internal virtual FlowExit Exits => FlowExit.Next;
    internal bool FallsThrough => (Exits & FlowExit.Next) != 0;
}
public sealed record BoundDeclaration(BoundVariable Variable, BoundExpression Value, BoundSpan Span) : BoundStatement(Span);
public sealed record BoundAssignment(BoundPlace Target, BoundExpression Value, BoundSpan Span) : BoundStatement(Span);
public sealed record BoundExpressionStatement(BoundExpression Expression, BoundSpan Span) : BoundStatement(Span)
{
    internal override FlowExit Exits => Expression is BoundTry guarded ? guarded.Exits : FlowExit.Next;
}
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
            if (!field.Receiver.Type.IsValueType)
                return true;
            expression = field.Receiver;
        }
        while (expression is BoundClrFieldPlace clrField)
        {
            if (clrField.Receiver is null)
                return true;
            if (!clrField.Receiver.Type.IsValueType)
                return true;
            expression = clrField.Receiver;
        }
        return expression is BoundSelf or BoundIndex or BoundMultiIndex or BoundDeref or BoundVariablePlace { Variable.IsParameter: false }
            or BoundVariablePlace { Variable.Type.IsByRef: true };
    }
}
public sealed record BoundVariablePlace(BoundVariable Variable, BoundSpan Span) : BoundPlace(Variable.Type, Span);
public sealed record BoundDeref(BoundExpression Reference, BoundSpan Span) : BoundPlace(Reference.Type.WithoutByRef, Span);
public sealed record BoundRef(BoundPlace Place, BoundSpan Span, KernType? ReferenceType = null) : BoundExpression(ReferenceType ?? Place.Type.AsByRef, Span);
public sealed record BoundFieldPlace(BoundExpression Receiver, BoundField Field, BoundSpan Span, KernType? EffectiveType = null)
    : BoundPlace(EffectiveType ?? Field.Type, Span);
public sealed record BoundStaticFieldPlace(BoundField Field, KernType DeclaringType, KernType ValueType, BoundSpan Span)
    : BoundPlace(ValueType, Span);
public sealed record BoundClrFieldPlace(FieldInfo Field, Type ReceiverType, BoundExpression? Receiver, KernType Type, BoundSpan Span)
    : BoundPlace(Type, Span);
public sealed record BoundIndex(BoundExpression Receiver, BoundExpression Index, BoundSpan Span, KernType? EffectiveType = null)
    : BoundPlace(EffectiveType ?? Receiver.Type.ElementType, Span);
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
public sealed record BoundDecimal(decimal Value, BoundSpan Span) : BoundExpression(new KernType(default, clrType: typeof(decimal)), Span);
public sealed record BoundBitwiseNot(BoundExpression Operand, BoundSpan Span) : BoundExpression(Operand.Type, Span);
public sealed record BoundNegation(BoundExpression Operand, BoundSpan Span) : BoundExpression(Operand.Type, Span);
public sealed record BoundLogicalNot(BoundExpression Operand, BoundSpan Span) : BoundExpression(KernType.Boolean, Span);
public enum BoundBinaryOperator
{
    Add, Subtract, Multiply, Divide, Remainder,
    Equal, NotEqual, Less, LessOrEqual, Greater, GreaterOrEqual,
    LogicalAnd, LogicalOr,
    BitwiseAnd, BitwiseOr, BitwiseXor, ShiftLeft, ShiftRight,
}
public sealed record BoundBinary(BoundExpression Left, BoundBinaryOperator Operator, BoundExpression Right, KernType Type,
    BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundFieldInit(BoundField Field, BoundExpression Value, BoundSpan Span);
public sealed record BoundStructLiteral(KernType Type, BoundAggregate Aggregate, IReadOnlyList<BoundFieldInit> Fields, BoundSpan Span)
    : BoundExpression(Type, Span);
public sealed record BoundNew(BoundAggregate Aggregate, IReadOnlyList<BoundExpression> Arguments, BoundSpan Span,
    KernType? ConstructedType = null, BoundRoutine? Constructor = null)
    : BoundExpression(ConstructedType ?? new KernType(default, Aggregate), Span);
public sealed record BoundNewClr(ConstructorInfo? Constructor, Type TargetType, IReadOnlyList<BoundExpression> Arguments,
    KernType Type, BoundSpan Span) : BoundExpression(Type, Span);
public sealed record BoundCall(BoundRoutine Method, BoundExpression? Receiver, IReadOnlyList<BoundExpression> Arguments, BoundSpan Span,
    KernType? ResultType = null, IReadOnlyList<KernType>? TypeArguments = null)
    : BoundExpression(ResultType ?? Method.Result, Span)
{
    public KernType? StaticOwnerType { get; init; }
}
public sealed record BoundDelegateCreate(BoundRoutine? Routine, MethodInfo? ClrMethod, BoundExpression? Receiver,
    KernType DelegateType, BoundSpan Span, IReadOnlyList<KernType>? TypeArguments = null)
    : BoundExpression(DelegateType, Span)
{
    public KernType? StaticOwnerType { get; init; }
}
public sealed record BoundDelegateInvoke(BoundExpression Target, IReadOnlyList<BoundExpression> Arguments,
    KernType ReturnType, BoundSpan Span) : BoundExpression(ReturnType, Span);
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
    IReadOnlyList<BoundExpression> Arguments, KernType Type, BoundSpan Span, bool IsNonVirtual = false,
    IReadOnlyList<KernType>? TypeArguments = null) : BoundExpression(Type, Span);

public sealed record BoundSequence(IReadOnlyList<BoundDeclaration> Locals, BoundExpression Value, BoundSpan Span)
    : BoundExpression(Value.Type, Span);
public sealed record BoundMultiIndex(BoundExpression Receiver, IReadOnlyList<BoundExpression> Indices, BoundSpan Span)
    : BoundPlace(Receiver.Type.ElementType, Span);
public sealed record BoundNewRectangularArray(KernType Type, IReadOnlyList<BoundExpression> Lengths, BoundSpan Span)
    : BoundExpression(Type, Span);
public sealed record BoundThrow(BoundExpression? Exception, BoundSpan Span) : BoundStatement(Span)
{
    internal override FlowExit Exits => FlowExit.None;
}
public sealed record BoundValueBlock(BoundBlock Block, BoundExpression? Value);
public sealed record BoundCatch(KernType Type, BoundVariable? Variable, BoundExpression? Filter, BoundValueBlock Body);
public sealed record BoundTry(BoundValueBlock Body, IReadOnlyList<BoundCatch> Catches, BoundBlock? Finally, KernType Type, BoundSpan Span)
    : BoundExpression(Type, Span)
{
    internal FlowExit Exits => Finally is { FallsThrough: false } cleanup ? cleanup.Exits :
        Catches.Aggregate(Body.Block.Exits, (exits, handler) => exits | handler.Body.Block.Exits);
}
public sealed record BoundTypeTest(BoundExpression Value, KernType Target, BoundVariable? Variable, BoundSpan Span)
    : BoundExpression(KernType.Boolean, Span);
public sealed record BoundMatchArm(BoundExpression Test, BoundExpression? Guard, BoundExpression Value);
public sealed record BoundMatch(BoundDeclaration Subject, IReadOnlyList<BoundMatchArm> Arms, KernType Type, BoundSpan Span)
    : BoundExpression(Type, Span);

public sealed record BoundArrayLiteral(KernType Type, IReadOnlyList<BoundExpression> Elements, BoundSpan Span)
    : BoundExpression(Type, Span);
public sealed record BoundLambda(BoundRoutine Routine, KernType Delegate, IReadOnlyList<BoundVariable> Captures, BoundSpan Span)
    : BoundExpression(Delegate, Span);

public sealed record BoundProperty(string Name, BoundAggregate Owner, KernType Type, MemberVisibility Visibility,
    IReadOnlyList<BoundVariable> Parameters, BoundRoutine? Getter, BoundRoutine? Setter, BoundSpan Span)
{
    public bool IsStatic => (Getter ?? Setter)!.IsStatic;
}
public sealed record BoundPropertyPlace(BoundProperty Property, BoundRoutine Accessor, BoundExpression? Receiver,
    IReadOnlyList<BoundExpression> Indices, KernType Type, BoundSpan Span) : BoundPlace(Type, Span);
public sealed record BoundAttributeNamedValue(MemberInfo Member, BoundExpression Value);
public sealed record BoundAttributeApplication(object Symbol, AttributeTargets Target, ConstructorInfo Constructor,
    IReadOnlyList<BoundExpression> Positional, IReadOnlyList<BoundAttributeNamedValue> Named, BoundSpan Span);
public sealed record BoundPInvoke(string Library, string EntryPoint, BoundAttributeApplication Attribute);
