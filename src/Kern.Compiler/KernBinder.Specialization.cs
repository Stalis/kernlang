namespace Kern.Compiler;

public sealed partial class KernBinder
{
    private readonly Dictionary<BoundAggregate, (AggregateSyntax Syntax, FileContext File)> templateAggregates = new();
    private readonly Dictionary<BoundRoutine, (FunctionSyntax Syntax, FileContext File)> templateFunctions = new();
    private readonly List<BoundAggregate> specializedAggregates = [];
    private readonly List<BoundRoutine> specializedFunctions = [];
    private Dictionary<string, KernType>? ambientTypeMap;
    private Dictionary<string, ComptimeValue>? ambientConstMap;

    private sealed class AmbientSpecScope(KernBinder binder,
        Dictionary<string, KernType>? prevTypes, Dictionary<string, ComptimeValue>? prevConsts) : IDisposable
    {
        public void Dispose()
        {
            binder.ambientTypeMap = prevTypes;
            binder.ambientConstMap = prevConsts;
        }
    }

    private IDisposable PushAmbientSpecialization(Dictionary<string, KernType>? typeMap, Dictionary<string, ComptimeValue>? constMap)
    {
        var scope = new AmbientSpecScope(this, ambientTypeMap, ambientConstMap);
        ambientTypeMap = typeMap;
        ambientConstMap = constMap;
        return scope;
    }

    private (KernType[] TypeArgs, ComptimeValue[] ConstArgs) SplitGenericArguments(
        IReadOnlyList<GenericParameterSyntax> genericParams,
        IReadOnlyList<TypeSyntax>? rawArgs,
        FileContext file,
        Token site,
        string displayName)
    {
        var provided = rawArgs?.Count ?? 0;
        if (provided != genericParams.Count)
            throw Error(site, $"'{displayName}' expects {genericParams.Count} generic argument(s), got {provided}.");

        var typeArgs = new List<KernType>();
        var constArgs = new List<ComptimeValue>();
        for (var i = 0; i < genericParams.Count; i++)
        {
            var gp = genericParams[i];
            var arg = rawArgs![i];
            if (gp.IsConst)
            {
                var expr = arg.ConstExpression;
                if (expr is null)
                {
                    // Could be a bare identifier referring to an ambient const generic parameter (e.g. N).
                    if (!arg.Name.IsQualified && ambientConstMap is not null &&
                        ambientConstMap.TryGetValue(arg.Name.First.Text, out var ambientVal))
                    {
                        constArgs.Add(ambientVal);
                        continue;
                    }
                    expr = new NameSyntax(arg.Name);
                }
                var value = EvaluateConstGenericArg(expr, file, arg.Name.First);
                if (gp.ValueType is { } declaredTypeSyntax)
                {
                    var declaredType = ResolveType(declaredTypeSyntax, file);
                    if (declaredType.IsInteger && value is ComptimeInt ci)
                        value = new ComptimeInt(ci.Value, declaredType);
                }
                constArgs.Add(value);
            }
            else
            {
                if (arg.IsConstArg)
                    throw Error(arg.Name.First, $"Expected a type argument for '{gp.Name.Text}', got a constant expression.");
                var resolved = ResolveType(arg, file);
                RejectByRefOrByRefLikeTypeArg(resolved, arg.Name.First);
                typeArgs.Add(resolved);
            }
        }
        return (typeArgs.ToArray(), constArgs.ToArray());
    }

    private ComptimeValue EvaluateConstGenericArg(ExpressionSyntax expr, FileContext file, Token site)
    {
        try
        {
            var dummy = new BoundRoutine("__const_arg", null, [], KernType.Void, MemberVisibility.Private, BoundSpan.From(site));
            var scope = new RoutineScope(dummy, file);
            var bound = BindExpression(expr, scope);
            return new ComptimeEvaluator().EvaluateExpression(bound);
        }
        catch (Exception ex) when (ex is not CompilationException)
        {
            throw Error(site, $"const generic argument must be a compile-time constant: {ex.Message}");
        }
    }

