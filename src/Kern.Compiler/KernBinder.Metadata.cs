using System.Reflection;

namespace Kern.Compiler;

public sealed partial class KernBinder
{
    private readonly List<BoundAttributeApplication> boundAttributes = [];

    private BoundProperty BindPropertyDeclaration(PropertySyntax syntax, BoundAggregate owner, AggregateScope scope, FileContext file)
    {
        var span = BoundSpan.From(syntax.Name);
        if (scope.Fields.ContainsKey(syntax.Name.Text))
            throw Error(syntax.Name, $"A field named '{syntax.Name.Text}' already exists.");
        var type = ResolveType(syntax.Type, file);
        var isStatic = syntax.Modifiers.HasFlag(DeclarationModifiers.Static);
        if (isStatic && syntax.IndexParameters.Count > 0)
            throw Error(syntax.Name, "An indexer cannot be static.");
        var parameters = BindParameters(syntax.IndexParameters, isStatic ? 0 : 1, file);
        BoundRoutine? getter = null;
        BoundRoutine? setter = null;
        foreach (var accessor in syntax.Accessors)
        {
            var visibility = accessor.Visibility ?? syntax.Visibility;
            if (accessor.Visibility is not null && !IsNarrowerVisibility(visibility, syntax.Visibility))
                throw Error(accessor.Keyword, "Accessor visibility must be narrower than property visibility.");
            if (accessor.Body is null && syntax.IndexParameters.Count > 0)
                throw Error(accessor.Keyword, "An indexer requires accessor bodies.");
            var name = syntax.IndexParameters.Count > 0 ? "Item" : syntax.Name.Text;
            if (accessor.Keyword.Text == "get")
                getter = new BoundRoutine($"get_{name}", owner, parameters, type, visibility, BoundSpan.From(accessor.Keyword))
                { Modifiers = syntax.Modifiers, IsAutoAccessor = accessor.Body is null };
            else
            {
                var value = new BoundVariable("value", type, parameters.Count() + (isStatic ? 0 : 1), true, span);
                setter = new BoundRoutine($"set_{name}", owner, parameters.Append(value).ToArray(), KernType.Void, visibility,
                    BoundSpan.From(accessor.Keyword)) { Modifiers = syntax.Modifiers, IsAutoAccessor = accessor.Body is null };
            }
        }
        if (syntax.Accessors.Count(accessor => accessor.Visibility is not null) > 1)
            throw Error(syntax.Name, "Only one accessor may narrow property visibility.");
        return new BoundProperty(syntax.Name.Text, owner, type, syntax.Visibility, parameters, getter, setter, span);
    }

    private static bool IsNarrowerVisibility(MemberVisibility accessor, MemberVisibility property) =>
        accessor != property && (property == MemberVisibility.Public ||
            accessor == MemberVisibility.Private && property != MemberVisibility.Private);

    private void BindPropertyBodies(PropertySyntax syntax, BoundProperty property, FileContext file)
    {
        foreach (var accessor in syntax.Accessors)
            if (accessor.Body is { } body)
                BindBody((accessor.Keyword.Text == "get" ? property.Getter : property.Setter)!, body.Statements, file);
    }

    private static BoundProperty? FindProperty(BoundAggregate owner, string name, bool isStatic)
    {
        for (var type = owner; type is not null; type = type.BaseClass)
            if (type.Properties.FirstOrDefault(property => property.Name == name && property.IsStatic == isStatic) is { } property)
                return property;
        return null;
    }

    private BoundExpression BindKernProperty(BoundProperty property, BoundExpression? receiver, IReadOnlyList<BoundExpression> indices,
        Token site, bool write, BoundAggregate? owner)
    {
        var accessor = (write ? property.Setter : property.Getter) ??
            throw Error(site, $"Property '{property.Name}' is {(write ? "read-only" : "write-only")}.");
        CheckAccess(site, "Property", accessor.Visibility, property.Owner, receiver?.Type.Aggregate ?? owner, owner);
        if (receiver is { Type.IsConst: true } && (write || !accessor.IsConst))
            throw Error(site, $"Cannot access non-const accessor for '{property.Name}' on a const receiver.");
        var map = receiver is { Type.IsGenericInstance: true }
            ? BuildTypeMap(property.Owner.TypeParameters, receiver.Type.GenericArguments) : EmptyTypeMap;
        var args = indices.Select((value, i) => RequireType(site, property.Parameters[i].Type.Substitute(map), value, "Indexer argument")).ToArray();
        var type = property.Type.Substitute(map);
        var span = BoundSpan.From(site);
        return write ? new BoundPropertyPlace(property, accessor, receiver, args, type, span)
            : new BoundCall(accessor, receiver, args, span, type);
    }

