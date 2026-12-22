using System.Reflection;

namespace Kern.Compiler;

internal sealed class AssemblyReferences : IDisposable
{
    private readonly MetadataLoadContext context;
    public IReadOnlyList<Assembly> Assemblies { get; }

    public AssemblyReferences(IReadOnlyList<string> paths, string outputName, bool targetReferences = false)
    {
        var core = typeof(object).Assembly;
        var runtimeDirectory = Path.GetDirectoryName(core.Location);
        var platformPaths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetDirectoryName(path) == runtimeDirectory);
        var resolverPaths = new List<string>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in targetReferences ? [] : platformPaths)
        {
            resolverPaths.Add(path);
            names.TryAdd(Path.GetFileNameWithoutExtension(path), path);
        }

        var references = new string[paths.Count];
        for (var i = 0; i < references.Length; i++)
        {
            var path = references[i] = Path.GetFullPath(paths[i]);
            var name = AssemblyName.GetAssemblyName(path).Name!;
            if (StringComparer.OrdinalIgnoreCase.Equals(name, outputName))
                throw new CompilationException($"Assembly reference '{path}' conflicts with output assembly '{outputName}'.");
            if (names.TryGetValue(name, out var other))
                throw new CompilationException($"Conflicting assembly references for '{name}': '{other}' and '{path}'.");
            names.Add(name, path);
            resolverPaths.Add(path);
        }

        context = new MetadataLoadContext(new PathAssemblyResolver(resolverPaths), targetReferences ? "System.Runtime" : core.GetName().Name);
        try
        {
            var assemblies = new Assembly[references.Length];
            for (var i = 0; i < references.Length; i++)
                assemblies[i] = context.LoadFromAssemblyPath(references[i]);
            Assemblies = assemblies;
        }
        catch
        {
            context.Dispose();
            throw;
        }
    }

    public void Dispose() => context.Dispose();

    public static CompilationException DescribeLoadError(Exception error, string context, SourcePosition? position = null)
    {
        var prefix = position is null ? "" : SourceLocations.Format(position);
        var message = error switch
        {
            FileNotFoundException missing => $"Missing assembly dependency '{missing.FileName ?? error.Message}' required by {context}.",
            FileLoadException load => $"Failed to load assembly dependency '{load.FileName ?? error.Message}' required by {context}: {load.Message}",
            TypeLoadException type => $"Failed to load type '{type.TypeName}' required by {context}: {type.Message}",
            _ => $"Failed to inspect metadata for {context}: {error.Message}",
        };
        return new CompilationException(prefix + message);
    }
}