    private KernType SpecializeAggregate(BoundAggregate template, IReadOnlyList<TypeSyntax>? rawArgs, FileContext file, Token site)
    {
        var (syntax, templateFile) = templateAggregates[template];
        var (typeArgs, constArgs) = SplitGenericArguments(syntax.GenericParameters, rawArgs, file, site, template.Name);
        var key = MonomorphizationKey.Create(template, typeArgs, constArgs);
        if (monomorphizer.TryGetAggregate(key, out var existing) && existing is not null)
            return new KernType(default, existing).WithConstArguments(constArgs);

        var mangled = MonomorphizationKey.MangleName(template.Name, typeArgs, constArgs);
        var spec = new BoundAggregate(mangled, template.Span, isStruct: true, template.Namespace)
        {
            Visibility = template.Visibility,
            Modifiers = template.Modifiers,
        };
        monomorphizer.RegisterAggregate(key, spec);
        aggregateScopes.Add(spec, new AggregateScope(spec));
        templateFile.Module.Aggregates.Add(mangled, spec);
        specializedAggregates.Add(spec);

        var typeMap = new Dictionary<string, KernType>(StringComparer.Ordinal);
        var ti = 0;
        var constMap = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
        var ci = 0;
        foreach (var gp in syntax.GenericParameters)
        {
            if (gp.IsConst)
                constMap[gp.Name.Text] = constArgs[ci++];
            else
                typeMap[gp.Name.Text] = typeArgs[ti++];
        }

        using (PushAmbientSpecialization(typeMap, constMap))
        {
            BindMembers(syntax, spec, templateFile);
            for (var j = 0; j < spec.Methods.Count; j++)
            {
                var method = spec.Methods[j];
                if (j < syntax.Methods.Count && !method.IsAbstract && !method.Modifiers.HasFlag(DeclarationModifiers.Extern))
                    BindBody(method, syntax.Methods[j].Body, templateFile);
            }
        }

        return new KernType(default, spec).WithConstArguments(constArgs);
    }

    private BoundCall SpecializeFunctionCall(BoundRoutine template, IReadOnlyList<TypeSyntax>? rawArgs,
        IReadOnlyList<ExpressionSyntax> callArgs, RoutineScope callerScope, int depth, Token site)
    {
        var (syntax, templateFile) = templateFunctions[template];
        var (typeArgs, constArgs) = SplitGenericArguments(syntax.GenericParameters, rawArgs, callerScope.File, site, template.Name);
        var key = MonomorphizationKey.Create(template, typeArgs, constArgs);

        BoundRoutine spec;
        if (monomorphizer.TryGetRoutine(key, out var existing) && existing is not null)
        {
            spec = existing;
        }
        else
        {
            var mangled = MonomorphizationKey.MangleName(template.Name, typeArgs, constArgs);
            var typeMap = new Dictionary<string, KernType>(StringComparer.Ordinal);
            var ti = 0;
            var constMap = new Dictionary<string, ComptimeValue>(StringComparer.Ordinal);
            var ci = 0;
            foreach (var gp in syntax.GenericParameters)
            {
                if (gp.IsConst)
                    constMap[gp.Name.Text] = constArgs[ci++];
                else
                    typeMap[gp.Name.Text] = typeArgs[ti++];
            }

            using (PushAmbientSpecialization(typeMap, constMap))
            {
                var paramList = new List<ParameterSyntax>();
                if (syntax.Receiver is { } recv)
                    paramList.Add(recv);
                paramList.AddRange(syntax.Parameters);
                var parameters = BindParameters(paramList, 0, templateFile, allowRefAndByRefLike: true);
                var result = syntax.ReturnType is { } annotation
                    ? ResolveType(annotation, templateFile, allowRefAndByRefLike: true)
                    : KernType.Void;
                spec = new BoundRoutine(mangled, null, parameters, result, template.Visibility, template.Span)
                {
                    ModuleName = template.ModuleName,
                    IsExtension = template.IsExtension,
                    IsConst = template.IsConst,
                    IsComptime = template.IsComptime,
                    Modifiers = template.Modifiers,
                };
                monomorphizer.RegisterRoutine(key, spec);
                templateFile.Module.GetOrCreateFunctionGroup(mangled).Add(spec);
                specializedFunctions.Add(spec);
                if (!spec.Modifiers.HasFlag(DeclarationModifiers.Extern))
                    BindBody(spec, syntax.Body, templateFile);
            }
        }

        var boundArgs = new BoundExpression[callArgs.Count];
        for (var i = 0; i < callArgs.Count; i++)
        {
            var expected = spec.Parameters[i].Type;
            boundArgs[i] = RequireType(site, expected, BindExpression(callArgs[i], callerScope, depth + 1, expected), "Argument");
        }
        return new BoundCall(spec, null, boundArgs, BoundSpan.From(site), spec.Result);
    }
}
