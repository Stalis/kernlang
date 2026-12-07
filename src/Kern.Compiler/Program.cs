using Kern.Compiler;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: Kern.Compiler <source.kern> <output-directory>");
    return 2;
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
    var bound = KernBinder.Bind(syntax);
    var image = KernIlEmitter.Emit(bound, name);

    var output = Directory.CreateDirectory(args[1]);
    var assemblyPath = Path.Combine(output.FullName, name + ".dll");
    var configPath = Path.Combine(output.FullName, name + ".runtimeconfig.json");
    if (File.Exists(assemblyPath) || File.Exists(configPath))
        throw new IOException($"Output files for '{name}' already exist in '{output.FullName}'.");

    using (var assembly = File.Open(assemblyPath, FileMode.CreateNew, FileAccess.Write))
        image.WriteContentTo(assembly);

    File.Copy(Path.Combine(AppContext.BaseDirectory, "Kern.Compiler.runtimeconfig.json"), configPath);
    return 0;
}
catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
    or ParseException or CompilationException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
