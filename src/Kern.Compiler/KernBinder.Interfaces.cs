using System.Reflection;

namespace Kern.Compiler;

public sealed partial class KernBinder
{
    private static Variance ClrVariance(Type parameter) =>
        (parameter.GenericParameterAttributes & GenericParameterAttributes.VarianceMask) switch
        {
            GenericParameterAttributes.Covariant => Variance.Out,
            GenericParameterAttributes.Contravariant => Variance.In,
            _ => Variance.Invariant,
        };

    private static void ValidateVariance(KernType type, int direction, BoundSpan site)
    {
        if (type.IsByRef)
        {
            ValidateVariance(type.WithoutByRef, 0, site);
            return;
        }
        if (type.ArrayDepth > 0)
        {
            ValidateVariance(type.ElementType, direction, site);
            return;
        }
        if (type.TypeParameter is { } parameter &&
            (parameter.Variance == Variance.Out && direction != 1 || parameter.Variance == Variance.In && direction != -1))
            throw Error(site, $"Type parameter '{parameter.Name}' occurs in an invalid variance position.");

        for (var i = 0; i < type.GenericArguments.Count; i++)
        {
            var variance = type.Interface is { } contract ? contract.TypeParameters[i].Variance :
                type.ClrType is { } clr ? ClrVariance(clr.GetGenericArguments()[i]) : Variance.Invariant;
            ValidateVariance(type.GenericArguments[i], variance switch
            {
                Variance.Out => direction, Variance.In => -direction, _ => 0,
            }, site);
        }
    }

    private static bool CompatibleVariantArgument(KernType expected, KernType actual, Variance variance)
    {
        if (expected == actual)
            return true;
        if (!expected.IsReferenceType || !actual.IsReferenceType)
            return false;
        return variance switch
        {
            Variance.Out => IsAssignable(expected, actual),
            Variance.In => IsAssignable(actual, expected),
            _ => false,
        };
    }

    private static bool CanAssignInterface(KernType expected, KernType actual)
    {
        var explored = new HashSet<BoundInterface>();
        return Visit(actual);

        bool Visit(KernType type)
        {
            if (type.Interface is not { } contract || !explored.Add(contract))
                return false;
            if (contract == expected.Interface && expected.GenericArguments.Count == type.GenericArguments.Count &&
                contract.TypeParameters.Select((parameter, i) =>
                    CompatibleVariantArgument(expected.GenericArguments[i], type.GenericArguments[i], parameter.Variance)).All(static ok => ok))
                return true;
            var map = BuildTypeMap(contract.TypeParameters, type.GenericArguments);
            return contract.Bases.Any(parent => Visit(parent.Substitute(map)));
        }
    }

    private static IEnumerable<KernType> InterfaceHierarchy(KernType type)
    {
        yield return type;
        if (type.Interface is not { } contract)
            yield break;
        var map = BuildTypeMap(contract.TypeParameters, type.GenericArguments);
        foreach (var parent in contract.Bases)
            foreach (var ancestor in InterfaceHierarchy(parent.Substitute(map)))
                yield return ancestor;
    }

    private static void ValidateInterfaceInheritance(BoundInterface contract, Token site)
    {
        var active = new HashSet<BoundInterface>();
        var complete = new HashSet<BoundInterface>();
        Visit(contract);
        void Visit(BoundInterface current)
        {
            if (complete.Contains(current))
                return;
            if (!active.Add(current))
                throw Error(site, $"Interface inheritance cycle involving '{current.Name}'.");
            foreach (var parent in current.Bases.Select(type => type.Interface).OfType<BoundInterface>())
                Visit(parent);
            active.Remove(current);
            complete.Add(current);
        }
    }

    private void BindExplicitImplementations(BoundAggregate aggregate)
    {
        foreach (var method in aggregate.Methods)
        {
            if (method.ExplicitInterface is not { } iface)
                continue;
            if (method.IsStatic || method.Dispatch != MethodDispatch.NonVirtual)
                throw Error(method.Span, "An explicit interface method must be a non-virtual instance method.");
            if (iface.Interface is { } contract && aggregate.InterfaceTypes.SelectMany(InterfaceHierarchy).Contains(iface))
            {
                var map = BuildTypeMap(contract.TypeParameters, iface.GenericArguments);
                method.ExplicitKernMethod = contract.AllMethods.SingleOrDefault(candidate => candidate.Name == method.Name &&
                    SameSignatureWithMap(method, candidate, map) && (!candidate.IsConst || method.IsConst))
                    ?? throw Error(method.Span, $"No matching interface method '{iface}.{method.Name}'.");
            }
            else if (iface.ClrType is { IsInterface: true } clr && aggregate.ClrInterfaceTypes.Contains(iface))
            {
                var map = iface.IsGenericInstance ? BuildClrGenericMap(clr, iface.GenericArguments) : null;
                method.ExplicitClrMethod = clr.GetMethods().SingleOrDefault(candidate => candidate.Name == method.Name &&
                    TryImportClrMethodSignature(candidate, method.Span.Start, out var parameters, out var result, out _, map) &&
                    SameClrSignature(method, parameters, result))
                    ?? throw Error(method.Span, $"No matching CLR interface method '{iface}.{method.Name}'.");
            }
            else
                throw Error(method.Span, $"'{iface}' must be a declared interface of '{aggregate.Name}'.");
            if (aggregate.Methods.Any(other => other != method && other.ExplicitInterface == iface &&
                (method.ExplicitKernMethod is { } kern && other.ExplicitKernMethod == kern ||
                    method.ExplicitClrMethod is { } imported && other.ExplicitClrMethod == imported)))
                throw Error(method.Span, $"Duplicate implementation of '{iface}.{method.Name}'.");
        }
    }
}
