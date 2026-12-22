using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Reflection.Metadata;

namespace Kern.Compiler;

public sealed partial class KernBinder
{
    private readonly record struct NumericParts(string Digits, int Radix, string Suffix, bool IsFloating);

    private static NumericParts ReadNumericParts(string text)
    {
        text = text.Replace("_", "", StringComparison.Ordinal);
        var radix = text.Length > 1 && text[0] == '0' ? char.ToLowerInvariant(text[1]) switch
        {
            'x' => 16, 'b' => 2, 'o' => 8, _ => 10,
        } : 10;
        var suffix = text.EndsWith("i64", StringComparison.Ordinal) ? "i64" :
            text.EndsWith('u') || (radix == 10 && text[^1] is 'f' or 'd' or 'm') ? text[^1..] : "";
        var digits = text[(radix == 10 ? 0 : 2)..(text.Length - suffix.Length)];
        var floating = radix == 10 && (suffix is "f" or "d" or "m" || digits.IndexOfAny(['.', 'e', 'E']) >= 0);
        return new NumericParts(digits, radix, suffix, floating);
    }

    private static bool TryReadMagnitude(NumericParts parts, out ulong value)
    {
        value = 0;
        if (parts.IsFloating)
            return false;
        if (parts.Radix == 10)
            return ulong.TryParse(parts.Digits, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        foreach (var digit in parts.Digits)
        {
            var n = char.IsAsciiDigit(digit) ? digit - '0' : char.ToLowerInvariant(digit) - 'a' + 10;
            if (n < 0 || n >= parts.Radix || value > (ulong.MaxValue - (ulong)n) / (ulong)parts.Radix)
                return false;
            value = value * (ulong)parts.Radix + (ulong)n;
        }
        return true;
    }

    private static BoundExpression FoldConstant(BoundExpression expression, Token site)
    {
        if (expression is BoundNegation negation)
        {
            return FoldConstant(negation.Operand, site) switch
            {
                BoundInteger number => MakeIntegerConstant(-IntegerConstant(number), number, site),
                BoundReal real => real with { Value = -real.Value },
                _ => expression,
            };
        }
        if (expression is BoundBinary { Type.IsInteger: true } binary &&
            FoldConstant(binary.Left, site) is BoundInteger left && FoldConstant(binary.Right, site) is BoundInteger right)
        {
            var a = IntegerConstant(left);
            var b = IntegerConstant(right);
            try
            {
                var value = binary.Operator switch
                {
                    BoundBinaryOperator.Add => a + b,
                    BoundBinaryOperator.Subtract => a - b,
                    BoundBinaryOperator.Multiply => a * b,
                    BoundBinaryOperator.Divide => a / b,
                    BoundBinaryOperator.Remainder => a % b,
                    BoundBinaryOperator.BitwiseAnd => a & b,
                    BoundBinaryOperator.BitwiseOr => a | b,
                    BoundBinaryOperator.BitwiseXor => a ^ b,
                    _ => (BigInteger?)null,
                };
                if (value is { } integer)
                    return MakeIntegerConstant(integer, left, site);
            }
            catch (DivideByZeroException)
            {
                throw Error(site, "Constant expression divides by zero.");
            }
        }
        return FoldPatternConstant(expression);
    }

    private static BigInteger IntegerConstant(BoundInteger number) => number.Type.IsUnsignedInteger
        ? new BigInteger(unchecked((ulong)number.Value)) : new BigInteger(number.Value);

    private static BoundInteger MakeIntegerConstant(BigInteger value, BoundInteger original, Token site)
    {
        var (min, max) = IntegerBounds(original.Type.Primitive);
        if (value < new BigInteger(min) || value > new BigInteger(max))
            throw Error(site, $"Constant expression is out of range for {original.Type}.");
        return original with { Value = original.Type.IsUnsignedInteger ? unchecked((long)(ulong)value) : (long)value };
    }

    private static bool IsDecimal(KernType type) => !type.IsNullable && type.ClrType?.FullName == "System.Decimal";

    private BoundExpression BindDecimalOperator(string name, Token site, params BoundExpression[] operands)
    {
        var type = ClrReceiverType(operands[0].Type, site);
        var (method, result, converted, _) = BindClrMethodOverload(type, name, operands,
            operands.Select(operand => operand.Type).ToArray(), site, instance: false, owner: null);
        return new BoundClrCall(method, type, null, converted, result, BoundSpan.From(site));
    }

    private static BoundVariable NewTemporary(RoutineScope scope, KernType type, BoundSpan span)
    {
        var symbol = new BoundVariable($"<temp{scope.Locals.Count}>", type, scope.Locals.Count, false, span);
        scope.Locals.Add(symbol);
        return symbol;
    }

    private sealed record ClrEventPlace(MethodInfo Accessor, Type ReceiverType, BoundExpression? Receiver, KernType Type, BoundSpan Span)
        : BoundExpression(Type, Span);

    private BoundExpression? TryBindEvent(Type ownerType, BoundExpression? receiver, Token name, string operation, BoundAggregate? scopeOwner)
    {
        var flags = BindingFlags.Public | BindingFlags.NonPublic |
            (receiver is null ? BindingFlags.Static | BindingFlags.FlattenHierarchy : BindingFlags.Instance);
        if (ownerType.GetEvent(name.Text, flags) is not { } @event)
            return null;
        var accessor = operation == "+=" ? @event.GetAddMethod(true) : @event.GetRemoveMethod(true);
        if (accessor is null || !IsClrMemberAccessible(accessor, ownerType, scopeOwner))
            throw Error(name, $"Event '{name.Text}' has no accessible accessor for '{operation}'.");
        if (receiver is { Type.IsConst: true })
            throw Error(name, $"Cannot modify an event on const receiver '{receiver.Type}'.");
        var map = receiver is { Type.IsGenericInstance: true }
            ? BuildClrGenericMap(receiver.Type.ClrType!, receiver.Type.GenericArguments) : null;
        if (@event.EventHandlerType is not { } delegateType ||
            !TryImportClrTypeWithMap(delegateType, false, false, map, out var type, out _))
            throw Error(name, "The CLR event delegate type is unsupported.");
        return new ClrEventPlace(accessor, ownerType, receiver, type, BoundSpan.From(name));
    }

    private BoundStatement BindCompoundAssignment(BoundPlace place, Token op, ExpressionSyntax rightSyntax, RoutineScope scope)
    {
        if (place.Type.IsConst)
            throw Error(op, "Compound assignment requires a readable, writable place.");
        var span = BoundSpan.From(op);
        var binary = op;
        binary.Text = binary.Text[..^1];
        var rightType = binary.Text is "<<" or ">>" ? new KernType(PrimitiveTypeCode.Int32) : place.Type;
        var right = BindExpression(rightSyntax, scope, expectedType: rightType);
        if (place is ClrSetter setter)
            return BindCompoundProperty(setter, binary, right, scope);
        if (place is BoundPropertyPlace property)
        {
            var getter = property.Property.Getter ?? throw Error(op, "Compound assignment requires a property getter.");
            var storage = new List<BoundStatement>();
            var receiver = SaveOperand(property.Receiver, scope, storage);
            var indices = property.Indices.Select(index => SaveOperand(index, scope, storage)!).ToArray();
            var read = new BoundCall(getter, receiver, indices, span, property.Type);
            var write = new BoundCall(property.Accessor, receiver, indices.Append(BindBinaryOperands(binary, read, right)).ToArray(), span);
            storage.Add(new BoundExpressionStatement(write, span));
            return new BoundBlock(storage, span);
        }
        if (place is BoundVariablePlace)
            return new BoundAssignment(place, BindBinaryOperands(binary, place, right), span);

        var address = new BoundRef(place, span);
        var temp = NewTemporary(scope, address.Type, span);
        var target = new BoundDeref(new BoundVariablePlace(temp, span), span);
        return new BoundBlock([
            new BoundDeclaration(temp, address, span),
            new BoundAssignment(target, BindBinaryOperands(binary, target, right), span),
        ], span);
    }

    private BoundStatement BindCompoundProperty(ClrSetter setter, Token op, BoundExpression right, RoutineScope scope)
    {
        var getter = setter.Getter ?? throw Error(op, "Compound assignment requires an accessible getter.");
        var span = BoundSpan.From(op);
        var statements = new List<BoundStatement>();
        var receiver = SaveOperand(setter.Receiver, scope, statements);
        var index = SaveOperand(setter.Index, scope, statements);
        var read = new BoundClrCall(getter, setter.ReceiverType, receiver, index is null ? [] : [index], setter.Type, span);
        var value = BindBinaryOperands(op, read, right);
        var write = new BoundClrCall(setter.Method, setter.ReceiverType, receiver, index is null ? [value] : [index, value], KernType.Void, span);
        statements.Add(new BoundExpressionStatement(write, span));
        return new BoundBlock(statements, span);
    }

    private static BoundExpression? SaveOperand(BoundExpression? expression, RoutineScope scope, List<BoundStatement> statements)
    {
        if (expression is null)
            return null;
        var span = expression.Span;
        var address = expression is BoundPlace place && expression.Type.IsValueType ? new BoundRef(place, span) : null;
        var value = (BoundExpression?)address ?? expression;
        var temporary = NewTemporary(scope, value.Type, span);
        statements.Add(new BoundDeclaration(temporary, value, span));
        var local = new BoundVariablePlace(temporary, span);
        return address is null ? local : new BoundDeref(local, span);
    }
}
