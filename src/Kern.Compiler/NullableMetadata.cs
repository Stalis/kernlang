using System.Reflection;

namespace Kern.Compiler;

internal static class NullableMetadata
{
    private const string NullableAttributeName = "System.Runtime.CompilerServices.NullableAttribute";
    private const string NullableContextAttributeName = "System.Runtime.CompilerServices.NullableContextAttribute";

    // NullableState values match ECMA/Roslyn convention: 0 = oblivious, 1 = not-null, 2 = nullable.
    // Policy: oblivious (unannotated) CLR references are treated as nullable for safety.
    public static bool IsParameterNullable(ParameterInfo parameter) =>
        IsMemberNullable(parameter.ParameterType, parameter.CustomAttributes, parameter.Member);

    public static bool IsReturnNullable(MethodInfo method) =>
        IsMemberNullable(method.ReturnType, method.ReturnParameter.CustomAttributes, method);

    public static bool IsFieldNullable(FieldInfo field) =>
        IsMemberNullable(field.FieldType, field.CustomAttributes, field);

    public static bool IsPropertyNullable(PropertyInfo property) =>
        IsMemberNullable(property.PropertyType, property.CustomAttributes, property);

    public static bool IsArrayElementNullable(ParameterInfo parameter) =>
        IsArrayElementNullable(parameter.ParameterType, parameter.CustomAttributes, parameter.Member);

    public static bool IsArrayElementNullable(MethodInfo method) =>
        IsArrayElementNullable(method.ReturnType, method.ReturnParameter.CustomAttributes, method);

    public static bool IsArrayElementNullable(FieldInfo field) =>
        IsArrayElementNullable(field.FieldType, field.CustomAttributes, field);

    public static bool IsArrayElementNullable(PropertyInfo property) =>
        IsArrayElementNullable(property.PropertyType, property.CustomAttributes, property);

    internal static KernType ApplyArrayLayers(KernType type, ParameterInfo parameter) =>
        ApplyArrayLayers(type, parameter.ParameterType, parameter.CustomAttributes, parameter.Member);

    internal static KernType ApplyArrayLayers(KernType type, FieldInfo field) =>
        ApplyArrayLayers(type, field.FieldType, field.CustomAttributes, field);

    internal static KernType ApplyArrayLayers(KernType type, PropertyInfo property) =>
        ApplyArrayLayers(type, property.PropertyType, property.CustomAttributes, property);

    private static KernType ApplyArrayLayers(KernType type, Type runtimeType,
        IEnumerable<CustomAttributeData> attributes, MemberInfo context)
    {
        if (type.ArrayDepth == 0)
            return type;
        if (runtimeType.IsByRef)
            runtimeType = runtimeType.GetElementType()!;
        var dimensions = new List<ArrayLayerSyntax>();
        var index = 0;
        while (runtimeType.IsArray)
        {
            dimensions.Add(new ArrayLayerSyntax(runtimeType.GetArrayRank(), ReadFlag(attributes, context, index++) != 1));
            runtimeType = runtimeType.GetElementType()!;
        }
        if (dimensions.Count != type.ArrayDepth)
            return type;
        dimensions.Reverse();
        var result = type.LeafType.WithArrayLayers(dimensions);
        return type.IsByRef ? result.AsByRef : result;
    }

    public static bool IsNullableValueType(Type type) =>
        type.IsValueType && type.IsGenericType && type.GetGenericTypeDefinition().FullName == "System.Nullable`1";

    private static bool IsMemberNullable(Type type, IEnumerable<CustomAttributeData> attributes, MemberInfo contextMember)
    {
        if (IsNullableValueType(type))
            return true;
        if (type.IsValueType)
            return false;
        return ReadFlag(attributes, contextMember, index: 0) != 1;
    }

    private static bool IsArrayElementNullable(Type type, IEnumerable<CustomAttributeData> attributes, MemberInfo contextMember)
    {
        var depth = 0;
        var element = type;
        while (element.IsArray && element.GetElementType() is { } inner)
        {
            depth++;
            element = inner;
        }
        if (depth == 0)
            return false;
        if (IsNullableValueType(element))
            return true;
        if (element.IsValueType)
            return false;
        return ReadFlag(attributes, contextMember, index: depth) != 1;
    }

    private static byte ReadFlag(IEnumerable<CustomAttributeData> attributes, MemberInfo contextMember, int index)
    {
        var nullable = FindAttribute(attributes, NullableAttributeName);
        if (nullable is not null && nullable.ConstructorArguments.Count == 1)
        {
            var arg = nullable.ConstructorArguments[0];
            if (arg.Value is byte single)
                return single;
            if (arg.Value is IReadOnlyCollection<CustomAttributeTypedArgument> array)
            {
                if (index < array.Count && array.ElementAt(index).Value is byte entry)
                    return entry;
                if (array.Count > 0 && array.ElementAt(0).Value is byte first)
                    return first;
            }
        }

        if (FindContextFlag(contextMember) is { } contextFlag)
            return contextFlag;
        return 0;
    }

    private static byte? FindContextFlag(MemberInfo? member)
    {
        if (member is null)
            return null;
        for (var current = member; current is not null; current = current.DeclaringType)
        {
            if (FindContextAttribute(current.CustomAttributes) is { } flag)
                return flag;
        }
        try
        {
            var module = member.Module;
            if (FindContextAttribute(module.CustomAttributes) is { } moduleFlag)
                return moduleFlag;
            if (FindContextAttribute(module.Assembly.CustomAttributes) is { } assemblyFlag)
                return assemblyFlag;
        }
        catch (FileNotFoundException) { }
        catch (FileLoadException) { }
        catch (TypeLoadException) { }
        catch (NotSupportedException) { }
        return null;
    }

    private static byte? FindContextAttribute(IEnumerable<CustomAttributeData> attributes)
    {
        var attr = FindAttribute(attributes, NullableContextAttributeName);
        if (attr is not null && attr.ConstructorArguments.Count == 1 && attr.ConstructorArguments[0].Value is byte flag)
            return flag;
        return null;
    }

    private static CustomAttributeData? FindAttribute(IEnumerable<CustomAttributeData> attributes, string fullName)
    {
        try
        {
            foreach (var attr in attributes)
            {
                if (attr.AttributeType.FullName == fullName)
                    return attr;
            }
        }
        catch (FileNotFoundException) { }
        catch (FileLoadException) { }
        catch (TypeLoadException) { }
        return null;
    }
}
