using System.Reflection;
using System.Reflection.Metadata;

namespace Kern.Compiler;

public sealed partial class KernBinder
{
    private static (decimal Min, decimal Max) IntegerBounds(PrimitiveTypeCode type) => type switch
    {
        PrimitiveTypeCode.SByte => (sbyte.MinValue, sbyte.MaxValue),
        PrimitiveTypeCode.Byte => (byte.MinValue, byte.MaxValue),
        PrimitiveTypeCode.Int16 => (short.MinValue, short.MaxValue),
        PrimitiveTypeCode.UInt16 => (ushort.MinValue, ushort.MaxValue),
        PrimitiveTypeCode.Int32 => (int.MinValue, int.MaxValue),
        PrimitiveTypeCode.UInt32 => (uint.MinValue, uint.MaxValue),
        PrimitiveTypeCode.Int64 => (long.MinValue, long.MaxValue),
        PrimitiveTypeCode.UInt64 => (ulong.MinValue, ulong.MaxValue),
        _ => throw new InvalidOperationException("Expected an integer type."),
    };

    private static IReadOnlyList<StatementSyntax> FieldInitializers(AggregateSyntax declaration, bool isStatic)
    {
        var assignments = new List<StatementSyntax>();
        foreach (var field in declaration.Fields)
        {
            if (field.Initializer is not { } value || field.Modifiers.HasFlag(DeclarationModifiers.Static) != isStatic)
                continue;
            var receiver = declaration.Name;
            if (!isStatic)
            {
                receiver.Text = "self";
                receiver.Kind = TokenKind.Keyword;
            }
            var target = isStatic && declaration.TypeParameters is { Count: > 0 } parameters
                ? (ExpressionSyntax)new FieldAccessSyntax(new GenericNameSyntax(new QualifiedName(receiver, []),
                    parameters.Select(parameter => new TypeSyntax(new QualifiedName(parameter, []), 0)).ToArray()), field.Name)
                : new NameSyntax(new QualifiedName(receiver, [field.Name]));
            assignments.Add(new AssignmentSyntax(target, value));
        }
        return assignments;
    }

    private BoundExpression BindFieldAccess(FieldAccessSyntax field, RoutineScope scope, int depth, bool write = false,
        string? eventOperation = null)
    {
        if (field.Receiver is GenericNameSyntax generic &&
            TryResolveKernType(generic.Name, generic.TypeArguments, scope.File) is { Aggregate: { } owner } type)
        {
            if (FindProperty(owner, field.Field.Text, isStatic: true) is { } property)
                return BindKernProperty(property, null, [], field.Field, write, scope.Routine.Owner);
            if (aggregateScopes[owner].Fields.TryGetValue(field.Field.Text, out var symbol) && symbol.IsStatic)
            {
                CheckAccess(field.Field, "Field", symbol.Visibility, owner, scope.Routine.Owner, scope.Routine.Owner);
                var valueType = symbol.Type.Substitute(BuildTypeMap(owner.TypeParameters, type.GenericArguments));
                return new BoundStaticFieldPlace(symbol, type, valueType, BoundSpan.From(field.Field));
            }
            throw Error(field.Field, $"Type '{type}' has no static field '{field.Field.Text}'.");
        }
        return BindMember(BindExpression(field.Receiver, scope, depth + 1), field.Field, scope.Routine.Owner, scope.File, write, eventOperation);
    }

    private static string OperatorName(Token token, int arity) => (token.Text, arity) switch
    {
        ("+", 1) => "op_UnaryPlus", ("-", 1) => "op_UnaryNegation",
        ("!", 1) => "op_LogicalNot", ("~", 1) => "op_OnesComplement",
        ("+", 2) => "op_Addition", ("-", 2) => "op_Subtraction", ("*", 2) => "op_Multiply",
        ("/", 2) => "op_Division", ("%", 2) => "op_Modulus",
        ("==", 2) => "op_Equality", ("!=", 2) => "op_Inequality",
        ("<", 2) => "op_LessThan", ("<=", 2) => "op_LessThanOrEqual", (">", 2) => "op_GreaterThan", (">=", 2) => "op_GreaterThanOrEqual",
        ("&", 2) => "op_BitwiseAnd", ("|", 2) => "op_BitwiseOr", ("^", 2) => "op_ExclusiveOr",
        ("<<", 2) => "op_LeftShift", (">>", 2) => "op_RightShift",
        _ => throw Error(token, $"Operator '{token.Text}' cannot be declared with {arity} operands."),
    };

    private BoundExpression? TryBindDeclaredOperator(Token token, params BoundExpression[] operands)
    {
        if (operands.All(operand => operand.Type.Aggregate is null))
            return null;
        var name = OperatorName(token, operands.Length);
        var matches = operands.Select(operand => operand.Type.Aggregate).OfType<BoundAggregate>().Distinct()
            .SelectMany(type => type.Methods).Where(routine => routine.IsOperator && routine.Name == name &&
                routine.Parameters.Select(parameter => parameter.Type).SequenceEqual(operands.Select(operand => operand.Type))).ToArray();
        if (matches.Length > 1)
            throw Error(token, $"Ambiguous operator '{token.Text}'.");
        return matches.Length == 1 ? new BoundCall(matches[0], null, operands, BoundSpan.From(token)) : null;
    }
}
