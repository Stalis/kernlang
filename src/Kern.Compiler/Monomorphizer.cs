using System.Text;

namespace Kern.Compiler;

public sealed record MonomorphizationKey(object Template, string Key)
{
    public static MonomorphizationKey Create(object template, IReadOnlyList<KernType> typeArgs,
        IReadOnlyList<ComptimeValue> constArgs)
    {
        var sb = new StringBuilder();
        foreach (var t in typeArgs)
        {
            if (sb.Length > 0) sb.Append("__");
            sb.Append(SanitizeTypeName(t));
        }
        foreach (var c in constArgs)
        {
            if (sb.Length > 0) sb.Append("__");
            sb.Append(c.ToMangleKey());
        }
        return new MonomorphizationKey(template, sb.ToString());
    }

    public static string SanitizeTypeName(KernType type)
    {
        var raw = type.ToString();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }
        return sb.ToString();
    }

    public static string MangleName(string baseName, IReadOnlyList<KernType> typeArgs,
        IReadOnlyList<ComptimeValue> constArgs)
    {
        var key = Create(baseName, typeArgs, constArgs).Key;
        return string.IsNullOrEmpty(key) ? baseName : $"{baseName}__{key}";
    }

    public static string MangleInlineArrayName(KernType elementType, int length) =>
        $"__InlineArray_{SanitizeTypeName(elementType)}_{length}";
}

public sealed record InlineArrayDescriptor(KernType ElementType, int Length, string Name);

public sealed class Monomorphizer
{
    private readonly Dictionary<MonomorphizationKey, BoundAggregate> aggregateCache = [];
    private readonly Dictionary<MonomorphizationKey, BoundRoutine> routineCache = [];
    private readonly Dictionary<(KernType ElementType, int Length), InlineArrayDescriptor> inlineArrays = [];

    public IReadOnlyCollection<BoundAggregate> SpecializedAggregates => aggregateCache.Values;
    public IReadOnlyCollection<BoundRoutine> SpecializedRoutines => routineCache.Values;
    public IReadOnlyCollection<InlineArrayDescriptor> InlineArrays => inlineArrays.Values;

    public bool TryGetAggregate(MonomorphizationKey key, out BoundAggregate? aggregate) =>
        aggregateCache.TryGetValue(key, out aggregate);

    public void RegisterAggregate(MonomorphizationKey key, BoundAggregate aggregate) =>
        aggregateCache[key] = aggregate;

    public bool TryGetRoutine(MonomorphizationKey key, out BoundRoutine? routine) =>
        routineCache.TryGetValue(key, out routine);

    public void RegisterRoutine(MonomorphizationKey key, BoundRoutine routine) =>
        routineCache[key] = routine;

    public InlineArrayDescriptor GetOrAddInlineArray(KernType elementType, int length)
    {
        if (length <= 0)
            throw new ComptimeException($"Fixed-size array length must be positive, got {length}.");
        var key = (elementType.WithoutConst.WithoutByRef, length);
        if (!inlineArrays.TryGetValue(key, out var desc))
        {
            desc = new InlineArrayDescriptor(key.Item1, length, MonomorphizationKey.MangleInlineArrayName(key.Item1, length));
            inlineArrays[key] = desc;
        }
        return desc;
    }
}