    private void BindTypeAttributes(AggregateSyntax syntax, BoundAggregate owner, FileContext file)
    {
        using var typeParameters = PushTypeParameters(owner.TypeParameters);
        BindAttributes(syntax.Attributes, owner, owner.IsStruct ? AttributeTargets.Struct : AttributeTargets.Class, file);
        for (var i = 0; i < syntax.Fields.Count; i++)
            BindAttributes(syntax.Fields[i].Attributes, owner.Fields[i], AttributeTargets.Field, file);
        for (var i = 0; i < syntax.Methods.Count; i++)
        {
            var declaration = syntax.Methods[i];
            using var methodParameters = PushTypeParameters(owner.Methods[i].TypeParameters);
            BindRoutineAttributes(owner.Methods[i], declaration.Attributes, declaration.ReturnAttributes, declaration.Parameters, file);
        }
        if (syntax.Constructors is { } constructors)
            for (var i = 0; i < constructors.Count; i++)
                BindRoutineAttributes(owner.Constructors[i], constructors[i].Attributes, [], constructors[i].Parameters, file);
        if (syntax.StaticConstructor is { } initializer)
            BindRoutineAttributes(owner.Methods.Single(method => method.IsTypeInitializer), initializer.Attributes, [], [], file);
        for (var i = 0; i < syntax.Properties.Count; i++)
            BindAttributes(syntax.Properties[i].Attributes, owner.Properties[i], AttributeTargets.Property, file);
    }

    private void BindRoutineAttributes(BoundRoutine routine, IReadOnlyList<AttributeSyntax> syntax, IReadOnlyList<AttributeSyntax> returns,
        IReadOnlyList<ParameterSyntax> parameters, FileContext file)
    {
        var attributes = BindAttributes(syntax, routine, routine.IsConstructor || routine.IsTypeInitializer
            ? AttributeTargets.Constructor : AttributeTargets.Method, file);
        if (routine.Result.IsVoid && returns.Count > 0)
            throw Error(returns[0].At, "A void routine cannot have a return attribute.");
        BindAttributes(returns, routine, AttributeTargets.ReturnValue, file);
        var offset = routine.IsExtension ? 1 : 0;
        for (var i = 0; i < parameters.Count; i++)
            BindAttributes(parameters[i].Attributes, routine.Parameters[i + offset], AttributeTargets.Parameter, file);
        var import = attributes.SingleOrDefault(attribute => attribute.Constructor.DeclaringType?.FullName ==
            "System.Runtime.InteropServices.DllImportAttribute");
        var isExtern = routine.Modifiers.HasFlag(DeclarationModifiers.Extern);
        if (import is null && !isExtern)
            return;
        if (!isExtern || !routine.IsStatic || import?.Positional.FirstOrDefault() is not BoundString { Value.Length: > 0 } library ||
            routine.TypeParameters.Count > 0 || routine.Owner?.TypeParameters.Count > 0)
            throw Error(routine.Span, "DllImport requires a non-generic static extern routine and a non-empty library name.");
        var entry = import.Named.FirstOrDefault(value => value.Member.Name == "EntryPoint")?.Value as BoundString;
        routine.PInvoke = new BoundPInvoke(library.Value, entry?.Value ?? routine.Name, import);
    }

