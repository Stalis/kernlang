using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Text;

namespace Kern.Compiler;

public sealed class KernBinder
{
    private readonly Dictionary<string, ModuleScope> modules = new(StringComparer.Ordinal);
    private readonly Dictionary<BoundAggregate, AggregateScope> aggregateScopes = new();
    private readonly Dictionary<PrimitiveTypeCode, MethodInfo> printMethods = new();
    private readonly IReadOnlyList<Assembly> references;
    private readonly bool targetReferences;
    private readonly List<FileContext> fileContexts = [];
    private readonly Dictionary<string, List<Type>> clrTypeIndex = new(StringComparer.Ordinal);

    private KernBinder(IReadOnlyList<Assembly> references, bool targetReferences = false)
    {
        this.references = references;
        this.targetReferences = targetReferences;
    }

    public static BoundProgram Bind(CompilationUnitSyntax syntax, bool library = false) =>
        BindUnits([syntax], library, null);

    public static BoundProgram BindUnits(IReadOnlyList<CompilationUnitSyntax> units, bool library = false) =>
        BindUnits(units, library, null);

    internal static BoundProgram Bind(CompilationUnitSyntax syntax, bool library, IReadOnlyList<Assembly>? references, bool targetReferences = false) =>
        BindUnits([syntax], library, references, targetReferences);

    internal static BoundProgram BindUnits(IReadOnlyList<CompilationUnitSyntax> units, bool library,
        IReadOnlyList<Assembly>? references, bool targetReferences = false) =>
        new KernBinder(references ?? [], targetReferences).BindProgram(units, library);

    private BoundProgram BindProgram(IReadOnlyList<CompilationUnitSyntax> units, bool library)
    {
        // Phase 1: Register modules and all type shells (supports cross-file & mutual references).
        var allAggregates = new List<(FileContext File, AggregateSyntax Syntax, BoundAggregate Type)>();
        var allEnums = new List<(FileContext File, EnumSyntax Syntax, BoundEnum Type)>();
        var allInterfaces = new List<(FileContext File, InterfaceSyntax Syntax, BoundInterface Type)>();
        var allFunctions = new List<(FileContext File, FunctionSyntax Syntax, BoundRoutine Routine)>();

        foreach (var unit in units)
        {
            var moduleName = unit.Module?.Name.ToString();
            var moduleKey = moduleName ?? "";
            if (!modules.TryGetValue(moduleKey, out var module))
            {
                module = new ModuleScope(moduleName);
                modules.Add(moduleKey, module);
            }

            var imports = new List<ImportEntry>();
            if (unit.Imports is { } unitImports)
            {
                foreach (var import in unitImports)
                {
                    var full = import.Target.ToString();
                    var prefix = import.Alias?.Text ?? (import.Target.IsQualified ? import.Target.Suffix[^1].Text : import.Target.First.Text);
                    imports.Add(new ImportEntry(full, prefix, import.Alias is not null, import.Keyword));
                }
            }

            var file = new FileContext(module, imports);
            fileContexts.Add(file);

            foreach (var declaration in unit.Aggregates)
            {
                var name = declaration.Name;
                var type = new BoundAggregate(name.Text, BoundSpan.From(name), declaration.IsStruct, module.Name);
                if (!module.HasType(name.Text))
                {
                    module.Aggregates.Add(name.Text, type);
                    aggregateScopes.Add(type, new AggregateScope(type));
                    allAggregates.Add((file, declaration, type));
                }
                else
                {
                    throw Error(name, $"Duplicate {(type.IsStruct ? "struct" : "class")} '{name.Text}'.");
                }
            }

            foreach (var declaration in unit.Enums)
            {
                var enumType = BindEnum(declaration, module);
                allEnums.Add((file, declaration, enumType));
            }

            foreach (var declaration in unit.Interfaces)
            {
                var name = declaration.Name;
                if (module.HasType(name.Text))
                    throw Error(name, $"Duplicate type '{name.Text}'.");
                var contract = new BoundInterface(name.Text, module.Name);
                module.Interfaces.Add(name.Text, contract);
                allInterfaces.Add((file, declaration, contract));
            }
        }

        // Phase 1b: Validate imports reference a known Kern module or CLR namespace.
        foreach (var file in fileContexts)
        {
            foreach (var import in file.Imports)
            {
                if (!modules.ContainsKey(import.FullName) && !ClrNamespaceExists(import.FullName, import.Site))
                    throw Error(import.Site, $"Unknown module or namespace '{import.FullName}'.");
            }
        }

        // Phase 2: Bind interface method signatures.
        foreach (var (file, syntax, contract) in allInterfaces)
            BindInterface(syntax, contract, file);

        // Phase 3: Declare module functions & check entry points.
        BoundRoutine? entryPoint = null;
        ModuleScope? entryModule = null;
        for (var u = 0; u < units.Count; u++)
        {
            var unit = units[u];
            var file = fileContexts[u];
            var module = file.Module;
            foreach (var function in unit.Functions)
            {
                var name = function.Name;
                if (module.Functions.ContainsKey(name.Text))
                    throw Error(name, $"Duplicate function '{name.Text}'.");
                if (!library && name.Text == "main" && (function.Parameters.Count != 0 || function.ReturnType is not null))
                    throw Error(name, "Entry point 'main' must have no parameters or return type.");

                var result = function.ReturnType is { } annotation ? ResolveType(annotation, file) : KernType.Void;
                var routine = new BoundRoutine(name.Text, null, BindParameters(function.Parameters, 0, file),
                    result, MemberVisibility.Public, BoundSpan.From(name)) { ModuleName = module.Name };
                module.Functions.Add(name.Text, routine);
                allFunctions.Add((file, function, routine));

                if (!library && name.Text == "main")
                {
                    if (entryPoint is not null)
                        throw Error(name, $"Multiple entry points 'main' found in modules '{entryModule!.DisplayName}' and '{module.DisplayName}'.");
                    entryPoint = routine;
                    entryModule = module;
                }
            }
        }

        if (!library && entryPoint is null)
            throw new CompilationException("Expected an entry point 'fn main()'.");

        // Phase 4: Bind inheritance & interfaces, validate cycles, bind members, validate layouts & overrides.
        foreach (var (file, syntax, type) in allAggregates)
            BindBases(syntax.Bases, type, file);

        var declaredAggregates = allAggregates.Select(static entry => entry.Type).ToArray();
        ValidateInheritance(declaredAggregates);

        foreach (var (file, syntax, type) in allAggregates)
            BindMembers(syntax, type, file);

        ValidateStructLayouts(declaredAggregates);

        foreach (var (_, _, type) in allAggregates)
        {
            ValidateOverrides(type);
            ValidateImplementations(type);
        }

        // Phase 5: Bind bodies.
        foreach (var (file, syntax, routine) in allFunctions)
            BindBody(routine, syntax.Body, file);

        foreach (var (file, syntax, type) in allAggregates)
        {
            BindBody(type.Constructor, syntax.Constructor?.Body ?? [], file, syntax.Constructor?.BaseInitializer);
            for (var j = 0; j < type.Methods.Count; j++)
                BindBody(type.Methods[j], syntax.Methods[j].Body, file);
        }

        // Preserve default module first in Modules list for predictable metadata layout.
        var orderedModules = modules.Values
            .OrderBy(static m => m.Name is null ? 0 : 1)
            .Select(static m => new BoundModule(m.Name, m.Functions.Values.ToArray(), m.Aggregates.Values.ToArray(),
                m.Enums.Values.ToArray(), m.Interfaces.Values.ToArray()))
            .ToArray();

        return new BoundProgram(entryPoint,
            allFunctions.Select(static f => f.Routine).ToArray(),
            declaredAggregates,
            allEnums.Select(static e => e.Type).ToArray(),
            allInterfaces.Select(static i => i.Type).ToArray())
        {
            Modules = orderedModules,
        };
    }

    private void BindInterface(InterfaceSyntax declaration, BoundInterface contract, FileContext file)
    {
        var methods = new Dictionary<string, BoundRoutine>(declaration.Methods.Count, StringComparer.Ordinal);
        foreach (var method in declaration.Methods)
        {
            var name = method.Name;
            if (methods.ContainsKey(name.Text))
                throw Error(name, $"Duplicate interface method '{contract.Name}.{name.Text}'.");
            var result = method.ReturnType is { } annotation ? ResolveType(annotation, file) : KernType.Void;
            methods.Add(name.Text, new BoundRoutine(name.Text, null, BindParameters(method.Parameters, 1, file),
                result, MemberVisibility.Public, BoundSpan.From(name)) { Interface = contract });
        }
        contract.Methods = methods;
    }

    private void BindBases(IReadOnlyList<QualifiedName> bases, BoundAggregate type, FileContext file)
    {
        List<BoundInterface>? contracts = null;
        List<Type>? clrContracts = null;
        for (var i = 0; i < bases.Count; i++)
        {
            var qname = bases[i];
            var site = qname.First;
            var resolved = TryResolveKernType(qname, file);
            if (resolved is { Interface: { } contract })
            {
                if (contracts is not null && contracts.Contains(contract))
                    throw Error(site, $"Duplicate interface '{qname}' on '{type.Name}'.");
                (contracts ??= []).Add(contract);
                continue;
            }
            if (resolved is { Aggregate: { IsStruct: false } parent })
            {
                if (type.IsStruct)
                    throw Error(site, "A struct cannot inherit another type.");
                if (i != 0 || type.BaseClass is not null || type.ClrBaseClass is not null)
                    throw Error(site, "A base class must be listed first and cannot be repeated.");
                type.BaseClass = parent;
                continue;
            }
            if (resolved is { Aggregate: { IsStruct: true } } || resolved is { Enum: not null })
                throw Error(site, i == 0 && !type.IsStruct ? $"Unknown base class '{qname}'." : $"Unknown interface '{qname}'.");

            var clrType = FindClrTypeWithImports(qname, file);
            if (clrType is null)
                throw Error(site, i == 0 && !type.IsStruct ? $"Unknown base class '{qname}'." : $"Unknown interface '{qname}'.");

            if (clrType.IsInterface)
            {
                if (!IsPublicType(clrType) || clrType.IsGenericType || clrType.ContainsGenericParameters)
                    throw Error(site, $"CLR interface '{clrType.FullName}' is not supported.");
                if (clrContracts is not null && clrContracts.Any(c => KernType.SameClrType(c, clrType)))
                    throw Error(site, $"Duplicate interface '{qname}' on '{type.Name}'.");
                (clrContracts ??= []).Add(clrType);
            }
            else if (clrType.IsClass && !IsDelegateOrSpecialBase(clrType))
            {
                if (type.IsStruct)
                    throw Error(site, "A struct cannot inherit another type.");
                if (i != 0 || type.BaseClass is not null || type.ClrBaseClass is not null)
                    throw Error(site, "A base class must be listed first and cannot be repeated.");
                if (!IsPublicType(clrType) || clrType.IsSealed || clrType.IsGenericType || clrType.ContainsGenericParameters)
                    throw Error(site, $"CLR class '{clrType.FullName}' cannot be inherited.");
                type.ClrBaseClass = clrType;
            }
            else
            {
                throw Error(site, $"CLR type '{clrType.FullName}' cannot be used as a base class or interface.");
            }
        }
        type.Interfaces = contracts ?? [];
        type.ClrInterfaces = clrContracts ?? [];
    }

    private static bool IsDelegateOrSpecialBase(Type type)
    {
        var full = type.FullName;
        return full is "System.MulticastDelegate" or "System.Delegate" or "System.Enum" or "System.ValueType" or "System.Array";
    }

    private void ValidateOverrides(BoundAggregate type)
    {
        foreach (var method in type.Methods)
        {
            if (method.Dispatch != MethodDispatch.Override)
                continue;

            var inherited = FindMethod(type.BaseClass, method.Name);
            if (inherited is not null)
            {
                if (inherited.Dispatch == MethodDispatch.NonVirtual)
                    throw Error(method.Span, $"Method '{type.Name}.{method.Name}' has no virtual base method to override.");
                if (method.Visibility != inherited.Visibility || !SameSignature(method, inherited))
                    throw Error(method.Span, $"Override '{type.Name}.{method.Name}' must keep the signature and visibility of '{inherited.Owner!.Name}.{inherited.Name}'.");
                continue;
            }

            var clrBase = GetEffectiveClrBase(type);
            if (clrBase is not null && FindOverridableClrMethod(clrBase, method) is { } clrMethod)
            {
                method.OverridesClrMethod = clrMethod;
                continue;
            }

            throw Error(method.Span, $"Method '{type.Name}.{method.Name}' has no virtual base method to override.");
        }

        // Reject concrete classes that leave abstract methods of an external CLR base class unimplemented.
        var effectiveClrBase = GetEffectiveClrBase(type);
        if (effectiveClrBase is not null)
        {
            foreach (var abstractMethod in CollectAbstractClrMethods(effectiveClrBase))
            {
                var found = FindMethod(type, abstractMethod.Name);
                if (found is null || found.OverridesClrMethod is null)
                    throw Error(type.Span, $"Type '{type.Name}' does not override abstract method '{effectiveClrBase.FullName}.{abstractMethod.Name}'.");
            }
        }
    }

    private static Type? GetEffectiveClrBase(BoundAggregate type)
    {
        for (var current = type; current is not null; current = current.BaseClass)
        {
            if (current.ClrBaseClass is { } clr)
                return clr;
        }
        return null;
    }

    private MethodInfo? FindOverridableClrMethod(Type clrBase, BoundRoutine method)
    {
        try
        {
            foreach (var candidate in clrBase.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (candidate.Name != method.Name || !candidate.IsVirtual || candidate.IsFinal || candidate.IsGenericMethod)
                    continue;
                if (!candidate.IsPublic && !candidate.IsFamily && !candidate.IsFamilyOrAssembly)
                    continue;
                var visibility = candidate.IsPublic ? MemberVisibility.Public : MemberVisibility.Protected;
                if (visibility != method.Visibility)
                    continue;
                if (!TryImportClrMethodSignature(candidate, method.Span.Start, out var paramTypes, out var returnType))
                    continue;
                if (SameClrSignature(method, paramTypes, returnType))
                    return candidate;
            }
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{clrBase.FullName}.{method.Name}'", method.Span.Start);
        }
        return null;
    }

