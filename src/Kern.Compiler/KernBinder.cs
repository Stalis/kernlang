using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Text;

namespace Kern.Compiler;

public sealed partial class KernBinder
{
    private readonly Dictionary<string, ModuleScope> modules = new(StringComparer.Ordinal);
    private readonly Monomorphizer monomorphizer = new();
    private readonly Dictionary<BoundAggregate, AggregateScope> aggregateScopes = new();
    private readonly Dictionary<PrimitiveTypeCode, MethodInfo> printMethods = new();
    private readonly IReadOnlyList<Assembly> references;
    private readonly bool targetReferences;
    private readonly List<FileContext> fileContexts = [];
    private readonly Dictionary<string, List<Type>> clrTypeIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, List<MethodInfo>>> clrExtensionMethods = new(StringComparer.Ordinal);
    private readonly Stack<Dictionary<string, BoundTypeParameter>> typeParamScopes = new();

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
        // Phase 1: Register modules, type shells, and generic type parameter shells.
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
                if (declaration.Modifiers.HasFlag(DeclarationModifiers.Abstract) && declaration.Modifiers.HasFlag(DeclarationModifiers.Sealed))
                    throw Error(name, "A class cannot be both abstract and sealed.");
                var type = new BoundAggregate(name.Text, BoundSpan.From(name), declaration.IsStruct, module.Name, declaration.IsRefStruct)
                {
                    Visibility = declaration.Visibility, Modifiers = declaration.Modifiers,
                };
                type.TypeParameters = CreateTypeParameters(declaration.TypeParameters, isMethod: false, owner: type);
                type.ConstParameters = CreateConstParameters(declaration.GenericParameters, file);
                if (!module.HasType(name.Text))
                {
                    module.Aggregates.Add(name.Text, type);
                    aggregateScopes.Add(type, new AggregateScope(type));
                    allAggregates.Add((file, declaration, type));
                    if (type.IsValueGenericTemplate)
                        templateAggregates[type] = (declaration, file);
                }
                else
                {
                    throw Error(name, $"Duplicate {(type.IsStruct ? "struct" : "class")} '{name.Text}'.");
                }
            }

            foreach (var declaration in unit.Enums)
            {
                var enumType = BindEnum(declaration, module, file);
                allEnums.Add((file, declaration, enumType));
            }

            foreach (var declaration in unit.Interfaces)
            {
                var name = declaration.Name;
                if (module.HasType(name.Text))
                    throw Error(name, $"Duplicate type '{name.Text}'.");
                var contract = new BoundInterface(name.Text, module.Name) { Visibility = declaration.Visibility };
                contract.TypeParameters = CreateTypeParameters(declaration.TypeParameters, isMethod: false, owner: contract);
                for (var i = 0; i < declaration.GenericParameters.Count; i++)
                    contract.TypeParameters[i].Variance = declaration.GenericParameters[i].Variance;
                module.Interfaces.Add(name.Text, contract);
                allInterfaces.Add((file, declaration, contract));
            }
        }

        // Phase 1b: Validate imports reference a known Kern module or CLR namespace.
        foreach (var file in fileContexts)
        {
            foreach (var import in file.Imports)
            {
                if (!modules.ContainsKey(import.FullName) && !ClrNamespaceExists(import.FullName))
                    throw Error(import.Site, $"Unknown module or namespace '{import.FullName}'.");
            }
        }

        // Phase 2: Bind generic constraints on types and interface method signatures.
        foreach (var (file, syntax, type) in allAggregates)
        {
            using (PushTypeParameters(type.TypeParameters))
                BindTypeConstraints(syntax.Constraints, type.TypeParameters, file);
        }
        foreach (var (file, syntax, contract) in allInterfaces)
        {
            using (PushTypeParameters(contract.TypeParameters))
            {
                BindTypeConstraints(syntax.Constraints, contract.TypeParameters, file);
                BindInterface(syntax, contract, file);
            }
        }

        foreach (var (_, syntax, contract) in allInterfaces)
            ValidateInterfaceInheritance(contract, syntax.Name);

        // Phase 3: Declare module functions & extension methods; check entry point uniqueness.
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
                if (!library && name.Text == "main" && function.Receiver is null &&
                    (function.Parameters.Count != 0 || function.ReturnType is not null || (function.TypeParameters?.Count ?? 0) != 0))
                    throw Error(name, "Entry point 'main' must have no parameters or return type.");

                var isExtension = function.Receiver is not null;
                var constParams = CreateConstParameters(function.GenericParameters, file);
                if (constParams.Length > 0)
                {
                    var templateRoutine = new BoundRoutine(name.Text, null, [], KernType.Void, function.Visibility, BoundSpan.From(name))
                    {
                        ModuleName = module.Name,
                        ConstParameters = constParams,
                        IsExtension = isExtension,
                        IsConst = function.IsConst,
                        IsComptime = function.IsComptime,
                        Modifiers = function.Modifiers,
                    };
                    templateFunctions[templateRoutine] = (function, file);
                    var group = isExtension ? module.GetOrCreateExtensionGroup(name.Text) : module.GetOrCreateFunctionGroup(name.Text);
                    group.Add(templateRoutine);
                    allFunctions.Add((file, function, templateRoutine));
                    continue;
                }
                var typeParams = CreateTypeParameters(function.TypeParameters, isMethod: true, owner: null);
                using (PushTypeParameters(typeParams))
                {
                    BindTypeConstraints(function.Constraints, typeParams, file);
                    var paramList = new List<ParameterSyntax>();
                    if (function.Receiver is { } recv)
                        paramList.Add(recv);
                    paramList.AddRange(function.Parameters);

                    var parameters = BindParameters(paramList, 0, file, allowRefAndByRefLike: true);
                    if (function.IsConst && isExtension && parameters.Length > 0 && !parameters[0].Type.IsConst)
                        parameters[0] = parameters[0] with { Type = parameters[0].Type.AsConst };

                    var result = function.ReturnType is { } annotation
                        ? ResolveType(annotation, file, allowRefAndByRefLike: true)
                        : KernType.Void;
                    var routine = new BoundRoutine(name.Text, null, parameters, result, function.Visibility, BoundSpan.From(name))
                    {
                        ModuleName = module.Name,
                        TypeParameters = typeParams,
                        IsExtension = isExtension,
                        IsConst = function.IsConst,
                        IsComptime = function.IsComptime,
                        Modifiers = function.Modifiers,
                    };
                    foreach (var tp in typeParams)
                        tp.Owner = routine;

                    if (isExtension)
                    {
                        var group = module.GetOrCreateExtensionGroup(name.Text);
                        if (group.Any(existing => SameParameterList(existing, routine)))
                            throw Error(name, $"Duplicate extension method '{name.Text}'.");
                        group.Add(routine);
                    }
                    else
                    {
                        var group = module.GetOrCreateFunctionGroup(name.Text);
                        if (group.Any(existing => SameParameterList(existing, routine)))
                            throw Error(name, $"Duplicate function '{name.Text}'.");
                        group.Add(routine);
                        module.Functions.TryAdd(name.Text, routine);
                    }
                    allFunctions.Add((file, function, routine));

                    if (!library && !isExtension && name.Text == "main")
                    {
                        if (entryPoint is not null)
                            throw Error(name, $"Multiple entry points 'main' found in modules '{entryModule!.DisplayName}' and '{module.DisplayName}'.");
                        entryPoint = routine;
                        entryModule = module;
                    }
                }
            }
        }

        if (!library && entryPoint is null)
            throw new CompilationException("Expected an entry point 'fn main()'.");

        // Phase 4: Bind bases, validate cycles, bind members, validate layouts & overrides/impls.
        foreach (var (file, syntax, type) in allAggregates)
        {
            using (PushTypeParameters(type.TypeParameters))
                BindBases(syntax.Bases, type, file);
        }

        var declaredAggregates = allAggregates.Select(static entry => entry.Type).ToArray();
        ValidateInheritance(declaredAggregates);

        foreach (var (file, syntax, type) in allAggregates)
        {
            if (type.IsValueGenericTemplate)
                continue;
            using (PushTypeParameters(type.TypeParameters))
                BindMembers(syntax, type, file);
        }

        ValidateStructLayouts(declaredAggregates);

        foreach (var (_, _, type) in allAggregates)
        {
            ValidateOverrides(type);
            BindExplicitImplementations(type);
            ValidateImplementations(type);
        }

        foreach (var (file, declaration, type) in allAggregates)
            if (!type.IsValueGenericTemplate)
                BindTypeAttributes(declaration, type, file);
        foreach (var (file, declaration, routine) in allFunctions)
            if (!routine.IsValueGenericTemplate)
                BindRoutineAttributes(routine, declaration.Attributes, declaration.ReturnAttributes, declaration.Parameters, file);
        foreach (var (file, declaration, type) in allEnums)
            BindAttributes(declaration.Attributes, type, AttributeTargets.Enum, file);
        foreach (var (file, declaration, type) in allInterfaces)
        {
            BindAttributes(declaration.Attributes, type, AttributeTargets.Interface, file);
            for (var i = 0; i < declaration.Methods.Count; i++)
            {
                var method = declaration.Methods[i];
                BindRoutineAttributes(type.AllMethods[i], method.Attributes, method.ReturnAttributes, method.Parameters, file);
            }
        }

        // Phase 5: Bind bodies.
        foreach (var (file, syntax, routine) in allFunctions.OrderByDescending(static item => item.Routine.IsComptime))
        {
            if (routine.IsValueGenericTemplate)
                continue;
            using (PushTypeParameters(routine.TypeParameters))
                if (!routine.Modifiers.HasFlag(DeclarationModifiers.Extern))
                    BindBody(routine, syntax.Body, file);
        }

        foreach (var (file, syntax, type) in allAggregates)
        {
            if (type.IsValueGenericTemplate)
                continue;
            using (PushTypeParameters(type.TypeParameters))
            {
                var ctorSyntaxes = syntax.Constructors is { Count: > 0 } cs
                    ? cs
                    : (syntax.Constructor is { } single ? [single] : []);
                for (var i = 0; i < type.Constructors.Count; i++)
                {
                    var ctorSyntax = i < ctorSyntaxes.Count ? ctorSyntaxes[i] : null;
                    BindBody(type.Constructors[i], ctorSyntax?.Body ?? [], file, ctorSyntax?.BaseInitializer,
                        FieldInitializers(syntax, isStatic: false));
                }
                for (var j = 0; j < type.Methods.Count; j++)
                {
                    var method = type.Methods[j];
                    using (PushTypeParameters(method.TypeParameters))
                    {
                        if (method.IsTypeInitializer)
                            BindBody(method, syntax.StaticConstructor?.Body ?? [], file, initializers: FieldInitializers(syntax, isStatic: true));
                        else if (j < syntax.Methods.Count && !method.IsAbstract && !method.Modifiers.HasFlag(DeclarationModifiers.Extern))
                            BindBody(method, syntax.Methods[j].Body, file);
                    }
                }
                for (var j = 0; j < syntax.Properties.Count; j++)
                    BindPropertyBodies(syntax.Properties[j], type.Properties[j], file);
            }
        }

        var orderedModules = modules.Values
            .OrderBy(static m => m.Name is null ? 0 : 1)
            .Select(static m => new BoundModule(m.Name, m.AllFunctions.ToArray(), m.Aggregates.Values.ToArray(),
                m.Enums.Values.ToArray(), m.Interfaces.Values.ToArray()))
            .ToArray();

        return new BoundProgram(entryPoint,
            allFunctions.Select(static f => f.Routine).ToArray(),
            declaredAggregates,
            allEnums.Select(static e => e.Type).ToArray(),
            allInterfaces.Select(static i => i.Type).ToArray())
        {
            Modules = orderedModules, Attributes = boundAttributes.ToArray(),
            InlineArrays = monomorphizer.InlineArrays.ToArray(),
        };
    }

    private BoundConstParameter[] CreateConstParameters(IReadOnlyList<GenericParameterSyntax> parameters, FileContext file)
    {
        var constParams = parameters.Where(p => p.IsConst).ToArray();
        if (constParams.Length == 0)
            return [];
        var result = new BoundConstParameter[constParams.Length];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < constParams.Length; i++)
        {
            var cp = constParams[i];
            if (!seen.Add(cp.Name.Text))
                throw Error(cp.Name, $"Duplicate const generic parameter '{cp.Name.Text}'.");
            if (cp.ValueType is not { } valueTypeSyntax)
                throw Error(cp.Name, $"const generic parameter '{cp.Name.Text}' requires a type annotation.");
            var valueType = ResolveType(valueTypeSyntax, file);
            if (!ComptimeEvaluator.IsValidConstGenericType(valueType))
                throw Error(cp.Name, $"Type '{valueType}' cannot be used for a const generic parameter. Allowed: bool, integers, char, string, enum.");
            result[i] = new BoundConstParameter(cp.Name.Text, i, valueType, BoundSpan.From(cp.Name));
        }
        return result;
    }

    private static BoundTypeParameter[] CreateTypeParameters(IReadOnlyList<Token>? tokens, bool isMethod, object? owner)
    {
        if (tokens is null || tokens.Count == 0)
            return [];
        var result = new BoundTypeParameter[tokens.Count];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!seen.Add(tokens[i].Text))
                throw Error(tokens[i], $"Duplicate type parameter '{tokens[i].Text}'.");
            result[i] = new BoundTypeParameter(tokens[i].Text, i, isMethod, BoundSpan.From(tokens[i])) { Owner = owner };
        }
        return result;
    }

    private void BindTypeConstraints(IReadOnlyList<TypeConstraintSyntax>? constraints, IReadOnlyList<BoundTypeParameter> typeParams, FileContext file)
    {
        if (constraints is null || constraints.Count == 0)
            return;
        var map = typeParams.ToDictionary(static tp => tp.Name, StringComparer.Ordinal);
        foreach (var clause in constraints)
        {
            if (!map.TryGetValue(clause.TypeParameter.Text, out var tp))
                throw Error(clause.TypeParameter, $"Unknown type parameter '{clause.TypeParameter.Text}'.");
            foreach (var item in clause.Constraints)
            {
                switch (item.Kind)
                {
                    case ConstraintKind.Class: tp.RequireClass = true; break;
                    case ConstraintKind.Struct: tp.RequireStruct = true; break;
                    case ConstraintKind.New: tp.RequireNew = true; break;
                    case ConstraintKind.Type:
                        var constraintType = ResolveType(item.Type!.Value, file);
                        tp.Constraints.Add(constraintType);
                        break;
                }
            }
        }
    }

    private IDisposable PushTypeParameters(IReadOnlyList<BoundTypeParameter> typeParams)
    {
        if (typeParams.Count == 0)
            return NoopScope.Instance;
        var dict = new Dictionary<string, BoundTypeParameter>(StringComparer.Ordinal);
        foreach (var tp in typeParams)
            dict[tp.Name] = tp;
        typeParamScopes.Push(dict);
        return new PopScope(typeParamScopes);
    }

    private BoundTypeParameter? FindActiveTypeParameter(string name)
    {
        foreach (var scope in typeParamScopes)
        {
            if (scope.TryGetValue(name, out var tp))
                return tp;
        }
        return null;
    }

    private void BindInterface(InterfaceSyntax declaration, BoundInterface contract, FileContext file)
    {
        contract.Bases = declaration.Bases.Select(syntax =>
        {
            var type = ResolveType(syntax, file);
            if (type.Interface is null && type.ClrType is not { IsInterface: true })
                throw Error(syntax.Name.First, "An interface can only inherit interfaces.");
            return type;
        }).ToArray();
        foreach (var baseType in contract.Bases)
            ValidateVariance(baseType, 1, BoundSpan.From(declaration.Name));
        var methods = new Dictionary<string, BoundRoutine>(StringComparer.Ordinal);
        var allMethods = new List<BoundRoutine>(declaration.Methods.Count);
        foreach (var method in declaration.Methods)
        {
            var name = method.Name;
            var typeParams = CreateTypeParameters(method.TypeParameters, isMethod: true, owner: null);
            using (PushTypeParameters(typeParams))
            {
                BindTypeConstraints(method.Constraints, typeParams, file);
                var result = method.ReturnType is { } annotation
                    ? ResolveType(annotation, file, allowRefAndByRefLike: true)
                    : KernType.Void;
                var routine = new BoundRoutine(name.Text, null, BindParameters(method.Parameters, 1, file, allowRefAndByRefLike: true),
                    result, MemberVisibility.Public, BoundSpan.From(name))
                {
                    Interface = contract,
                    TypeParameters = typeParams,
                    IsConst = method.IsConst,
                };
                foreach (var tp in typeParams)
                    tp.Owner = routine;
                if (allMethods.Any(m => m.Name == routine.Name && SameParameterList(m, routine)))
                    throw Error(name, $"Duplicate interface method '{contract.Name}.{name.Text}'.");
                allMethods.Add(routine);
                methods.TryAdd(name.Text, routine);
            }
        }
        contract.Methods = methods;
        foreach (var method in allMethods)
        {
            ValidateVariance(method.Result, 1, method.Span);
            foreach (var parameter in method.Parameters)
                ValidateVariance(parameter.Type, -1, parameter.Span);
        }
        contract.AllMethods = allMethods;
    }

    private void BindBases(IReadOnlyList<TypeSyntax> bases, BoundAggregate type, FileContext file)
    {
        List<BoundInterface>? contracts = null;
        List<KernType>? contractTypes = null;
        List<Type>? clrContracts = null;
        List<KernType>? clrContractTypes = null;
        for (var i = 0; i < bases.Count; i++)
        {
            var baseSyntax = bases[i];
            var qname = baseSyntax.Name;
            var site = qname.First;
            var resolved = ResolveTypeSyntaxOpt(baseSyntax, file);
            if (resolved is { Interface: { } contract } ifaceType)
            {
                if (contracts is not null && contracts.Contains(contract))
                    throw Error(site, $"Duplicate interface '{qname}' on '{type.Name}'.");
                (contracts ??= []).Add(contract);
                (contractTypes ??= []).Add(ifaceType);
                continue;
            }
            if (resolved is { Aggregate: { IsStruct: false } parent } parentType)
            {
                if (type.IsStruct)
                    throw Error(site, "A struct cannot inherit another type.");
                if (i != 0 || type.BaseClass is not null || type.ClrBaseClass is not null)
                    throw Error(site, "A base class must be listed first and cannot be repeated.");
                if (parent.Modifiers.HasFlag(DeclarationModifiers.Sealed))
                    throw Error(site, $"Cannot inherit sealed type '{parent.Name}'.");
                type.BaseClass = parent;
                type.BaseType = parentType;
                continue;
            }
            if (resolved is { Aggregate: { IsStruct: true } } || resolved is { Enum: not null })
                throw Error(site, i == 0 && !type.IsStruct ? $"Unknown base class '{qname}'." : $"Unknown interface '{qname}'.");

            var clrResolved = resolved is { ClrType: not null } r ? r : TryResolveClrBaseType(baseSyntax, file);
            if (clrResolved is not { ClrType: { } clrType } clrKern)
                throw Error(site, i == 0 && !type.IsStruct ? $"Unknown base class '{qname}'." : $"Unknown interface '{qname}'.");

            if (clrType.IsInterface)
            {
                if (!IsPublicType(clrType))
                    throw Error(site, $"CLR interface '{clrType.FullName}' is not supported.");
                if (clrContracts is not null && clrContracts.Any(c => KernType.SameClrType(c, clrType)))
                    throw Error(site, $"Duplicate interface '{qname}' on '{type.Name}'.");
                (clrContracts ??= []).Add(clrType);
                (clrContractTypes ??= []).Add(clrKern);
            }
            else if (clrType.IsClass && !IsDelegateOrSpecialBase(clrType))
            {
                if (type.IsStruct)
                    throw Error(site, "A struct cannot inherit another type.");
                if (i != 0 || type.BaseClass is not null || type.ClrBaseClass is not null)
                    throw Error(site, "A base class must be listed first and cannot be repeated.");
                if (!IsPublicType(clrType) || clrType.IsSealed)
                    throw Error(site, $"CLR class '{clrType.FullName}' cannot be inherited.");
                type.ClrBaseClass = clrType;
                type.BaseType = clrKern;
            }
            else
            {
                throw Error(site, $"CLR type '{clrType.FullName}' cannot be used as a base class or interface.");
            }
        }
        type.Interfaces = contracts ?? [];
        type.InterfaceTypes = contractTypes ?? [];
        type.ClrInterfaces = clrContracts ?? [];
        type.ClrInterfaceTypes = clrContractTypes ?? [];
    }

    private KernType? ResolveTypeSyntaxOpt(TypeSyntax syntax, FileContext file)
    {
        if (TryResolveKernType(syntax.Name, syntax.TypeArguments, file) is { } kernType)
            return kernType;
        return null;
    }

    private KernType? TryResolveClrBaseType(TypeSyntax syntax, FileContext file)
    {
        var typeArgs = syntax.TypeArguments;
        var arity = typeArgs?.Count ?? 0;
        var clrType = FindClrTypeWithImports(syntax.Name, file, arity);
        if (clrType is null)
            return null;
        if (arity == 0)
            return new KernType(default, clrType: clrType);
        var resolvedArgs = new KernType[arity];
        for (var i = 0; i < arity; i++)
            resolvedArgs[i] = ResolveType(typeArgs![i], file);
        ValidateClrTypeConstraints(clrType, resolvedArgs, syntax.Name.First);
        return new KernType(default, clrType: clrType, genericArguments: resolvedArgs);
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

            var inherited = FindMatchingMethod(type.BaseClass, method);
            if (inherited is not null)
            {
                if (inherited.Modifiers.HasFlag(DeclarationModifiers.Sealed))
                    throw Error(method.Span, $"Cannot override sealed method '{inherited.Name}'.");
                if (inherited.Dispatch == MethodDispatch.NonVirtual)
                    throw Error(method.Span, $"Method '{type.Name}.{method.Name}' has no virtual base method to override.");
                if (method.Visibility != inherited.Visibility || !SameSignatureWithSubstitution(method, inherited, type.BaseType))
                    throw Error(method.Span, $"Override '{type.Name}.{method.Name}' must keep the signature and visibility of '{inherited.Owner!.Name}.{inherited.Name}'.");
                if (inherited.IsConst && !method.IsConst)
                    throw Error(method.Span, $"Override '{type.Name}.{method.Name}' cannot weaken const contract of '{inherited.Owner!.Name}.{inherited.Name}'.");
                continue;
            }

            var clrBase = GetEffectiveClrBase(type);
            if (clrBase is not null && FindOverridableClrMethod(clrBase, method) is { } clrMethod)
            {
                method.OverridesClrMethod = clrMethod;
                continue;
            }

            var anySameName = FindMethod(type.BaseClass, method.Name);
            if (anySameName is not null)
            {
                if (anySameName.Dispatch == MethodDispatch.NonVirtual)
                    throw Error(method.Span, $"Method '{type.Name}.{method.Name}' has no virtual base method to override.");
                throw Error(method.Span, $"Override '{type.Name}.{method.Name}' must keep the signature and visibility of '{anySameName.Owner!.Name}.{anySameName.Name}'.");
            }

            throw Error(method.Span, $"Method '{type.Name}.{method.Name}' has no virtual base method to override.");
        }

        if (type.Modifiers.HasFlag(DeclarationModifiers.Abstract))
            return;
        for (var parent = type.BaseClass; parent is not null; parent = parent.BaseClass)
            foreach (var required in parent.Methods.Where(method => method.IsAbstract))
            {
                var implementation = FindMatchingMethod(type, required);
                if (implementation is null || implementation.IsAbstract || implementation.Dispatch != MethodDispatch.Override)
                    throw Error(type.Span, $"Type '{type.Name}' does not override abstract method '{parent.Name}.{required.Name}'.");
            }

        var effectiveClrBase = GetEffectiveClrBase(type);
        if (effectiveClrBase is not null)
        {
            foreach (var abstractMethod in CollectAbstractClrMethods(effectiveClrBase))
            {
                var sigKey = GetClrMethodSignatureKey(abstractMethod);
                var overridden = false;
                for (var current = type; current is not null && !overridden; current = current.BaseClass)
                {
                    if (!aggregateScopes[current].MethodGroups.TryGetValue(abstractMethod.Name, out var group))
                        continue;
                    foreach (var m in group)
                    {
                        if (m.OverridesClrMethod is { } ov && GetClrMethodSignatureKey(ov) == sigKey)
                        {
                            overridden = true;
                            break;
                        }
                    }
                }
                if (!overridden)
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
                    var key = GetClrMethodSignatureKey(method);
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

    private static string GetClrMethodSignatureKey(MethodInfo method)
    {
        var parameters = method.GetParameters();
        if (parameters.Length == 0)
            return method.Name + "()";
        var parts = new string[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
            parts[i] = FormatClrTypeKey(parameters[i].ParameterType);
        return method.Name + "(" + string.Join(",", parts) + ")";
    }

    private static string FormatClrTypeKey(Type type)
    {
        if (type.IsByRef && type.GetElementType() is { } byRefInner)
            return FormatClrTypeKey(byRefInner) + "&";
        if (type.IsArray && type.GetElementType() is { } elem)
            return FormatClrTypeKey(elem) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        if (type.IsGenericParameter)
            return (type.IsGenericMethodParameter ? "!!" : "!") + type.GenericParameterPosition;
        if (type.IsGenericType)
        {
            var def = type.IsGenericTypeDefinition ? type : type.GetGenericTypeDefinition();
            var args = type.GetGenericArguments().Select(FormatClrTypeKey);
            return (def.FullName ?? def.Name) + "<" + string.Join(",", args) + ">";
        }
        return type.FullName ?? type.Name;
    }

    private static bool SameClrParamTypes(BoundRoutine method, KernType[] paramTypes)
    {
        if (method.Parameters.Count != paramTypes.Length)
            return false;
        for (var i = 0; i < paramTypes.Length; i++)
        {
            if (method.Parameters[i].Type.NonNullable.WithoutConst != paramTypes[i].NonNullable.WithoutConst ||
                method.Parameters[i].Type.ArrayDepth != paramTypes[i].ArrayDepth)
                return false;
        }
        return true;
    }

    private static bool SameClrSignature(BoundRoutine method, KernType[] paramTypes, KernType returnType)
    {
        if (!SameClrParamTypes(method, paramTypes))
            return false;
        return method.Result.NonNullable.WithoutConst == returnType.NonNullable.WithoutConst && method.Result.ArrayDepth == returnType.ArrayDepth;
    }

    private void ValidateImplementations(BoundAggregate type)
    {
        foreach (var contractType in type.InterfaceTypes.SelectMany(InterfaceHierarchy).Distinct().Where(type => type.Interface is not null))
        {
            var contract = contractType.Interface!;
            var map = BuildTypeMap(contract.TypeParameters, contractType.GenericArguments);
            var ifaceMethods = contract.AllMethods.Count > 0 ? contract.AllMethods : contract.Methods.Values.ToArray();
            foreach (var signature in ifaceMethods)
            {
                if (type.Methods.Any(method => method.ExplicitInterface == contractType && method.ExplicitKernMethod == signature))
                    continue;
                var method = FindMatchingMethodByNameAndParams(type, signature, map) ?? FindMethod(type, signature.Name);
                if (method is null)
                    throw Error(type.Span, $"Type '{type.Name}' does not implement '{contract.Name}.{signature.Name}'.");
                if (method.Visibility != MemberVisibility.Public || !SameSignatureWithMap(method, signature, map))
                    throw Error(method.Span, $"Method '{method.Owner!.Name}.{method.Name}' must be public and match '{contract.Name}.{signature.Name}'.");
                if (signature.IsConst && !method.IsConst)
                    throw Error(method.Span, $"Method '{method.Owner!.Name}.{method.Name}' must be 'const fn' to implement '{contract.Name}.{signature.Name}'.");
                method.ImplementsInterfaceMethod = true;
            }
        }

        foreach (var clrContractType in type.ClrInterfaceTypes.Concat(
            type.InterfaceTypes.SelectMany(InterfaceHierarchy).Where(candidate => candidate.ClrType is { IsInterface: true })).Distinct())
        {
            var clrContract = clrContractType.ClrType!;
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
                    if (!signature.IsAbstract || type.Methods.Any(method => method.ExplicitClrMethod == signature))
                        continue;
                    var interfaceMap = clrContractType.IsGenericInstance && KernType.SameClrType(iface, clrContract)
                        ? BuildClrGenericMap(clrContract, clrContractType.GenericArguments) : null;
                    if (!TryImportClrMethodSignature(signature, type.Span.Start, out var paramTypes, out var returnType, out var reason, interfaceMap))
                        throw Error(type.Span, $"Interface method '{iface.FullName}.{signature.Name}' has an unsupported signature: {reason}.");

                    BoundRoutine? method = null;
                    BoundRoutine? paramMatch = null;
                    for (var current = type; current is not null && method is null; current = current.BaseClass)
                    {
                        if (!aggregateScopes[current].MethodGroups.TryGetValue(signature.Name, out var group))
                            continue;
                        foreach (var candidate in group)
                        {
                            if (SameClrSignature(candidate, paramTypes, returnType))
                            {
                                method = candidate;
                                break;
                            }
                            if (paramMatch is null && SameClrParamTypes(candidate, paramTypes))
                                paramMatch = candidate;
                        }
                    }
                    if (method is null)
                    {
                        if (paramMatch is not null)
                            throw Error(paramMatch.Span, $"Method '{paramMatch.Owner!.Name}.{paramMatch.Name}' must be public and match '{iface.FullName}.{signature.Name}'.");
                        throw Error(type.Span, $"Type '{type.Name}' does not implement '{iface.FullName}.{signature.Name}'.");
                    }
                    if (method.Visibility != MemberVisibility.Public)
                        throw Error(method.Span, $"Method '{method.Owner!.Name}.{method.Name}' must be public and match '{iface.FullName}.{signature.Name}'.");
                    method.ImplementsClrInterfaceMethod = true;
                }
            }
        }
    }

    private static bool SameSignatureWithSubstitution(BoundRoutine method, BoundRoutine inherited, KernType? baseType)
    {
        var map = baseType is { IsGenericInstance: true } bt && inherited.Owner is not null
            ? BuildTypeMap(inherited.Owner.TypeParameters, bt.GenericArguments)
            : EmptyTypeMap;
        return SameSignatureWithMap(method, inherited, map);
    }

    private static bool SameSignatureWithMap(BoundRoutine method, BoundRoutine signature, IReadOnlyDictionary<BoundTypeParameter, KernType> map)
    {
        var expectedRet = signature.Result.Substitute(map);
        if (method.Result.WithoutConst != expectedRet.WithoutConst || method.Parameters.Count != signature.Parameters.Count)
            return false;
        for (var i = 0; i < method.Parameters.Count; i++)
        {
            var expectedParam = signature.Parameters[i].Type.Substitute(map);
            if (method.Parameters[i].Type.WithoutConst != expectedParam.WithoutConst)
                return false;
        }
        return true;
    }

    private static bool SameParameterList(BoundRoutine a, BoundRoutine b)
    {
        if (a.Parameters.Count != b.Parameters.Count || a.TypeParameters.Count != b.TypeParameters.Count)
            return false;
        for (var i = 0; i < a.Parameters.Count; i++)
        {
            if (a.Parameters[i].Type != b.Parameters[i].Type)
                return false;
        }
        return true;
    }

    private BoundEnum BindEnum(EnumSyntax declaration, ModuleScope module, FileContext file)
    {
        var name = declaration.Name;
        if (module.HasType(name.Text))
            throw Error(name, $"Duplicate type '{name.Text}'.");

        var underlying = declaration.UnderlyingType is { } raw ? ResolveType(raw, file) : new KernType(PrimitiveTypeCode.Int32);
        if (!underlying.IsInteger)
            throw Error(name, "Enum underlying type must be a fixed-width integer.");
        var (minimum, maximum) = IntegerBounds(underlying.Primitive);
        var members = new Dictionary<string, long>(declaration.Members.Count, StringComparer.Ordinal);
        decimal next = 0;
        foreach (var member in declaration.Members)
        {
            var memberName = member.Name.Text;
            if (memberName == "value__")
                throw Error(member.Name, "'value__' is reserved for the enum storage field.");

            var value = next;
            if (member.Value is { } literal)
            {
                if (!TryReadMagnitude(ReadNumericParts(literal.Text), out var magnitude))
                    throw Error(literal, declaration.UnderlyingType is null ? "Expected an Int32 enum value." : "Expected an integer enum value.");
                value = member.Negative ? -(decimal)magnitude : magnitude;
            }
            if (value < minimum || value > maximum)
                throw Error(member.Value ?? member.Name, $"Enum value is out of range for {underlying.Primitive}.");
            var bits = underlying.IsUnsignedInteger ? unchecked((long)(ulong)value) : (long)value;
            if (!members.TryAdd(memberName, bits))
                throw Error(member.Name, $"Duplicate enum member '{name.Text}.{memberName}'.");
            next = value + 1;
        }
        var type = new BoundEnum(name.Text, members, module.Name)
        {
            Visibility = declaration.Visibility, Underlying = underlying.Primitive,
        };
        module.Enums.Add(type.Name, type);
        return type;
    }

    private void BindMembers(AggregateSyntax declaration, BoundAggregate type, FileContext file)
    {
        var scope = aggregateScopes[type];
        var ctorSyntaxes = declaration.Constructors is { Count: > 0 } cs
            ? cs
            : (declaration.Constructor is { } single ? [single] : []);

        var ctors = new List<BoundRoutine>();
        if (ctorSyntaxes.Count == 0)
        {
            ctors.Add(new BoundRoutine(".ctor", type, [], KernType.Void, MemberVisibility.Public, type.Span));
        }
        else
        {
            foreach (var ctorSyntax in ctorSyntaxes)
            {
                if (type.IsStruct && ctorSyntax.Visibility == MemberVisibility.Protected)
                    throw Error(ctorSyntax.Name ?? declaration.Name, "A struct constructor cannot be protected.");
                var ctor = new BoundRoutine(".ctor", type, BindParameters(ctorSyntax.Parameters, 1, file, allowRefAndByRefLike: true),
                    KernType.Void, ctorSyntax.Visibility, type.Span);
                if (ctors.Any(existing => SameParameterList(existing, ctor)))
                    throw Error(type.Span, $"Duplicate constructor on '{type.Name}'.");
                ctors.Add(ctor);
            }
        }
        type.Constructors = ctors;
        type.Constructor = ctors[0];
        scope.Constructors.AddRange(ctors);

        var fields = new BoundField[declaration.Fields.Count];
        for (var i = 0; i < fields.Length; i++)
        {
            var field = declaration.Fields[i];
            if (type.IsStruct && field.Visibility == MemberVisibility.Protected)
                throw Error(field.Name, "A struct field cannot be protected.");
            var name = field.Name.Text;
            if (scope.Fields.ContainsKey(name))
                throw Error(field.Name, $"Duplicate field '{type.Name}.{name}'.");
            var fieldType = ResolveType(field.Type, file, allowRefAndByRefLike: type.IsRefStruct);
            if (!type.IsRefStruct && (fieldType.IsByRef || fieldType.IsByRefLike))
                throw Error(field.Name, $"Ref or byref-like type '{fieldType}' cannot be stored in a field of '{type.Name}'.");
            var symbol = new BoundField(name, fieldType, field.Visibility, BoundSpan.From(field.Name))
            {
                Owner = type, IsStatic = field.Modifiers.HasFlag(DeclarationModifiers.Static), IsInitOnly = field.IsConst,
            };
            scope.Fields.Add(name, symbol);
            fields[i] = symbol;
        }
        type.Fields = fields;

        var methods = new List<BoundRoutine>();
        for (var i = 0; i < declaration.Methods.Count; i++)
        {
            var method = declaration.Methods[i];
            if (method.Dispatch != MethodDispatch.NonVirtual && (type.IsStruct || method.Visibility == MemberVisibility.Private))
            {
                var modifier = method.Dispatch == MethodDispatch.Virtual ? "virtual" : "override";
                throw Error(method.Name, $"'{modifier}' requires a public or protected class method.");
            }
            if (type.IsStruct && method.Visibility == MemberVisibility.Protected)
                throw Error(method.Name, "A struct method cannot be protected.");
            var isStatic = method.Modifiers.HasFlag(DeclarationModifiers.Static);
            var isAbstract = method.Modifiers.HasFlag(DeclarationModifiers.Abstract);
            if (isStatic && (method.Dispatch != MethodDispatch.NonVirtual || isAbstract))
                throw Error(method.Name, "A static method cannot be virtual, override, or abstract.");
            if (isAbstract && (!type.Modifiers.HasFlag(DeclarationModifiers.Abstract) || method.Visibility == MemberVisibility.Private))
                throw Error(method.Name, "An abstract method requires an abstract class and non-private visibility.");
            var name = method.IsOperator ? OperatorName(method.Name, method.Parameters.Count) : method.Name.Text;
            var typeParams = CreateTypeParameters(method.TypeParameters, isMethod: true, owner: null);
            using (PushTypeParameters(typeParams))
            {
                BindTypeConstraints(method.Constraints, typeParams, file);
                var result = method.ReturnType is { } annotation
                    ? ResolveType(annotation, file, allowRefAndByRefLike: true)
                    : KernType.Void;
                var symbol = new BoundRoutine(name, type, BindParameters(method.Parameters, isStatic ? 0 : 1, file, allowRefAndByRefLike: true),
                    result, method.ExplicitInterface is null ? method.Visibility : MemberVisibility.Private, BoundSpan.From(method.Name))
                {
                    Dispatch = isAbstract && method.Dispatch == MethodDispatch.NonVirtual ? MethodDispatch.Virtual : method.Dispatch,
                    TypeParameters = typeParams,
                    Modifiers = method.Modifiers,
                    IsConst = method.IsConst || type.Modifiers.HasFlag(DeclarationModifiers.Readonly) && !isStatic,
                    IsOperator = method.IsOperator,
                    ExplicitInterface = method.ExplicitInterface is { } explicitType ? ResolveType(explicitType, file) : null,
                };
                foreach (var tp in typeParams)
                    tp.Owner = symbol;

                if (symbol.ExplicitInterface is null)
                {
                    var group = scope.GetOrCreateMethodGroup(name);
                    if (group.Any(existing => SameParameterList(existing, symbol)))
                        throw Error(method.Name, $"Duplicate method '{type.Name}.{name}'.");
                    group.Add(symbol);
                    scope.Methods.TryAdd(name, symbol);
                }
                if (method.IsOperator && (method.Visibility != MemberVisibility.Public || result.IsVoid ||
                    !symbol.Parameters.Any(parameter => parameter.Type.Aggregate == type)))
                    throw Error(method.Name, "An operator requires public visibility, a result, and an operand of its declaring type.");
                methods.Add(symbol);
            }
        }
        if (declaration.StaticConstructor is not null || declaration.Fields.Any(field =>
                field.Modifiers.HasFlag(DeclarationModifiers.Static) && field.Initializer is not null))
            methods.Add(new BoundRoutine(".cctor", type, [], KernType.Void, MemberVisibility.Private, type.Span)
            {
                Modifiers = DeclarationModifiers.Static,
            });
        type.Properties = declaration.Properties.Select(property => BindPropertyDeclaration(property, type, scope, file)).ToArray();
        type.Methods = methods;
    }

    private BoundVariable[] BindParameters(IReadOnlyList<ParameterSyntax> parameters, int firstArgument, FileContext file,
        bool allowRefAndByRefLike = false)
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
            var type = ResolveType(parameter.Type, file, allowRefAndByRefLike);
            if (parameter.Modifier is ParameterModifier.Out or ParameterModifier.In)
            {
                if (type.IsByRef)
                    throw Error(parameter.Name, "A parameter can have only one reference modifier.");
                type = parameter.Modifier == ParameterModifier.In ? type.AsForcedConst.AsByRef : type.AsByRef;
            }
            if (parameter.Modifier == ParameterModifier.Params && (i != parameters.Count - 1 || type.ArrayRank != 1 || type.IsByRef))
                throw Error(parameter.Name, "A params parameter must be the last parameter and have a vector type.");
            var defaultValue = parameter.Default is { } expression ? BindDefaultValue(expression, type, parameter.Name, file) : null;
            result[i] = new BoundVariable(parameter.Name.Text, type, firstArgument + i, true, BoundSpan.From(parameter.Name))
            {
                ParameterModifier = parameter.Modifier, DefaultValue = defaultValue,
            };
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

    private void BindBody(BoundRoutine routine, IReadOnlyList<StatementSyntax> statements, FileContext file,
        BaseInitializerSyntax? initializer = null, IReadOnlyList<StatementSyntax>? initializers = null)
    {
        var scope = new RoutineScope(routine, file);
        foreach (var parameter in routine.Parameters)
        {
            scope.Names.Variables.Add(parameter.Name, parameter);
            if (parameter.ParameterModifier == ParameterModifier.Out)
                scope.Unassigned.Add(parameter);
        }

        if (routine.IsConstructor)
        {
            var owner = routine.Owner!;
            if (initializer is not null && owner.BaseClass is null && owner.ClrBaseClass is null)
                throw Error(initializer.Keyword, "'base' requires a base class.");

            if (owner.BaseClass is { } parent)
            {
                var span = initializer is not null ? BoundSpan.From(initializer.Keyword) : routine.Span;
                var ctorCandidates = AccessibleConstructors(parent, owner, span, baseInitializer: true);
                var map = owner.BaseType is { IsGenericInstance: true } bt
                    ? BuildTypeMap(parent.TypeParameters, bt.GenericArguments)
                    : EmptyTypeMap;
                var (selectedCtor, args) = BindKernOverload(ctorCandidates, initializer?.Arguments ?? [], [], span, scope, 0, map, isConstructor: true, targetName: parent.Name);
                routine.BaseConstructor = selectedCtor;
                routine.BaseArguments = args;
            }
            else if (owner.ClrBaseClass is { } clrParent)
            {
                var span = initializer is not null ? BoundSpan.From(initializer.Keyword) : routine.Span;
                var (ctor, boundArgs) = BindClrConstructor(clrParent, initializer?.Arguments ?? [], span, scope, 0, allowProtected: true,
                    owner.BaseType is { IsGenericInstance: true } bt ? bt.GenericArguments : []);
                routine.BaseClrConstructor = ctor;
                routine.BaseArguments = boundArgs;
            }
        }

        scope.SelfAvailable = !routine.IsStatic;
        var body = BindStatements(initializers is { Count: > 0 } ? initializers.Concat(statements).ToArray() : statements, scope);
        if (!routine.Result.IsVoid && (body.Count == 0 || body[^1].FallsThrough))
            throw Error(routine.Span, $"{(routine.Owner is null ? "Function" : "Method")} '{routine.Name}' must return a value.");

        if (body.Count == 0 || body[^1].FallsThrough)
            CheckOutParameters(scope, routine.Span);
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

                var expected = variable.Type is { } annotation
                    ? ResolveType(annotation, scope.File, allowRefAndByRefLike: true)
                    : (KernType?)null;
                var value = BindExpression(variable.Initializer, scope, expectedType: expected);
                if (expected is { } type)
                    value = RequireType(variable.Name, type, value, "Variable");

                var span = BoundSpan.From(variable.Name);
                var varType = expected ?? value.Type;
                if (variable.IsConst && !varType.IsByRef)
                    varType = varType.AsConst;
                var symbol = new BoundVariable(variable.Name.Text, varType, scope.Locals.Count, false, span)
                {
                    IsReadOnlyBinding = variable.IsConst,
                };
                scope.Names.Variables.Add(symbol.Name, symbol);
                scope.Locals.Add(symbol);
                if (varType.IsByRef && value is BoundRef boundRef)
                    scope.RefLifetimes[symbol] = GetRefLifetime(boundRef.Place, scope);
                if (symbol.Type.IsNullable && !value.Type.IsNullable)
                    scope.NarrowedNonNull.Add(symbol);
                return new BoundDeclaration(symbol, value, span);
            }
            case DestructureSyntax destructure:
                return BindDestructure(destructure, scope);
            case ForSyntax loop:
                return BindFor(loop, scope);
            case ThrowSyntax raised:
                return BindThrow(raised, scope);
            case ExpressionStatementSyntax expression:
            {
                var bound = BindExpression(expression.Expression, scope, expectedType: KernType.Void);
                return new BoundExpressionStatement(bound, bound.Span);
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
                scope.NarrowedNonNull.UnionWith(trueNarrow);
                var beforeLoop = new HashSet<BoundVariable>(scope.Unassigned);
                var previousNames = scope.Names;
                scope.Names = WithTruePatternBindings(previousNames, condition);
                scope.LoopDepth++;
                var body = BindBlock(loop.Body, scope);
                scope.LoopDepth--;
                scope.Names = previousNames;
                scope.Unassigned.UnionWith(beforeLoop);
                scope.NarrowedNonNull = saved;
                foreach (var v in assigned)
                    scope.NarrowedNonNull.Remove(v);
                return new BoundWhile(condition, body, BoundSpan.From(loop.Keyword));
            }
            case LoopJumpSyntax jump:
                if (scope.LoopDepth == 0)
                    throw Error(jump.Keyword, $"'{jump.Keyword.Text}' is only allowed inside a loop.");
                return new BoundLoopJump(jump.IsBreak, BoundSpan.From(jump.Keyword));
            case DeferSyntax deferred:
                var outerLoopDepth = scope.LoopDepth;
                var beforeCleanup = new HashSet<BoundVariable>(scope.Unassigned);
                var beforeNarrowing = new HashSet<BoundVariable>(scope.NarrowedNonNull);
                scope.LoopDepth = 0;
                scope.DeferDepth++;
                var cleanup = BindBlock(deferred.Body, scope);
                scope.DeferDepth--;
                scope.LoopDepth = outerLoopDepth;
                scope.Unassigned = beforeCleanup;
                scope.NarrowedNonNull = beforeNarrowing;
                return new BoundDefer(cleanup, BoundSpan.From(deferred.Keyword));
            default:
                throw new CompilationException("Unsupported statement.");
        }
    }

    private BoundIf BindIf(IfSyntax branch, RoutineScope scope)
    {
        var condition = BindCondition(branch.Keyword, branch.Condition, scope);
        var names = scope.Names;
        scope.Names = WithTruePatternBindings(names, condition);
        var (trueNarrow, falseNarrow) = ExtractNullNarrowing(branch.Condition, scope);
        var before = new HashSet<BoundVariable>(scope.NarrowedNonNull);
        var previouslyUnassigned = new HashSet<BoundVariable>(scope.Unassigned);
        scope.NarrowedNonNull = new HashSet<BoundVariable>(before);
        scope.NarrowedNonNull.UnionWith(trueNarrow);
        var body = BindBlock(branch.Body, scope);
        scope.Names = names;
        var afterBody = scope.NarrowedNonNull;
        var bodyUnassigned = scope.Unassigned;
        scope.Unassigned = previouslyUnassigned;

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
        if (!altFalls)
            scope.Unassigned = bodyUnassigned;
        else if (bodyFalls)
            scope.Unassigned.UnionWith(bodyUnassigned);
        if (bodyFalls && altFalls)
        {
            afterBody.IntersectWith(afterAlt);
            scope.NarrowedNonNull = afterBody;
        }
        else if (!bodyFalls && altFalls)
            scope.NarrowedNonNull = afterAlt;
        else if (bodyFalls && !altFalls)
            scope.NarrowedNonNull = afterBody;
        else
            scope.NarrowedNonNull = before;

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
        if (scope.InferLambdaResult)
        {
            if (exit.Value is { } expression)
            {
                var inferred = BindExpression(expression, scope);
                scope.Routine.Result = inferred.Type;
                scope.InferLambdaResult = false;
                return new BoundReturn(inferred, span);
            }
            scope.InferLambdaResult = false;
        }
        if (exit.Value is null)
        {
            CheckOutParameters(scope, span);
            if (!expected.IsVoid)
                throw Error(exit.Keyword, "Expected a return value.");
            return new BoundReturn(null, span);
        }

        if (expected.IsVoid)
            throw Error(exit.Keyword, "Cannot return a value from a void member.");

        var value = BindExpression(exit.Value, scope, expectedType: expected);
        if (expected.IsByRef)
        {
            if (value is BoundRef boundRef && GetRefLifetime(boundRef.Place, scope) == RefLifetime.Local)
                throw Error(exit.Value.Token, "Cannot return a reference to local variable or local state.");
            if (value is BoundVariablePlace { Variable: var v } && v.Type.IsByRef && GetVariableRefLifetime(v, scope) == RefLifetime.Local)
                throw Error(exit.Value.Token, "Cannot return a reference to local variable or local state.");
            if (value is BoundCall call && call.Arguments.Any(a => a is BoundRef r && GetRefLifetime(r.Place, scope) == RefLifetime.Local))
                throw Error(exit.Value.Token, "Cannot return a reference that may refer to local state.");
        }
        if (!IsAssignable(expected, value.Type))
            throw Error(exit.Value.Token, $"Return value requires {expected}, found {value.Type}.");
        return new BoundReturn(ConvertAssignable(expected, value), span);
    }

    private static RefLifetime GetVariableRefLifetime(BoundVariable v, RoutineScope scope)
    {
        if (v.IsParameter && v.Type.IsByRef)
            return RefLifetime.Caller;
        return scope.RefLifetimes.TryGetValue(v, out var lt) ? lt : RefLifetime.Local;
    }

    private static RefLifetime GetRefLifetime(BoundPlace place, RoutineScope scope)
    {
        switch (place)
        {
            case BoundVariablePlace variable:
                return variable.Variable.Type.IsByRef
                    ? GetVariableRefLifetime(variable.Variable, scope)
                    : RefLifetime.Local;
            case BoundDeref deref:
                return deref.Reference is BoundVariablePlace dv ? GetVariableRefLifetime(dv.Variable, scope) : RefLifetime.Caller;
            case BoundIndex:
                return RefLifetime.Caller;
            case BoundFieldPlace field:
                if (!field.Receiver.Type.IsValueType)
                    return RefLifetime.Caller;
                if (field.Receiver is BoundPlace rp)
                    return GetRefLifetime(rp, scope);
                return RefLifetime.Local;
            case BoundClrFieldPlace clrField:
                if (clrField.Receiver is null || !clrField.Receiver.Type.IsValueType)
                    return RefLifetime.Caller;
                if (clrField.Receiver is BoundPlace crp)
                    return GetRefLifetime(crp, scope);
                return RefLifetime.Local;
            default:
                return RefLifetime.Local;
        }
    }

    private BoundStatement BindAssignment(AssignmentSyntax assignment, RoutineScope scope)
    {
        BoundExpression target;
        Token site;
        var eventOperation = assignment.Operator is { Text: "+=" or "-=" } eventOp ? eventOp.Text : null;
        if (assignment.Target is NameSyntax name)
        {
            if (!name.Name.IsQualified)
            {
                site = name.Token;
                if (site.Text == "self")
                    throw Error(site, "Cannot assign to 'self'.");
                var variable = FindVariable(site, scope);
                RegisterLambdaCapture(variable, scope, site);
                if (variable.IsParameter && !variable.Type.IsByRef)
                    throw Error(site, $"Cannot assign to parameter '{site.Text}'.");
                if (assignment.Operator is { Text: not "=" } && scope.Unassigned.Contains(variable))
                    throw Error(site, $"Variable '{site.Text}' is not definitely assigned.");
                if (variable.IsReadOnlyBinding && (!variable.Type.IsByRef || assignment.Value is RefSyntax))
                    throw Error(site, $"Cannot reassign const variable '{site.Text}'.");
                target = new BoundVariablePlace(variable, BoundSpan.From(site));
            }
            else
            {
                site = name.Name.Suffix[^1];
                target = BindName(name.Name, scope, name.Name.Suffix.Count, write: true, eventOperation: eventOperation);
            }
        }
        else if (assignment.Target is FieldAccessSyntax field)
        {
            site = field.Field;
            target = BindFieldAccess(field, scope, 0, write: true, eventOperation);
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

        if (target is ClrEventPlace @event)
        {
            var handler = RequireType(site, @event.Type,
                BindExpression(assignment.Value, scope, expectedType: @event.Type), "Event handler");
            var call = new BoundClrCall(@event.Accessor, @event.ReceiverType, @event.Receiver, [handler], KernType.Void, @event.Span);
            return new BoundExpressionStatement(call, @event.Span);
        }

        // Const mutability checks (#8)
        if (target is BoundFieldPlace { Receiver: var constRecv } && IsConstAccess(constRecv))
            throw Error(site, $"Cannot mutate field '{assignment.Target.Token.Text}' through const access path '{constRecv.Type}'.");
        if (target is BoundClrFieldPlace { Receiver: { } constClrRecv } && IsConstAccess(constClrRecv))
            throw Error(site, $"Cannot mutate field '{assignment.Target.Token.Text}' through const access path '{constClrRecv.Type}'.");
        if (target is BoundIndex { Receiver: var constArr } && constArr.Type.IsConst)
            throw Error(site, $"Cannot mutate element through const access path '{constArr.Type}'.");

        if (target is BoundFieldPlace { Receiver: var structReceiver } && structReceiver.Type.IsValueType &&
            !BoundPlace.IsWritableStruct(structReceiver))
            throw Error(site, "Cannot assign a field of a temporary or read-only struct.");
        if (target is BoundClrFieldPlace { Receiver: { } clrStructReceiver } && clrStructReceiver.Type.IsValueType &&
            !BoundPlace.IsWritableStruct(clrStructReceiver))
            throw Error(site, "Cannot assign a field of a temporary or read-only struct.");
        if (target is not BoundPlace place)
            throw Error(site, "Expected a writable assignment target.");
        if (place is BoundFieldPlace { Field.IsInitOnly: true } fieldPlace &&
            (!scope.Routine.IsConstructor || scope.Routine.Owner != fieldPlace.Field.Owner || fieldPlace.Receiver is not BoundSelf) ||
            place is BoundStaticFieldPlace { Field.IsInitOnly: true } staticPlace &&
            (!scope.Routine.IsTypeInitializer || scope.Routine.Owner != staticPlace.Field.Owner))
            throw Error(site, "A const field can only be assigned in its declaring constructor.");

        if (assignment.Operator is { Text: not "=" } op)
        {
            if (place is BoundVariablePlace { Type.IsByRef: true })
                place = new BoundDeref(place, place.Span);
            return BindCompoundAssignment(place, op, assignment.Value, scope);
        }

        // Assigning through a ref variable writes to the referent unless assigning a ref value itself.
        if (place is BoundVariablePlace { Variable.Type.IsByRef: true } refPlace)
        {
            var innerTarget = refPlace.Variable.Type.WithoutByRef;
            if (assignment.Value is RefSyntax)
            {
                if (refPlace.Variable.IsParameter)
                    throw Error(site, $"Cannot reassign ref parameter '{refPlace.Variable.Name}'.");
                var newRef = BindExpression(assignment.Value, scope, expectedType: refPlace.Variable.Type);
                if (newRef is BoundRef br)
                    scope.RefLifetimes[refPlace.Variable] = GetRefLifetime(br.Place, scope);
                return new BoundAssignment(refPlace, RequireType(site, refPlace.Variable.Type, newRef, "Variable"), refPlace.Span);
            }
            if (innerTarget.IsConst || refPlace.Variable.ParameterModifier == ParameterModifier.In)
                throw Error(site, $"Cannot mutate through readonly reference '{site.Text}'.");
            var derefVal = BindExpression(assignment.Value, scope, expectedType: innerTarget);
            derefVal = RequireType(site, innerTarget, derefVal, "Variable");
            scope.Unassigned.Remove(refPlace.Variable);
            return new BoundAssignment(new BoundDeref(refPlace, refPlace.Span), derefVal, refPlace.Span);
        }

        var value = BindExpression(assignment.Value, scope, expectedType: target.Type);
        if (place is BoundPropertyPlace property)
        {
            var call = new BoundCall(property.Accessor, property.Receiver,
                property.Indices.Append(RequireType(site, property.Type, value, "Property")).ToArray(), property.Span);
            return new BoundExpressionStatement(call, property.Span);
        }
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
        if (place is BoundVariablePlace assigned)
            scope.Unassigned.Remove(assigned.Variable);
        return new BoundAssignment(place, value, place.Span);
    }

    private static bool IsConstAccess(BoundExpression receiver) => receiver.Type.IsConst;

    private BoundExpression BindName(QualifiedName name, RoutineScope scope, int fieldCount, bool write = false,
        bool applyNarrowing = false, bool autoDeref = true, string? eventOperation = null)
    {
        BoundExpression value;
        var start = 0;
        var span = BoundSpan.From(name.First);
        if (name.First.Text == "self" && !scope.Routine.IsExtension)
        {
            var owner = scope.Routine.Owner ?? throw Error(name.First, "'self' is only available in an instance member.");
            if (!scope.SelfAvailable)
                throw Error(name.First, scope.Routine.IsStatic ? "'self' is only available in an instance member."
                    : "'self' is not available in base constructor arguments.");
            var selfType = new KernType(default, owner);
            if (scope.Routine.IsConst)
                selfType = selfType.AsConst;
            value = new BoundSelf(selfType, span);
        }
        else
        {
            var variable = scope.Names.Find(name.First.Text);
            if (variable is null && ambientConstMap is not null && ambientConstMap.TryGetValue(name.First.Text, out var constVal))
            {
                value = constVal.ToBoundExpression(span);
            }
            else if (variable is not null)
            {
                RegisterLambdaCapture(variable, scope, name.First);
                if (scope.Unassigned.Contains(variable) && !write)
                    throw Error(name.First, $"Variable '{variable.Name}' is not definitely assigned.");
                value = new BoundVariablePlace(variable, span);
                if (variable.Type.IsByRef && (fieldCount > 0 || autoDeref) && !write)
                    value = new BoundDeref(value, span);
                if ((fieldCount > 0 || applyNarrowing) && value.Type.IsNullable && scope.NarrowedNonNull.Contains(variable))
                    value = NarrowExpression(value);
            }
            else if (fieldCount > 0 && TryResolveEnumMember(name, fieldCount, scope.File, out var enumValue, out start))
            {
                value = enumValue;
            }
            else if (BindStaticMember(name, fieldCount, scope.File, write, scope.Routine.Owner, out start, eventOperation) is { } staticMember)
            {
                value = staticMember;
            }
            else
            {
                throw Error(name.First, $"Unknown variable '{name.First.Text}'.");
            }
        }

        for (var i = start; i < fieldCount; i++)
            value = BindMember(value, name.Suffix[i], scope.Routine.Owner, scope.File, write && i == fieldCount - 1,
                i == fieldCount - 1 ? eventOperation : null);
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

        if (TryResolveKernType(new QualifiedName(name.First, []), null, file)?.Enum is { } kernEnum)
        {
            var member = name.Suffix[0];
            if (!kernEnum.Members.TryGetValue(member.Text, out var constant))
                throw Error(member, $"Enum '{kernEnum.Name}' has no member '{member.Text}'.");
            result = new BoundInteger(constant, new KernType(default, Enum: kernEnum), BoundSpan.From(member));
            consumed = 1;
            return true;
        }

        for (var prefixLen = fieldCount - 1; prefixLen >= 1; prefixLen--)
        {
            var prefixName = new QualifiedName(name.First, name.Suffix.Take(prefixLen).ToArray());
            if (TryResolveKernType(prefixName, null, file)?.Enum is { } qualifiedEnum)
            {
                var member = name.Suffix[prefixLen];
                if (!qualifiedEnum.Members.TryGetValue(member.Text, out var constant))
                    throw Error(member, $"Enum '{qualifiedEnum.Name}' has no member '{member.Text}'.");
                result = new BoundInteger(constant, new KernType(default, Enum: qualifiedEnum), BoundSpan.From(member));
                consumed = prefixLen + 1;
                return true;
            }
        }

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

    private BoundExpression BindMember(BoundExpression receiver, Token name, BoundAggregate? owner, FileContext file,
        bool write = false, string? eventOperation = null)
    {
        if (receiver.Type.IsByRef)
            receiver = new BoundDeref(receiver, receiver.Span);

        if (receiver.Type.IsNullableValueType)
        {
            if (write)
                throw Error(name, $"Cannot assign member '{name.Text}' on nullable value type '{receiver.Type}'.");
            return BindNullableMember(receiver, name);
        }

        if (receiver.Type.IsNullable)
            throw Error(name, $"Cannot access member '{name.Text}' on nullable type '{receiver.Type}'.");

        if (receiver.Type.IsFixedArray && name.Text == "Length")
            return write ? throw Error(name, "Array length is read-only.")
                : new BoundInteger(receiver.Type.FixedArrayLength, new KernType(PrimitiveTypeCode.Int64), BoundSpan.From(name));

        if (receiver.Type.ArrayDepth != 0 && name.Text == "Length")
            return write ? throw Error(name, "Array length is read-only.") : new BoundArrayLength(receiver, BoundSpan.From(name));

        var propagateConst = receiver.Type.IsConst;
        if (receiver.Type.Aggregate is not null)
        {
            if (TryFindKernField(receiver, name, owner, propagateConst) is { } kernField)
                return kernField;
            if (FindProperty(receiver.Type.Aggregate, name.Text, isStatic: false) is { } property)
                return BindKernProperty(property, receiver, [], name, write, owner);
            if (GetEffectiveClrBase(receiver.Type.Aggregate) is { } clrBase)
            {
                if (eventOperation is not null && TryBindEvent(clrBase, receiver, name, eventOperation, owner) is { } baseEvent)
                    return baseEvent;
                if (TryBindClrProperty(clrBase, receiver, name, null, write, owner) is { } baseProp)
                    return baseProp;
                if (TryBindClrField(clrBase, receiver, name, write, owner, propagateConst) is { } baseField)
                    return baseField;
            }
            throw Error(name, $"Type '{receiver.Type}' has no field '{name.Text}'.");
        }

        if (receiver.Type.Primitive != default || receiver.Type.ClrType is not null)
        {
            var type = ClrReceiverType(receiver.Type, name);
            if (eventOperation is not null && TryBindEvent(type, receiver, name, eventOperation, owner) is { } @event)
                return @event;
            if (TryBindClrProperty(type, receiver, name, null, write, owner) is { } property)
                return property;
            if (TryBindClrField(type, receiver, name, write, owner, propagateConst) is { } field)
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

    private BoundExpression? BindStaticMember(QualifiedName name, int fieldCount, FileContext file, bool write,
        BoundAggregate? owner, out int consumed, string? eventOperation = null)
    {
        for (var i = 0; i < fieldCount; i++)
        {
            var typeQName = new QualifiedName(name.First, name.Suffix.Take(i).ToArray());
            var member = name.Suffix[i];
            if (TryResolveKernType(typeQName, null, file) is { Aggregate: { } aggregate } kernType &&
                aggregateScopes[aggregate].Fields.TryGetValue(member.Text, out var declaredField) && declaredField.IsStatic)
            {
                CheckAccess(member, "Field", declaredField.Visibility, aggregate, owner, owner);
                consumed = i + 1;
                return new BoundStaticFieldPlace(declaredField, kernType, declaredField.Type, BoundSpan.From(member));
            }
            if (TryResolveKernType(typeQName, null, file)?.Aggregate is { } propertyOwner &&
                FindProperty(propertyOwner, member.Text, isStatic: true) is { } declaredProperty)
            {
                consumed = i + 1;
                return BindKernProperty(declaredProperty, null, [], member, write && i == fieldCount - 1, owner);
            }
            if (FindClrTypeWithImports(typeQName, file) is not { } type)
                continue;
            var isWrite = write && i == fieldCount - 1;
            if (i == fieldCount - 1 && eventOperation is not null && TryBindEvent(type, null, member, eventOperation, owner) is { } @event)
            {
                consumed = i + 1;
                return @event;
            }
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
        if (receiver.Type.ArrayDepth > 0 && (receiver.Type.ArrayRank > 1 || index.Indices.Count > 1))
        {
            if (index.Indices.Count != receiver.Type.ArrayRank)
                throw Error(index.Opening, $"Array requires {receiver.Type.ArrayRank} indices.");
            if (receiver.Type.IsNullable || (write && receiver.Type.IsConst))
                throw Error(index.Opening, "Cannot access this multidimensional array through a nullable or read-only receiver.");
            var span = BoundSpan.From(index.Opening);
            return new BoundMultiIndex(receiver, index.Indices.Select(item =>
                BindArrayInteger(item, scope, depth, "index")).ToArray(), span);
        }
        if (receiver.Type.IsNullable)
            throw Error(index.Opening, $"Cannot index nullable type '{receiver.Type}'.");
        if (receiver.Type.ArrayDepth != 0)
        {
            var offset = BindArrayInteger(index.Index, scope, depth, "index");
            var elemType = receiver.Type.ElementType;
            if (receiver.Type.IsConst)
                elemType = elemType.AsConst;
            return new BoundIndex(receiver, offset, BoundSpan.From(index.Opening), elemType);
        }

        if (receiver.Type.Aggregate is { } aggregate && FindProperty(aggregate, "self", isStatic: false) is { } indexer)
        {
            if (index.Indices.Count != indexer.Parameters.Count)
                throw Error(index.Opening, $"Indexer requires {indexer.Parameters.Count} arguments.");
            var indices = index.Indices.Select((argument, i) => BindExpression(argument, scope, depth + 1,
                indexer.Parameters[i].Type)).ToArray();
            return BindKernProperty(indexer, receiver, indices, index.Opening, write, scope.Routine.Owner);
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
        var clrTypeMap = receiver is { Type.IsGenericInstance: true } r
            ? BuildClrGenericMap(type, r.Type.GenericArguments)
            : null;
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
                if (!TryImportClrTypeWithMap(parameters[0].ParameterType, NullableMetadata.IsParameterNullable(parameters[0]),
                        NullableMetadata.IsArrayElementNullable(parameters[0]), clrTypeMap, out var idxType, out _))
                    continue;
                if (!IsAssignable(idxType, index.Type))
                    continue;
            }
            if (match is not null)
                throw Error(site, $"Ambiguous {Subject()}.");
            match = property;
            if (!TryImportClrTypeWithMap(property.PropertyType, NullableMetadata.IsPropertyNullable(property),
                    NullableMetadata.IsArrayElementNullable(property), clrTypeMap, out var propType, out _))
                throw Error(site, $"{Subject()} has an unsupported signature.");
            matchType = NullableMetadata.ApplyArrayLayers(propType, property);
        }
        if (match is null)
            return null;

        var method = write ? match.GetSetMethod(true) : match.GetGetMethod(true);
        if (method is null || !IsClrMemberAccessible(method, type, owner))
            throw Error(site, $"{Subject()} is {(write ? "read-only" : "write-only")}.");

        if (write && receiver is not null && receiver.Type.IsConst)
            throw Error(site, $"Cannot mutate property '{site.Text}' through const access path '{receiver.Type}'.");
        if (!write && receiver is not null && receiver.Type.IsConst && !IsClrMethodConst(method))
            throw Error(site, $"Cannot read non-const property '{site.Text}' on const receiver '{receiver.Type}'.");

        var result = matchType!.Value;
        var span = BoundSpan.From(site);
        if (write)
            return new ClrSetter(method, type, receiver, index, result, span,
                match.GetGetMethod(true) is { } getter && IsClrMemberAccessible(getter, type, owner) ? getter : null);
        return new BoundClrCall(method, type, receiver, index is null ? [] : [index], result, span);
    }

    private BoundExpression? TryBindClrField(Type type, BoundExpression? receiver, Token name, bool write, BoundAggregate? owner, bool propagateConst = false)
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
        var clrTypeMap = receiver is { Type.IsGenericInstance: true } r
            ? BuildClrGenericMap(type, r.Type.GenericArguments)
            : null;
        if (!TryImportClrTypeWithMap(field.FieldType, NullableMetadata.IsFieldNullable(field),
                NullableMetadata.IsArrayElementNullable(field), clrTypeMap, out var fieldType, out var reason))
            throw Error(name, $"CLR field '{type.FullName}.{name.Text}' has an unsupported signature: {reason}.");
        fieldType = NullableMetadata.ApplyArrayLayers(fieldType, field);
        if (propagateConst && !IsTriviallyImmutable(fieldType))
            fieldType = fieldType.AsConst;
        return new BoundClrFieldPlace(field, type, receiver, fieldType, BoundSpan.From(name));
    }

    private static bool IsTriviallyImmutable(KernType type) =>
        type.ArrayDepth == 0 && (type.Primitive is not (default(PrimitiveTypeCode) or PrimitiveTypeCode.Object) || type.IsEnum);

    private static bool IsClrMethodConst(MethodInfo method)
    {
        try
        {
            if (method.DeclaringType is { FullName: "System.String" })
                return true;
            foreach (var attr in method.CustomAttributes)
            {
                if (attr.AttributeType.FullName is "Kern.Runtime.CompilerServices.ConstAttribute" or "System.Runtime.CompilerServices.IsReadOnlyAttribute")
                    return true;
            }
            if (method.DeclaringType is { } declaring)
            {
                foreach (var attr in declaring.CustomAttributes)
                {
                    if (attr.AttributeType.FullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute")
                        return true;
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (FileLoadException) { }
        catch (TypeLoadException) { }
        return false;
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

    private BoundFieldPlace? TryFindKernField(BoundExpression receiver, Token name, BoundAggregate? owner, bool propagateConst)
    {
        var ownerMap = receiver.Type.IsGenericInstance && receiver.Type.Aggregate is { } agg
            ? BuildTypeMap(agg.TypeParameters, receiver.Type.GenericArguments)
            : EmptyTypeMap;
        for (var type = receiver.Type.Aggregate; type is not null; type = type.BaseClass)
        {
            if (!aggregateScopes[type].Fields.TryGetValue(name.Text, out var field) || field.IsStatic)
                continue;
            CheckAccess(name, "Field", field.Visibility, type, receiver.Type.Aggregate, owner);
            var effective = field.Type.Substitute(ownerMap);
            if ((propagateConst || field.IsInitOnly) && !IsTriviallyImmutable(effective))
                effective = effective.AsConst;
            return new BoundFieldPlace(receiver, field, BoundSpan.From(name), effective);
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

    private BoundExpression EvaluateComptimeCall(BoundCall call, Token site)
    {
        try
        {
            var evaluator = new ComptimeEvaluator();
            var value = evaluator.EvaluateCall(call);
            return value.ToBoundExpression(call.Span);
        }
        catch (Exception ex) when (ex is not CompilationException)
        {
            throw Error(site, $"comptime evaluation failed: {ex.Message}");
        }
    }

    private BoundExpression BindComptimeExpression(ComptimeExpressionSyntax expr, RoutineScope scope, int depth, KernType? expectedType)
    {
        var inner = BindExpression(expr.Expression, scope, depth + 1, expectedType);
        try
        {
            var evaluator = new ComptimeEvaluator();
            return evaluator.EvaluateExpression(inner).ToBoundExpression(BoundSpan.From(expr.Keyword));
        }
        catch (Exception ex) when (ex is not CompilationException)
        {
            throw Error(expr.Keyword, $"comptime evaluation failed: {ex.Message}");
        }
    }

    private BoundExpression BindComptimeBlock(ComptimeBlockSyntax block, RoutineScope scope, int depth, KernType? expectedType)
    {
        var boundBlock = BindValueBlock(block.Body, scope, expectedType);
        try
        {
            var evaluator = new ComptimeEvaluator();
            var temp = new BoundRoutine($"__comptime_{block.Keyword.Position.Line}_{block.Keyword.Position.Column}",
                null, [], boundBlock.Value?.Type ?? KernType.Void, MemberVisibility.Private, BoundSpan.From(block.Keyword))
            {
                Body = boundBlock.Value is null
                    ? boundBlock.Block.Statements
                    : boundBlock.Block.Statements.Append(new BoundReturn(boundBlock.Value, boundBlock.Value.Span)).ToArray(),
            };
            var call = new BoundCall(temp, null, [], BoundSpan.From(block.Keyword));
            return evaluator.EvaluateCall(call).ToBoundExpression(BoundSpan.From(block.Keyword));
        }
        catch (Exception ex) when (ex is not CompilationException)
        {
            throw Error(block.Keyword, $"comptime evaluation failed: {ex.Message}");
        }
    }

    private BoundExpression BindComptimeAssert(ComptimeAssertSyntax assertSyntax, RoutineScope scope, int depth)
    {
        if (assertSyntax.Arguments.Count is < 1 or > 2)
            throw Error(assertSyntax.Keyword, "comptime assert expects 1 or 2 arguments: (condition[, message]).");
        var cond = BindExpression(assertSyntax.Arguments[0], scope, depth + 1, KernType.Boolean);
        cond = RequireType(assertSyntax.Keyword, KernType.Boolean, cond, "comptime assert condition");
        string? message = null;
        if (assertSyntax.Arguments.Count == 2)
        {
            var msgExpr = BindExpression(assertSyntax.Arguments[1], scope, depth + 1, KernType.String);
            if (new ComptimeEvaluator().EvaluateExpression(msgExpr) is ComptimeString s)
                message = s.Value;
        }
        try
        {
            var result = new ComptimeEvaluator().EvaluateExpression(cond);
            if (!ComptimeEvaluator.ToBool(result))
                throw Error(assertSyntax.Keyword, message is null ? "comptime assertion failed." : $"comptime assertion failed: {message}");
        }
        catch (Exception ex) when (ex is not CompilationException)
        {
            throw Error(assertSyntax.Keyword, $"comptime assert failed: {ex.Message}");
        }
        return new BoundInteger(1, KernType.Boolean, BoundSpan.From(assertSyntax.Keyword));
    }

    private BoundExpression BindInvocation(InvocationSyntax call, RoutineScope scope, int depth)
    {
        var span = BoundSpan.From(call.Token);
        if (call is InvokeSyntax invokeExpr)
        {
            var target = BindExpression(invokeExpr.Target, scope, depth + 1);
            if (!target.Type.IsDelegate)
                throw Error(invokeExpr.OpenParen, $"Expression of type '{target.Type}' is not callable.");
            return BindDelegateInvoke(target, invokeExpr.Arguments, span, scope, depth);
        }

        if (call is NewSyntax creation)
        {
            var className = creation.ClassName;
            var typeArgs = creation.TypeArguments;
            if (!className.IsQualified && (typeArgs is null || typeArgs.Count == 0) &&
                FindActiveTypeParameter(className.First.Text) is { } tp)
            {
                if (!tp.RequireNew && !tp.RequireStruct)
                    throw Error(creation.Token, $"Type parameter '{tp.Name}' requires a 'new()' or 'struct' constraint for 'new {tp.Name}()'.");
                if (call.Arguments.Count != 0)
                    throw Error(creation.Token, $"Cannot pass constructor arguments to type parameter '{tp.Name}'.");
                var activator = FindClrType("System.Activator", creation.Token)
                    ?? throw Error(creation.Token, "Missing .NET type 'System.Activator'.");
                var createMethod = activator.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .First(m => m.Name == "CreateInstance" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0);
                var tpType = new KernType(default, typeParameter: tp);
                return new BoundClrCall(createMethod, activator, null, [], tpType, span, TypeArguments: [tpType]);
            }
            if (TryResolveKernType(className, typeArgs, scope.File) is { } kernType)
            {
                if (kernType.Interface is not null)
                    throw Error(creation.Token, $"Cannot instantiate interface '{className}'.");
                if (kernType.Aggregate is { } agg)
                {
                    if (agg.Modifiers.HasFlag(DeclarationModifiers.Abstract))
                    throw Error(creation.Token, $"Cannot instantiate abstract type '{agg.Name}'.");
                var ctors = AccessibleConstructors(agg, scope.Routine.Owner, span, baseInitializer: false);
                    var map = BuildTypeMap(agg.TypeParameters, kernType.GenericArguments);
                    var (ctor, args) = BindKernOverload(ctors, call.Arguments, [], span, scope, depth, map, isConstructor: true, targetName: agg.Name);
                    return new BoundNew(agg, args, span, kernType, ctor);
                }
                throw Error(creation.Token, $"Unknown Kern class '{className}'.");
            }

            var arity = typeArgs?.Count ?? 0;
            if (FindClrTypeWithImports(className, scope.File, arity) is { } clrType)
            {
                if (!IsPublicType(clrType) || clrType.IsInterface || clrType.IsAbstract)
                    throw Error(creation.Token, $"Cannot instantiate CLR type '{clrType.FullName}'.");
                var resolvedTypeArgs = Array.Empty<KernType>();
                if (arity > 0)
                {
                    resolvedTypeArgs = new KernType[arity];
                    for (var i = 0; i < arity; i++)
                    {
                        resolvedTypeArgs[i] = ResolveType(typeArgs![i], scope.File);
                        RejectByRefOrByRefLikeTypeArg(resolvedTypeArgs[i], typeArgs[i].Name.First);
                    }
                    ValidateClrTypeConstraints(clrType, resolvedTypeArgs, creation.Token);
                }
                var (ctor, args) = BindClrConstructor(clrType, call.Arguments, span, scope, depth, allowProtected: false, resolvedTypeArgs);
                var resultType = arity > 0
                    ? new KernType(default, clrType: clrType, genericArguments: resolvedTypeArgs)
                    : ImportClrTypeDirect(clrType, isNullable: false, elementIsNullable: false);
                return new BoundNewClr(ctor, clrType, args, resultType, span);
            }

            throw Error(creation.Token, $"Unknown Kern class '{className}'.");
        }

        if (call is MemberCallSyntax member)
        {
            if (member.Receiver is GenericNameSyntax generic &&
                TryResolveKernType(generic.Name, generic.TypeArguments, scope.File) is { Aggregate: { } owner } staticType)
            {
                var methods = CollectMethods(owner, member.Method.Text, scope.Routine.Owner, member.Method, staticOnly: true);
                if (methods.Count == 0)
                    throw Error(member.Method, $"Type '{staticType}' has no static method '{member.Method.Text}'.");
                var map = BuildTypeMap(owner.TypeParameters, staticType.GenericArguments);
                var (method, args, result, typeArguments) = BindKernOverloadWithGenerics(methods, member.Arguments,
                    ResolveOptionalTypeArguments(member.TypeArguments, scope.File), span, scope, depth, map, false, member.Method.Text);
                return new BoundCall(method, null, args, span, result, typeArguments) { StaticOwnerType = staticType };
            }
            return BindInstanceCall(call, member.Method, BindExpression(member.Receiver, scope, depth + 1), member.TypeArguments, scope, depth);
        }

        var callSyntax = (CallSyntax)call;
        var name = callSyntax.Callee;

        if (!name.IsQualified)
        {
            // Check if local variable / parameter is a delegate.
            if (scope.Names.Find(name.First.Text) is { } localVar)
            {
                var target = new BoundVariablePlace(localVar, span);
                if (!target.Type.IsDelegate)
                    throw Error(name.First, $"Variable '{name.First.Text}' of type '{target.Type}' is not callable.");
                return BindDelegateInvoke(target, call.Arguments, span, scope, depth);
            }

            var funcCandidates = CollectUnqualifiedFunctions(name.First, scope.File);
            if (funcCandidates.Count > 0)
            {
                if (funcCandidates.Count == 1 && funcCandidates[0].IsValueGenericTemplate)
                {
                    var specCall = SpecializeFunctionCall(funcCandidates[0], callSyntax.TypeArguments, call.Arguments, scope, depth, name.First);
                    return specCall.Method.IsComptime && !scope.Routine.IsComptime ? EvaluateComptimeCall(specCall, name.First) : specCall;
                }
                var explicitArgs = ResolveOptionalTypeArguments(callSyntax.TypeArguments, scope.File);
                var (selected, args, retType, inferredTypeArgs) = BindKernOverloadWithGenerics(
                    funcCandidates, call.Arguments, explicitArgs, span, scope, depth, EmptyTypeMap, false, name.First.Text);
                var boundCall = new BoundCall(selected, null, args, span, retType, inferredTypeArgs);
                return selected.IsComptime && !scope.Routine.IsComptime ? EvaluateComptimeCall(boundCall, name.First) : boundCall;
            }

            if (name.First.Text != "print")
                throw Error(name.First, $"Unknown function '{name.First.Text}'.");
            if (call.Arguments.Count != 1)
                throw Error(name.First, "'print' takes exactly one argument.");

            var argument = BindExpression(call.Arguments[0], scope);
            if (argument.Type.IsVoid)
                throw Error(call.Arguments[0].Token, "Cannot print a void value.");
            if (argument.Type.IsByRefLike)
                throw Error(call.Arguments[0].Token, $"Byref-like type '{argument.Type}' cannot be boxed.");
            var code = ClrPrintCode(argument.Type, call.Arguments[0].Token);
            if (code is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16)
                code = PrimitiveTypeCode.Int32;
            else if (code is PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr)
                code = PrimitiveTypeCode.Object;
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

        var explicitTypeArgs = ResolveOptionalTypeArguments(callSyntax.TypeArguments, scope.File);
        var methodName = name.Suffix[^1];
        if (scope.Names.Find(name.First.Text) is not null || name.First.Text == "self")
            return BindInstanceCall(call, methodName, BindName(name, scope, name.Suffix.Count - 1), callSyntax.TypeArguments, scope, depth);

        var receiverParts = name.Suffix.Count - 1;
        var receiverQName = new QualifiedName(name.First, name.Suffix.Take(receiverParts).ToArray());

        if (TryResolveModule(receiverQName, scope.File) is { } targetModule &&
            targetModule.FunctionGroups.TryGetValue(methodName.Text, out var modFuncs))
        {
            var (selected, args, retType, inferredTypeArgs) = BindKernOverloadWithGenerics(
                modFuncs, call.Arguments, explicitTypeArgs, span, scope, depth, EmptyTypeMap, false, methodName.Text);
            return new BoundCall(selected, null, args, span, retType, inferredTypeArgs);
        }

        if (TryResolveKernType(receiverQName, null, scope.File)?.Aggregate is { } kernStatic)
        {
            var candidates = CollectMethods(kernStatic, methodName.Text, scope.Routine.Owner, methodName, staticOnly: true);
            if (candidates.Count > 0)
            {
                var (selected, args, result, generics) = BindKernOverloadWithGenerics(candidates, call.Arguments,
                    explicitTypeArgs, span, scope, depth, EmptyTypeMap, false, methodName.Text);
                return new BoundCall(selected, null, args, span, result, generics);
            }
        }

        if (FindClrTypeWithImports(receiverQName, scope.File) is { } clrTypeStatic)
            return BindClrCall(call, methodName.Text, clrTypeStatic, null, callSyntax.TypeArguments, scope, depth);

        if (TryResolveEnumMember(name, receiverParts, scope.File, out var enumReceiver, out var enumConsumed))
        {
            for (var i = enumConsumed; i < receiverParts; i++)
                enumReceiver = BindMember(enumReceiver, name.Suffix[i], scope.Routine.Owner, scope.File);
            return BindInstanceCall(call, methodName, enumReceiver, callSyntax.TypeArguments, scope, depth);
        }

        if (BindStaticMember(name, receiverParts, scope.File, write: false, scope.Routine.Owner, out var consumed) is { } receiver)
        {
            for (var i = consumed; i < receiverParts; i++)
                receiver = BindMember(receiver, name.Suffix[i], scope.Routine.Owner, scope.File);
            return BindInstanceCall(call, methodName, receiver, callSyntax.TypeArguments, scope, depth);
        }

        throw Error(name.First, $"Unknown .NET type '{receiverQName}'.");
    }

    private BoundDelegateInvoke BindDelegateInvoke(BoundExpression target, IReadOnlyList<ExpressionSyntax> arguments,
        BoundSpan site, RoutineScope scope, int depth)
    {
        var clrType = target.Type.ClrType!;
        var invokeMethod = clrType.GetMethod("Invoke")!;
        var clrMap = target.Type.IsGenericInstance ? BuildClrGenericMap(clrType, target.Type.GenericArguments) : null;
        var parameters = invokeMethod.GetParameters();
        if (parameters.Length != arguments.Count)
            throw Error(site, $"Delegate '{target.Type}' expects {parameters.Length} argument(s), got {arguments.Count}.");

        if (arguments.Any(argument => argument is ArgumentSyntax or LambdaSyntax) ||
            parameters.Any(parameter => parameter.IsIn || parameter.IsOut || parameter.IsOptional || HasParamArray(parameter)))
        {
            var token = new Token { Kind = TokenKind.Identifier, Text = "Invoke", Position = site.Start };
            var (_, result) = ExtractDelegateSignature(target.Type, token);
            var shaped = ShapeCall(ImportClrCallParameters(invokeMethod, clrMap, token), arguments, scope, site, depth);
            return new BoundDelegateInvoke(target, shaped.Arguments, result, site);
        }
        var boundArgs = new BoundExpression[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
        {
            var p = parameters[i];
            if (!TryImportClrTypeWithMap(p.ParameterType, NullableMetadata.IsParameterNullable(p),
                    NullableMetadata.IsArrayElementNullable(p), clrMap, out var pType, out var reason))
                throw Error(site, $"Delegate parameter '{p.Name}' has unsupported type: {reason}.");
            var val = BindExpression(arguments[i], scope, depth + 1, expectedType: pType);
            boundArgs[i] = RequireType(arguments[i].Token, pType, val, "Argument");
        }

        KernType retType;
        if (IsClrVoid(invokeMethod.ReturnType))
            retType = KernType.Void;
        else if (!TryImportClrTypeWithMap(invokeMethod.ReturnType, NullableMetadata.IsReturnNullable(invokeMethod),
                     NullableMetadata.IsArrayElementNullable(invokeMethod), clrMap, out retType, out var retReason))
            throw Error(site, $"Delegate return type has unsupported type: {retReason}.");

        return new BoundDelegateInvoke(target, boundArgs, retType, site);
    }

    private IReadOnlyList<BoundRoutine> AccessibleConstructors(BoundAggregate type, BoundAggregate? owner,
        BoundSpan site, bool baseInitializer)
    {
        var candidates = aggregateScopes[type].Constructors.Where(ctor => ctor.Visibility switch
        {
            MemberVisibility.Private => owner == type,
            MemberVisibility.Protected => owner == type || (baseInitializer && IsSameOrDerived(owner, type)),
            _ => true,
        }).ToArray();
        if (candidates.Length == 0)
            throw Error(site, $"Type '{type.Name}' has no accessible constructor.");
        return candidates;
    }

    private (ConstructorInfo? Constructor, BoundExpression[] Arguments) BindClrConstructor(Type clrType,
        IReadOnlyList<ExpressionSyntax> arguments, BoundSpan site, RoutineScope scope, int depth, bool allowProtected,
        IReadOnlyList<KernType> typeArguments)
    {
        if (clrType.IsValueType && arguments.Count == 0)
        {
            var parameterless = clrType.GetConstructor(BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes);
            return (parameterless, []);
        }

        var clrMap = typeArguments.Count > 0 ? BuildClrGenericMap(clrType, typeArguments) : null;
        ConstructorInfo[] ctors;
        try
        {
            ctors = clrType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{clrType.FullName}'", site.Start);
        }

        if (arguments.Any(argument => argument is ArgumentSyntax or LambdaSyntax) ||
            ctors.Any(ctor => ctor.GetParameters().Any(parameter => parameter.IsOptional || HasParamArray(parameter))))
        {
            var token = new Token { Kind = TokenKind.Identifier, Text = clrType.Name, Position = site.Start };
            var accessible = ctors.Where(ctor => ctor.IsPublic || allowProtected && (ctor.IsFamily || ctor.IsFamilyOrAssembly)).ToArray();
            var selected = SelectShapedCandidate(accessible,
                ctor => ShapeCall(ImportClrCallParameters(ctor, clrMap, token), arguments, scope, site, depth),
                scope, site, clrType.FullName!);
            var shape = ShapeCall(ImportClrCallParameters(selected, clrMap, token), arguments, scope, site, depth);
            return (selected, shape.Arguments);
        }
        var arityMatches = ctors.Where(c =>
            c.GetParameters().Length == arguments.Count &&
            (c.IsPublic || (allowProtected && (c.IsFamily || c.IsFamilyOrAssembly)))).ToArray();
        var boundArgs = BindClrCallArguments(arguments, arityMatches, clrMap, scope, depth);

        ConstructorInfo? best = null;
        int[]? bestRanks = null;
        var ambiguous = false;
        string? unsupportedReason = null;
        BoundExpression[]? bestConverted = null;

        foreach (var ctor in arityMatches)
        {
            if (!TryImportParameterTypes(ctor.GetParameters(), clrMap, out var paramTypes, out var reason))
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
                ambiguous = true;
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

    private BoundExpression BindInstanceCall(InvocationSyntax call, Token name, BoundExpression receiver,
        IReadOnlyList<TypeSyntax>? rawTypeArgs, RoutineScope scope, int depth)
    {
        var span = BoundSpan.From(name);
        if (receiver.Type.IsByRef)
            receiver = new BoundDeref(receiver, receiver.Span);
        if (receiver.Type.IsNullableValueType)
            return BindNullableMethodCall(call, name, receiver, scope, depth);
        if (receiver.Type.IsNullable)
            throw Error(name, $"Cannot call method '{name.Text}' on nullable type '{receiver.Type}'.");

        var explicitTypeArgs = ResolveOptionalTypeArguments(rawTypeArgs, scope.File);

        // 1. Check Kern interface methods.
        if (receiver.Type.Interface is { } contract)
        {
            var choices = InterfaceHierarchy(receiver.Type)
                .Where(current => current.Interface?.AllMethods.Any(method => method.Name == name.Text) == true)
                .ToArray();
            if (choices.Length > 1 && choices[0].Interface != contract)
                throw Error(name, $"Ambiguous inherited interface method '{name.Text}'.");
            if (choices.FirstOrDefault() is { Interface: { } declaring } view)
            {
                var ifaceMatches = declaring.AllMethods.Where(method => method.Name == name.Text).ToArray();
                var map = BuildTypeMap(declaring.TypeParameters, view.GenericArguments);
                var (selected, args, retType, inferredTypeArgs) = BindKernOverloadWithGenerics(
                    ifaceMatches, call.Arguments, explicitTypeArgs, span, scope, depth, map, false, $"{declaring.Name}.{name.Text}");
                if (receiver.Type.IsConst && !selected.IsConst)
                    throw Error(name, $"Cannot call non-const method '{declaring.Name}.{name.Text}' on const receiver '{receiver.Type}'.");
                var effective = view == receiver.Type ? receiver : new BoundConversion(receiver, view, ConversionKind.ReferenceCast, span);
                return new BoundCall(selected, effective, args, span, retType, inferredTypeArgs);
            }
        }

        // 2. Check Kern class/struct instance methods (instance ALWAYS beats extensions!).
        if (receiver.Type.Aggregate is { } agg)
        {
            var instanceCandidates = CollectMethods(agg, name.Text, scope.Routine.Owner, name);
            if (instanceCandidates.Count > 0)
            {
                var ownerMap = BuildTypeMap(agg.TypeParameters, receiver.Type.GenericArguments);
                var (selected, args, retType, inferredTypeArgs) = BindKernOverloadWithGenerics(
                    instanceCandidates, call.Arguments, explicitTypeArgs, span, scope, depth, ownerMap, false, $"{agg.Name}.{name.Text}");
                if (receiver.Type.IsConst && !selected.IsConst)
                    throw Error(name, $"Cannot call non-const method '{selected.Owner!.Name}.{name.Text}' on const receiver '{receiver.Type}'.");
                return new BoundCall(selected, receiver, args, span, retType, inferredTypeArgs);
            }
            // Also check inherited CLR base class (or System.Object) methods.
            var clrBase = GetEffectiveClrBase(agg) ?? (agg.IsStruct ? null : ClrReceiverType(receiver.Type, name));
            if (clrBase is not null && TryBindClrInstanceCall(call, name, clrBase, receiver, rawTypeArgs, scope, depth, out var clrCall))
                return clrCall;
        }

        // 3. Check CLR instance methods (on primitives, strings, objects, external CLR types).
        if (receiver.Type.Aggregate is null && receiver.Type.Enum is null && receiver.Type.ArrayDepth == 0 && receiver.Type.Interface is null)
        {
            var clrReceiverType = receiver.Type.TypeParameter is not null
                ? ResolveTypeParameterClrBase(receiver.Type.TypeParameter)
                : ClrReceiverType(receiver.Type, name);
            if (clrReceiverType is not null && TryBindClrInstanceCall(call, name, clrReceiverType, receiver, rawTypeArgs, scope, depth, out var clrCall))
                return clrCall;
        }

        // 4. Check extension methods (current module has priority over imported modules).
        if (TryBindExtensionCall(call, name, receiver, explicitTypeArgs, span, scope, depth, out var extCall))
            return extCall;

        // 5. Check CLR extension methods from imported namespaces/assemblies.
        if (TryBindClrExtensionCall(call, name, receiver, explicitTypeArgs, span, scope, depth, out var clrExtCall))
            return clrExtCall;

        // If no extension matched, fall back to CLR call for a clear CLR diagnostic when applicable.
        if (receiver.Type.Aggregate is null && receiver.Type.Enum is null && receiver.Type.ArrayDepth == 0 && receiver.Type.Interface is null &&
            receiver.Type.TypeParameter is null)
        {
            return BindClrCall(call, name.Text, ClrReceiverType(receiver.Type, name), receiver, rawTypeArgs, scope, depth);
        }

        throw Error(name, $"Type '{receiver.Type}' has no method '{name.Text}'.");
    }

    private Type? ResolveTypeParameterClrBase(BoundTypeParameter tp)
    {
        foreach (var c in tp.Constraints)
        {
            if (c.ClrType is { IsClass: true } cls)
                return cls;
        }
        return typeof(object);
    }

    private bool TryBindClrInstanceCall(InvocationSyntax call, Token name, Type clrType, BoundExpression receiver,
        IReadOnlyList<TypeSyntax>? rawTypeArgs, RoutineScope scope, int depth, out BoundClrCall result)
    {
        result = null!;
        var flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic;
        var has = false;
        try
        {
            has = clrType.GetMember(name.Text, MemberTypes.Method, flags).Length > 0;
            if (!has && clrType.IsInterface)
                has = clrType.GetInterfaces().Any(i => i.GetMember(name.Text, MemberTypes.Method, BindingFlags.Public | BindingFlags.Instance).Length > 0);
        }
        catch (FileNotFoundException) { }
        catch (FileLoadException) { }
        catch (TypeLoadException) { }
        if (!has)
            return false;

        result = BindClrCall(call, name.Text, clrType, receiver, rawTypeArgs, scope, depth);
        return true;
    }

    private bool TryBindExtensionCall(InvocationSyntax call, Token name, BoundExpression receiver,
        IReadOnlyList<KernType> explicitTypeArgs, BoundSpan span, RoutineScope scope, int depth, out BoundCall result)
    {
        result = null!;
        // Current module extensions take precedence over imported module extensions.
        if (scope.File.Module.ExtensionGroups.TryGetValue(name.Text, out var localExts))
        {
            var matching = FilterCompatibleExtensions(localExts, receiver.Type, explicitTypeArgs);
            if (matching.Count > 0)
            {
                result = BindExtensionOverload(matching, receiver, call.Arguments, explicitTypeArgs, span, scope, depth, name.Text);
                return true;
            }
        }

        var importedMatches = new List<BoundRoutine>();
        foreach (var import in scope.File.Imports)
        {
            if (import.HasAlias)
                continue;
            if (!modules.TryGetValue(import.FullName, out var imported))
                continue;
            if (!imported.ExtensionGroups.TryGetValue(name.Text, out var exts))
                continue;
            importedMatches.AddRange(FilterCompatibleExtensions(exts, receiver.Type, explicitTypeArgs));
        }

        if (importedMatches.Count > 0)
        {
            result = BindExtensionOverload(importedMatches, receiver, call.Arguments, explicitTypeArgs, span, scope, depth, name.Text);
            return true;
        }
        return false;
    }

    private bool TryBindClrExtensionCall(InvocationSyntax call, Token name, BoundExpression receiver,
        IReadOnlyList<KernType> explicitTypeArgs, BoundSpan span, RoutineScope scope, int depth, out BoundClrCall result)
    {
        result = null!;
        List<MethodInfo>? candidates = null;
        var expectedArity = 1 + call.Arguments.Count;
        foreach (var import in scope.File.Imports)
        {
            if (import.HasAlias || modules.ContainsKey(import.FullName))
                continue;
            var nsExts = GetClrExtensionsForNamespace(import.FullName);
            if (!nsExts.TryGetValue(name.Text, out var group))
                continue;
            foreach (var m in group)
            {
                if (m.GetParameters().Length != expectedArity &&
                    !m.GetParameters().Any(parameter => parameter.IsOptional || HasParamArray(parameter)))
                    continue;
                if (explicitTypeArgs.Count > 0 && (!m.IsGenericMethod || m.GetGenericArguments().Length != explicitTypeArgs.Count))
                    continue;
                (candidates ??= []).Add(m);
            }
        }
        if (candidates is null || candidates.Count == 0)
            return false;

        if (call.Arguments.Any(argument => argument is ArgumentSyntax or LambdaSyntax) ||
            candidates.Any(method => method.GetParameters().Any(parameter => parameter.IsOptional || HasParamArray(parameter))))
        {
            var syntax = new ExpressionSyntax[] { new PreboundArgumentSyntax(name, receiver) }.Concat(call.Arguments).ToArray();
            var chosen = SelectShapedCandidate(candidates, method =>
                BindClrCallShape(method, syntax, name, scope, depth, null, explicitTypeArgs).Shape, scope, span, name.Text);
            var (shape, returnType, typeArgs) = BindClrCallShape(chosen, syntax, name, scope, depth, null, explicitTypeArgs);
            result = new BoundClrCall(chosen, chosen.DeclaringType!, null, shape.Arguments, returnType, span, TypeArguments: typeArgs);
            return true;
        }

        var allArgs = new BoundExpression[expectedArity];
        allArgs[0] = receiver;
        for (var i = 0; i < call.Arguments.Count; i++)
            allArgs[i + 1] = BindExpression(call.Arguments[i], scope, depth + 1);

        MethodInfo? best = null;
        KernType bestResult = KernType.Void;
        int[]? bestRanks = null;
        BoundExpression[]? bestConverted = null;
        IReadOnlyList<KernType>? bestTypeArgs = null;
        var ambiguous = false;

        foreach (var method in candidates)
        {
            if ((method.CallingConvention & CallingConventions.VarArgs) != 0)
                continue;

            Dictionary<Type, KernType>? methodMap = null;
            KernType[]? usedMethodTypeArgs = null;
            if (method.IsGenericMethod)
            {
                var def = method.IsGenericMethodDefinition ? method : method.GetGenericMethodDefinition();
                var gParams = def.GetGenericArguments();
                if (explicitTypeArgs.Count > 0)
                {
                    if (explicitTypeArgs.Count != gParams.Length)
                        continue;
                    usedMethodTypeArgs = explicitTypeArgs.ToArray();
                    methodMap = new Dictionary<Type, KernType>();
                    for (var g = 0; g < gParams.Length; g++)
                        methodMap[gParams[g]] = usedMethodTypeArgs[g];
                }
                else
                {
                    if (!TryInferClrMethodTypeArgs(def, allArgs, null, out methodMap, out usedMethodTypeArgs))
                        continue;
                }
            }

            if (!TryImportClrMethodSignature(method, name.Position, out var paramTypes, out var candidateResult, out _, methodMap))
                continue;

            var ranks = ScoreOverload(allArgs, paramTypes);
            if (ranks is null)
                continue;

            var cmp = bestRanks is null ? -1 : CompareRanks(ranks, bestRanks, best!.IsGenericMethod, method.IsGenericMethod);
            if (cmp < 0)
            {
                best = method;
                bestResult = candidateResult;
                bestRanks = ranks;
                ambiguous = false;
                bestConverted = ConvertArguments(allArgs, paramTypes);
                bestTypeArgs = usedMethodTypeArgs;
            }
            else if (cmp == 0)
                ambiguous = true;
        }

        if (best is null)
            return false;
        if (ambiguous)
            throw Error(span, $"Ambiguous extension method '{name.Text}'.");
        if (best.IsGenericMethod && bestTypeArgs is { Count: > 0 })
        {
            var def = best.IsGenericMethodDefinition ? best : best.GetGenericMethodDefinition();
            ValidateClrMethodTypeConstraints(def, bestTypeArgs.ToArray(), name);
        }
        if (receiver.Type.IsConst && !IsClrMethodConst(best))
            throw Error(name, $"Cannot call non-const extension method '{best.DeclaringType?.FullName}.{name.Text}' on const receiver '{receiver.Type}'.");
        result = new BoundClrCall(best, best.DeclaringType!, null, bestConverted!, bestResult, span, TypeArguments: bestTypeArgs);
        return true;
    }

    private Dictionary<string, List<MethodInfo>> GetClrExtensionsForNamespace(string ns)
    {
        if (clrExtensionMethods.TryGetValue(ns, out var cached))
            return cached;
        cached = new Dictionary<string, List<MethodInfo>>(StringComparer.Ordinal);
        clrExtensionMethods[ns] = cached;
        EnsureClrTypeIndex();
        if (!clrTypeIndex.TryGetValue(ns, out var types))
            return cached;
        foreach (var type in types)
        {
            if (!type.IsAbstract || !type.IsSealed || !HasExtensionAttribute(type))
                continue;
            MethodInfo[] methods;
            try { methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static); }
            catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException) { continue; }
            foreach (var method in methods)
            {
                if (!method.IsStatic || method.GetParameters().Length == 0 || !HasExtensionAttribute(method))
                    continue;
                if (!cached.TryGetValue(method.Name, out var list))
                {
                    list = [];
                    cached[method.Name] = list;
                }
                list.Add(method);
            }
        }
        return cached;
    }

    private static bool HasExtensionAttribute(MemberInfo member)
    {
        try
        {
            foreach (var attr in member.CustomAttributes)
            {
                if (attr.AttributeType.FullName == "System.Runtime.CompilerServices.ExtensionAttribute")
                    return true;
            }
        }
        catch (FileNotFoundException) { }
        catch (FileLoadException) { }
        catch (TypeLoadException) { }
        return false;
    }

    private static List<BoundRoutine> FilterCompatibleExtensions(List<BoundRoutine> extensions, KernType receiverType, IReadOnlyList<KernType> explicitTypeArgs)
    {
        var result = new List<BoundRoutine>();
        foreach (var ext in extensions)
        {
            if (ext.Parameters.Count == 0)
                continue;
            if (explicitTypeArgs.Count > 0 && ext.TypeParameters.Count != explicitTypeArgs.Count)
                continue;
            var selfType = ext.Parameters[0].Type;
            if (ext.TypeParameters.Count > 0 && explicitTypeArgs.Count > 0)
            {
                var map = BuildTypeMap(ext.TypeParameters, explicitTypeArgs);
                selfType = selfType.Substitute(map);
            }
            if (ext.TypeParameters.Count > 0 && explicitTypeArgs.Count == 0)
            {
                var inferred = new Dictionary<BoundTypeParameter, KernType>();
                if (TryInferTypeArgs(selfType, receiverType, inferred))
                    selfType = selfType.Substitute(inferred);
            }
            if (IsAssignable(selfType, receiverType))
                result.Add(ext);
        }
        return result;
    }

    private BoundCall BindExtensionOverload(List<BoundRoutine> candidates, BoundExpression receiver,
        IReadOnlyList<ExpressionSyntax> arguments, IReadOnlyList<KernType> explicitTypeArgs,
        BoundSpan span, RoutineScope scope, int depth, string name)
    {
        if (arguments.Any(argument => argument is ArgumentSyntax or LambdaSyntax) || candidates.Any(candidate =>
            candidate.Parameters.Any(parameter => parameter.DefaultValue is not null ||
                parameter.ParameterModifier is ParameterModifier.Params or ParameterModifier.In or ParameterModifier.Out)))
        {
            var token = new Token { Kind = TokenKind.Identifier, Text = name, Position = span.Start };
            var syntax = new ExpressionSyntax[] { new PreboundArgumentSyntax(token, receiver) }.Concat(arguments).ToArray();
            var (routine, shaped, result, inferred) = BindShapedKernCall(candidates, syntax, explicitTypeArgs,
                span, scope, depth, EmptyTypeMap, name);
            return new BoundCall(routine, null, shaped, span, result, inferred);
        }

        var allArgs = new List<BoundExpression>(1 + arguments.Count) { receiver };
        for (var i = 0; i < arguments.Count; i++)
            allArgs.Add(BindExpression(arguments[i], scope, depth + 1));

        BoundRoutine? best = null;
        int[]? bestRanks = null;
        BoundExpression[]? bestConverted = null;
        KernType bestRet = KernType.Void;
        IReadOnlyList<KernType>? bestTypeArgs = null;
        var ambiguous = false;

        foreach (var candidate in candidates)
        {
            if (candidate.Parameters.Count != allArgs.Count)
                continue;
            var map = BuildMethodTypeMap(candidate, explicitTypeArgs, allArgs, EmptyTypeMap, skipFirstParam: false);
            if (map is null)
                continue;
            var paramTypes = candidate.Parameters.Select(p => p.Type.Substitute(map)).ToArray();
            var ranks = ScoreOverload(allArgs.ToArray(), paramTypes);
            if (ranks is null)
                continue;
            var cmp = bestRanks is null ? -1 : CompareRanks(ranks, bestRanks, best!.TypeParameters.Count > 0, candidate.TypeParameters.Count > 0);
            if (cmp < 0)
            {
                best = candidate;
                bestRanks = ranks;
                ambiguous = false;
                bestConverted = ConvertArguments(allArgs.ToArray(), paramTypes);
                bestRet = candidate.Result.Substitute(map);
                bestTypeArgs = candidate.TypeParameters.Count > 0 ? candidate.TypeParameters.Select(tp => map[tp]).ToArray() : null;
            }
            else if (cmp == 0)
                ambiguous = true;
        }

        if (ambiguous)
            throw Error(span, $"Ambiguous extension method '{name}'.");
        if (best is null)
            throw Error(span, $"No extension method '{name}' matches the argument types.");
        return new BoundCall(best, null, bestConverted!, span, bestRet, bestTypeArgs);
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
        if (name.Text == "ToString" && call.Arguments.Count == 0)
        {
            var objectType = FindClrType("System.Object", name) ?? typeof(object);
            var method = objectType.GetMethod("ToString", Type.EmptyTypes)!;
            return new BoundClrCall(method, objectType, receiver, [], KernType.String, span);
        }
        if (name.Text == "GetHashCode" && call.Arguments.Count == 0)
        {
            var objectType = FindClrType("System.Object", name) ?? typeof(object);
            var method = objectType.GetMethod("GetHashCode", Type.EmptyTypes)!;
            return new BoundClrCall(method, objectType, receiver, [], new KernType(PrimitiveTypeCode.Int32), span);
        }
        if (name.Text == "Equals" && call.Arguments.Count == 1)
        {
            var objectType = FindClrType("System.Object", name) ?? typeof(object);
            var nullableObj = KernType.Object.AsNullable;
            var arg = BindExpression(call.Arguments[0], scope, depth + 1, expectedType: nullableObj);
            arg = RequireType(call.Arguments[0].Token, nullableObj, arg, "Argument");
            var method = objectType.GetMethod("Equals", [objectType])!;
            return new BoundClrCall(method, objectType, receiver, [arg], KernType.Boolean, span);
        }
        throw Error(name, $"Nullable value type '{receiver.Type}' has no method '{name.Text}'.");
    }

    private List<BoundRoutine> CollectMethods(BoundAggregate type, string name, BoundAggregate? owner, Token? site = null, bool staticOnly = false)
    {
        var result = new List<BoundRoutine>();
        for (var current = type; current is not null; current = current.BaseClass)
        {
            if (aggregateScopes[current].MethodGroups.TryGetValue(name, out var group))
            {
                foreach (var m in group)
                {
                    if (m.IsStatic != staticOnly)
                        continue;
                    if (m.Visibility == MemberVisibility.Private && current != owner)
                        continue;
                    if (m.Visibility == MemberVisibility.Protected && (owner is null || !IsSameOrDerived(owner, current)))
                        continue;
                    if (!result.Any(existing => SameParameterList(existing, m)))
                        result.Add(m);
                }
            }
        }
        // If no accessible method found, still check inaccessible methods so we emit exact visibility diagnostic.
        if (result.Count == 0)
        {
            var hidden = FindMethod(type, name);
            if (hidden is not null)
                CheckAccess(site ?? new Token { Position = hidden.Span.Start, Text = name }, "Method", hidden.Visibility, hidden.Owner!, type, owner);
        }
        return result;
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

    private BoundRoutine? FindMatchingMethod(BoundAggregate? type, BoundRoutine target)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (aggregateScopes[type].MethodGroups.TryGetValue(target.Name, out var group))
            {
                foreach (var m in group)
                {
                    if (m.Parameters.Count == target.Parameters.Count)
                        return m;
                }
            }
        }
        return null;
    }

    private BoundRoutine? FindMatchingMethodByNameAndParams(BoundAggregate? type, BoundRoutine target,
        IReadOnlyDictionary<BoundTypeParameter, KernType> map)
    {
        for (; type is not null; type = type.BaseClass)
        {
            if (aggregateScopes[type].MethodGroups.TryGetValue(target.Name, out var group))
            {
                foreach (var m in group)
                {
                    if (SameSignatureWithMap(m, target, map))
                        return m;
                }
            }
        }
        return null;
    }

    private (BoundRoutine Routine, BoundExpression[] Arguments) BindKernOverload(
        IReadOnlyList<BoundRoutine> candidates, IReadOnlyList<ExpressionSyntax> arguments,
        IReadOnlyList<KernType> explicitTypeArgs, BoundSpan site, RoutineScope scope, int depth,
        IReadOnlyDictionary<BoundTypeParameter, KernType> ownerMap, bool isConstructor, string targetName)
    {
        var (routine, args, _, _) = BindKernOverloadWithGenerics(candidates, arguments, explicitTypeArgs, site, scope, depth, ownerMap, isConstructor, targetName);
        return (routine, args);
    }

    private (BoundRoutine Routine, BoundExpression[] Arguments, KernType ReturnType, IReadOnlyList<KernType>? TypeArgs)
        BindKernOverloadWithGenerics(
            IReadOnlyList<BoundRoutine> candidates, IReadOnlyList<ExpressionSyntax> arguments,
            IReadOnlyList<KernType> explicitTypeArgs, BoundSpan site, RoutineScope scope, int depth,
            IReadOnlyDictionary<BoundTypeParameter, KernType> ownerMap, bool isConstructor, string targetName)
    {
        if (arguments.Any(argument => argument is ArgumentSyntax or LambdaSyntax) ||
            candidates.Any(candidate => candidate.Parameters.Any(parameter => parameter.DefaultValue is not null ||
                parameter.ParameterModifier is ParameterModifier.Params or ParameterModifier.In or ParameterModifier.Out)))
            return BindShapedKernCall(candidates, arguments, explicitTypeArgs, site, scope, depth, ownerMap, targetName);

        var arityMatches = candidates.Where(c => c.Parameters.Count == arguments.Count &&
            (explicitTypeArgs.Count == 0 || c.TypeParameters.Count == explicitTypeArgs.Count)).ToList();

        if (arityMatches.Count == 0)
        {
            var single = candidates[0];
            var detail = single.Parameters.Count == 0 ? "takes no arguments" : $"expects {single.Parameters.Count} argument(s), got {arguments.Count}";
            var prefix = isConstructor ? $"Constructor for '{targetName}'"
                : single.Interface is { } iface ? $"Method '{iface.Name}.{single.Name}'"
                : single.Owner is null ? $"Function '{single.Name}'" : $"Method '{single.Owner.Name}.{single.Name}'";
            throw Error(site, $"{prefix} {detail}.");
        }

        // Fast exact path for single candidate (preserves contextual literal & delegate typing!).
        if (arityMatches.Count == 1)
        {
            var routine = arityMatches[0];
            var boundArgs = new BoundExpression[arguments.Count];
            var map = new Dictionary<BoundTypeParameter, KernType>(ownerMap);
            if (explicitTypeArgs.Count > 0)
            {
                for (var i = 0; i < routine.TypeParameters.Count; i++)
                {
                    ValidateKernTypeConstraints(routine.TypeParameters[i], explicitTypeArgs[i], site.Start);
                    map[routine.TypeParameters[i]] = explicitTypeArgs[i];
                }
            }
            for (var i = 0; i < arguments.Count; i++)
            {
                var param = routine.Parameters[i];
                var expected = param.Type.Substitute(map);
                var val = BindExpression(arguments[i], scope, depth + 1,
                    expectedType: routine.TypeParameters.Count > 0 && explicitTypeArgs.Count == 0 && expected.TypeParameter is not null ? null : expected);
                if (routine.TypeParameters.Count > 0 && explicitTypeArgs.Count == 0)
                {
                    TryInferTypeArgs(param.Type, val.Type, map);
                    expected = param.Type.Substitute(map);
                }
                if (!IsAssignable(expected, val.Type))
                    throw Error(arguments[i].Token, $"Argument '{param.Name}' requires {expected}, found {val.Type}.");
                boundArgs[i] = ConvertAssignable(expected, val);
            }
            if (routine.TypeParameters.Count > 0 && explicitTypeArgs.Count == 0)
            {
                foreach (var tp in routine.TypeParameters)
                {
                    if (!map.TryGetValue(tp, out var inferred))
                        throw Error(site, $"Could not infer type argument for '{tp.Name}'.");
                    ValidateKernTypeConstraints(tp, inferred, site.Start);
                }
            }
            var retType = routine.Result.Substitute(map);
            var usedTypeArgs = routine.TypeParameters.Count > 0 ? routine.TypeParameters.Select(tp => map[tp]).ToArray() : null;
            return (routine, boundArgs, retType, usedTypeArgs);
        }

        // Multiple overloads: bind arguments once, rank order-independently.
        var evaluated = new BoundExpression[arguments.Count];
        for (var i = 0; i < arguments.Count; i++)
            evaluated[i] = BindExpression(arguments[i], scope, depth + 1);

        BoundRoutine? best = null;
        int[]? bestRanks = null;
        BoundExpression[]? bestConverted = null;
        KernType bestRet = KernType.Void;
        IReadOnlyList<KernType>? bestTypeArgs = null;
        var ambiguous = false;

        foreach (var candidate in arityMatches)
        {
            var map = BuildMethodTypeMap(candidate, explicitTypeArgs, evaluated, ownerMap, skipFirstParam: false);
            if (map is null)
                continue;
            var paramTypes = candidate.Parameters.Select(p => p.Type.Substitute(map)).ToArray();
            var ranks = ScoreOverload(evaluated, paramTypes);
            if (ranks is null)
                continue;
            var cmp = bestRanks is null ? -1 : CompareRanks(ranks, bestRanks, best!.TypeParameters.Count > 0, candidate.TypeParameters.Count > 0);
            if (cmp < 0)
            {
                best = candidate;
                bestRanks = ranks;
                ambiguous = false;
                bestConverted = ConvertArguments(evaluated, paramTypes);
                bestRet = candidate.Result.Substitute(map);
                bestTypeArgs = candidate.TypeParameters.Count > 0 ? candidate.TypeParameters.Select(tp => map[tp]).ToArray() : null;
            }
            else if (cmp == 0)
                ambiguous = true;
        }

        if (ambiguous)
            throw Error(site, $"Ambiguous overload for '{targetName}'.");
        if (best is null)
            throw Error(site, $"No overload for '{targetName}' matches the argument types.");
        return (best, bestConverted!, bestRet, bestTypeArgs);
    }

    private Dictionary<BoundTypeParameter, KernType>? BuildMethodTypeMap(BoundRoutine candidate,
        IReadOnlyList<KernType> explicitTypeArgs, IReadOnlyList<BoundExpression> args,
        IReadOnlyDictionary<BoundTypeParameter, KernType> ownerMap, bool skipFirstParam)
    {
        var map = new Dictionary<BoundTypeParameter, KernType>(ownerMap);
        if (explicitTypeArgs.Count > 0)
        {
            if (explicitTypeArgs.Count != candidate.TypeParameters.Count)
                return null;
            for (var i = 0; i < explicitTypeArgs.Count; i++)
                map[candidate.TypeParameters[i]] = explicitTypeArgs[i];
            return map;
        }
        if (candidate.TypeParameters.Count == 0)
            return map;
        var start = skipFirstParam ? 1 : 0;
        for (var i = start; i < candidate.Parameters.Count && i < args.Count; i++)
            TryInferTypeArgs(candidate.Parameters[i].Type, args[i].Type, map);
        foreach (var tp in candidate.TypeParameters)
        {
            if (!map.ContainsKey(tp))
                return null;
        }
        return map;
    }

    private static bool TryInferTypeArgs(KernType pattern, KernType actual, Dictionary<BoundTypeParameter, KernType> map)
    {
        if (pattern.TypeParameter is { } tp)
        {
            if (!map.ContainsKey(tp))
            {
                map[tp] = actual;
                return true;
            }
            return map[tp] == actual;
        }
        if (pattern.ArrayDepth > 0 && actual.ArrayDepth == pattern.ArrayDepth)
            return TryInferTypeArgs(pattern.LeafType, actual.LeafType, map);
        if (pattern.GenericArguments.Count > 0 && pattern.GenericArguments.Count == actual.GenericArguments.Count)
        {
            var ok = true;
            for (var i = 0; i < pattern.GenericArguments.Count; i++)
                ok &= TryInferTypeArgs(pattern.GenericArguments[i], actual.GenericArguments[i], map);
            return ok;
        }
        return false;
    }

    private BoundExpression[] BindClrCallArguments(IReadOnlyList<ExpressionSyntax> arguments,
        IReadOnlyList<MethodBase> arityCandidates, Dictionary<Type, KernType>? clrMap, RoutineScope scope, int depth)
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
                if (TryImportClrTypeWithMap(p.ParameterType, NullableMetadata.IsParameterNullable(p),
                        NullableMetadata.IsArrayElementNullable(p), clrMap, out var pType, out _))
                    hint = pType;
            }
            result[i] = BindExpression(arguments[i], scope, depth + 1, expectedType: hint);
        }
        return result;
    }

    private BoundClrCall BindClrCall(InvocationSyntax call, string name, Type type, BoundExpression? receiver,
        IReadOnlyList<TypeSyntax>? rawTypeArgs, RoutineScope scope, int depth)
    {
        var explicitTypeArgs = ResolveOptionalTypeArguments(rawTypeArgs, scope.File);
        var clrMap = receiver is { Type.IsGenericInstance: true } r
            ? BuildClrGenericMap(type, r.Type.GenericArguments)
            : null;
        MethodInfo[] candidates;
        try
        {
            var flags = BindingFlags.Public | (receiver is null
                ? BindingFlags.Static | BindingFlags.FlattenHierarchy
                : BindingFlags.Instance | BindingFlags.NonPublic);
            candidates = type.GetMember(name, MemberTypes.Method, flags)
                .OfType<MethodInfo>()
                .Where(m => IsClrMemberAccessible(m, type, scope.Routine.Owner))
                .ToArray();
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{type.FullName}.{name}'", call.Token.Position);
        }

        if (receiver is not null && type.IsInterface)
        {
            var extra = new List<MethodInfo>(candidates);
            foreach (var iface in type.GetInterfaces())
            {
                try
                {
                    extra.AddRange(iface.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .Where(m => m.Name == name));
                }
                catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
                {
                    throw AssemblyReferences.DescribeLoadError(error, $"'{iface.FullName}.{name}'", call.Token.Position);
                }
            }
            candidates = extra.ToArray();
        }

        if (call.Arguments.Any(argument => argument is ArgumentSyntax or LambdaSyntax) ||
            (!candidates.Any(method => method.GetParameters().Length == call.Arguments.Count &&
                !method.GetParameters().Any(HasParamArray)) &&
                candidates.Any(method => method.GetParameters().Any(parameter => parameter.IsOptional || HasParamArray(parameter)))))
        {
            var callSpan = BoundSpan.From(call.Token);
            var selected = SelectShapedCandidate(candidates, method =>
                BindClrCallShape(method, call.Arguments, call.Token, scope, depth, clrMap, explicitTypeArgs).Shape,
                scope, callSpan, $"{type.FullName}.{name}");
            var (shape, returnType, typeArguments) = BindClrCallShape(selected, call.Arguments, call.Token, scope, depth, clrMap, explicitTypeArgs);
            if (receiver is { Type.IsConst: true } && !IsClrMethodConst(selected))
                throw Error(call.Token, $"Cannot call non-const method '{type.FullName}.{name}' on const receiver '{receiver.Type}'.");
            return new BoundClrCall(selected, type, receiver, shape.Arguments, returnType, callSpan, TypeArguments: typeArguments);
        }

        candidates = candidates.Where(method => method.GetParameters().Length == call.Arguments.Count).ToArray();
        var boundArgs = BindClrCallArguments(call.Arguments, candidates, clrMap, scope, depth);
        var (method, result, converted, usedTypeArgs) = BindClrMethodOverload(type, name, boundArgs, null, call.Token,
            instance: receiver is not null, owner: scope.Routine.Owner, prefiltered: candidates, clrMap: clrMap, explicitTypeArgs: explicitTypeArgs);
        if (receiver is not null && receiver.Type.IsConst && !IsClrMethodConst(method))
            throw Error(call.Token, $"Cannot call non-const method '{type.FullName}.{name}' on const receiver '{receiver.Type}'.");
        return new BoundClrCall(method, type, receiver, converted, result, BoundSpan.From(call.Token), TypeArguments: usedTypeArgs);
    }

    private (MethodInfo Method, KernType Result, BoundExpression[] Arguments, IReadOnlyList<KernType>? TypeArgs) BindClrMethodOverload(
        Type type, string name, BoundExpression[] arguments, KernType[]? exactSignature,
        Token site, bool instance, BoundAggregate? owner, MethodInfo[]? prefiltered = null,
        Dictionary<Type, KernType>? clrMap = null, IReadOnlyList<KernType>? explicitTypeArgs = null)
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
        IReadOnlyList<KernType>? bestTypeArgs = null;
        bool bestNeedsConstraintCheck = false;
        var ambiguous = false;
        string? unsupportedReason = null;

        foreach (var method in candidates)
        {
            if ((method.CallingConvention & CallingConventions.VarArgs) != 0)
            {
                unsupportedReason ??= "varargs methods are not supported";
                continue;
            }

            Dictionary<Type, KernType>? methodMap = clrMap;
            KernType[]? usedMethodTypeArgs = null;
            var needsConstraintCheck = false;
            if (method.IsGenericMethod)
            {
                var def = method.IsGenericMethodDefinition ? method : method.GetGenericMethodDefinition();
                var gParams = def.GetGenericArguments();
                if (explicitTypeArgs is { Count: > 0 })
                {
                    if (explicitTypeArgs.Count != gParams.Length)
                        continue;
                    usedMethodTypeArgs = explicitTypeArgs.ToArray();
                    methodMap = methodMap is null ? new Dictionary<Type, KernType>() : new Dictionary<Type, KernType>(methodMap);
                    for (var g = 0; g < gParams.Length; g++)
                        methodMap[gParams[g]] = usedMethodTypeArgs[g];
                    ValidateClrMethodTypeConstraints(def, usedMethodTypeArgs, site);
                }
                else if (exactSignature is null && TryInferClrMethodTypeArgs(def, arguments, clrMap, out methodMap, out usedMethodTypeArgs))
                {
                    needsConstraintCheck = true;
                }
                else
                {
                    unsupportedReason ??= "could not infer generic type arguments";
                    continue;
                }
            }

            if (!TryImportClrMethodSignature(method, site.Position, out var paramTypes, out var candidateResult, out var reason, methodMap))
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

            var cmp = bestRanks is null ? -1 : CompareRanks(ranks, bestRanks, best!.IsGenericMethod, method.IsGenericMethod);
            if (cmp < 0)
            {
                best = method;
                bestResult = candidateResult;
                bestRanks = ranks;
                ambiguous = false;
                bestConverted = ConvertArguments(arguments, paramTypes);
                bestTypeArgs = usedMethodTypeArgs;
                bestNeedsConstraintCheck = needsConstraintCheck;
            }
            else if (cmp == 0)
                ambiguous = true;
        }

        if (ambiguous)
            throw Error(site, $"Ambiguous {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}'.");
        if (best is null)
        {
            if (unsupportedReason is not null && exactSignature is null)
                throw Error(site, $"No supported {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}' ({unsupportedReason}).");
            throw Error(site, $"No supported {(instance ? "instance" : "static")} .NET overload for '{type.FullName}.{name}' matches the argument types.");
        }
        if (bestNeedsConstraintCheck && bestTypeArgs is { Count: > 0 })
        {
            var def = best.IsGenericMethodDefinition ? best : best.GetGenericMethodDefinition();
            ValidateClrMethodTypeConstraints(def, bestTypeArgs.ToArray(), site);
        }
        return (best, bestResult, bestConverted!, bestTypeArgs);
    }

    private bool TryInferClrMethodTypeArgs(MethodInfo methodDef, BoundExpression[] arguments,
        Dictionary<Type, KernType>? baseMap, out Dictionary<Type, KernType> methodMap, out KernType[] typeArgs)
    {
        methodMap = baseMap is null ? new Dictionary<Type, KernType>() : new Dictionary<Type, KernType>(baseMap);
        typeArgs = [];
        var gParams = methodDef.GetGenericArguments();
        var parameters = methodDef.GetParameters();
        var inferred = new Dictionary<int, KernType>();

        for (var i = 0; i < parameters.Length && i < arguments.Length; i++)
        {
            if (arguments[i] is BoundNull)
                continue;
            TryInferClrTypeArgs(parameters[i].ParameterType, arguments[i].Type, inferred);
        }

        if (inferred.Count < gParams.Length)
            return false;

        typeArgs = new KernType[gParams.Length];
        for (var i = 0; i < gParams.Length; i++)
        {
            if (!inferred.TryGetValue(gParams[i].GenericParameterPosition, out var arg))
                return false;
            typeArgs[i] = arg;
            methodMap[gParams[i]] = arg;
        }
        return true;
    }

    private bool TryInferClrTypeArgs(Type pattern, KernType actual, Dictionary<int, KernType> inferred)
    {
        if (pattern.IsByRef && pattern.GetElementType() is { } byRefInner)
            return TryInferClrTypeArgs(byRefInner, actual.IsByRef ? actual.WithoutByRef : actual, inferred);
        if (pattern.IsGenericParameter)
        {
            if (!pattern.IsGenericMethodParameter)
                return false;
            var candidate = actual.WithoutConst;
            var pos = pattern.GenericParameterPosition;
            if (!inferred.TryGetValue(pos, out var existing))
            {
                inferred[pos] = candidate;
                return true;
            }
            return existing == candidate;
        }
        if (pattern.IsArray)
        {
            if (pattern.GetArrayRank() != 1 || !pattern.Name.EndsWith("[]", StringComparison.Ordinal))
                return false;
            if (actual.ArrayDepth > 0 && pattern.GetElementType() is { } elem)
                return TryInferClrTypeArgs(elem, actual.ElementType, inferred);
            return false;
        }
        if (NullableMetadata.IsNullableValueType(pattern))
        {
            var inner = pattern.GetGenericArguments()[0];
            return TryInferClrTypeArgs(inner, actual.IsNullableValueType ? actual.NonNullable : actual, inferred);
        }
        if (pattern.IsGenericType)
        {
            var patDef = pattern.IsGenericTypeDefinition ? pattern : pattern.GetGenericTypeDefinition();
            var patArgs = pattern.GetGenericArguments();
            if (actual.ClrType is { } actClr && actual.GenericArguments.Count == patArgs.Length && SameClrTypeOrCore(actClr, patDef))
            {
                var ok = true;
                for (var i = 0; i < patArgs.Length; i++)
                    ok &= TryInferClrTypeArgs(patArgs[i], actual.GenericArguments[i], inferred);
                return ok;
            }
            if (actual.ArrayRank == 1 && patDef.FullName == "System.Collections.Generic.IEnumerable`1")
                return TryInferClrTypeArgs(patArgs[0], actual.ElementType, inferred);
            if (actual.ClrType is { } source)
            {
                var map = actual.IsGenericInstance ? BuildClrGenericMap(source, actual.GenericArguments) : null;
                var matches = source.GetInterfaces().Where(contract => SameClrTypeOrCore(contract, patDef)).ToArray();
                if (matches.Length == 1 && TryImportClrTypeWithMap(matches[0], false, false, map, out var converted, out _))
                    return TryInferClrTypeArgs(pattern, converted, inferred);
            }
        }
        return false;
    }

    private static bool SameTypesExact(KernType[] expected, KernType[] actual)
    {
        if (expected.Length != actual.Length)
            return false;
        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i].NonNullable.WithoutConst != actual[i].NonNullable.WithoutConst || expected[i].ArrayDepth != actual[i].ArrayDepth)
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
            else if (param.IsConst && !arg.Type.IsConst && arg.Type == param.WithoutConst)
                ranks[i] = 1;
            else if (IsAssignable(param, arg.Type))
                ranks[i] = 2;
            else
                return null;
        }
        return ranks;
    }

    private static int CompareRanks(int[] left, int[] right, bool leftGeneric = false, bool rightGeneric = false)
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
        if (leftGeneric != rightGeneric)
            return leftGeneric ? 1 : -1;
        return 0;
    }

    private static BoundExpression[] ConvertArguments(BoundExpression[] arguments, KernType[] paramTypes)
    {
        if (arguments.Length == 0)
            return [];
        var converted = new BoundExpression[arguments.Count()];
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

    private BoundExpression BindStructLiteral(StructLiteralSyntax literal, RoutineScope scope, int depth)
    {
        var type = ResolveType(literal.Type, scope.File);
        if (type.Aggregate is not { IsStruct: true } aggregate)
            throw Error(literal.OpenBrace, $"Struct literal requires a Kern struct type, got '{type}'.");

        var scopeInfo = aggregateScopes[aggregate];
        var typeMap = BuildTypeMap(aggregate.TypeParameters, type.GenericArguments);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var boundFields = new List<BoundFieldInit>();
        foreach (var init in literal.Fields)
        {
            if (!seen.Add(init.Name.Text))
                throw Error(init.Name, $"Duplicate field initializer '{init.Name.Text}'.");
            if (!scopeInfo.Fields.TryGetValue(init.Name.Text, out var field) || field.IsStatic)
                throw Error(init.Name, $"Struct '{type}' has no instance field '{init.Name.Text}'.");
            CheckAccess(init.Name, "Field", field.Visibility, aggregate, scope.Routine.Owner, scope.Routine.Owner);
            var fieldType = field.Type.Substitute(typeMap);
            var value = BindExpression(init.Value, scope, depth + 1, fieldType);
            value = RequireType(init.Name, fieldType, value, "Field");
            boundFields.Add(new BoundFieldInit(field, value, BoundSpan.From(init.Name)));
        }

        return new BoundStructLiteral(type, aggregate, boundFields, BoundSpan.From(literal.OpenBrace));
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
                if (expectedType is { IsDelegate: true } delType)
                    return BindDelegateFromName(name.Name, delType, scope, span);
                return BindName(name.Name, scope, name.Name.Suffix.Count, write: false,
                    applyNarrowing: expectedType is { IsNullable: false },
                    autoDeref: expectedType is not { IsByRef: true });
            case GenericNameSyntax genName:
                if (expectedType is { IsDelegate: true } genDelType)
                    return BindDelegateFromName(genName.Name, genDelType, scope, span, genName.TypeArguments);
                throw Error(token, $"Unexpected generic name '{genName.Name}'.");
            case RefSyntax refExpr:
            {
                var placeExpr = BindExpression(refExpr.Operand, scope, depth + 1, expectedType: expectedType?.WithoutByRef.AsByRef);
                if (placeExpr is not BoundPlace place)
                    throw Error(refExpr.Keyword, "'ref' requires a variable, field, or array element.");
                if (place is BoundVariablePlace { Variable.IsReadOnlyBinding: true, Type.IsByRef: false } &&
                    expectedType is not { IsConst: true })
                    throw Error(refExpr.Keyword, "Cannot take a mutable reference to a const variable.");
                if (place is BoundVariablePlace { Variable: var v } && v.IsParameter && !v.Type.IsByRef)
                    throw Error(refExpr.Keyword, $"Cannot take mutable ref to parameter '{v.Name}'.");
                if (expectedType is not { IsConst: true } &&
                    (place.Type.IsConst || (place is BoundFieldPlace fp && fp.Receiver.Type.IsConst) ||
                    (place is BoundClrFieldPlace cfp && cfp.Receiver is { Type.IsConst: true }) ||
                    (place is BoundIndex idx && idx.Receiver.Type.IsConst)))
                    throw Error(refExpr.Keyword, $"Cannot take mutable ref to const access path '{place.Type}'.");
                if (place is BoundFieldPlace { Field.IsInitOnly: true } or BoundStaticFieldPlace { Field.IsInitOnly: true })
                    throw Error(refExpr.Keyword, "Cannot take ref to a const field.");
                if (place is BoundClrFieldPlace readonlyClr && (readonlyClr.Field.IsInitOnly || readonlyClr.Field.IsLiteral))
                    throw Error(refExpr.Keyword, $"Cannot take mutable ref to read-only field '{readonlyClr.Field.Name}'.");
                if (place is ClrSetter or BoundPropertyPlace)
                    throw Error(refExpr.Keyword, "Cannot take ref to a CLR property.");
                return new BoundRef(place, span, expectedType is { IsConst: true } ? place.Type.AsForcedConst.AsByRef : null);
            }
            case FieldAccessSyntax field:
                if (expectedType is { IsDelegate: true } fieldDelType)
                {
                    var recv = BindExpression(field.Receiver, scope, depth + 1);
                    return BindDelegateFromMember(recv, field.Field, fieldDelType, scope, span, field.TypeArguments);
                }
                if (field.TypeArguments is { Count: > 0 })
                    throw Error(field.Field, $"Unexpected generic member '{field.Field.Text}'.");
                return BindFieldAccess(field, scope, depth);
            case IndexSyntax index:
                return BindIndex(index, scope, depth);
            case ComptimeExpressionSyntax comptimeExpr:
                return BindComptimeExpression(comptimeExpr, scope, depth, expectedType);
            case ComptimeBlockSyntax comptimeBlock:
                return BindComptimeBlock(comptimeBlock, scope, depth, expectedType);
            case ComptimeAssertSyntax comptimeAssert:
                return BindComptimeAssert(comptimeAssert, scope, depth);
            case StructLiteralSyntax structLiteral:
                return BindStructLiteral(structLiteral, scope, depth);
            case NewArraySyntax array:
            {
                var element = ResolveTypeName(array.Element, array.TypeArguments, scope.File);
                var shape = array.Ranks.Count == 0 ? Enumerable.Repeat(1, array.ArrayDepth) :
                    array.Ranks.Skip(1).Reverse().Append(array.Ranks[0]);
                var type = element.WithArrayLayers(shape.Select(rank => new ArrayLayerSyntax(rank, false)).ToArray());
                if (type.HasExtendedArrayShape)
                {
                    return new BoundNewRectangularArray(type, array.Lengths.Select(length =>
                        BindArrayInteger(length, scope, depth, "length")).ToArray(), span);
                }
                if (type.ElementType.IsByRef || type.ElementType.IsByRefLike)
                    throw Error(token, $"Ref or byref-like type '{type.ElementType}' cannot be used as an array element.");
                return new BoundNewArray(type, BindArrayInteger(array.Length, scope, depth, "length"), span);
            }
            case PreboundArgumentSyntax argument:
                return argument.Value;
            case LambdaSyntax lambda:
                return BindLambda(lambda, scope, depth, expectedType);
            case TupleSyntax tuple:
                return BindTuple(tuple, scope, depth, expectedType);
            case RangeSyntax range:
                return BindRange(range, scope, depth);
            case TrySyntax guarded:
                return BindTry(guarded, scope, expectedType);
            case IsPatternSyntax pattern:
                return BindTypeTest(pattern, scope, depth);
            case MatchSyntax match:
                return BindMatch(match, scope, depth, expectedType);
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

    private BoundExpression BindDelegateFromName(QualifiedName name, KernType delegateType, RoutineScope scope,
        BoundSpan span, IReadOnlyList<TypeSyntax>? rawTypeArgs = null)
    {
        if (!name.IsQualified)
        {
            if (rawTypeArgs is null && scope.Names.Find(name.First.Text) is { } localVar)
            {
                var existing = new BoundVariablePlace(localVar, span);
                if (existing.Type == delegateType || IsAssignable(delegateType, existing.Type))
                    return existing;
            }

            var funcs = CollectUnqualifiedFunctions(name.First, scope.File);
            if (funcs.Count > 0)
            {
                var explicitTypeArgs = ResolveOptionalTypeArguments(rawTypeArgs, scope.File);
                var (routine, typeArgs) = MatchRoutineToDelegate(funcs, delegateType, explicitTypeArgs, name.First);
                return new BoundDelegateCreate(routine, null, null, delegateType, span, typeArgs);
            }
            throw Error(name.First, $"Unknown function '{name.First.Text}'.");
        }

        var memberName = name.Suffix[^1];
        var receiverParts = name.Suffix.Count - 1;
        var receiverQName = new QualifiedName(name.First, name.Suffix.Take(receiverParts).ToArray());

        if (scope.Names.Find(name.First.Text) is not null || name.First.Text == "self")
        {
            var recv = BindName(name, scope, receiverParts);
            return BindDelegateFromMember(recv, memberName, delegateType, scope, span, rawTypeArgs);
        }

        if (TryResolveModule(receiverQName, scope.File) is { } mod && mod.FunctionGroups.TryGetValue(memberName.Text, out var modFuncs))
        {
            var explicitTypeArgs = ResolveOptionalTypeArguments(rawTypeArgs, scope.File);
            var (routine, typeArgs) = MatchRoutineToDelegate(modFuncs, delegateType, explicitTypeArgs, memberName);
            return new BoundDelegateCreate(routine, null, null, delegateType, span, typeArgs);
        }

        if (FindClrTypeWithImports(receiverQName, scope.File) is { } clrType)
        {
            var arguments = ResolveOptionalTypeArguments(rawTypeArgs, scope.File);
            var clrMethod = MatchClrMethodToDelegate(clrType, memberName, delegateType, isStatic: true, scope.Routine.Owner, arguments, null);
            return new BoundDelegateCreate(null, clrMethod, null, delegateType, span, arguments);
        }

        throw Error(name.First, $"Cannot bind '{name}' as delegate '{delegateType}'.");
    }

    private BoundExpression BindDelegateFromMember(BoundExpression receiver, Token memberName, KernType delegateType,
        RoutineScope scope, BoundSpan span, IReadOnlyList<TypeSyntax>? rawTypeArgs = null)
    {
        if (receiver.Type.Aggregate is { } agg)
        {
            var methods = CollectMethods(agg, memberName.Text, scope.Routine.Owner, memberName);
            if (methods.Count > 0)
            {
                var explicitTypeArgs = ResolveOptionalTypeArguments(rawTypeArgs, scope.File);
                var (routine, typeArgs) = MatchRoutineToDelegate(methods, delegateType, explicitTypeArgs, memberName);
                if (receiver.Type.IsConst && !routine.IsConst)
                    throw Error(memberName, $"Cannot create delegate from non-const method '{memberName.Text}' on const receiver '{receiver.Type}'.");
                return new BoundDelegateCreate(routine, null, receiver, delegateType, span, typeArgs);
            }
        }
        var clrType = ClrReceiverType(receiver.Type, memberName);
        var arguments = ResolveOptionalTypeArguments(rawTypeArgs, scope.File);
        var ownerMap = receiver.Type.IsGenericInstance ? BuildClrGenericMap(clrType, receiver.Type.GenericArguments) : null;
        var clrMethod = MatchClrMethodToDelegate(clrType, memberName, delegateType, isStatic: false, scope.Routine.Owner, arguments, ownerMap);
        if (receiver.Type.IsConst && !IsClrMethodConst(clrMethod))
            throw Error(memberName, $"Cannot create delegate from non-const method '{memberName.Text}' on const receiver '{receiver.Type}'.");
        return new BoundDelegateCreate(null, clrMethod, receiver, delegateType, span, arguments);
    }

    private (BoundRoutine Routine, IReadOnlyList<KernType>? TypeArgs) MatchRoutineToDelegate(
        IReadOnlyList<BoundRoutine> candidates, KernType delegateType, IReadOnlyList<KernType> explicitTypeArgs, Token site)
    {
        var (delParams, delRet) = ExtractDelegateSignature(delegateType, site);
        BoundRoutine? match = null;
        IReadOnlyList<KernType>? matchTypeArgs = null;
        foreach (var candidate in candidates)
        {
            if (candidate.Parameters.Count != delParams.Length || candidate.TypeParameters.Count != explicitTypeArgs.Count)
                continue;
            var map = EmptyTypeMap;
            IReadOnlyList<KernType>? typeArgs = null;
            if (candidate.TypeParameters.Count > 0)
            {
                map = BuildTypeMap(candidate.TypeParameters, explicitTypeArgs);
                typeArgs = explicitTypeArgs;
            }
            var ok = candidate.Result.Substitute(map) == delRet;
            for (var i = 0; ok && i < delParams.Length; i++)
                ok = candidate.Parameters[i].Type.Substitute(map) == delParams[i];
            if (!ok)
                continue;
            if (match is not null)
                throw Error(site, $"Ambiguous method '{site.Text}' for delegate '{delegateType}'.");
            match = candidate;
            matchTypeArgs = typeArgs;
        }
        if (match is null)
            throw Error(site, $"Method '{site.Text}' signature does not match delegate '{delegateType}'.");
        return (match, matchTypeArgs);
    }

    private MethodInfo MatchClrMethodToDelegate(Type type, Token name, KernType delegateType, bool isStatic,
        BoundAggregate? owner, IReadOnlyList<KernType> arguments, Dictionary<Type, KernType>? ownerMap)
    {
        var (delParams, delRet) = ExtractDelegateSignature(delegateType, name);
        var flags = BindingFlags.Public | (isStatic ? BindingFlags.Static | BindingFlags.FlattenHierarchy : BindingFlags.Instance | BindingFlags.NonPublic);
        MethodInfo? match = null;
        foreach (var member in type.GetMember(name.Text, MemberTypes.Method, flags))
        {
            var method = (MethodInfo)member;
            if (!IsClrMemberAccessible(method, type, owner) || method.GetGenericArguments().Length != arguments.Count)
                continue;
            var map = ownerMap;
            if (arguments.Count > 0)
            {
                map = ownerMap is null ? [] : new Dictionary<Type, KernType>(ownerMap);
                var generic = method.GetGenericArguments();
                for (var i = 0; i < arguments.Count; i++)
                    map[generic[i]] = arguments[i];
            }
            if (!TryImportClrMethodSignature(method, name.Position, out var pTypes, out var ret, out _, map))
                continue;
            if (pTypes.Length != delParams.Length || ret != delRet)
                continue;
            var ok = true;
            for (var i = 0; i < delParams.Length; i++)
            {
                if (pTypes[i].NonNullable != delParams[i].NonNullable) { ok = false; break; }
            }
            if (!ok) continue;
            if (match is not null)
                throw Error(name, $"Ambiguous method '{type.FullName}.{name.Text}' for delegate '{delegateType}'.");
            match = method;
        }
        if (match is null)
            throw Error(name, $"Method '{type.FullName}.{name.Text}' signature does not match delegate '{delegateType}'.");
        if (arguments.Count > 0)
            ValidateClrMethodTypeConstraints(match, arguments.ToArray(), name);
        return match;
    }

    private (KernType[] Params, KernType Return) ExtractDelegateSignature(KernType delegateType, Token site)
    {
        var clrType = delegateType.ClrType!;
        var invoke = clrType.GetMethod("Invoke")!;
        var clrMap = delegateType.IsGenericInstance ? BuildClrGenericMap(clrType, delegateType.GenericArguments) : null;
        if (!TryImportParameterTypes(invoke.GetParameters(), clrMap, out var pTypes, out var pReason))
            throw Error(site, $"Delegate '{delegateType}' has unsupported parameter: {pReason}.");
        KernType ret;
        if (IsClrVoid(invoke.ReturnType))
            ret = KernType.Void;
        else if (!TryImportClrTypeWithMap(invoke.ReturnType, NullableMetadata.IsReturnNullable(invoke),
                     NullableMetadata.IsArrayElementNullable(invoke), clrMap, out ret, out var rReason))
            throw Error(site, $"Delegate '{delegateType}' has unsupported return type: {rReason}.");
        return (pTypes, ret);
    }

    private BoundExpression BindCast(CastSyntax cast, RoutineScope scope, int depth)
    {
        var target = ResolveType(cast.TargetType, scope.File);
        var operand = BindExpression(cast.Operand, scope, depth + 1, expectedType: target);
        var source = operand.Type;
        var span = BoundSpan.From(cast.Keyword);

        if (source.IsByRefLike && !target.IsByRefLike)
            throw Error(cast.Keyword, $"Byref-like type '{source}' cannot be boxed.");

        if (source.IsConst && !target.IsConst && !IsTriviallyImmutable(target))
            throw Error(cast.Keyword, $"Cannot convert const type '{source}' to mutable '{target}'.");

        if (operand is BoundNull)
        {
            if (!target.IsNullable)
                throw Error(cast.Keyword, $"Cannot cast 'null' to non-nullable type '{target}'.");
            return new BoundNull(target, span);
        }

        if (source == target)
            return operand;

        if (target.IsNullable && source == target.NonNullable)
            return source.IsValueType
                ? new BoundConversion(operand, target, ConversionKind.NullableWrap, span)
                : operand;

        if (source.IsNullable && target == source.NonNullable)
            return target.IsValueType
                ? new BoundConversion(operand, target, ConversionKind.NullableUnwrap, span)
                : new BoundConversion(operand, target, ConversionKind.NullCheck, span);

        if (source.IsInteger && target.IsInteger)
            return new BoundConversion(operand, target, ConversionKind.NumericChecked, span);
        if (source.IsInteger && target.IsFloatingPoint)
            return new BoundConversion(operand, target, ConversionKind.NumericToFloat, span);
        if (source.IsFloatingPoint && target.IsInteger)
            return new BoundConversion(operand, target, ConversionKind.NumericChecked, span);
        if (source.IsFloatingPoint && target.IsFloatingPoint)
            return new BoundConversion(operand, target, ConversionKind.FloatToFloat, span);

        if (source.IsEnum && target.IsInteger)
            return new BoundConversion(operand, target, ConversionKind.EnumToInt, span);
        if (source.IsInteger && target.IsEnum)
            return new BoundConversion(operand, target, ConversionKind.IntToEnum, span);

        var srcNonNull = source.NonNullable.WithoutConst;
        var dstNonNull = target.NonNullable.WithoutConst;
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
            ReadNumericParts(number.Token.Text) is { } signedParts &&
            TryReadMagnitude(signedParts, out var magnitude))
        {
            var target = signedParts.Suffix switch
            {
                "u" => PrimitiveTypeCode.UInt64,
                "i64" => PrimitiveTypeCode.Int64,
                _ => numericHint?.Primitive ?? PrimitiveTypeCode.Int64,
            };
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
        if (TryBindDeclaredOperator(token, operand) is { } overloaded)
            return overloaded;
        if (token.Text == "!")
        {
            if (operand.Type != KernType.Boolean)
                throw Error(token, "Operator '!' requires a Boolean operand.");
            return new BoundLogicalNot(operand, span);
        }
        if (token.Text == "~")
        {
            if (!operand.Type.IsInteger)
                throw Error(token, "Operator '~' requires an integer operand.");
            return new BoundBitwiseNot(operand, span);
        }
        if (IsDecimal(operand.Type))
            return token.Text == "-" ? BindDecimalOperator("op_UnaryNegation", token, operand) : operand;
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
            var previouslyUnassigned = new HashSet<BoundVariable>(scope.Unassigned);
            var names = scope.Names;
            if (token.Text == "&&")
                scope.Names = WithTruePatternBindings(names, leftBool);
            scope.NarrowedNonNull.UnionWith(token.Text == "&&" ? lt : lf);
            var rightBool = BindExpression(binary.Right, scope, depth + 1);
            scope.Names = names;
            scope.Unassigned.UnionWith(previouslyUnassigned);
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

            if (TryBindDeclaredOperator(token, leftEq, rightEq) is { } overloaded)
                return overloaded;
            if (IsDecimal(leftEq.Type) && leftEq.Type == rightEq.Type)
                return BindDecimalOperator(equal ? "op_Equality" : "op_Inequality", token, leftEq, rightEq);

            var eqSame = leftEq.Type.WithoutConst == rightEq.Type.WithoutConst;
            var eqSameBase = leftEq.Type.NonNullable.WithoutConst == rightEq.Type.NonNullable.WithoutConst &&
                (leftEq.Type.IsNullable || rightEq.Type.IsNullable);
            if (eqSameBase)
            {
                var unified = leftEq.Type.WithoutConst.AsNullable;
                leftEq = ConvertAssignable(unified, leftEq);
                rightEq = ConvertAssignable(unified, rightEq);
                eqSame = true;
            }
            if (eqSame && leftEq.Type.NonNullable.WithoutConst.Primitive == PrimitiveTypeCode.String && leftEq.Type.ArrayDepth == 0)
            {
                var stringType = ClrReceiverType(KernType.String, token);
                var (method, result, _, _) = BindClrMethodOverload(stringType, nameof(string.Equals), [leftEq, rightEq],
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
        var operandHint = token.Text is "<<" or ">>" ? new KernType(PrimitiveTypeCode.Int32)
            : numericHint ?? (token.Text is "&" or "|" or "^" && left.Type.IsInteger && IsNumericLiteral(binary.Right) ? left.Type : null);
        var right = BindExpression(binary.Right, scope, depth + 1, expectedType: operandHint);
        if (numericHint is null && token.Text is "&" or "|" or "^" &&
            right.Type.IsInteger && left.Type != right.Type && IsNumericLiteral(binary.Left))
            left = BindExpression(binary.Left, scope, depth + 1, expectedType: right.Type);
        return BindBinaryOperands(token, left, right);
    }

    private BoundExpression BindBinaryOperands(Token token, BoundExpression left, BoundExpression right)
    {
        var span = BoundSpan.From(token);
        if (TryBindDeclaredOperator(token, left, right) is { } overloaded)
            return overloaded;
        var bitwise = token.Text switch
        {
            "&" => BoundBinaryOperator.BitwiseAnd,
            "|" => BoundBinaryOperator.BitwiseOr,
            "^" => BoundBinaryOperator.BitwiseXor,
            "<<" => BoundBinaryOperator.ShiftLeft,
            ">>" => BoundBinaryOperator.ShiftRight,
            _ => (BoundBinaryOperator?)null,
        };
        if (bitwise is { } operation)
        {
            var shift = operation is BoundBinaryOperator.ShiftLeft or BoundBinaryOperator.ShiftRight;
            if (!left.Type.IsInteger || (shift ? right.Type.Primitive != PrimitiveTypeCode.Int32 : left.Type != right.Type))
                throw Error(token, shift ? "A shift requires an integer and an Int32 count."
                    : $"Operator '{token.Text}' requires matching integer types.");
            return new BoundBinary(left, operation, right, left.Type, span);
        }
        if (IsDecimal(left.Type) && right.Type == left.Type)
        {
            var name = token.Text switch
            {
                "+" => "op_Addition", "-" => "op_Subtraction", "*" => "op_Multiply",
                "/" => "op_Division", "%" => "op_Modulus",
                "<" => "op_LessThan", "<=" => "op_LessThanOrEqual", ">" => "op_GreaterThan", ">=" => "op_GreaterThanOrEqual",
                _ => throw Error(token, $"Unsupported Decimal operator '{token.Text}'."),
            };
            return BindDecimalOperator(name, token, left, right);
        }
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
        if (value.ClrType is not null)
            return PrimitiveTypeCode.Object;
        throw Error(site, $"Kern type '{value}' cannot be passed as a .NET argument.");
    }

    private static BoundVariable FindVariable(Token name, RoutineScope scope) =>
        scope.Names.Find(name.Text) ?? throw Error(name, $"Unknown variable '{name.Text}'.");

    private IReadOnlyList<KernType> ResolveOptionalTypeArguments(IReadOnlyList<TypeSyntax>? raw, FileContext file)
    {
        if (raw is null || raw.Count == 0)
            return [];
        var result = new KernType[raw.Count];
        for (var i = 0; i < raw.Count; i++)
        {
            result[i] = ResolveType(raw[i], file);
            RejectByRefOrByRefLikeTypeArg(result[i], raw[i].Name.First);
        }
        return result;
    }

    private static void RejectByRefOrByRefLikeTypeArg(KernType type, Token site)
    {
        if (type.IsRange || type.IsByRef || type.IsByRefLike)
            throw Error(site, $"Ref or byref-like type '{type}' cannot be used as a generic type argument.");
    }

    private int EvaluateFixedArrayLength(ExpressionSyntax lengthExpr, FileContext file)
    {
        try
        {
            var dummy = new BoundRoutine("__fixed_array_len", null, [], new KernType(PrimitiveTypeCode.Int32),
                MemberVisibility.Private, BoundSpan.From(lengthExpr.Token));
            var scope = new RoutineScope(dummy, file);
            var bound = BindExpression(lengthExpr, scope);
            var value = new ComptimeEvaluator().EvaluateExpression(bound);
            var length = ComptimeEvaluator.ToLong(value);
            if (length <= 0 || length > int.MaxValue)
                throw Error(lengthExpr.Token, $"Fixed-size array length must be a positive 32-bit integer, got {length}.");
            return (int)length;
        }
        catch (Exception ex) when (ex is not CompilationException)
        {
            throw Error(lengthExpr.Token, $"Fixed-size array length must be a compile-time constant integer: {ex.Message}");
        }
    }

    private KernType ResolveType(TypeSyntax type, FileContext file, bool allowRefAndByRefLike = false)
    {
        KernType result;
        if (type.TupleElements is { } tuple)
            result = TupleType(tuple.Select(element => ResolveType(element, file)).ToArray(), type.Name.First);
        else if (type.IsFunctionType)
        {
            var fnParams = type.FunctionParameters!;
            var isAction = type.FunctionReturn is null;
            var delegateName = isAction
                ? (fnParams.Count == 0 ? "System.Action" : $"System.Action`{fnParams.Count}")
                : $"System.Func`{fnParams.Count + 1}";
            var delType = FindClrType(delegateName, type.Name.First)
                ?? throw Error(type.Name.First, $"Missing delegate type '{delegateName}'.");
            var argCount = isAction ? fnParams.Count : fnParams.Count + 1;
            var genArgs = new KernType[argCount];
            for (var i = 0; i < fnParams.Count; i++)
            {
                genArgs[i] = ResolveType(fnParams[i], file);
                RejectByRefOrByRefLikeTypeArg(genArgs[i], fnParams[i].Name.First);
            }
            if (!isAction)
            {
                genArgs[^1] = ResolveType(type.FunctionReturn!.Value, file);
                RejectByRefOrByRefLikeTypeArg(genArgs[^1], type.FunctionReturn.Value.Name.First);
            }
            result = new KernType(default, clrType: delType, genericArguments: genArgs.Length > 0 ? genArgs : null);
        }
        else
            result = ResolveTypeName(type.Name, type.TypeArguments, file);
        if (type.ArrayDepth > 0)
        {
            if (result.IsByRef || result.IsByRefLike)
                throw Error(type.Name.First, $"Ref or byref-like type '{result}' cannot be used as an array element.");
            if (type.ArrayLayers is { Count: 1 } single && single[0].FixedLength is { } fixedLenExpr)
            {
                var length = EvaluateFixedArrayLength(fixedLenExpr, file);
                if (result.IsByRef || result.IsByRefLike)
                    throw Error(type.Name.First, $"Ref or byref-like type '{result}' cannot be used as a fixed-size array element.");
                monomorphizer.GetOrAddInlineArray(result, length);
                result = result.WithFixedArrayLength(length);
            }
            else
            {
                result = type.ArrayLayers is { } layers
                    ? result.WithNullability(type.ElementIsNullable).WithArrayLayers(layers)
                    : result.WithArrayDepth(type.ArrayDepth, type.IsNullable, type.ElementIsNullable);
            }
        }
        else if (type.IsNullable)
        {
            if (result.IsByRef || result.IsByRefLike)
                throw Error(type.Name.First, $"Ref or byref-like type '{result}' cannot be nullable.");
            result = result.AsNullable;
        }
        if (type.IsConst)
            result = type.IsByRef ? result.AsForcedConst : result.AsConst;
        if (type.IsByRef)
            result = result.AsByRef;

        if (!allowRefAndByRefLike && (result.IsByRef || result.IsByRefLike))
            throw Error(type.Name.First, $"Ref or byref-like type '{result}' is not allowed in this position.");
        return result;
    }

    private KernType ResolveTypeName(QualifiedName name, IReadOnlyList<TypeSyntax>? typeArgs, FileContext file)
    {
        if (!name.IsQualified && (typeArgs is null || typeArgs.Count == 0) && ambientTypeMap is not null &&
            ambientTypeMap.TryGetValue(name.First.Text, out var ambientType))
            return ambientType;

        if (!name.IsQualified && (typeArgs is null || typeArgs.Count == 0) && FindActiveTypeParameter(name.First.Text) is { } tp)
            return new KernType(default, typeParameter: tp);

        if (TryResolveKernType(name, typeArgs, file) is { } kernType)
            return kernType;

        if (!name.IsQualified && (typeArgs is null || typeArgs.Count == 0))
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

        var arity = typeArgs?.Count ?? 0;
        if (FindClrTypeWithImports(name, file, arity) is { } clrType)
        {
            if (arity > 0)
            {
                if (!IsPublicType(clrType))
                    throw Error(name.First, $"Unknown or unsupported type '{name}'.");
                var resolvedArgs = new KernType[arity];
                for (var i = 0; i < arity; i++)
                {
                    resolvedArgs[i] = ResolveType(typeArgs![i], file);
                    RejectByRefOrByRefLikeTypeArg(resolvedArgs[i], typeArgs[i].Name.First);
                }
                if (NullableMetadata.IsNullableValueType(clrType))
                    return resolvedArgs[0].AsNullable;
                ValidateClrTypeConstraints(clrType, resolvedArgs, name.First);
                return new KernType(default, clrType: clrType, genericArguments: resolvedArgs);
            }
            if (TryImportClrType(clrType, isNullable: false, elementIsNullable: false, out var imported, out var reason))
                return imported;
            throw Error(name.First, $"Unknown or unsupported type '{name}' ({reason}).");
        }

        throw Error(name.First, $"Unknown or unsupported type '{name}'.");
    }

    private KernType? TryResolveKernType(QualifiedName name, IReadOnlyList<TypeSyntax>? typeArgs, FileContext file)
    {
        KernType? raw = null;
        if (!name.IsQualified)
        {
            var id = name.First.Text;
            if (file.Module.TryGetType(id, out var local))
                raw = local;
            else
            {
                ModuleScope? matchedModule = null;
                foreach (var import in file.Imports)
                {
                    if (import.HasAlias)
                        continue;
                    if (!modules.TryGetValue(import.FullName, out var imported) || !imported.TryGetType(id, out var candidate))
                        continue;
                    if (raw is not null && raw.Value != candidate)
                        throw Error(name.First, $"Ambiguous type '{id}' imported from modules '{matchedModule!.DisplayName}' and '{imported.DisplayName}'.");
                    raw = candidate;
                    matchedModule = imported;
                }
            }
        }
        else
        {
            var modulePrefix = new QualifiedName(name.First, name.Suffix.Take(name.Suffix.Count - 1).ToArray());
            var typeName = name.Suffix[^1].Text;
            if (TryResolveModule(modulePrefix, file) is { } target && target.TryGetType(typeName, out var qualified))
                raw = qualified;
        }

        if (raw is null)
            return null;

        if (raw.Value.Aggregate is { IsValueGenericTemplate: true } templateAgg)
            return SpecializeAggregate(templateAgg, typeArgs, file, name.First);

        var expectedParams = raw.Value.Aggregate?.TypeParameters ?? raw.Value.Interface?.TypeParameters ?? [];
        var provided = typeArgs?.Count ?? 0;
        if (provided == 0 && expectedParams.Count == 0)
            return raw;
        if (provided != expectedParams.Count)
            throw Error(name.First, $"Type '{name}' expects {expectedParams.Count} type argument(s), got {provided}.");

        var resolvedArgs = new KernType[provided];
        for (var i = 0; i < provided; i++)
        {
            resolvedArgs[i] = ResolveType(typeArgs![i], file);
            RejectByRefOrByRefLikeTypeArg(resolvedArgs[i], typeArgs[i].Name.First);
            ValidateKernTypeConstraints(expectedParams[i], resolvedArgs[i], typeArgs[i].Name.First.Position);
        }
        return raw.Value.WithGenericArguments(resolvedArgs);
    }

    private void ValidateKernTypeConstraints(BoundTypeParameter tp, KernType actual, SourcePosition position)
    {
        if (tp.RequireClass && !actual.IsReferenceType)
            throw new CompilationException($"{SourceLocations.Format(position)}Type argument '{actual}' does not satisfy 'class' constraint for type parameter '{tp.Name}'.");
        if (tp.RequireStruct && (!actual.IsValueType || actual.IsNullableValueType))
            throw new CompilationException($"{SourceLocations.Format(position)}Type argument '{actual}' does not satisfy 'struct' constraint for type parameter '{tp.Name}'.");
        if (tp.RequireNew && !HasPublicParameterlessConstructor(actual))
            throw new CompilationException($"{SourceLocations.Format(position)}Type argument '{actual}' does not satisfy 'new()' constraint for type parameter '{tp.Name}'.");
        foreach (var constraint in tp.Constraints)
        {
            if (!IsAssignable(constraint, actual))
                throw new CompilationException($"{SourceLocations.Format(position)}Type argument '{actual}' does not satisfy constraint '{constraint}' for type parameter '{tp.Name}'.");
        }
    }

    private void ValidateClrTypeConstraints(Type clrGenericDef, KernType[] typeArgs, Token site)
    {
        if (!clrGenericDef.IsGenericTypeDefinition)
            return;
        var gParams = clrGenericDef.GetGenericArguments();
        var map = BuildClrGenericMap(clrGenericDef, typeArgs);
        for (var i = 0; i < gParams.Length && i < typeArgs.Length; i++)
            CheckClrGenericParameterConstraint(gParams[i], typeArgs[i], map, site);
    }

    private void ValidateClrMethodTypeConstraints(MethodInfo methodDef, KernType[] typeArgs, Token site)
    {
        var gParams = methodDef.GetGenericArguments();
        var map = new Dictionary<Type, KernType>();
        for (var i = 0; i < gParams.Length; i++)
            map[gParams[i]] = typeArgs[i];
        for (var i = 0; i < gParams.Length && i < typeArgs.Length; i++)
            CheckClrGenericParameterConstraint(gParams[i], typeArgs[i], map, site);
    }

    private void CheckClrGenericParameterConstraint(Type gp, KernType actual, Dictionary<Type, KernType> map, Token site)
    {
        var attrs = gp.GenericParameterAttributes;
        if ((attrs & GenericParameterAttributes.ReferenceTypeConstraint) != 0 && !actual.IsReferenceType)
            throw Error(site, $"Type argument '{actual}' does not satisfy 'class' constraint for '{gp.Name}'.");
        if ((attrs & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0 && (!actual.IsValueType || actual.IsNullableValueType))
            throw Error(site, $"Type argument '{actual}' does not satisfy 'struct' constraint for '{gp.Name}'.");
        if ((attrs & GenericParameterAttributes.DefaultConstructorConstraint) != 0 && !HasPublicParameterlessConstructor(actual))
            throw Error(site, $"Type argument '{actual}' does not satisfy 'new()' constraint for '{gp.Name}'.");
        foreach (var constraint in gp.GetGenericParameterConstraints())
        {
            if (constraint.FullName == "System.ValueType")
                continue;
            if (TryImportClrTypeWithMap(constraint, isNullable: false, elementIsNullable: false, map, out var imported, out _))
            {
                if (!IsAssignable(imported, actual))
                    throw Error(site, $"Type argument '{actual}' does not satisfy constraint '{imported}' for '{gp.Name}'.");
            }
        }
    }

    private bool HasPublicParameterlessConstructor(KernType type)
    {
        if (type.IsValueType)
            return true;
        if (type.TypeParameter is { } tp)
            return tp.RequireNew || tp.RequireStruct;
        if (type.Aggregate is { IsStruct: false } agg)
            return aggregateScopes[agg].Constructors.Any(c => c.Parameters.Count == 0 && c.Visibility == MemberVisibility.Public);
        if (type.ClrType is { IsClass: true, IsAbstract: false } clr)
            return clr.GetConstructor(BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes) is not null;
        return false;
    }

    private List<BoundRoutine> CollectUnqualifiedFunctions(Token name, FileContext file)
    {
        if (file.Module.FunctionGroups.TryGetValue(name.Text, out var local))
            return local;

        List<BoundRoutine>? match = null;
        ModuleScope? matchedModule = null;
        foreach (var import in file.Imports)
        {
            if (import.HasAlias)
                continue;
            if (!modules.TryGetValue(import.FullName, out var imported) || !imported.FunctionGroups.TryGetValue(name.Text, out var candidate))
                continue;
            if (match is not null && match != candidate)
                throw Error(name, $"Ambiguous function '{name.Text}' imported from modules '{matchedModule!.DisplayName}' and '{imported.DisplayName}'.");
            match = candidate;
            matchedModule = imported;
        }
        return match ?? [];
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
        return null;
    }

    private Type? FindClrTypeWithImports(QualifiedName name, FileContext file, int genericArity = 0)
    {
        var suffix = genericArity > 0 ? $"`{genericArity}" : "";
        var full = name + suffix;
        if (FindClrType(full, name.First) is { } direct)
            return direct;

        Type? match = null;
        foreach (var import in file.Imports)
        {
            if (modules.ContainsKey(import.FullName))
                continue;
            string candidateName;
            if (import.HasAlias && name.IsQualified && name.First.Text == import.PrefixName)
                candidateName = import.FullName + "." + string.Join(".", name.Suffix.Select(static s => s.Text)) + suffix;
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

    private void EnsureClrTypeIndex()
    {
        if (clrTypeIndex.Count != 0)
            return;
        var assembliesToScan = new List<Assembly>(references);
        if (!targetReferences)
        {
            assembliesToScan.Add(typeof(object).Assembly);
            assembliesToScan.Add(typeof(Console).Assembly);
            assembliesToScan.Add(typeof(List<>).Assembly);
            assembliesToScan.Add(typeof(Enumerable).Assembly);
        }
        foreach (var assembly in assembliesToScan)
        {
            Type[] types;
            try { types = assembly.GetExportedTypes(); }
            catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException) { continue; }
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

    private bool ClrNamespaceExists(string ns)
    {
        EnsureClrTypeIndex();
        return clrTypeIndex.ContainsKey(ns);
    }

    private Type? FindClrType(string name, Token site)
    {
        var systemName = name.Contains('.') ? name : "System." + name;
        Type? match = null;
        if (!targetReferences)
        {
            match = typeof(object).Assembly.GetType(systemName)
                ?? typeof(Console).Assembly.GetType(systemName)
                ?? typeof(List<>).Assembly.GetType(systemName);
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

    private static Dictionary<Type, KernType> BuildClrGenericMap(Type genericType, IReadOnlyList<KernType> args)
    {
        var map = new Dictionary<Type, KernType>();
        var def = genericType.IsGenericTypeDefinition ? genericType : (genericType.IsGenericType ? genericType.GetGenericTypeDefinition() : null);
        if (def is null)
            return map;
        var gParams = def.GetGenericArguments();
        for (var i = 0; i < gParams.Length && i < args.Count; i++)
            map[gParams[i]] = args[i];
        return map;
    }

    private static readonly IReadOnlyDictionary<BoundTypeParameter, KernType> EmptyTypeMap =
        new Dictionary<BoundTypeParameter, KernType>();

    private static IReadOnlyDictionary<BoundTypeParameter, KernType> BuildTypeMap(
        IReadOnlyList<BoundTypeParameter> parameters, IReadOnlyList<KernType> arguments)
    {
        if (parameters.Count == 0 || arguments.Count == 0)
            return EmptyTypeMap;
        var map = new Dictionary<BoundTypeParameter, KernType>();
        for (var i = 0; i < parameters.Count && i < arguments.Count; i++)
            map[parameters[i]] = arguments[i];
        return map;
    }

    private bool TryImportParameterTypes(ParameterInfo[] parameters, Dictionary<Type, KernType>? clrMap,
        out KernType[] types, out string reason)
    {
        types = new KernType[parameters.Length];
        reason = "";
        for (var i = 0; i < parameters.Length; i++)
        {
            var p = parameters[i];
            if (!TryImportClrTypeWithMap(p.ParameterType, NullableMetadata.IsParameterNullable(p),
                    NullableMetadata.IsArrayElementNullable(p), clrMap, out types[i], out var inner))
            {
                reason = $"parameter '{p.Name}': {inner}";
                return false;
            }
        }
        return true;
    }

    private bool TryImportClrMethodSignature(MethodInfo method, SourcePosition position, out KernType[] paramTypes,
        out KernType returnType) =>
        TryImportClrMethodSignature(method, position, out paramTypes, out returnType, out _, null);

    private bool TryImportClrMethodSignature(MethodInfo method, SourcePosition position, out KernType[] paramTypes,
        out KernType returnType, out string reason, Dictionary<Type, KernType>? clrMap = null)
    {
        paramTypes = [];
        returnType = KernType.Void;
        reason = "";
        try
        {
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
            else if (!TryImportClrTypeWithMap(method.ReturnType, NullableMetadata.IsReturnNullable(method),
                         NullableMetadata.IsArrayElementNullable(method), clrMap, out returnType, out var retReason))
            {
                reason = $"return type: {retReason}";
                return false;
            }

            returnType = NullableMetadata.ApplyArrayLayers(returnType, method.ReturnParameter);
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
                if (!TryImportClrTypeWithMap(p.ParameterType, NullableMetadata.IsParameterNullable(p),
                        NullableMetadata.IsArrayElementNullable(p), clrMap, out paramTypes[i], out var pReason))
                {
                    reason = $"parameter '{p.Name}': {pReason}";
                    return false;
                }
                paramTypes[i] = NullableMetadata.ApplyArrayLayers(paramTypes[i], p);
            }
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            throw AssemblyReferences.DescribeLoadError(error, $"'{method.DeclaringType?.FullName}.{method.Name}'", position);
        }
    }

    private bool TryImportClrType(Type type, bool isNullable, bool elementIsNullable, out KernType result, out string reason) =>
        TryImportClrTypeWithMap(type, isNullable, elementIsNullable, null, out result, out reason);

    private bool TryImportClrTypeWithMap(Type type, bool isNullable, bool elementIsNullable,
        Dictionary<Type, KernType>? clrMap, out KernType result, out string reason)
    {
        result = default;
        reason = "";

        if (type.IsByRef && type.GetElementType() is { } byRefInner)
        {
            if (!TryImportClrTypeWithMap(byRefInner, isNullable, elementIsNullable, clrMap, out var inner, out reason))
                return false;
            result = inner.AsByRef;
            return true;
        }
        if (type.IsPointer) { reason = "pointer types are not supported"; return false; }
        if (type.IsFunctionPointer) { reason = "function pointer types are not supported"; return false; }

        if (type.IsGenericParameter)
        {
            if (clrMap is not null)
            {
                foreach (var (k, v) in clrMap)
                {
                    if (k == type || (k.Name == type.Name && k.GenericParameterPosition == type.GenericParameterPosition &&
                        k.IsGenericMethodParameter == type.IsGenericMethodParameter))
                    {
                        result = isNullable && !v.IsValueType ? v.AsNullable : v;
                        return true;
                    }
                }
            }
            reason = "generic type parameters are not supported";
            return false;
        }

        if (type.IsArray)
        {
            var element = type.GetElementType()!;
            if (!TryImportClrTypeWithMap(element, elementIsNullable && !element.IsValueType && !element.IsArray, elementIsNullable && element.IsArray, clrMap,
                    out var importedElement, out reason))
                return false;
            result = importedElement.LeafType.WithArrayLayers(importedElement.GetArrayLayers()
                .Append(new ArrayLayerSyntax(type.GetArrayRank(), isNullable)).ToArray());
            return true;
        }

        if (NullableMetadata.IsNullableValueType(type))
        {
            var inner = type.GetGenericArguments()[0];
            if (!TryImportClrTypeWithMap(inner, isNullable: false, elementIsNullable: false, clrMap, out var importedInner, out reason))
                return false;
            result = importedInner.AsNullable;
            return true;
        }

        if (type.IsGenericType)
        {
            var def = type.IsGenericTypeDefinition ? type : type.GetGenericTypeDefinition();
            if (!IsPublicType(def))
            {
                reason = $"type '{type.FullName}' is not public";
                return false;
            }
            var rawArgs = type.GetGenericArguments();
            var importedArgs = new KernType[rawArgs.Length];
            for (var i = 0; i < rawArgs.Length; i++)
            {
                if (!TryImportClrTypeWithMap(rawArgs[i], isNullable: false, elementIsNullable: false, clrMap, out importedArgs[i], out reason))
                    return false;
            }
            result = new KernType(default, clrType: def, genericArguments: importedArgs).WithNullability(isNullable && !def.IsValueType);
            return true;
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
        "System.IntPtr" => PrimitiveTypeCode.IntPtr,
        "System.UIntPtr" => PrimitiveTypeCode.UIntPtr,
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

        // Byref-like types cannot be boxed or assigned to object/interfaces.
        if (actual.IsByRefLike && !expected.IsByRefLike)
            return false;

        // Const safety: cannot convert const T to mutable T.
        if (actual.IsConst && !expected.IsConst && !IsTriviallyImmutable(expected))
            return false;

        // ByRef exact match (ignoring const weakening).
        if (expected.IsByRef || actual.IsByRef)
            return expected.IsByRef && actual.IsByRef && (expected.IsConst || !actual.IsConst) &&
                expected.WithoutByRef.WithoutConst == actual.WithoutByRef.WithoutConst;
        if (actual.IsRange || expected.IsRange)
            return false;

        // Implicit widening T -> const T
        if (expected.IsConst && !actual.IsConst && IsAssignable(expected.WithoutConst, actual))
            return true;

        // Implicit widening T -> T?
        if (expected.IsNullable && !actual.IsNullable && expected.NonNullable.WithoutConst == actual.WithoutConst)
            return true;

        // Non-null check for reference types.
        if (actual.IsNullable && !expected.IsNullable)
            return false;

        var exp = expected.NonNullable.WithoutConst;
        var act = actual.NonNullable.WithoutConst;
        if (exp == act)
            return true;

        if (act.TypeParameter is { } actTp)
        {
            foreach (var c in actTp.Constraints)
            {
                if (IsAssignable(exp, c))
                    return true;
            }
        }

        if (exp.Aggregate is { IsStruct: false } target && IsSameOrDerived(act.Aggregate, target))
            return true;
        if (exp.Interface is not null)
        {
            if (CanAssignInterface(exp, act))
                return true;
            for (var current = act.Aggregate; current is not null; current = current.BaseClass)
            {
                var map = current == act.Aggregate ? BuildTypeMap(current.TypeParameters, act.GenericArguments) : EmptyTypeMap;
                if (current.InterfaceTypes.Any(candidate => CanAssignInterface(exp, candidate.Substitute(map))))
                    return true;
            }
        }
        if (exp.Primitive == PrimitiveTypeCode.Object && exp.ArrayDepth == 0)
            return true;
        if (exp.ClrType is { } clrTarget && exp.ArrayDepth == 0)
        {
            if (act.ArrayRank == 1 && act.ArrayDepth > 0)
            {
                if (clrTarget.FullName == "System.Collections.IEnumerable")
                    return true;
                if (clrTarget.FullName == "System.Collections.Generic.IEnumerable`1" && exp.GenericArguments.Count == 1)
                    return CompatibleVariantArgument(exp.GenericArguments[0], act.ElementType, Variance.Out);
            }
            if (act.Aggregate is { } kernAgg)
            {
                if (clrTarget.IsInterface)
                    return ImplementsClrInterface(kernAgg, clrTarget);
                var baseClr = GetEffectiveClrBase(kernAgg);
                return baseClr is not null && IsSameOrDerivedClr(baseClr, clrTarget);
            }
            if (act.ClrType is { } clrAct && act.ArrayDepth == 0)
            {
                if (KernType.SameClrType(clrTarget, clrAct) && exp.IsGenericInstance && act.IsGenericInstance)
                {
                    var slots = clrTarget.GetGenericArguments();
                    return slots.Length == exp.GenericArguments.Count && slots.Length == act.GenericArguments.Count &&
                        slots.Select((slot, i) => CompatibleVariantArgument(exp.GenericArguments[i], act.GenericArguments[i],
                            ClrVariance(slot))).All(static value => value);
                }
                if (clrTarget.IsInterface)
                    return ImplementsClrInterface(clrAct, clrTarget);
                return IsSameOrDerivedClr(clrAct, clrTarget);
            }
            if (act.Primitive != default && act.ArrayDepth == 0 && clrTarget.IsInterface)
                return PrimitiveImplementsClrInterface(act, exp);
        }
        return false;
    }

    private static bool SameClrTypeOrCore(Type? left, Type? right)
    {
        if (KernType.SameClrType(left, right))
            return true;
        if (left is null || right is null || !IsCoreAssembly(left) || !IsCoreAssembly(right))
            return false;
        var leftName = left.IsGenericType && !left.IsGenericTypeDefinition ? left.GetGenericTypeDefinition().FullName : left.FullName;
        var rightName = right.IsGenericType && !right.IsGenericTypeDefinition ? right.GetGenericTypeDefinition().FullName : right.FullName;
        return leftName == rightName;
    }

    private static bool PrimitiveImplementsClrInterface(KernType primitive, KernType target)
    {
        var clrTarget = target.ClrType!;
        var runtimeType = primitive.ClrPrimitive;
        try
        {
            foreach (var iface in runtimeType.GetInterfaces())
            {
                if (!SameClrTypeOrCore(iface, clrTarget))
                    continue;
                if (target.GenericArguments.Count == 0 && !iface.IsGenericType)
                    return true;
                if (target.GenericArguments.Count > 0 && iface.IsGenericType)
                {
                    var ifaceArgs = iface.GetGenericArguments();
                    if (ifaceArgs.Length != target.GenericArguments.Count)
                        continue;
                    var allMatch = true;
                    for (var i = 0; i < ifaceArgs.Length; i++)
                    {
                        var argCode = ClrValueType(ifaceArgs[i]);
                        if (argCode is not null)
                        {
                            if (target.GenericArguments[i].Primitive != argCode.Value ||
                                target.GenericArguments[i].ArrayDepth != 0 ||
                                target.GenericArguments[i].IsNullable)
                            {
                                allMatch = false;
                                break;
                            }
                        }
                        else if (target.GenericArguments[i].ClrType is null || !SameClrTypeOrCore(ifaceArgs[i], target.GenericArguments[i].ClrType))
                        {
                            allMatch = false;
                            break;
                        }
                    }
                    if (allMatch)
                        return true;
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (FileLoadException) { }
        catch (TypeLoadException) { }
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
                var parts = ReadNumericParts(text);
                var target = parts.Suffix switch
                {
                    "u" => new KernType(PrimitiveTypeCode.UInt64),
                    "i64" => new KernType(PrimitiveTypeCode.Int64),
                    "f" => new KernType(PrimitiveTypeCode.Single),
                    "d" => new KernType(PrimitiveTypeCode.Double),
                    _ => expectedType?.NonNullable,
                };
                if (parts.Suffix == "m")
                {
                    if (!decimal.TryParse(parts.Digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var money))
                        throw Error(literal, $"Numeric literal '{text}' is out of range for Decimal.");
                    return new BoundDecimal(money, span);
                }
                var isFloatLiteral = parts.IsFloating;
                if (!isFloatLiteral && TryReadMagnitude(parts, out var unsignedValue))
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
                        if (float.TryParse(parts.Digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var single) && float.IsFinite(single))
                            return new BoundReal(single, new KernType(PrimitiveTypeCode.Single), span);
                        throw Error(literal, $"Numeric literal '{text}' is out of range for Single.");
                    }
                    if (double.TryParse(parts.Digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) && double.IsFinite(real))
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

    private enum RefLifetime { Local, Caller }

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();
        public void Dispose() { }
    }

    private sealed class PopScope(Stack<Dictionary<string, BoundTypeParameter>> stack) : IDisposable
    {
        public void Dispose() => stack.Pop();
    }

    private sealed record ClrSetter(MethodInfo Method, Type ReceiverType, BoundExpression? Receiver, BoundExpression? Index,
        KernType Type, BoundSpan Span, MethodInfo? Getter) : BoundPlace(Type, Span);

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
        public Dictionary<string, List<BoundRoutine>> FunctionGroups { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<BoundRoutine>> ExtensionGroups { get; } = new(StringComparer.Ordinal);
        public List<BoundRoutine> AllFunctions
        {
            get
            {
                var list = new List<BoundRoutine>();
                foreach (var g in FunctionGroups.Values) list.AddRange(g);
                foreach (var g in ExtensionGroups.Values) list.AddRange(g);
                list.AddRange(Lambdas);
                return list;
            }
        }
        public List<BoundRoutine> Lambdas { get; } = [];
        public Dictionary<string, BoundAggregate> Aggregates { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BoundEnum> Enums { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BoundInterface> Interfaces { get; } = new(StringComparer.Ordinal);

        public List<BoundRoutine> GetOrCreateFunctionGroup(string name)
        {
            if (!FunctionGroups.TryGetValue(name, out var list))
            {
                list = [];
                FunctionGroups.Add(name, list);
            }
            return list;
        }

        public List<BoundRoutine> GetOrCreateExtensionGroup(string name)
        {
            if (!ExtensionGroups.TryGetValue(name, out var list))
            {
                list = [];
                ExtensionGroups.Add(name, list);
            }
            return list;
        }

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
        public List<BoundRoutine> Constructors { get; } = [];
        public Dictionary<string, BoundField> Fields { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, BoundRoutine> Methods { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<BoundRoutine>> MethodGroups { get; } = new(StringComparer.Ordinal);

        public List<BoundRoutine> GetOrCreateMethodGroup(string name)
        {
            if (!MethodGroups.TryGetValue(name, out var list))
            {
                list = [];
                MethodGroups.Add(name, list);
            }
            return list;
        }
    }

    private sealed class RoutineScope(BoundRoutine routine, FileContext file)
    {
        public BoundRoutine Routine { get; } = routine;
        public FileContext File { get; } = file;
        public bool SelfAvailable { get; set; }
        public int LoopDepth { get; set; }
        public int DeferDepth { get; set; }
        public bool InCatch { get; set; }
        public RoutineScope? LambdaParent { get; init; }
        public bool InferLambdaResult { get; set; }
        public HashSet<BoundVariable> Captures { get; } = [];
        public HashSet<BoundVariable> Unassigned { get; set; } = [];
        public NameScope Names { get; set; } = new(null);
        public List<BoundVariable> Locals { get; } = [];
        public HashSet<BoundVariable> NarrowedNonNull { get; set; } = [];
        public Dictionary<BoundVariable, RefLifetime> RefLifetimes { get; } = [];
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
