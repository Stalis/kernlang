using Kern.Compiler;

const string usage = "Usage: Kern.Compiler <source.kern> <output-directory> [--library] [--reference <assembly.dll>]...";
if (args.Length < 2)
{
    Console.Error.WriteLine(usage);
    return 2;
}

var library = false;
var references = new List<string>();
for (var i = 2; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--library":
            library = true;
            break;
        case "--reference" when i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
            references.Add(args[++i]);
            break;
        default:
            Console.Error.WriteLine(usage);
            return 2;
    }
}

if (!File.Exists(args[0]))
{
    Console.Error.WriteLine($"Source file not found: {args[0]}");
    return 1;
}

try
{
    var name = Path.GetFileNameWithoutExtension(args[0]);
    if (name.Length == 0)
        throw new ArgumentException("The source file must have a name before its extension.");

    using var reader = new StringReader(File.ReadAllText(args[0]));
    var syntax = new KernParser(new KernLexer(reader)).Parse();
    using var assemblies = references.Count == 0 ? null : new AssemblyReferences(references, name);
    var bound = KernBinder.Bind(syntax, library, assemblies?.Assemblies);
    var image = KernIlEmitter.Emit(bound, name);

    var output = Directory.CreateDirectory(args[1]);
    var assemblyPath = Path.Combine(output.FullName, name + ".dll");
    var configPath = Path.Combine(output.FullName, name + ".runtimeconfig.json");
    if (File.Exists(assemblyPath) || (!library && File.Exists(configPath)))
        throw new IOException($"Output files for '{name}' already exist in '{output.FullName}'.");

    using (var assembly = File.Open(assemblyPath, FileMode.CreateNew, FileAccess.Write))
        image.WriteContentTo(assembly);

    if (!library)
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Kern.Compiler.runtimeconfig.json"), configPath);
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
    or BadImageFormatException or ParseException or CompilationException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