    private List<MethodInfo> CollectAbstractClrMethods(Type clrBase)
    {
        var result = new List<MethodInfo>();
        try
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var current = clrBase; current is not null; current = current.BaseType)
            {
                foreach (var method in current.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (method.IsSpecialName && !method.IsAbstract)
                        continue;
                    var key = method.Name + "/" + method.GetParameters().Length;
                    if (method.IsAbstract)
                    {
                        if (seen.Add(key))
                            result.Add(method);
                    }
                    else if (method.IsVirtual)
                    {
                        seen.Add(key);
                    }
                }
            }
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{clrBase.FullName}'");
        }
        return result;
    }

    private static bool SameClrSignature(BoundRoutine method, KernType[] paramTypes, KernType returnType)
    {
        if (method.Parameters.Count != paramTypes.Length)
            return false;
        if (method.Result.NonNullable != returnType.NonNullable || method.Result.ArrayDepth != returnType.ArrayDepth)
            return false;
        for (var i = 0; i < paramTypes.Length; i++)
        {
            if (method.Parameters[i].Type.NonNullable != paramTypes[i].NonNullable ||
                method.Parameters[i].Type.ArrayDepth != paramTypes[i].ArrayDepth)
                return false;
        }
        return true;
    }

    private void ValidateImplementations(BoundAggregate type)
    {
        foreach (var contract in type.Interfaces)
        {
            foreach (var signature in contract.Methods.Values)
            {
                var method = FindMethod(type, signature.Name);
                if (method is null)
                    throw Error(type.Span, $"Type '{type.Name}' does not implement '{contract.Name}.{signature.Name}'.");
                if (method.Visibility != MemberVisibility.Public || !SameSignature(method, signature))
                    throw Error(method.Span, $"Method '{method.Owner!.Name}.{method.Name}' must be public and match '{contract.Name}.{signature.Name}'.");
                method.ImplementsInterfaceMethod = true;
            }
        }

        foreach (var clrContract in type.ClrInterfaces)
        {
            var requiredInterfaces = new List<Type> { clrContract };
            try
            {
                requiredInterfaces.AddRange(clrContract.GetInterfaces());
            }
            catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
            {
                throw AssemblyReferences.DescribeLoadError(error, $"'{clrContract.FullName}'", type.Span.Start);
            }

            foreach (var iface in requiredInterfaces)
            {
                MethodInfo[] methods;
                try
                {
                    methods = iface.GetMethods(BindingFlags.Public | BindingFlags.Instance);
                }
                catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
                {
                    throw AssemblyReferences.DescribeLoadError(error, $"'{iface.FullName}'", type.Span.Start);
                }

                foreach (var signature in methods)
                {
                    if (!signature.IsAbstract)
                        continue;
                    if (!TryImportClrMethodSignature(signature, type.Span.Start, out var paramTypes, out var returnType, out var reason))
                        throw Error(type.Span, $"Interface method '{iface.FullName}.{signature.Name}' has an unsupported signature: {reason}.");

                    var method = FindMethod(type, signature.Name);
                    if (method is null)
                        throw Error(type.Span, $"Type '{type.Name}' does not implement '{iface.FullName}.{signature.Name}'.");
                    if (method.Visibility != MemberVisibility.Public || !SameClrSignature(method, paramTypes, returnType))
                        throw Error(method.Span, $"Method '{method.Owner!.Name}.{method.Name}' must be public and match '{iface.FullName}.{signature.Name}'.");
                    method.ImplementsClrInterfaceMethod = true;
                }
            }
        }
    }

    private static bool SameSignature(BoundRoutine method, BoundRoutine signature)
    {
        if (method.Result != signature.Result || method.Parameters.Count != signature.Parameters.Count)
            return false;
        for (var i = 0; i < method.Parameters.Count; i++)
        {
            if (method.Parameters[i].Type != signature.Parameters[i].Type)
                return false;
        }
        return true;
    }

    private BoundEnum BindEnum(EnumSyntax declaration, ModuleScope module)
    {
        var name = declaration.Name;
        if (module.HasType(name.Text))
            throw Error(name, $"Duplicate type '{name.Text}'.");

        var members = new Dictionary<string, int>(declaration.Members.Count, StringComparer.Ordinal);
        long next = 0;
        foreach (var member in declaration.Members)
        {
            var memberName = member.Name.Text;
            if (memberName == "value__")
                throw Error(member.Name, "'value__' is reserved for the enum storage field.");

            var value = next;
            if (member.Value is { } literal)
            {
                if (!long.TryParse(literal.Text, NumberStyles.None, CultureInfo.InvariantCulture, out value))
                    throw Error(literal, "Expected an Int32 enum value.");
                if (member.Negative)
                    value = -value;
            }
            if (value is < int.MinValue or > int.MaxValue)
                throw Error(member.Value ?? member.Name, "Enum value is out of range for Int32.");
            if (!members.TryAdd(memberName, (int)value))
                throw Error(member.Name, $"Duplicate enum member '{name.Text}.{memberName}'.");
            next = value + 1;
        }
        var type = new BoundEnum(name.Text, members, module.Name);
        module.Enums.Add(type.Name, type);
        return type;
    }

    private void BindMembers(AggregateSyntax declaration, BoundAggregate type, FileContext file)
    {
        var scope = aggregateScopes[type];
        type.Constructor = new BoundRoutine(".ctor", type, BindParameters(declaration.Constructor?.Parameters ?? [], 1, file),
            KernType.Void, MemberVisibility.Public, type.Span);

        var fields = new BoundField[declaration.Fields.Count];
        for (var i = 0; i < fields.Length; i++)
        {
            var field = declaration.Fields[i];
            if (type.IsStruct && field.Visibility == MemberVisibility.Protected)
                throw Error(field.Name, "A struct field cannot be protected.");
            var name = field.Name.Text;
            if (scope.Fields.ContainsKey(name))
                throw Error(field.Name, $"Duplicate field '{type.Name}.{name}'.");
            var symbol = new BoundField(name, ResolveType(field.Type, file), field.Visibility, BoundSpan.From(field.Name));
            scope.Fields.Add(name, symbol);
            fields[i] = symbol;
        }
        type.Fields = fields;

        var methods = new BoundRoutine[declaration.Methods.Count];
        for (var i = 0; i < methods.Length; i++)
        {
            var method = declaration.Methods[i];
            if (method.Dispatch != MethodDispatch.NonVirtual && (type.IsStruct || method.Visibility == MemberVisibility.Private))
            {
                var modifier = method.Dispatch == MethodDispatch.Virtual ? "virtual" : "override";
                throw Error(method.Name, $"'{modifier}' requires a public or protected class method.");
            }
            if (type.IsStruct && method.Visibility == MemberVisibility.Protected)
                throw Error(method.Name, "A struct method cannot be protected.");
            var name = method.Name.Text;
            if (scope.Methods.ContainsKey(name))
                throw Error(method.Name, $"Duplicate method '{type.Name}.{name}'.");
            var result = method.ReturnType is { } annotation ? ResolveType(annotation, file) : KernType.Void;
            var symbol = new BoundRoutine(name, type, BindParameters(method.Parameters, 1, file),
                result, method.Visibility, BoundSpan.From(method.Name)) { Dispatch = method.Dispatch };
            scope.Methods.Add(name, symbol);
            methods[i] = symbol;
        }
        type.Methods = methods;
    }

    private BoundVariable[] BindParameters(IReadOnlyList<ParameterSyntax> parameters, int firstArgument, FileContext file)
    {
        if (parameters.Count == 0)
            return [];

        var result = new BoundVariable[parameters.Count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < parameters.Count; i++)
        {
            var parameter = parameters[i];
            if (!names.Add(parameter.Name.Text))
                throw Error(parameter.Name, $"Duplicate parameter '{parameter.Name.Text}'.");
            result[i] = new BoundVariable(parameter.Name.Text, ResolveType(parameter.Type, file), firstArgument + i, true, BoundSpan.From(parameter.Name));
        }
        return result;
    }

    private static void ValidateInheritance(IReadOnlyList<BoundAggregate> declarations)
    {
        var complete = new Dictionary<BoundAggregate, bool>();
        foreach (var root in declarations)
        {
            if (root.IsStruct)
                continue;
            BoundAggregate? type = root;
            while (type is not null && complete.TryAdd(type, false))
                type = type.BaseClass;

            if (type is not null && !complete[type])
                throw Error(root.Span, $"Inheritance cycle involving '{type.Name}'.");

            for (type = root; type is not null && !complete[type]; type = type.BaseClass)
                complete[type] = true;
        }
    }

    private static void ValidateStructLayouts(IReadOnlyList<BoundAggregate> declarations)
    {
        var complete = new Dictionary<BoundAggregate, bool>();
        var path = new Stack<(BoundAggregate Type, int NextField)>();
        foreach (var root in declarations)
        {
            if (!root.IsStruct || !complete.TryAdd(root, false))
                continue;
            path.Push((root, 0));
            while (path.TryPop(out var frame))
            {
                var (type, index) = frame;
                for (; index < type.Fields.Count; index++)
                {
                    var field = type.Fields[index];
                    if (field.Type.Aggregate is not { IsStruct: true } nested)
                        continue;
                    if (complete.TryAdd(nested, false))
                    {
                        path.Push((type, index + 1));
                        path.Push((nested, 0));
                        break;
                    }
                    if (!complete[nested])
                        throw Error(field.Span, $"Field '{type.Name}.{field.Name}' creates a recursive struct layout.");
                }
                if (index == type.Fields.Count)
                    complete[type] = true;
            }
        }
    }

    private void BindBody(BoundRoutine routine, IReadOnlyList<StatementSyntax> statements, FileContext file, BaseInitializerSyntax? initializer = null)
    {
        var scope = new RoutineScope(routine, file);
        foreach (var parameter in routine.Parameters)
            scope.Names.Variables.Add(parameter.Name, parameter);

        if (routine.IsConstructor)
        {
            var owner = routine.Owner!;
            if (initializer is not null && owner.BaseClass is null && owner.ClrBaseClass is null)
                throw Error(initializer.Keyword, "'base' requires a base class.");

            if (owner.BaseClass is { } parent)
            {
                var span = initializer is not null ? BoundSpan.From(initializer.Keyword) : routine.Span;
                routine.BaseArguments = BindKernArguments(parent.Constructor, initializer?.Arguments ?? [], span, scope, 0);
            }
            else if (owner.ClrBaseClass is { } clrParent)
            {
                var site = initializer is not null ? initializer.Keyword : default;
                var span = initializer is not null ? BoundSpan.From(initializer.Keyword) : routine.Span;
                var (ctor, boundArgs) = BindClrConstructor(clrParent, initializer?.Arguments ?? [], span, site, scope, 0, allowProtected: true);
                routine.BaseClrConstructor = ctor;
                routine.BaseArguments = boundArgs;
            }
        }

        scope.SelfAvailable = true;
        var body = BindStatements(statements, scope);
        if (!routine.Result.IsVoid && (body.Count == 0 || body[^1].FallsThrough))
            throw Error(routine.Span, $"{(routine.Owner is null ? "Function" : "Method")} '{routine.Name}' must return a value.");

        routine.Body = body;
        routine.Locals = scope.Locals;
    }

    private IReadOnlyList<BoundStatement> BindStatements(IReadOnlyList<StatementSyntax> statements, RoutineScope scope)
    {
        if (statements.Count == 0)
            return [];

        var body = new BoundStatement[statements.Count];
        for (var i = 0; i < body.Length; i++)
        {
            var statement = BindStatement(statements[i], scope);
            if (i > 0 && !body[i - 1].FallsThrough)
                throw Error(statement.Span, "Unreachable statement.");
            body[i] = statement;
        }
        return body;
    }

    private BoundBlock BindBlock(BlockSyntax block, RoutineScope scope)
    {
        var parent = scope.Names;
        scope.Names = new NameScope(parent);
        var statements = BindStatements(block.Statements, scope);
        scope.Names = parent;
        return new BoundBlock(statements, BoundSpan.From(block.OpenBrace));
    }

    private BoundExpression BindCondition(Token keyword, ExpressionSyntax condition, RoutineScope scope)
    {
        var expression = BindExpression(condition, scope);
        if (expression.Type != KernType.Boolean)
            throw Error(expression.Span, $"'{keyword.Text}' condition requires Boolean, found {expression.Type}.");
        return expression;
    }

    private BoundStatement BindStatement(StatementSyntax statement, RoutineScope scope)
    {
        switch (statement)
        {
            case VariableSyntax variable:
            {
                if (scope.Names.Find(variable.Name.Text) is not null)
                    throw Error(variable.Name, $"Duplicate variable '{variable.Name.Text}'.");

                var expected = variable.Type is { } annotation ? ResolveType(annotation, scope.File) : (KernType?)null;
                var value = BindExpression(variable.Initializer, scope, expectedType: expected);
                if (expected is { } type)
                    value = RequireType(variable.Name, type, value, "Variable");

                var span = BoundSpan.From(variable.Name);
                var symbol = new BoundVariable(variable.Name.Text, expected ?? value.Type, scope.Locals.Count, false, span);
                scope.Names.Variables.Add(symbol.Name, symbol);
                scope.Locals.Add(symbol);
                if (symbol.Type.IsNullable && !value.Type.IsNullable)
                    scope.NarrowedNonNull.Add(symbol);
                return new BoundDeclaration(symbol, value, span);
            }
            case AssignmentSyntax assignment:
                return BindAssignment(assignment, scope);
            case CallStatementSyntax statementCall:
                var call = BindInvocation(statementCall.Call, scope, 0);
                return new BoundExpressionStatement(call, call.Span);
            case ReturnSyntax exit:
                return BindReturn(exit, scope);
            case BlockSyntax block:
                return BindBlock(block, scope);
            case IfSyntax branch:
                return BindIf(branch, scope);
            case WhileSyntax loop:
            {
                var assigned = new HashSet<BoundVariable>();
                CollectAssignedVariables(loop.Body, scope, assigned);
                var saved = new HashSet<BoundVariable>(scope.NarrowedNonNull);
                foreach (var v in assigned)
                    scope.NarrowedNonNull.Remove(v);
                var condition = BindCondition(loop.Keyword, loop.Condition, scope);
                var (trueNarrow, _) = ExtractNullNarrowing(loop.Condition, scope);
                var bodySaved = new HashSet<BoundVariable>(scope.NarrowedNonNull);
                scope.NarrowedNonNull.UnionWith(trueNarrow);
                scope.LoopDepth++;
                var body = BindBlock(loop.Body, scope);
                scope.LoopDepth--;
                scope.NarrowedNonNull = saved;
                foreach (var v in assigned)
                    scope.NarrowedNonNull.Remove(v);
                _ = bodySaved;
                return new BoundWhile(condition, body, BoundSpan.From(loop.Keyword));
            }
            case LoopJumpSyntax jump:
                if (scope.LoopDepth == 0)
                    throw Error(jump.Keyword, $"'{jump.Keyword.Text}' is only allowed inside a loop.");
                return new BoundLoopJump(jump.IsBreak, BoundSpan.From(jump.Keyword));
            case DeferSyntax deferred:
                var outerLoopDepth = scope.LoopDepth;
                scope.LoopDepth = 0;
                scope.DeferDepth++;
                var cleanup = BindBlock(deferred.Body, scope);
                scope.DeferDepth--;
                scope.LoopDepth = outerLoopDepth;
                return new BoundDefer(cleanup, BoundSpan.From(deferred.Keyword));
            default:
                throw new CompilationException("Unsupported statement.");
        }
    }

    private BoundIf BindIf(IfSyntax branch, RoutineScope scope)
    {
        var condition = BindCondition(branch.Keyword, branch.Condition, scope);
        var (trueNarrow, falseNarrow) = ExtractNullNarrowing(branch.Condition, scope);
        var before = new HashSet<BoundVariable>(scope.NarrowedNonNull);

        scope.NarrowedNonNull = new HashSet<BoundVariable>(before);
        scope.NarrowedNonNull.UnionWith(trueNarrow);
        var body = BindBlock(branch.Body, scope);
        var afterBody = scope.NarrowedNonNull;

        BoundStatement? alternative = null;
        var afterAlt = new HashSet<BoundVariable>(before);
        afterAlt.UnionWith(falseNarrow);
        if (branch.Alternative is { } altSyntax)
        {
            scope.NarrowedNonNull = afterAlt;
            alternative = BindStatement(altSyntax, scope);
            afterAlt = scope.NarrowedNonNull;
        }

        var bodyFalls = body.FallsThrough;
        var altFalls = alternative?.FallsThrough ?? true;
        if (bodyFalls && altFalls)
        {
            afterBody.IntersectWith(afterAlt);
            scope.NarrowedNonNull = afterBody;
        }
        else if (!bodyFalls && altFalls)
        {
            scope.NarrowedNonNull = afterAlt;
        }
        else if (bodyFalls && !altFalls)
        {
            scope.NarrowedNonNull = afterBody;
        }
        else
        {
            scope.NarrowedNonNull = before;
        }

        return new BoundIf(condition, body, alternative, BoundSpan.From(branch.Keyword));
    }

    private static (HashSet<BoundVariable> WhenTrue, HashSet<BoundVariable> WhenFalse) ExtractNullNarrowing(
        ExpressionSyntax condition, RoutineScope scope)
    {
        var whenTrue = new HashSet<BoundVariable>();
        var whenFalse = new HashSet<BoundVariable>();
        switch (condition)
        {
            case UnarySyntax { Token.Text: "!" } not:
                var (t, f) = ExtractNullNarrowing(not.Operand, scope);
                return (f, t);
            case BinarySyntax { Token.Text: "&&" } and:
            {
                var (lt, _) = ExtractNullNarrowing(and.Left, scope);
                var (rt, _) = ExtractNullNarrowing(and.Right, scope);
                whenTrue.UnionWith(lt);
                whenTrue.UnionWith(rt);
                return (whenTrue, whenFalse);
            }
            case BinarySyntax { Token.Text: "||" } or:
            {
                var (_, lf) = ExtractNullNarrowing(or.Left, scope);
                var (_, rf) = ExtractNullNarrowing(or.Right, scope);
                whenFalse.UnionWith(lf);
                whenFalse.UnionWith(rf);
                return (whenTrue, whenFalse);
            }
            case BinarySyntax { Token.Text: "==" or "!=" } eq:
            {
                BoundVariable? variable = null;
                if (IsNullLiteral(eq.Right) && eq.Left is NameSyntax { Name.IsQualified: false } leftName)
                    variable = scope.Names.Find(leftName.Name.First.Text);
                else if (IsNullLiteral(eq.Left) && eq.Right is NameSyntax { Name.IsQualified: false } rightName)
                    variable = scope.Names.Find(rightName.Name.First.Text);
                if (variable is not null && variable.Type.IsNullable)
                {
                    if (eq.Token.Text == "!=")
                        whenTrue.Add(variable);
                    else
                        whenFalse.Add(variable);
                }
                return (whenTrue, whenFalse);
            }
            default:
                return (whenTrue, whenFalse);
        }
    }

    private static bool IsNullLiteral(ExpressionSyntax expr) =>
        expr is AtomSyntax { Token: { Kind: TokenKind.Keyword, Text: "null" } };

    private static bool IsNumericLiteral(ExpressionSyntax expr) =>
        expr is AtomSyntax { Token.Kind: TokenKind.LiteralNumber }
            or UnarySyntax { Token.Text: "-" or "+", Operand: AtomSyntax { Token.Kind: TokenKind.LiteralNumber } };

    private static void CollectAssignedVariables(StatementSyntax statement, RoutineScope scope, HashSet<BoundVariable> assigned)
    {
        switch (statement)
        {
            case BlockSyntax block:
                foreach (var inner in block.Statements)
                    CollectAssignedVariables(inner, scope, assigned);
                break;
            case IfSyntax branch:
                CollectAssignedVariables(branch.Body, scope, assigned);
                if (branch.Alternative is { } alt)
                    CollectAssignedVariables(alt, scope, assigned);
                break;
            case WhileSyntax loop:
                CollectAssignedVariables(loop.Body, scope, assigned);
                break;
            case DeferSyntax defer:
                CollectAssignedVariables(defer.Body, scope, assigned);
                break;
            case AssignmentSyntax { Target: NameSyntax { Name.IsQualified: false } name }:
                if (scope.Names.Find(name.Name.First.Text) is { } v)
                    assigned.Add(v);
                break;
        }
    }

    private BoundReturn BindReturn(ReturnSyntax exit, RoutineScope scope)
    {
        if (scope.DeferDepth != 0)
            throw Error(exit.Keyword, "'return' is not allowed inside defer.");

        var expected = scope.Routine.Result;
        var span = BoundSpan.From(exit.Keyword);
        if (exit.Value is null)
        {
            if (!expected.IsVoid)
                throw Error(exit.Keyword, "Expected a return value.");
            return new BoundReturn(null, span);
        }

        if (expected.IsVoid)
            throw Error(exit.Keyword, "Cannot return a value from a void member.");

        var value = BindExpression(exit.Value, scope, expectedType: expected);
        if (!IsAssignable(expected, value.Type))
            throw Error(exit.Value.Token, $"Return value requires {expected}, found {value.Type}.");
        return new BoundReturn(ConvertAssignable(expected, value), span);
    }

    private BoundStatement BindAssignment(AssignmentSyntax assignment, RoutineScope scope)
    {
        BoundExpression target;
        Token site;
        if (assignment.Target is NameSyntax name)
        {
            if (!name.Name.IsQualified)
            {
                site = name.Token;
                if (site.Text == "self")
                    throw Error(site, "Cannot assign to 'self'.");
                var variable = FindVariable(site, scope);
                if (variable.IsParameter)
                    throw Error(site, $"Cannot assign to parameter '{site.Text}'.");
                target = new BoundVariablePlace(variable, BoundSpan.From(site));
            }
            else
            {
                site = name.Name.Suffix[^1];
                target = BindName(name.Name, scope, name.Name.Suffix.Count, write: true);
            }
        }
        else if (assignment.Target is FieldAccessSyntax field)
        {
            site = field.Field;
            target = BindMember(BindExpression(field.Receiver, scope), site, scope.Routine.Owner, scope.File, write: true);
        }
        else if (assignment.Target is IndexSyntax index)
        {
            site = index.Opening;
            target = BindIndex(index, scope, 0, write: true);
        }
        else
        {
            throw Error(assignment.Target.Token, "Expected a variable, field, or array element as assignment target.");
        }

        if (target is BoundFieldPlace { Receiver: var structReceiver } && structReceiver.Type.IsValueType &&
            !BoundPlace.IsWritableStruct(structReceiver))
            throw Error(site, "Cannot assign a field of a temporary or read-only struct.");
        if (target is BoundClrFieldPlace { Receiver: { } clrStructReceiver } && clrStructReceiver.Type.IsValueType &&
            !BoundPlace.IsWritableStruct(clrStructReceiver))
            throw Error(site, "Cannot assign a field of a temporary or read-only struct.");
        if (target is not BoundPlace place)
            throw Error(site, "Expected a writable assignment target.");

        var value = BindExpression(assignment.Value, scope, expectedType: target.Type);
        if (place is ClrSetter setter)
        {
            value = RequireType(site, setter.Type, value, "CLR member");
            var call = new BoundClrCall(setter.Method, setter.ReceiverType, setter.Receiver,
                setter.Index is { } offset ? [offset, value] : [value], KernType.Void, setter.Span);
            return new BoundExpressionStatement(call, setter.Span);
        }
        if (target is BoundIndex)
        {
            if (!IsAssignable(target.Type, value.Type))
                throw Error(site, $"Array element requires {target.Type}, found {value.Type}.");
            value = ConvertAssignable(target.Type, value);
        }
        else
        {
            value = RequireType(site, target.Type, value, target is BoundFieldPlace or BoundClrFieldPlace ? "Field" : "Variable");
        }

        if (place is BoundVariablePlace assignedVar && assignedVar.Variable.Type.IsNullable)
        {
            if (value.Type.IsNullable)
                scope.NarrowedNonNull.Remove(assignedVar.Variable);
            else
                scope.NarrowedNonNull.Add(assignedVar.Variable);
        }
        return new BoundAssignment(place, value, place.Span);
    }

    private BoundExpression BindName(QualifiedName name, RoutineScope scope, int fieldCount, bool write = false, bool applyNarrowing = false)
    {
        BoundExpression value;
        var start = 0;
        var span = BoundSpan.From(name.First);
        if (name.First.Text == "self")
        {
            var owner = scope.Routine.Owner ?? throw Error(name.First, "'self' is only available in an instance member.");
            if (!scope.SelfAvailable)
                throw Error(name.First, "'self' is not available in base constructor arguments.");
            value = new BoundSelf(new KernType(default, owner), span);
        }
        else
        {
            var variable = scope.Names.Find(name.First.Text);
            if (variable is not null)
            {
                value = new BoundVariablePlace(variable, span);
                if ((fieldCount > 0 || applyNarrowing) && variable.Type.IsNullable && scope.NarrowedNonNull.Contains(variable))
                    value = NarrowExpression(value);
            }
            else if (fieldCount > 0 && TryResolveEnumMember(name, fieldCount, scope.File, out var enumValue, out start))
            {
                value = enumValue;
            }
            else if (BindStaticMember(name, fieldCount, scope.File, write, scope.Routine.Owner, out start) is { } staticMember)
            {
                value = staticMember;
            }
            else
            {
                throw Error(name.First, $"Unknown variable '{name.First.Text}'.");
            }
        }

        for (var i = start; i < fieldCount; i++)
            value = BindMember(value, name.Suffix[i], scope.Routine.Owner, scope.File, write && i == fieldCount - 1);
        return value;
    }

    private static BoundExpression NarrowExpression(BoundExpression value)
    {
        if (!value.Type.IsNullable)
            return value;
        var nonNull = value.Type.NonNullable;
        return value.Type.IsValueType
            ? new BoundConversion(value, nonNull, ConversionKind.NullableUnwrap, value.Span)
            : new BoundConversion(value, nonNull, ConversionKind.Identity, value.Span);
    }

    private bool TryResolveEnumMember(QualifiedName name, int fieldCount, FileContext file, out BoundExpression result, out int consumed)
    {
        result = null!;
        consumed = 0;

        // Check unqualified Kern enum (current module or imported).
        if (TryResolveKernEnum(new QualifiedName(name.First, []), file) is { } kernEnum)
        {
            var member = name.Suffix[0];
            if (!kernEnum.Members.TryGetValue(member.Text, out var constant))
                throw Error(member, $"Enum '{kernEnum.Name}' has no member '{member.Text}'.");
            result = new BoundInteger(constant, new KernType(default, Enum: kernEnum), BoundSpan.From(member));
            consumed = 1;
            return true;
        }

        // Check qualified Kern enum (e.g. Module.Enum.Member or Alias.Enum.Member).
        for (var prefixLen = fieldCount - 1; prefixLen >= 1; prefixLen--)
        {
            var prefixName = new QualifiedName(name.First, name.Suffix.Take(prefixLen).ToArray());
            if (TryResolveKernEnum(prefixName, file) is { } qualifiedEnum)
            {
                var member = name.Suffix[prefixLen];
                if (!qualifiedEnum.Members.TryGetValue(member.Text, out var constant))
                    throw Error(member, $"Enum '{qualifiedEnum.Name}' has no member '{member.Text}'.");
                result = new BoundInteger(constant, new KernType(default, Enum: qualifiedEnum), BoundSpan.From(member));
                consumed = prefixLen + 1;
                return true;
            }
        }

        // Check CLR enum (e.g. Foreign.Mode.Active).
        for (var i = 0; i < fieldCount; i++)
        {
            var typeQName = new QualifiedName(name.First, name.Suffix.Take(i).ToArray());
            if (FindClrTypeWithImports(typeQName, file) is not { IsEnum: true } clrEnum)
                continue;
            var member = name.Suffix[i];
            var field = clrEnum.GetField(member.Text, BindingFlags.Public | BindingFlags.Static);
            if (field is null)
                throw Error(member, $"Enum '{clrEnum.FullName}' has no member '{member.Text}'.");
            result = new BoundClrFieldPlace(field, clrEnum, null, new KernType(default, clrType: clrEnum), BoundSpan.From(member));
            consumed = i + 1;
            return true;
        }

        return false;
    }

    private BoundExpression BindMember(BoundExpression receiver, Token name, BoundAggregate? owner, FileContext file, bool write = false)
    {
        if (receiver.Type.IsNullableValueType)
        {
            if (write)
                throw Error(name, $"Cannot assign member '{name.Text}' on nullable value type '{receiver.Type}'.");
            return BindNullableMember(receiver, name);
        }

        if (receiver.Type.IsNullable)
            throw Error(name, $"Cannot access member '{name.Text}' on nullable type '{receiver.Type}'.");

        if (receiver.Type.ArrayDepth != 0 && name.Text == "Length")
            return write ? throw Error(name, "Array length is read-only.") : new BoundArrayLength(receiver, BoundSpan.From(name));

        if (receiver.Type.Aggregate is not null)
        {
            if (TryFindKernField(receiver, name, owner) is { } kernField)
                return kernField;
            // Fall through to inherited CLR base class fields/properties if any!
            if (GetEffectiveClrBase(receiver.Type.Aggregate) is { } clrBase)
            {
                if (TryBindClrProperty(clrBase, receiver, name, null, write, owner) is { } baseProp)
                    return baseProp;
                if (TryBindClrField(clrBase, receiver, name, write, owner) is { } baseField)
                    return baseField;
            }
            throw Error(name, $"Type '{receiver.Type}' has no field '{name.Text}'.");
        }

        if (receiver.Type.Primitive != default || receiver.Type.ClrType is not null)
        {
            var type = ClrReceiverType(receiver.Type, name);
            if (TryBindClrProperty(type, receiver, name, null, write, owner) is { } property)
                return property;
            if (TryBindClrField(type, receiver, name, write, owner) is { } field)
                return field;
        }

        throw Error(name, $"Type '{receiver.Type}' has no field '{name.Text}'.");
    }

    private BoundExpression BindNullableMember(BoundExpression receiver, Token name)
    {
        var inner = receiver.Type.NonNullable;
        var span = BoundSpan.From(name);
        if (name.Text == "HasValue")
        {
            var prop = typeof(Nullable<>).GetProperty("HasValue")!.GetGetMethod()!;
            return new BoundClrCall(prop, typeof(Nullable<>), receiver, [], KernType.Boolean, span);
        }
        if (name.Text == "Value")
        {
            var prop = typeof(Nullable<>).GetProperty("Value")!.GetGetMethod()!;
            return new BoundClrCall(prop, typeof(Nullable<>), receiver, [], inner, span);
        }
        throw Error(name, $"Nullable value type '{receiver.Type}' has no member '{name.Text}'.");
    }

    private BoundExpression? BindStaticMember(QualifiedName name, int fieldCount, FileContext file, bool write, BoundAggregate? owner, out int consumed)
    {
        for (var i = 0; i < fieldCount; i++)
        {
            var typeQName = new QualifiedName(name.First, name.Suffix.Take(i).ToArray());
            if (FindClrTypeWithImports(typeQName, file) is not { } type)
                continue;
            var member = name.Suffix[i];
            var isWrite = write && i == fieldCount - 1;
            if (TryBindClrProperty(type, null, member, null, isWrite, owner) is { } property)
            {
                consumed = i + 1;
                return property;
            }
            if (TryBindClrField(type, null, member, isWrite, owner) is { } field)
            {
                consumed = i + 1;
                return field;
            }
        }
        consumed = 0;
        return null;
    }

    private BoundExpression BindIndex(IndexSyntax index, RoutineScope scope, int depth, bool write = false)
    {
        var receiver = BindExpression(index.Receiver, scope, depth + 1);
        if (receiver.Type.IsNullable)
            throw Error(index.Opening, $"Cannot index nullable type '{receiver.Type}'.");
        if (receiver.Type.ArrayDepth != 0)
        {
            var offset = BindArrayInteger(index.Index, scope, depth, "index");
            return new BoundIndex(receiver, offset, BoundSpan.From(index.Opening));
        }

        if (receiver.Type.Primitive != default || receiver.Type.ClrType is not null)
        {
            var type = ClrReceiverType(receiver.Type, index.Opening);
            MemberInfo[] members;
            try
            {
                members = type.GetDefaultMembers();
            }
            catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
            {
                throw AssemblyReferences.DescribeLoadError(error, $"'{type.FullName}'", index.Opening.Position);
            }
            if (members.Length != 0)
            {
                var offset = BindExpression(index.Index, scope, depth + 1, expectedType: new KernType(PrimitiveTypeCode.Int32));
                if (BindClrProperty(members, type, receiver, offset, index.Opening, write) is { } property)
                    return property;
                throw Error(index.Opening, $"No supported CLR indexer on '{type.FullName}' accepts {offset.Type}.");
            }
        }
        throw Error(index.Opening, $"Cannot index a value of type {receiver.Type}.");
    }

    private BoundExpression? TryBindClrProperty(Type type, BoundExpression? receiver, Token name,
        BoundExpression? index, bool write, BoundAggregate? owner)
    {
        MemberInfo[] members;
        try
        {
            var flags = BindingFlags.Public | (receiver is null
                ? BindingFlags.Static | BindingFlags.FlattenHierarchy
                : BindingFlags.Instance | BindingFlags.NonPublic);
            members = type.GetMember(name.Text, MemberTypes.Property, flags);
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{type.FullName}.{name.Text}'", name.Position);
        }
        return BindClrProperty(members, type, receiver, index, name, write, owner);
    }

    private BoundExpression? BindClrProperty(MemberInfo[] members, Type type, BoundExpression? receiver,
        BoundExpression? index, Token site, bool write, BoundAggregate? owner = null)
    {
        string Subject() => index is null ? $"CLR property '{type.FullName}.{site.Text}'" : $"CLR indexer on '{type.FullName}'";
        PropertyInfo? match = null;
        KernType? matchType = null;
        foreach (var member in members)
        {
            if (member is not PropertyInfo property)
                continue;
            var accessor = write ? (property.GetSetMethod(true) ?? property.GetGetMethod(true)) : (property.GetGetMethod(true) ?? property.GetSetMethod(true));
            if (accessor is null || accessor.IsStatic != (receiver is null))
                continue;
            if (!IsClrMemberAccessible(accessor, type, owner))
                continue;
            ParameterInfo[] parameters;
            try
            {
                parameters = property.GetIndexParameters();
            }
            catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
            {
                throw AssemblyReferences.DescribeLoadError(error, Subject(), site.Position);
            }
            if (index is null ? parameters.Length != 0 : parameters.Length != 1)
                continue;
            if (index is not null)
            {
                if (!TryImportClrType(parameters[0].ParameterType, NullableMetadata.IsParameterNullable(parameters[0]),
                        NullableMetadata.IsArrayElementNullable(parameters[0]), out var idxType, out _))
                    continue;
                if (!IsAssignable(idxType, index.Type))
                    continue;
            }
            if (match is not null)
                throw Error(site, $"Ambiguous {Subject()}.");
            match = property;
            if (!TryImportClrType(property.PropertyType, NullableMetadata.IsPropertyNullable(property),
                    NullableMetadata.IsArrayElementNullable(property), out var propType, out _))
                throw Error(site, $"{Subject()} has an unsupported signature.");
            matchType = propType;
        }
        if (match is null)
            return null;

        var method = write ? match.GetSetMethod(true) : match.GetGetMethod(true);
        if (method is null || !IsClrMemberAccessible(method, type, owner))
            throw Error(site, $"{Subject()} is {(write ? "read-only" : "write-only")}.");

        var result = matchType!.Value;
        var span = BoundSpan.From(site);
        if (write)
            return new ClrSetter(method, type, receiver, index, result, span);
        return new BoundClrCall(method, type, receiver, index is null ? [] : [index], result, span);
    }

    private BoundExpression? TryBindClrField(Type type, BoundExpression? receiver, Token name, bool write, BoundAggregate? owner)
    {
        FieldInfo? field;
        try
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | (receiver is null
                ? BindingFlags.Static | BindingFlags.FlattenHierarchy
                : BindingFlags.Instance);
            field = type.GetField(name.Text, flags);
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{type.FullName}.{name.Text}'", name.Position);
        }
        if (field is null || !IsClrFieldAccessible(field, type, owner))
            return null;
        if (write && (field.IsInitOnly || field.IsLiteral))
            throw Error(name, $"CLR field '{type.FullName}.{name.Text}' is read-only.");
        if (!TryImportClrType(field.FieldType, NullableMetadata.IsFieldNullable(field),
                NullableMetadata.IsArrayElementNullable(field), out var fieldType, out var reason))
            throw Error(name, $"CLR field '{type.FullName}.{name.Text}' has an unsupported signature: {reason}.");
        return new BoundClrFieldPlace(field, type, receiver, fieldType, BoundSpan.From(name));
    }

    private static bool IsClrMemberAccessible(MethodBase member, Type receiverType, BoundAggregate? owner)
    {
        if (member.DeclaringType is { } declaring && !IsPublicType(declaring))
            return false;
        if (member.IsPublic)
            return true;
        if ((member.IsFamily || member.IsFamilyOrAssembly) && owner is not null)
        {
            var clrBase = GetEffectiveClrBase(owner);
            return clrBase is not null && IsSameOrDerivedClr(clrBase, member.DeclaringType!) &&
                (receiverType == owner.ClrBaseClass || IsSameOrDerivedClr(receiverType, member.DeclaringType!));
        }
        return false;
    }

    private static bool IsClrFieldAccessible(FieldInfo field, Type receiverType, BoundAggregate? owner)
    {
        if (field.DeclaringType is { } declaring && !IsPublicType(declaring))
            return false;
        if (field.IsPublic)
            return true;
        if ((field.IsFamily || field.IsFamilyOrAssembly) && owner is not null)
        {
            var clrBase = GetEffectiveClrBase(owner);
            return clrBase is not null && IsSameOrDerivedClr(clrBase, field.DeclaringType!) &&
                IsSameOrDerivedClr(receiverType, field.DeclaringType!);
        }
        return false;
    }

    private BoundExpression BindArrayInteger(ExpressionSyntax syntax, RoutineScope scope, int depth, string subject)
    {
        var value = BindExpression(syntax, scope, depth + 1);
        if (value.Type.ArrayDepth != 0 || value.Type.IsNullable ||
            value.Type.Primitive is not (PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt64))
            throw Error(syntax.Token, $"Array {subject} requires Int32 or Int64, found {value.Type}.");
        return value;
    }

    private BoundFieldPlace? TryFindKernField(BoundExpression receiver, Token name, BoundAggregate? owner)
    {
        for (var type = receiver.Type.Aggregate; type is not null; type = type.BaseClass)
        {
            if (!aggregateScopes[type].Fields.TryGetValue(name.Text, out var field))
                continue;
            CheckAccess(name, "Field", field.Visibility, type, receiver.Type.Aggregate, owner);
            return new BoundFieldPlace(receiver, field, BoundSpan.From(name));
        }
        return null;
    }

    private static void CheckAccess(Token name, string member, MemberVisibility visibility, BoundAggregate declaring,
        BoundAggregate? receiver, BoundAggregate? owner)
    {
        if (visibility == MemberVisibility.Private && declaring != owner)
            throw Error(name, $"{member} '{declaring.Name}.{name.Text}' is private.");
        if (visibility != MemberVisibility.Protected)
            return;

        if (owner is null || !IsSameOrDerived(owner, declaring))
            throw Error(name, $"{member} '{declaring.Name}.{name.Text}' is protected.");
        if (!IsSameOrDerived(receiver, owner))
            throw Error(name, $"Protected {member.ToLowerInvariant()} '{declaring.Name}.{name.Text}' requires a receiver of type '{owner.Name}' or a subclass.");
    }

    private BoundExpression BindInvocation(InvocationSyntax call, RoutineScope scope, int depth)
    {
        var span = BoundSpan.From(call.Token);
        if (call is NewSyntax creation)
        {
            var className = creation.ClassName;
            if (TryResolveKernType(className, scope.File) is { } kernType)
            {
                if (kernType.Interface is not null)
                    throw Error(creation.Token, $"Cannot instantiate interface '{className}'.");
                if (kernType.Aggregate is { } agg)
                    return new BoundNew(agg, BindKernArguments(agg.Constructor, call.Arguments, span, scope, depth), span);
                throw Error(creation.Token, $"Unknown Kern class '{className}'.");
            }

            if (FindClrTypeWithImports(className, scope.File) is { } clrType)
            {
                if (!IsPublicType(clrType) || clrType.IsInterface || clrType.IsAbstract || clrType.IsGenericType || clrType.ContainsGenericParameters)
                    throw Error(creation.Token, $"Cannot instantiate CLR type '{clrType.FullName}'.");
                if (clrType.IsByRefLike)
                    throw Error(creation.Token, $"Byref-like CLR type '{clrType.FullName}' is not supported.");
                var (ctor, args) = BindClrConstructor(clrType, call.Arguments, span, creation.Token, scope, depth, allowProtected: false);
                var resultType = ImportClrTypeDirect(clrType, isNullable: false, elementIsNullable: false);
                return new BoundNewClr(ctor, clrType, args, resultType, span);
            }

            throw Error(creation.Token, $"Unknown Kern class '{className}'.");
        }

        if (call is MemberCallSyntax member)
            return BindInstanceCall(call, member.Method, BindExpression(member.Receiver, scope, depth + 1), scope, depth);

        var name = ((CallSyntax)call).Callee;
        if (!name.IsQualified)
        {
            if (TryResolveUnqualifiedFunction(name.First, scope.File) is { } function)
                return new BoundCall(function, null, BindKernArguments(function, call.Arguments, span, scope, depth), span);

            if (name.First.Text != "print")
                throw Error(name.First, $"Unknown function '{name.First.Text}'.");
            if (call.Arguments.Count != 1)
                throw Error(name.First, "'print' takes exactly one argument.");

            var argument = BindExpression(call.Arguments[0], scope);
            if (argument.Type.IsVoid)
                throw Error(call.Arguments[0].Token, "Cannot print a void value.");
            var code = ClrPrintCode(argument.Type, call.Arguments[0].Token);
            if (code is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16)
                code = PrimitiveTypeCode.Int32;
            if (!printMethods.TryGetValue(code, out var method))
            {
                var console = FindClrType("System.Console", name.First)
                    ?? throw Error(name.First, "Missing .NET type 'System.Console'.");
                var paramType = code == PrimitiveTypeCode.Object ? KernType.Object.AsNullable : new KernType(code);
                method = BindClrMethodOverload(console, nameof(Console.WriteLine), [argument], [paramType], name.First, instance: false, owner: null).Method;
                printMethods.Add(code, method);
            }
            var finalArg = argument.Type.IsValueType && code == PrimitiveTypeCode.Object
                ? new BoundBox(argument, KernType.Object)
                : argument;
            return new BoundClrCall(method, method.DeclaringType!, null, [finalArg], KernType.Void, span);
        }

        var methodName = name.Suffix[^1];
        if (scope.Names.Find(name.First.Text) is not null || name.First.Text == "self")
            return BindInstanceCall(call, methodName, BindName(name, scope, name.Suffix.Count - 1), scope, depth);

        var receiverParts = name.Suffix.Count - 1;
        var receiverQName = new QualifiedName(name.First, name.Suffix.Take(receiverParts).ToArray());

        // Check qualified Kern module function call (e.g. Math.add(...) or Alias.add(...)).
        if (TryResolveModule(receiverQName, scope.File) is { } targetModule &&
            targetModule.Functions.TryGetValue(methodName.Text, out var modFunc))
        {
            return new BoundCall(modFunc, null, BindKernArguments(modFunc, call.Arguments, span, scope, depth), span);
        }

        // Check CLR static call (including imported CLR namespaces & aliases).
        if (FindClrTypeWithImports(receiverQName, scope.File) is { } clrTypeStatic)
            return BindClrCall(call, methodName.Text, clrTypeStatic, null, scope, depth);

        if (TryResolveEnumMember(name, receiverParts, scope.File, out var enumReceiver, out var enumConsumed))
        {
            for (var i = enumConsumed; i < receiverParts; i++)
                enumReceiver = BindMember(enumReceiver, name.Suffix[i], scope.Routine.Owner, scope.File);
            return BindInstanceCall(call, methodName, enumReceiver, scope, depth);
        }

        if (BindStaticMember(name, receiverParts, scope.File, write: false, scope.Routine.Owner, out var consumed) is { } receiver)
        {
            for (var i = consumed; i < receiverParts; i++)
                receiver = BindMember(receiver, name.Suffix[i], scope.Routine.Owner, scope.File);
            return BindInstanceCall(call, methodName, receiver, scope, depth);
        }

        throw Error(name.First, $"Unknown .NET type '{receiverQName}'.");
    }

    private (ConstructorInfo? Constructor, BoundExpression[] Arguments) BindClrConstructor(Type clrType,
        IReadOnlyList<ExpressionSyntax> arguments, BoundSpan site, Token token, RoutineScope scope, int depth, bool allowProtected)
    {
        if (clrType.IsValueType && arguments.Count == 0)
        {
            var parameterless = clrType.GetConstructor(BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
            return (parameterless, []);
        }

        ConstructorInfo[] ctors;
        try
        {
            ctors = clrType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{clrType.FullName}'", site.Start);
        }

        // Pre-filter constructors with matching arity to provide contextual literal typing when unambiguous.
        var arityMatches = ctors.Where(c =>
            c.GetParameters().Length == arguments.Count &&
            (c.IsPublic || (allowProtected && (c.IsFamily || c.IsFamilyOrAssembly)))).ToArray();
        var boundArgs = BindClrCallArguments(arguments, arityMatches, scope, depth);

        ConstructorInfo? best = null;
        int[]? bestRanks = null;
        var ambiguous = false;
        string? unsupportedReason = null;
        BoundExpression[]? bestConverted = null;

        foreach (var ctor in arityMatches)
        {
            if (!TryImportParameterTypes(ctor.GetParameters(), out var paramTypes, out var reason))
            {
                unsupportedReason ??= reason;
                continue;
            }
            var ranks = ScoreOverload(boundArgs, paramTypes);
            if (ranks is null)
                continue;
            var cmp = bestRanks is null ? -1 : CompareRanks(ranks, bestRanks);
            if (cmp < 0)
            {
                best = ctor;
                bestRanks = ranks;
                ambiguous = false;
                bestConverted = ConvertArguments(boundArgs, paramTypes);
            }
            else if (cmp == 0)
            {
                ambiguous = true;
            }
        }

        if (ambiguous)
            throw Error(site, $"Ambiguous constructor for CLR type '{clrType.FullName}'.");
        if (best is null)
        {
            if (unsupportedReason is not null)
                throw Error(site, $"Constructor for CLR type '{clrType.FullName}' has an unsupported signature: {unsupportedReason}.");
            throw Error(site, $"No supported constructor for CLR type '{clrType.FullName}' matches the argument types.");
        }
        return (best, bestConverted!);
    }

    private BoundExpression BindInstanceCall(InvocationSyntax call, Token name, BoundExpression receiver, RoutineScope scope, int depth)
    {
        var span = BoundSpan.From(name);
        if (receiver.Type.IsNullableValueType)
            return BindNullableMethodCall(call, name, receiver, scope, depth);

        if (receiver.Type.IsNullable)
            throw Error(name, $"Cannot call method '{name.Text}' on nullable type '{receiver.Type}'.");

        if (receiver.Type.Interface is { } contract)
        {
            if (!contract.Methods.TryGetValue(name.Text, out var signature))
                throw Error(name, $"Type '{contract.Name}' has no method '{name.Text}'.");
            return new BoundCall(signature, receiver, BindKernArguments(signature, call.Arguments, span, scope, depth), span);
        }

        if (FindMethod(receiver.Type.Aggregate, name.Text) is { } method)
        {
            CheckAccess(name, "Method", method.Visibility, method.Owner!, receiver.Type.Aggregate, scope.Routine.Owner);
            return new BoundCall(method, receiver, BindKernArguments(method, call.Arguments, span, scope, depth), span);
        }

        if (receiver.Type.Aggregate is { IsStruct: true } || receiver.Type.Enum is not null || receiver.Type.ArrayDepth != 0)
            throw Error(name, $"Type '{receiver.Type}' has no method '{name.Text}'.");

        var clrReceiverType = receiver.Type.Aggregate is { } agg
            ? GetEffectiveClrBase(agg) ?? ClrReceiverType(receiver.Type, name)
            : ClrReceiverType(receiver.Type, name);
        return BindClrCall(call, name.Text, clrReceiverType, receiver, scope, depth);
    }

    private BoundExpression BindNullableMethodCall(InvocationSyntax call, Token name, BoundExpression receiver, RoutineScope scope, int depth)
    {
        var inner = receiver.Type.NonNullable;
        var span = BoundSpan.From(name);
        if (name.Text == "GetValueOrDefault")
        {
            if (call.Arguments.Count == 0)
            {
                var method = typeof(Nullable<>).GetMethod("GetValueOrDefault", Type.EmptyTypes)!;
                return new BoundClrCall(method, typeof(Nullable<>), receiver, [], inner, span);
            }
            if (call.Arguments.Count == 1)
            {
                var defaultVal = BindExpression(call.Arguments[0], scope, depth + 1, expectedType: inner);
                defaultVal = RequireType(call.Arguments[0].Token, inner, defaultVal, "Argument");
                var method = typeof(Nullable<>).GetMethods().First(m => m.Name == "GetValueOrDefault" && m.GetParameters().Length == 1);
                return new BoundClrCall(method, typeof(Nullable<>), receiver, [defaultVal], inner, span);
            }
            throw Error(name, "'GetValueOrDefault' accepts 0 or 1 argument.");
        }
        throw Error(name, $"Nullable value type '{receiver.Type}' has no method '{name.Text}'.");
    }

    private BoundRoutine? FindMethod(BoundAggregate? type, string name)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (aggregateScopes[type].Methods.TryGetValue(name, out var method))
                return method;
        }
        return null;
    }

    private BoundExpression[] BindKernArguments(BoundRoutine routine, IReadOnlyList<ExpressionSyntax> arguments,
        BoundSpan site, RoutineScope scope, int depth)
    {
        var parameters = routine.Parameters;
        if (arguments.Count != parameters.Count)
        {
            var detail = parameters.Count == 0 ? "takes no arguments" : $"expects {parameters.Count} argument(s), got {arguments.Count}";
            var target = routine.Interface is { } contract ? $"Method '{contract.Name}.{routine.Name}'"
                : routine.Owner is null ? $"Function '{routine.Name}'"
                : routine.IsConstructor ? $"Constructor for '{routine.Owner.Name}'" : $"Method '{routine.Owner.Name}.{routine.Name}'";
            throw Error(site, $"{target} {detail}.");
        }

        if (arguments.Count == 0)
            return [];
        var bound = new BoundExpression[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            var parameter = parameters[i];
            var argument = arguments[i];
            var value = BindExpression(argument, scope, depth + 1, expectedType: parameter.Type);
            if (!IsAssignable(parameter.Type, value.Type))
                throw Error(argument.Token, $"Argument '{parameter.Name}' requires {parameter.Type}, found {value.Type}.");
            bound[i] = ConvertAssignable(parameter.Type, value);
        }
        return bound;
    }

    private BoundExpression[] BindClrCallArguments(IReadOnlyList<ExpressionSyntax> arguments,
        IReadOnlyList<MethodBase> arityCandidates, RoutineScope scope, int depth)
    {
        if (arguments.Count == 0)
            return [];
        var result = new BoundExpression[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            KernType? hint = null;
            if (arityCandidates.Count == 1)
            {
                var p = arityCandidates[0].GetParameters()[i];
                if (TryImportClrType(p.ParameterType, NullableMetadata.IsParameterNullable(p),
                        NullableMetadata.IsArrayElementNullable(p), out var pType, out _))
                    hint = pType;
            }
            result[i] = BindExpression(arguments[i], scope, depth + 1, expectedType: hint);
        }
        return result;
    }

    private BoundClrCall BindClrCall(InvocationSyntax call, string name, Type type, BoundExpression? receiver, RoutineScope scope, int depth)
    {
        MethodInfo[] candidates;
        try
        {
            var flags = BindingFlags.Public | (receiver is null
                ? BindingFlags.Static | BindingFlags.FlattenHierarchy
                : BindingFlags.Instance | BindingFlags.NonPublic);
            candidates = type.GetMember(name, MemberTypes.Method, flags)
                .OfType<MethodInfo>()
                .Where(m => m.GetParameters().Length == call.Arguments.Count && IsClrMemberAccessible(m, type, scope.Routine.Owner))
                .ToArray();
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{type.FullName}.{name}'", call.Token.Position);
        }

        // For an interface receiver, also inspect inherited interfaces.
        if (receiver is not null && type.IsInterface)
        {
            var extra = new List<MethodInfo>(candidates);
            foreach (var iface in type.GetInterfaces())
            {
                try
                {
                    extra.AddRange(iface.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .Where(m => m.Name == name && m.GetParameters().Length == call.Arguments.Count));
                }
                catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
                {
                    throw AssemblyReferences.DescribeLoadError(error, $"'{iface.FullName}.{name}'", call.Token.Position);
                }
            }
            candidates = extra.ToArray();
        }

        var boundArgs = BindClrCallArguments(call.Arguments, candidates, scope, depth);
        var (method, result, converted) = BindClrMethodOverload(type, name, boundArgs, null, call.Token,
            instance: receiver is not null, owner: scope.Routine.Owner, prefiltered: candidates);
        return new BoundClrCall(method, type, receiver, converted, result, BoundSpan.From(call.Token));
    }

    private (MethodInfo Method, KernType Result, BoundExpression[] Arguments) BindClrMethodOverload(
        Type type, string name, BoundExpression[] arguments, KernType[]? exactSignature,
        Token site, bool instance, BoundAggregate? owner, MethodInfo[]? prefiltered = null)
    {
        MethodInfo[] candidates;
        if (prefiltered is not null)
        {
            candidates = prefiltered;
        }
        else
        {
            var flags = BindingFlags.Public | (instance ? BindingFlags.Instance | BindingFlags.NonPublic : BindingFlags.Static | BindingFlags.FlattenHierarchy);
            candidates = type.GetMember(name, MemberTypes.Method, flags)
                .OfType<MethodInfo>()
                .Where(m => m.GetParameters().Length == arguments.Length && IsClrMemberAccessible(m, type, owner))
                .ToArray();
        }

        MethodInfo? best = null;
        KernType bestResult = KernType.Void;
        int[]? bestRanks = null;
        BoundExpression[]? bestConverted = null;
        var ambiguous = false;
        string? unsupportedReason = null;

        foreach (var method in candidates)
        {
            if (method.IsGenericMethod || method.ContainsGenericParameters || (method.CallingConvention & CallingConventions.VarArgs) != 0)
            {
                unsupportedReason ??= method.IsGenericMethod ? "generic methods are not supported" : "varargs methods are not supported";
                continue;
            }

            if (!TryImportClrMethodSignature(method, site.Position, out var paramTypes, out var candidateResult, out var reason))
            {
                unsupportedReason ??= reason;
                continue;
            }

            int[]? ranks;
            if (exactSignature is not null)
            {
                if (!SameTypesExact(exactSignature, paramTypes))
                    continue;
                ranks = new int[paramTypes.Length];
            }
            else
            {
                ranks = ScoreOverload(arguments, paramTypes);
                if (ranks is null)
                    continue;
            }

            var cmp = bestRanks is null ? -1 : CompareRanks(ranks, bestRanks);
            if (cmp < 0)
            {
                best = method;
                bestResult = candidateResult;
                bestRanks = ranks;
                ambiguous = false;
                bestConverted = ConvertArguments(arguments, paramTypes);
            }
            else if (cmp == 0)
            {
                ambiguous = true;
            }
        }

        if (ambiguous)
            throw Error(site, $"Ambiguous {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}'.");
        if (best is null)
        {
            if (unsupportedReason is not null && exactSignature is null)
                throw Error(site, $"No supported {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}' ({unsupportedReason}).");
            throw Error(site, $"No supported {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}' matches the argument types.");
        }
        return (best, bestResult, bestConverted!);
    }

    private static bool SameTypesExact(KernType[] expected, KernType[] actual)
    {
        if (expected.Length != actual.Length)
            return false;
        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i].NonNullable != actual[i].NonNullable || expected[i].ArrayDepth != actual[i].ArrayDepth)
                return false;
        }
        return true;
    }

    private static int[]? ScoreOverload(BoundExpression[] arguments, KernType[] paramTypes)
    {
        var ranks = new int[arguments.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            var arg = arguments[i];
            var param = paramTypes[i];
            if (arg is BoundNull && param.IsNullable)
                ranks[i] = 1;
            else if (arg.Type == param)
                ranks[i] = 0;
            else if (param.IsNullable && !arg.Type.IsNullable && arg.Type == param.NonNullable)
                ranks[i] = 1;
            else if (IsAssignable(param, arg.Type))
                ranks[i] = 2;
            else
                return null;
        }
        return ranks;
    }

    private static int CompareRanks(int[] left, int[] right)
    {
        var leftBetter = false;
        var rightBetter = false;
        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] < right[i])
                leftBetter = true;
            else if (right[i] < left[i])
                rightBetter = true;
        }
        if (leftBetter && !rightBetter)
            return -1;
        if (rightBetter && !leftBetter)
            return 1;
        var sumCmp = left.Sum().CompareTo(right.Sum());
        return sumCmp;
    }

    private static BoundExpression[] ConvertArguments(BoundExpression[] arguments, KernType[] paramTypes)
    {
        if (arguments.Length == 0)
            return [];
        var converted = new BoundExpression[arguments.Length];
        for (var i = 0; i < arguments.Length; i++)
        {
            var arg = arguments[i];
            var param = paramTypes[i];
            converted[i] = arg is BoundNull
                ? new BoundNull(param, arg.Span)
                : ConvertAssignable(param, arg);
        }
        return converted;
    }

    private BoundExpression BindExpression(ExpressionSyntax expression, RoutineScope scope, int depth = 0, KernType? expectedType = null)
    {
        var token = expression.Token;
        if (depth >= ExpressionSyntax.MaxDepth)
            throw Error(token, "Expression exceeds the nesting limit.");

        var span = BoundSpan.From(token);
        switch (expression)
        {
            case NameSyntax name:
                return BindName(name.Name, scope, name.Name.Suffix.Count, write: false,
                    applyNarrowing: expectedType is { IsNullable: false });
            case FieldAccessSyntax field:
                return BindMember(BindExpression(field.Receiver, scope, depth + 1), field.Field, scope.Routine.Owner, scope.File);
            case IndexSyntax index:
                return BindIndex(index, scope, depth);
            case NewArraySyntax array:
                var type = ResolveTypeName(array.Element, scope.File).WithArrayDepth(array.ArrayDepth);
                return new BoundNewArray(type, BindArrayInteger(array.Length, scope, depth, "length"), span);
            case AtomSyntax:
                return BindLiteral(token, span, expectedType);
            case CastSyntax cast:
                return BindCast(cast, scope, depth);
            case InvocationSyntax call:
                var invocation = BindInvocation(call, scope, depth);
                return !invocation.Type.IsVoid ? invocation
                    : throw Error(token, $"Void call '{(call is CallSyntax named ? named.Callee.ToString() : token.Text)}' cannot be used as a value.");
            case UnarySyntax unary:
                return BindUnary(unary, scope, depth, expectedType);
            case BinarySyntax binary:
                return BindBinary(binary, scope, depth, expectedType);
            default:
                throw Error(token, "Unsupported expression.");
        }
    }

    private BoundExpression BindCast(CastSyntax cast, RoutineScope scope, int depth)
    {
        var target = ResolveType(cast.TargetType, scope.File);
        var operand = BindExpression(cast.Operand, scope, depth + 1, expectedType: target);
        var source = operand.Type;
        var span = BoundSpan.From(cast.Keyword);

        if (operand is BoundNull)
        {
            if (!target.IsNullable)
                throw Error(cast.Keyword, $"Cannot cast 'null' to non-nullable type '{target}'.");
            return new BoundNull(target, span);
        }

        if (source == target)
            return operand;

        // T -> T?
        if (target.IsNullable && source == target.NonNullable)
            return source.IsValueType
                ? new BoundConversion(operand, target, ConversionKind.NullableWrap, span)
                : operand;

        // T? -> T
        if (source.IsNullable && target == source.NonNullable)
            return target.IsValueType
                ? new BoundConversion(operand, target, ConversionKind.NullableUnwrap, span)
                : new BoundConversion(operand, target, ConversionKind.NullCheck, span);

        // Numeric -> numeric
        if (source.IsInteger && target.IsInteger)
            return new BoundConversion(operand, target, ConversionKind.NumericChecked, span);
        if (source.IsInteger && target.IsFloatingPoint)
            return new BoundConversion(operand, target, ConversionKind.NumericToFloat, span);
        if (source.IsFloatingPoint && target.IsInteger)
            return new BoundConversion(operand, target, ConversionKind.NumericChecked, span);
        if (source.IsFloatingPoint && target.IsFloatingPoint)
            return new BoundConversion(operand, target, ConversionKind.FloatToFloat, span);

        // Enum <-> Integer
        if (source.IsEnum && target.IsInteger)
            return new BoundConversion(operand, target, ConversionKind.EnumToInt, span);
        if (source.IsInteger && target.IsEnum)
            return new BoundConversion(operand, target, ConversionKind.IntToEnum, span);

        // Boxing / unboxing / reference casts
        var srcNonNull = source.NonNullable;
        var dstNonNull = target.NonNullable;
        if (srcNonNull.IsValueType && dstNonNull.IsReferenceType && IsAssignable(dstNonNull, srcNonNull))
            return new BoundConversion(operand, target, ConversionKind.Box, span);
        if (srcNonNull.IsReferenceType && dstNonNull.IsValueType && IsAssignable(srcNonNull, dstNonNull))
            return new BoundConversion(operand, target, source.IsNullable && !target.IsNullable ? ConversionKind.NullCheckAndCast : ConversionKind.Unbox, span);
        if (srcNonNull.IsReferenceType && dstNonNull.IsReferenceType)
        {
            if (IsAssignable(dstNonNull, srcNonNull))
                return source.IsNullable && !target.IsNullable
                    ? new BoundConversion(operand, target, ConversionKind.NullCheck, span)
                    : operand;
            if (IsAssignable(srcNonNull, dstNonNull) || dstNonNull.Interface is not null || srcNonNull.Interface is not null ||
                dstNonNull.ClrType is { IsInterface: true } || srcNonNull.ClrType is { IsInterface: true })
                return new BoundConversion(operand, target,
                    source.IsNullable && !target.IsNullable ? ConversionKind.NullCheckAndCast : ConversionKind.ReferenceCast, span);
        }

        throw Error(cast.Keyword, $"Cannot convert '{source}' to '{target}'.");
    }

    private BoundExpression BindUnary(UnarySyntax unary, RoutineScope scope, int depth, KernType? expectedType)
    {
        var token = unary.Token;
        var span = BoundSpan.From(token);
        var numericHint = expectedType is { IsNumeric: true } ? expectedType : null;
        if (token.Text == "-" && unary.Operand is AtomSyntax { Token.Kind: TokenKind.LiteralNumber } number &&
            ulong.TryParse(number.Token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var magnitude))
        {
            var target = numericHint?.Primitive ?? PrimitiveTypeCode.Int64;
            switch (target)
            {
                case PrimitiveTypeCode.SByte when magnitude == 128UL:
                    return new BoundInteger(sbyte.MinValue, new KernType(PrimitiveTypeCode.SByte), span);
                case PrimitiveTypeCode.Int16 when magnitude == 32768UL:
                    return new BoundInteger(short.MinValue, new KernType(PrimitiveTypeCode.Int16), span);
                case PrimitiveTypeCode.Int32 when magnitude == 1UL << 31:
                    return new BoundInteger(int.MinValue, new KernType(PrimitiveTypeCode.Int32), span);
                case PrimitiveTypeCode.Int64 when magnitude == 1UL << 63:
                    return new BoundInteger(long.MinValue, new KernType(PrimitiveTypeCode.Int64), span);
                case PrimitiveTypeCode.Byte or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt64:
                    throw Error(token, $"Numeric literal '-{number.Token.Text}' is out of range for {target}.");
            }
        }

        var operand = BindExpression(unary.Operand, scope, depth + 1, expectedType: numericHint);
        if (token.Text == "!")
        {
            if (operand.Type != KernType.Boolean)
                throw Error(token, "Operator '!' requires a Boolean operand.");
            return new BoundLogicalNot(operand, span);
        }
        if (!operand.Type.IsNumeric)
            throw Error(token, $"Operator '{token.Text}' requires a numeric operand.");
        if (token.Text == "-" && operand.Type.IsUnsignedInteger)
            throw Error(token, $"Operator '-' cannot be applied to unsigned type {operand.Type}.");
        return token.Text == "-" ? new BoundNegation(operand, span) : operand;
    }

    private BoundExpression BindBinary(BinarySyntax binary, RoutineScope scope, int depth, KernType? expectedType)
    {
        var token = binary.Token;
        var span = BoundSpan.From(token);
        var numericHint = expectedType is { IsNumeric: true } ? expectedType : null;

        if (token.Text is "&&" or "||")
        {
            var leftBool = BindExpression(binary.Left, scope, depth + 1);
            var (lt, lf) = ExtractNullNarrowing(binary.Left, scope);
            var saved = new HashSet<BoundVariable>(scope.NarrowedNonNull);
            scope.NarrowedNonNull.UnionWith(token.Text == "&&" ? lt : lf);
            var rightBool = BindExpression(binary.Right, scope, depth + 1);
            scope.NarrowedNonNull = saved;
            if (leftBool.Type != KernType.Boolean || rightBool.Type != KernType.Boolean)
                throw Error(token, $"Operator '{token.Text}' requires two Boolean operands.");
            return new BoundBinary(leftBool, token.Text == "&&" ? BoundBinaryOperator.LogicalAnd : BoundBinaryOperator.LogicalOr,
                rightBool, KernType.Boolean, span);
        }

        if (token.Text is "==" or "!=")
        {
            var equal = token.Text == "==";
            var leftIsNull = IsNullLiteral(binary.Left);
            var rightIsNull = IsNullLiteral(binary.Right);
            if (leftIsNull && rightIsNull)
                return new BoundInteger(equal ? 1 : 0, KernType.Boolean, span);
            if (rightIsNull)
            {
                var l = BindExpression(binary.Left, scope, depth + 1);
                if (!l.Type.IsNullable)
                    throw Error(token, $"Cannot compare non-nullable type '{l.Type}' with 'null'.");
                return new BoundBinary(l, equal ? BoundBinaryOperator.Equal : BoundBinaryOperator.NotEqual,
                    new BoundNull(l.Type, BoundSpan.From(binary.Right.Token)), KernType.Boolean, span);
            }
            if (leftIsNull)
            {
                var r = BindExpression(binary.Right, scope, depth + 1);
                if (!r.Type.IsNullable)
                    throw Error(token, $"Cannot compare non-nullable type '{r.Type}' with 'null'.");
                return new BoundBinary(new BoundNull(r.Type, BoundSpan.From(binary.Left.Token)),
                    equal ? BoundBinaryOperator.Equal : BoundBinaryOperator.NotEqual, r, KernType.Boolean, span);
            }

            var leftEq = BindExpression(binary.Left, scope, depth + 1);
            var rightHint = leftEq.Type.NonNullable.IsInteger && IsNumericLiteral(binary.Right)
                ? leftEq.Type.NonNullable
                : (KernType?)null;
            var rightEq = BindExpression(binary.Right, scope, depth + 1, expectedType: rightHint);
            if (rightEq.Type.NonNullable.IsInteger && IsNumericLiteral(binary.Left) && leftEq.Type != rightEq.Type)
                leftEq = BindExpression(binary.Left, scope, depth + 1, expectedType: rightEq.Type.NonNullable);
            var eqSame = leftEq.Type == rightEq.Type;
            var eqSameBase = leftEq.Type.NonNullable == rightEq.Type.NonNullable &&
                (leftEq.Type.IsNullable || rightEq.Type.IsNullable);
            if (eqSameBase)
            {
                var unified = leftEq.Type.AsNullable;
                leftEq = ConvertAssignable(unified, leftEq);
                rightEq = ConvertAssignable(unified, rightEq);
                eqSame = true;
            }
            if (eqSame && leftEq.Type.NonNullable.Primitive == PrimitiveTypeCode.String && leftEq.Type.ArrayDepth == 0)
            {
                var stringType = ClrReceiverType(KernType.String, token);
                var (method, result, _) = BindClrMethodOverload(stringType, nameof(string.Equals), [leftEq, rightEq],
                    [KernType.String.AsNullable, KernType.String.AsNullable], token, instance: false, owner: null);
                var call = new BoundClrCall(method, stringType, null, [leftEq, rightEq], result, span);
                return equal ? call : new BoundLogicalNot(call, span);
            }
            if (eqSame && (leftEq.Type.IsNumeric || leftEq.Type.IsNullableValueType || leftEq.Type.Primitive == PrimitiveTypeCode.Char ||
                leftEq.Type == KernType.Boolean || leftEq.Type.IsEnum || leftEq.Type.IsReferenceType))
                return new BoundBinary(leftEq, equal ? BoundBinaryOperator.Equal : BoundBinaryOperator.NotEqual,
                    rightEq, KernType.Boolean, span);
            throw Error(token, $"Operator '{token.Text}' requires matching numeric, Char, Boolean, String, or enum types.");
        }

        var left = BindExpression(binary.Left, scope, depth + 1, expectedType: numericHint);
        var right = BindExpression(binary.Right, scope, depth + 1, expectedType: numericHint);
        var sameType = left.Type == right.Type;
        var numeric = sameType && left.Type.IsNumeric;
        var chars = sameType && left.Type.Primitive == PrimitiveTypeCode.Char && !left.Type.IsNullable && left.Type.ArrayDepth == 0;

        if (token.Text is "<" or "<=" or ">" or ">=")
        {
            if (!numeric && !chars)
                throw Error(token, $"Operator '{token.Text}' requires matching numeric or Char types.");
            var relation = token.Text switch
            {
                "<" => BoundBinaryOperator.Less,
                "<=" => BoundBinaryOperator.LessOrEqual,
                ">" => BoundBinaryOperator.Greater,
                _ => BoundBinaryOperator.GreaterOrEqual,
            };
            return new BoundBinary(left, relation, right, KernType.Boolean, span);
        }

        if (!numeric)
            throw Error(token, $"Operator '{token.Text}' requires two numbers of the same type.");
        var arithmetic = token.Text switch
        {
            "+" => BoundBinaryOperator.Add,
            "-" => BoundBinaryOperator.Subtract,
            "*" => BoundBinaryOperator.Multiply,
            "/" => BoundBinaryOperator.Divide,
            "%" => BoundBinaryOperator.Remainder,
            _ => throw Error(token, $"Unsupported operator '{token.Text}'."),
        };
        return new BoundBinary(left, arithmetic, right, left.Type, span);
    }

    private static PrimitiveTypeCode ClrPrintCode(KernType value, Token site)
    {
        if (value.ArrayDepth == 0 && !value.IsNullable && value.Primitive is not (default(PrimitiveTypeCode) or PrimitiveTypeCode.Void))
            return value.Primitive;
        if (value.Primitive == PrimitiveTypeCode.String && value.ArrayDepth == 0)
            return PrimitiveTypeCode.String;
        if (value.IsReferenceType || value.IsNullableValueType)
            return PrimitiveTypeCode.Object;
        throw Error(site, $"Kern type '{value}' cannot be passed as a .NET argument.");
    }

    private static BoundVariable FindVariable(Token name, RoutineScope scope) =>
        scope.Names.Find(name.Text) ?? throw Error(name, $"Unknown variable '{name.Text}'.");

    private KernType ResolveType(TypeSyntax type, FileContext file) =>
        ResolveTypeName(type.Name, file).WithArrayDepth(type.ArrayDepth, type.IsNullable, type.ElementIsNullable);

    private KernType ResolveTypeName(QualifiedName name, FileContext file)
    {
        if (TryResolveKernType(name, file) is { } kernType)
            return kernType;

        if (!name.IsQualified)
        {
            var primitive = name.First.Text switch
            {
                "i8" => PrimitiveTypeCode.SByte,
                "u8" => PrimitiveTypeCode.Byte,
                "i16" => PrimitiveTypeCode.Int16,
                "u16" => PrimitiveTypeCode.UInt16,
                "i32" => PrimitiveTypeCode.Int32,
                "u32" => PrimitiveTypeCode.UInt32,
                "i64" => PrimitiveTypeCode.Int64,
                "u64" => PrimitiveTypeCode.UInt64,
                "f32" => PrimitiveTypeCode.Single,
                "f64" => PrimitiveTypeCode.Double,
                "bool" => PrimitiveTypeCode.Boolean,
                "char" => PrimitiveTypeCode.Char,
                "string" => PrimitiveTypeCode.String,
                "object" => PrimitiveTypeCode.Object,
                _ => default,
            };
            if (primitive != default)
                return new KernType(primitive);
        }

        if (FindClrTypeWithImports(name, file) is { } clrType)
        {
            if (TryImportClrType(clrType, isNullable: false, elementIsNullable: false, out var imported, out var reason))
                return imported;
            throw Error(name.First, $"Unknown or unsupported type '{name}' ({reason}).");
        }

        throw Error(name.First, $"Unknown or unsupported type '{name}'.");
    }

    private KernType? TryResolveKernType(QualifiedName name, FileContext file)
    {
        if (!name.IsQualified)
        {
            var id = name.First.Text;
            if (file.Module.TryGetType(id, out var local))
                return local;

            KernType? match = null;
            ModuleScope? matchedModule = null;
            foreach (var import in file.Imports)
            {
                if (!modules.TryGetValue(import.FullName, out var imported) || !imported.TryGetType(id, out var candidate))
                    continue;
                if (match is not null && match.Value != candidate)
                    throw Error(name.First, $"Ambiguous type '{id}' imported from modules '{matchedModule!.DisplayName}' and '{imported.DisplayName}'.");
                match = candidate;
                matchedModule = imported;
            }
            return match;
        }

        var modulePrefix = new QualifiedName(name.First, name.Suffix.Take(name.Suffix.Count - 1).ToArray());
        var typeName = name.Suffix[^1].Text;
        if (TryResolveModule(modulePrefix, file) is { } target && target.TryGetType(typeName, out var qualified))
            return qualified;
        return null;
    }

    private BoundEnum? TryResolveKernEnum(QualifiedName name, FileContext file) =>
        TryResolveKernType(name, file)?.Enum;

    private BoundRoutine? TryResolveUnqualifiedFunction(Token name, FileContext file)
    {
        if (file.Module.Functions.TryGetValue(name.Text, out var local))
            return local;

        BoundRoutine? match = null;
        ModuleScope? matchedModule = null;
        foreach (var import in file.Imports)
        {
            if (!modules.TryGetValue(import.FullName, out var imported) || !imported.Functions.TryGetValue(name.Text, out var candidate))
                continue;
            if (match is not null && match != candidate)
                throw Error(name, $"Ambiguous function '{name.Text}' imported from modules '{matchedModule!.DisplayName}' and '{imported.DisplayName}'.");
            match = candidate;
            matchedModule = imported;
        }
        return match;
    }

    private ModuleScope? TryResolveModule(QualifiedName prefix, FileContext file)
    {
        var full = prefix.ToString();
        if (modules.TryGetValue(full, out var direct))
            return direct;

        if (!prefix.IsQualified)
        {
            ModuleScope? match = null;
            foreach (var import in file.Imports)
            {
                if (import.PrefixName != prefix.First.Text)
                    continue;
                if (!modules.TryGetValue(import.FullName, out var imported))
                    continue;
                if (match is not null && match != imported)
                    throw Error(prefix.First, $"Ambiguous module alias '{prefix.First.Text}'.");
                match = imported;
            }
            return match;
        }

        // Alias.NestedModule or similar — only direct alias supported at root segment.
        return null;
    }

    private Type? FindClrTypeWithImports(QualifiedName name, FileContext file)
    {
        var full = name.ToString();
        if (FindClrType(full, name.First) is { } direct)
            return direct;

        // Check imported CLR namespaces (e.g. `import System.IO` -> `File`).
        Type? match = null;
        foreach (var import in file.Imports)
        {
            if (modules.ContainsKey(import.FullName))
                continue;
            string candidateName;
            if (import.HasAlias && name.IsQualified && name.First.Text == import.PrefixName)
                candidateName = import.FullName + "." + string.Join(".", name.Suffix.Select(static s => s.Text));
            else if (!import.HasAlias)
                candidateName = import.FullName + "." + full;
            else
                continue;

            var candidate = FindClrType(candidateName, name.First);
            if (candidate is null)
                continue;
            if (match is not null && !KernType.SameClrType(match, candidate))
                throw Error(name.First, $"Ambiguous .NET type '{name}'.");
            match = candidate;
        }
        return match;
    }

    private bool ClrNamespaceExists(string ns, Token site)
    {
        if (clrTypeIndex.Count == 0)
        {
            var assembliesToScan = new List<Assembly>(references);
            if (!targetReferences)
            {
                assembliesToScan.Add(typeof(object).Assembly);
                assembliesToScan.Add(typeof(Console).Assembly);
            }
            foreach (var assembly in assembliesToScan)
            {
                Type[] types;
                try
                {
                    types = assembly.GetExportedTypes();
                }
                catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
                {
                    continue;
                }
                foreach (var type in types)
                {
                    if (string.IsNullOrEmpty(type.Namespace))
                        continue;
                    if (!clrTypeIndex.TryGetValue(type.Namespace, out var list))
                    {
                        list = [];
                        clrTypeIndex.Add(type.Namespace, list);
                    }
                    list.Add(type);
                }
            }
        }
        return clrTypeIndex.ContainsKey(ns);
    }

    private Type? FindClrType(string name, Token site)
    {
        var systemName = name.Contains('.') ? name : "System." + name;
        Type? match = null;
        if (!targetReferences)
        {
            match = typeof(object).Assembly.GetType(systemName) ?? typeof(Console).Assembly.GetType(systemName);
            if (!IsPublicType(match))
                match = null;
        }
        foreach (var assembly in references)
        {
            Type? candidate;
            try
            {
                candidate = assembly.GetType(targetReferences ? systemName : name);
            }
            catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
            {
                throw AssemblyReferences.DescribeLoadError(error, $"'{name}'", site.Position);
            }
            // A forwarded type belongs to its defining assembly, not the forwarding reference.
            if (!IsPublicType(candidate) || (!targetReferences && candidate!.Assembly != assembly))
                continue;
            if (match is not null && match != candidate)
                throw Error(site, $"Ambiguous .NET type '{name}' in '{match.Assembly.FullName}' and '{assembly.FullName}'.");
            match = candidate;
        }
        return match;
    }

    private static bool IsPublicType(Type? type)
    {
        if (type is null)
            return false;
        return type.IsPublic || (type.IsNestedPublic && IsPublicType(type.DeclaringType));
    }

    private bool TryImportParameterTypes(ParameterInfo[] parameters, out KernType[] types, out string reason)
    {
        types = new KernType[parameters.Length];
        reason = "";
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            if (!TryImportClrType(p.ParameterType, NullableMetadata.IsParameterNullable(p),
                    NullableMetadata.IsArrayElementNullable(p), out types[i], out var inner))
            {
                reason = $"parameter '{p.Name}': {inner}";
                return false;
            }
        }
        return true;
    }

    private bool TryImportClrMethodSignature(MethodInfo method, SourcePosition position, out KernType[] paramTypes, out KernType returnType)
        => TryImportClrMethodSignature(method, position, out paramTypes, out returnType, out _);

    private bool TryImportClrMethodSignature(MethodInfo method, SourcePosition position, out KernType[] paramTypes, out KernType returnType, out string reason)
    {
        paramTypes = [];
        returnType = KernType.Void;
        reason = "";
        try
        {
            if (method.IsGenericMethod || method.ContainsGenericParameters)
            {
                reason = "generic methods are not supported";
                return false;
            }
            if ((method.CallingConvention & CallingConventions.VarArgs) != 0)
            {
                reason = "varargs methods are not supported";
                return false;
            }
            if (method.ReturnParameter.GetRequiredCustomModifiers().Length > 0)
            {
                reason = "required custom modifiers are not supported";
                return false;
            }
            if (IsClrVoid(method.ReturnType))
            {
                returnType = KernType.Void;
            }
            else if (!TryImportClrType(method.ReturnType, NullableMetadata.IsReturnNullable(method),
                         NullableMetadata.IsArrayElementNullable(method), out returnType, out var retReason))
            {
                reason = $"return type: {retReason}";
                return false;
            }

            var parameters = method.GetParameters();
            paramTypes = new KernType[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                if (p.GetRequiredCustomModifiers().Length > 0)
                {
                    reason = $"parameter '{p.Name}' has required custom modifiers";
                    return false;
                }
                if (!TryImportClrType(p.ParameterType, NullableMetadata.IsParameterNullable(p),
                        NullableMetadata.IsArrayElementNullable(p), out paramTypes[i], out var pReason))
                {
                    reason = $"parameter '{p.Name}': {pReason}";
                    return false;
                }
            }
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{method.DeclaringType?.FullName}.{method.Name}'", position);
        }
    }

    private bool TryImportClrType(Type type, bool isNullable, bool elementIsNullable, out KernType result, out string reason)
    {
        result = default;
        reason = "";

        if (type.IsByRef) { reason = "byref types are not supported"; return false; }
        if (type.IsPointer) { reason = "pointer types are not supported"; return false; }
        if (type.IsFunctionPointer) { reason = "function pointer types are not supported"; return false; }
        if (type.IsByRefLike) { reason = $"byref-like type '{type.FullName}' is not supported"; return false; }
        if (type.IsGenericParameter) { reason = "generic type parameters are not supported"; return false; }

        if (type.IsArray)
        {
            if (type.GetArrayRank() != 1 || !type.Name.EndsWith("[]", StringComparison.Ordinal))
            {
                reason = "only single-dimensional SZ arrays are supported";
                return false;
            }
            var depth = 0;
            var element = type;
            while (element.IsArray && element.GetElementType() is { } inner)
            {
                depth++;
                element = inner;
            }
            if (!TryImportClrType(element, elementIsNullable, false, out var importedElement, out reason))
                return false;
            result = importedElement.WithArrayDepth(depth, isNullable, importedElement.IsNullable);
            return true;
        }

        if (NullableMetadata.IsNullableValueType(type))
        {
            var inner = type.GetGenericArguments()[0];
            if (!TryImportClrType(inner, isNullable: false, elementIsNullable: false, out var importedInner, out reason))
                return false;
            result = importedInner.AsNullable;
            return true;
        }

        if (type.IsGenericType || type.ContainsGenericParameters)
        {
            reason = $"generic type '{type.FullName}' is not supported";
            return false;
        }

        if (!IsPublicType(type))
        {
            reason = $"type '{type.FullName}' is not public";
            return false;
        }

        result = ImportClrTypeDirect(type, isNullable, elementIsNullable);
        return true;
    }

    private static KernType ImportClrTypeDirect(Type type, bool isNullable, bool elementIsNullable)
    {
        if (ClrValueType(type) is { } code)
        {
            var kern = new KernType(code);
            return isNullable && !kern.IsValueType ? kern.AsNullable : kern;
        }
        return new KernType(default, clrType: type).WithNullability(isNullable && !type.IsValueType, elementIsNullable);
    }

    // Runtime and metadata-only Type objects cannot be compared across contexts.
    private static bool IsCoreAssembly(Type type) =>
        type.Assembly == typeof(object).Assembly || type.Assembly.FullName == typeof(object).Assembly.FullName ||
        (type.Assembly.GetName().Name == "System.Runtime" && type.Assembly.GetName().GetPublicKeyToken() is { Length: > 0 } token && Convert.ToHexString(token) == "B03F5F7F11D50A3A");

    private static bool IsClrVoid(Type type) => type.FullName == "System.Void" && IsCoreAssembly(type);

    private static PrimitiveTypeCode? ClrValueType(Type? type) => type is not null && IsCoreAssembly(type) ? type.FullName switch
    {
        "System.Boolean" => PrimitiveTypeCode.Boolean,
        "System.Char" => PrimitiveTypeCode.Char,
        "System.SByte" => PrimitiveTypeCode.SByte,
        "System.Byte" => PrimitiveTypeCode.Byte,
        "System.Int16" => PrimitiveTypeCode.Int16,
        "System.UInt16" => PrimitiveTypeCode.UInt16,
        "System.Int32" => PrimitiveTypeCode.Int32,
        "System.UInt32" => PrimitiveTypeCode.UInt32,
        "System.Int64" => PrimitiveTypeCode.Int64,
        "System.UInt64" => PrimitiveTypeCode.UInt64,
        "System.Single" => PrimitiveTypeCode.Single,
        "System.Double" => PrimitiveTypeCode.Double,
        "System.String" => PrimitiveTypeCode.String,
        "System.Object" => PrimitiveTypeCode.Object,
        _ => null,
    } : null;

    private Type ClrReceiverType(KernType type, Token site)
    {
        if (type.ClrType is { } clr)
            return clr;
        var runtimeType = type.Aggregate is not null ? typeof(object) : type.ClrPrimitive;
        return targetReferences ? FindClrType(runtimeType.FullName!, site) ?? throw Error(site, $"Missing .NET type '{runtimeType.FullName}'.") : runtimeType;
    }

    private static BoundExpression RequireType(Token name, KernType expected, BoundExpression actual, string subject)
    {
        if (!IsAssignable(expected, actual.Type))
            throw Error(name, $"{subject} '{name.Text}' requires {expected}, found {actual.Type}.");
        return ConvertAssignable(expected, actual);
    }

    private static bool IsAssignable(KernType expected, KernType actual)
    {
        if (actual.IsVoid || expected.IsVoid)
            return false;
        if (expected == actual)
            return true;

        // Implicit widening T -> T?
        if (expected.IsNullable && !actual.IsNullable && expected.NonNullable == actual)
            return true;

        // Non-null check for reference types: cannot assign T? to non-null T.
        if (actual.IsNullable && !expected.IsNullable)
            return false;

        var exp = expected.NonNullable;
        var act = actual.NonNullable;

        // Kern class inheritance
        if (exp.Aggregate is { IsStruct: false } target && IsSameOrDerived(act.Aggregate, target))
            return true;
        // Kern interface implementation
        if (exp.Interface is { } contract && Implements(act.Aggregate, contract))
            return true;
        // Everything (ref & value types) is assignable to System.Object (with boxing for value types).
        if (exp.Primitive == PrimitiveTypeCode.Object && exp.ArrayDepth == 0)
            return true;
        // CLR class inheritance & interface implementation
        if (exp.ClrType is { } clrTarget && exp.ArrayDepth == 0)
        {
            if (act.Aggregate is { } kernAgg)
            {
                if (clrTarget.IsInterface)
                    return ImplementsClrInterface(kernAgg, clrTarget);
                var baseClr = GetEffectiveClrBase(kernAgg);
                return baseClr is not null && IsSameOrDerivedClr(baseClr, clrTarget);
            }
            if (act.ClrType is { } clrAct && act.ArrayDepth == 0)
            {
                if (clrTarget.IsInterface)
                    return ImplementsClrInterface(clrAct, clrTarget);
                return IsSameOrDerivedClr(clrAct, clrTarget);
            }
        }
        return false;
    }

    private static BoundExpression ConvertAssignable(KernType expected, BoundExpression actual)
    {
        if (actual is BoundNull)
            return new BoundNull(expected, actual.Span);
        if (expected.IsNullableValueType && !actual.Type.IsNullable)
            return new BoundConversion(actual, expected, ConversionKind.NullableWrap, actual.Span);
        if ((expected.Interface is not null || expected.ClrType is { IsInterface: true } || expected.Primitive == PrimitiveTypeCode.Object) &&
            actual.Type.IsValueType && !actual.Type.IsNullableValueType)
            return new BoundBox(actual, expected);
        if (expected.Primitive == PrimitiveTypeCode.Object && actual.Type.IsNullableValueType)
            return new BoundBox(actual, expected);
        return actual;
    }

    private static bool Implements(BoundAggregate? type, BoundInterface contract)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (type.Interfaces.Contains(contract))
                return true;
        }
        return false;
    }

    private static bool ImplementsClrInterface(BoundAggregate? type, Type clrInterface)
    {
        for (; type is not null; type = type.BaseClass)
        {
            foreach (var iface in type.ClrInterfaces)
            {
                if (KernType.SameClrType(iface, clrInterface) || ImplementsClrInterface(iface, clrInterface))
                    return true;
            }
            if (type.ClrBaseClass is { } clrBase && ImplementsClrInterface(clrBase, clrInterface))
                return true;
        }
        return false;
    }

    private static bool ImplementsClrInterface(Type type, Type clrInterface)
    {
        if (KernType.SameClrType(type, clrInterface))
            return true;
        try
        {
            foreach (var iface in type.GetInterfaces())
            {
                if (KernType.SameClrType(iface, clrInterface))
                    return true;
            }
        }
        catch (FileNotFoundException) { }
        catch (FileLoadException) { }
        catch (TypeLoadException) { }
        return false;
    }

    private static bool IsSameOrDerived(BoundAggregate? type, BoundAggregate target)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (type == target)
                return true;
        }
        return false;
    }

    private static bool IsSameOrDerivedClr(Type type, Type target)
    {
        for (Type? current = type; current is not null; current = current.BaseType)
        {
            if (KernType.SameClrType(current, target))
                return true;
        }
        return false;
    }

    private static BoundExpression BindLiteral(Token literal, BoundSpan span, KernType? expectedType)
    {
        var text = literal.Text;
        switch (literal.Kind)
        {
            case TokenKind.Keyword when text == "null":
                if (expectedType is null)
                    throw Error(literal, "Cannot infer type of 'null'; specify a nullable type.");
                if (!expectedType.Value.IsNullable)
                    throw Error(literal, $"Cannot assign 'null' to non-nullable type '{expectedType.Value}'.");
                return new BoundNull(expectedType.Value, span);
            case TokenKind.Keyword when text is "true" or "false":
                return new BoundInteger(text == "true" ? 1 : 0, KernType.Boolean, span);
            case TokenKind.LiteralString:
                return new BoundString(DecodeString(text.AsSpan(1, text.Length - 2)), span);
            case TokenKind.LiteralChar:
                return new BoundInteger(text[1] == '\\' ? DecodeEscape(text[2]) : text[1], new KernType(PrimitiveTypeCode.Char), span);
            case TokenKind.LiteralNumber:
            {
                var target = expectedType?.NonNullable;
                var isFloatLiteral = text.Contains('.') || text.Contains('e') || text.Contains('E');
                if (!isFloatLiteral && ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var unsignedValue))
                {
                    var code = target is { IsInteger: true } ? target.Value.Primitive : PrimitiveTypeCode.Int64;
                    var inRange = code switch
                    {
                        PrimitiveTypeCode.SByte => unsignedValue <= (ulong)sbyte.MaxValue,
                        PrimitiveTypeCode.Byte => unsignedValue <= byte.MaxValue,
                        PrimitiveTypeCode.Int16 => unsignedValue <= (ulong)short.MaxValue,
                        PrimitiveTypeCode.UInt16 => unsignedValue <= ushort.MaxValue,
                        PrimitiveTypeCode.Int32 => unsignedValue <= int.MaxValue,
                        PrimitiveTypeCode.UInt32 => unsignedValue <= uint.MaxValue,
                        PrimitiveTypeCode.Int64 => unsignedValue <= long.MaxValue,
                        PrimitiveTypeCode.UInt64 => true,
                        _ => false,
                    };
                    if (!inRange)
                        throw Error(literal, $"Numeric literal '{text}' is out of range for {code}.");
                    return new BoundInteger(unchecked((long)unsignedValue), new KernType(code), span);
                }
                if (isFloatLiteral)
                {
                    if (target is { Primitive: PrimitiveTypeCode.Single })
                    {
                        if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var single) && float.IsFinite(single))
                            return new BoundReal(single, new KernType(PrimitiveTypeCode.Single), span);
                        throw Error(literal, $"Numeric literal '{text}' is out of range for Single.");
                    }
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
                        return new BoundReal(real, new KernType(PrimitiveTypeCode.Double), span);
                }
                throw Error(literal, $"Numeric literal '{text}' is out of range.");
            }
            default:
                throw Error(literal, $"Expected a literal, found '{text}'.");
        }
    }

    private static string DecodeString(ReadOnlySpan<char> contents)
    {
        if (!contents.Contains('\\'))
            return new string(contents);

        var result = new StringBuilder();
        for (var i = 0; i < contents.Length; i++)
            result.Append(contents[i] == '\\' ? DecodeEscape(contents[++i]) : contents[i]);
        return result.ToString();
    }

    private static char DecodeEscape(char c) => c switch
    {
        '0' => '\0',
        'n' => '\n',
        'r' => '\r',
        't' => '\t',
        _ => c,
    };

    private static CompilationException Error(Token token, string message) => Error(BoundSpan.From(token), message);
    private static CompilationException Error(BoundSpan span, string message) =>
        new($"{SourceLocations.Format(span.Start)}{message}");

    private sealed record ClrSetter(MethodInfo Method, Type ReceiverType, BoundExpression? Receiver, BoundExpression? Index,
        KernType Type, BoundSpan Span) : BoundPlace(Type, Span);

    private sealed record ImportEntry(string FullName, string PrefixName, bool HasAlias, Token Site);

    private sealed class FileContext(ModuleScope module, IReadOnlyList<ImportEntry> imports)
    {
        public ModuleScope Module { get; } = module;
        public IReadOnlyList<ImportEntry> Imports { get; } = imports;
    }

    private sealed class ModuleScope(string? name)
    {
        public string? Name { get; } = name;
        public string DisplayName => Name ?? "<default>";
        public Dictionary<string, BoundRoutine> Functions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BoundAggregate> Aggregates { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BoundEnum> Enums { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BoundInterface> Interfaces { get; } = new(StringComparer.Ordinal);

        public bool HasType(string name) =>
            Aggregates.ContainsKey(name) || Enums.ContainsKey(name) || Interfaces.ContainsKey(name);

        public bool TryGetType(string name, out KernType result)
        {
            if (Aggregates.TryGetValue(name, out var agg)) { result = new KernType(default, agg); return true; }
            if (Enums.TryGetValue(name, out var en)) { result = new KernType(default, Enum: en); return true; }
            if (Interfaces.TryGetValue(name, out var iface)) { result = new KernType(default, Interface: iface); return true; }
            result = default;
            return false;
        }
    }

    private sealed class AggregateScope(BoundAggregate type)
    {
        public BoundAggregate Type { get; } = type;
        public Dictionary<string, BoundField> Fields { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BoundRoutine> Methods { get; } = new(StringComparer.Ordinal);
    }

    private sealed class RoutineScope(BoundRoutine routine, FileContext file)
    {
        public BoundRoutine Routine { get; } = routine;
        public FileContext File { get; } = file;
        public bool SelfAvailable { get; set; }
        public int LoopDepth { get; set; }
        public int DeferDepth { get; set; }
        public NameScope Names { get; set; } = new(null);
        public List<BoundVariable> Locals { get; } = [];
        public HashSet<BoundVariable> NarrowedNonNull { get; set; } = [];
    }

    private sealed class NameScope(NameScope? parent)
    {
        private NameScope? Parent { get; } = parent;
        public Dictionary<string, BoundVariable> Variables { get; } = new(StringComparer.Ordinal);

        public BoundVariable? Find(string name)
        {
            for (NameScope? scope = this; scope is not null; scope = scope.Parent)
            {
                if (scope.Variables.TryGetValue(name, out var variable))
                    return variable;
            }
            return null;
        }
    }
}

public sealed class CompilationException(string message) : Exception(message);