    private IReadOnlyList<BoundAttributeApplication> BindAttributes(IReadOnlyList<AttributeSyntax> attributes, object symbol,
        AttributeTargets target, FileContext file)
    {
        var bound = new List<BoundAttributeApplication>();
        foreach (var syntax in attributes)
        {
            var name = syntax.Name;
            var type = FindClrTypeWithImports(name, file);
            if (type is null)
            {
                var last = name.IsQualified ? name.Suffix[^1] : name.First;
                last.Text += "Attribute";
                var expanded = name.IsQualified
                    ? name with { Suffix = name.Suffix.Take(name.Suffix.Count - 1).Append(last).ToArray() }
                    : new QualifiedName(last, []);
                type = FindClrTypeWithImports(expanded, file);
            }
            var attributeType = FindClrType("System.Attribute", syntax.At)!;
            if (type is null || type.IsAbstract || !IsSameOrDerivedClr(type, attributeType))
                throw Error(syntax.At, $"'{name}' is not a concrete CLR attribute type.");
            var usage = AttributeUsage(type);
            if ((usage.Targets & target) == 0)
                throw Error(syntax.At, $"Attribute '{name}' cannot target {target}.");
            if (!usage.Multiple && bound.Any(previous => KernType.SameClrType(previous.Constructor.DeclaringType, type)))
                throw Error(syntax.At, $"Attribute '{name}' cannot appear more than once.");

            var scope = new RoutineScope(new BoundRoutine("<attribute>", null, [], KernType.Void, MemberVisibility.Private, BoundSpan.From(syntax.At)), file);
            var args = syntax.Arguments.TakeWhile(argument => argument is not ArgumentSyntax { Name: not null }).ToArray();
            var candidates = type.GetConstructors().Where(ctor => ctor.GetParameters().Length == args.Length).ToArray();
            var site = BoundSpan.From(syntax.At);
            var ctor = SelectShapedCandidate(candidates, candidate =>
                ShapeCall(ImportClrCallParameters(candidate, null, syntax.At), args, scope, site, 0), scope, site, name.ToString());
            var positional = ShapeCall(ImportClrCallParameters(ctor, null, syntax.At), args, scope, site, 0).Arguments;
            foreach (var value in positional)
                CheckAttributeValue(value, syntax.At);

            var named = new List<BoundAttributeNamedValue>();
            foreach (var argument in syntax.Arguments.Skip(args.Length))
            {
                if (argument is not ArgumentSyntax { Name: { } key, Value: { } expression, Modifier: ArgumentModifier.None })
                    throw Error(argument.Token, "Expected a named attribute value.");
                if (named.Any(value => value.Member.Name == key.Text))
                    throw Error(key, $"Attribute member '{key.Text}' was already supplied.");
                var field = type.GetField(key.Text, BindingFlags.Public | BindingFlags.Instance);
                var property = type.GetProperty(key.Text, BindingFlags.Public | BindingFlags.Instance);
                MemberInfo member;
                Type rawType;
                if (field is { IsInitOnly: false, IsLiteral: false })
                {
                    member = field;
                    rawType = field.FieldType;
                }
                else if (property is { SetMethod.IsPublic: true } && property.GetIndexParameters().Length == 0)
                {
                    member = property;
                    rawType = property.PropertyType;
                }
                else
                    throw Error(key, $"'{key.Text}' is not a writable attribute member.");
                if (!TryImportClrType(rawType, !rawType.IsValueType, false, out var memberType, out var reason))
                    throw Error(key, $"Unsupported attribute member type: {reason}.");
                var value = RequireType(key, memberType, BindExpression(expression, scope, expectedType: memberType), "Attribute member");
                CheckAttributeValue(value, key);
                named.Add(new BoundAttributeNamedValue(member, value));
            }
            var application = new BoundAttributeApplication(symbol, target, ctor, positional, named, site);
            bound.Add(application);
            boundAttributes.Add(application);
        }
        return bound;
    }

    private static (AttributeTargets Targets, bool Multiple) AttributeUsage(Type attribute)
    {
        for (var type = attribute; type is not null; type = type.BaseType)
        {
            var usage = type.CustomAttributes.FirstOrDefault(value => value.AttributeType.FullName == "System.AttributeUsageAttribute");
            if (usage is not null)
                return ((AttributeTargets)(int)usage.ConstructorArguments[0].Value!,
                    usage.NamedArguments.Any(argument => argument.MemberName == "AllowMultiple" && argument.TypedValue.Value is true));
        }
        return (AttributeTargets.All, false);
    }

    private static void CheckAttributeValue(BoundExpression value, Token site)
    {
        if (value is BoundBox box)
            value = box.Value;
        if (value is BoundArrayLiteral array)
        {
            foreach (var item in array.Elements)
                CheckAttributeValue(item, site);
            return;
        }
        if (value is not (BoundInteger or BoundReal or BoundString or BoundNull or
            BoundNegation { Operand: BoundInteger or BoundReal } or BoundClrFieldPlace { Field.IsLiteral: true }))
            throw Error(site, "Attribute arguments must be CLR constants.");
    }
}
