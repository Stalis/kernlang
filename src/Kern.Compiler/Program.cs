using System.CommandLine;
using System.Diagnostics;
using Kern.Compiler;

var root = new RootCommand("Build and run Kern programs.");
root.Subcommands.Add(CreateCommand("build", run: false));
root.Subcommands.Add(CreateCommand("run", run: true));
if (args.Length == 0)
    args = ["--help"];
return root.Parse(args).Invoke();

static Command CreateCommand(string name, bool run)
{
    var source = new Argument<string[]>("source") { Description = "Kern source files to compile.", Arity = ArgumentArity.ZeroOrMore };
    var sourceList = new Option<string?>("--source-list") { Description = "File containing source paths, one per line.", Hidden = true };
    var referenceList = new Option<string?>("--reference-list") { Description = "File containing compile-time reference paths.", Hidden = true };
    var assemblyName = new Option<string?>("--assembly-name") { Description = "Name of the output assembly." };
    var assemblyVersion = new Option<string?>("--assembly-version") { Description = "Assembly version (e.g., 1.2.3.4)." };
    var output = new Option<string>("--output", "-o")
    {
        Description = "Directory for build output (default: ./bin).",
        DefaultValueFactory = _ => "bin"
    };
    var references = new Option<string[]>("--reference")
    {
        Description = "Path to a referenced assembly; may be specified multiple times."
    };
    var library = new Option<bool>("--library") { Description = "Build a library without an entry point." };
    var command = new Command(name, run ? "Build and run a Kern program." : "Build a Kern program or library.");
    command.Arguments.Add(source);
    command.Options.Add(output);
    command.Options.Add(sourceList);
    command.Options.Add(referenceList);
    command.Options.Add(assemblyName);
    command.Options.Add(assemblyVersion);
    command.Options.Add(references);
    if (!run)
        command.Options.Add(library);
    command.SetAction(result => Compile(result.GetValue(source) ?? [], result.GetValue(sourceList), result.GetValue(assemblyName),
        result.GetValue(assemblyVersion), result.GetValue(output)!,
        result.GetValue(references) ?? [], result.GetValue(referenceList), !run && result.GetValue(library), run));
    return command;
}

static int Compile(string[] sources, string? sourceList, string? requestedName, string? requestedVersion, string outputPath, IReadOnlyList<string> references, string? referenceList, bool library, bool run)
{
    string? staging = null;
    try
    {
        var paths = sources.Concat(sourceList is null ? [] : File.ReadAllLines(sourceList))
            .Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
        if (paths.Length == 0)
            throw new ArgumentException("At least one source file is required.");
        var name = requestedName ?? Path.GetFileNameWithoutExtension(paths[0]);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException("The assembly name must be a valid file name.");
        Version? parsedVersion = null;
        if (!string.IsNullOrWhiteSpace(requestedVersion))
        {
            var normalized = requestedVersion.Split(['-', '+'], 2)[0];
            if (!Version.TryParse(normalized, out parsedVersion))
                throw new ArgumentException($"Invalid assembly version '{requestedVersion}'.");
            if (parsedVersion.Build < 0 || parsedVersion.Revision < 0)
                parsedVersion = new Version(parsedVersion.Major, parsedVersion.Minor,
                    parsedVersion.Build < 0 ? 0 : parsedVersion.Build,
                    parsedVersion.Revision < 0 ? 0 : parsedVersion.Revision);
        }

        var units = new List<CompilationUnitSyntax>();
        foreach (var source in paths)
        {
            if (!File.Exists(source))
                throw new FileNotFoundException($"Source file not found: {source}");
            using var reader = new StringReader(File.ReadAllText(source));
            ITokenStream lexer = new KernLexer(reader);
            if (paths.Length > 1 || sourceList is not null)
                lexer = new FileTokenStream(lexer, source);
            units.Add(new KernParser(lexer).Parse());
        }
        var compileReferences = referenceList is null ? references : File.ReadAllLines(referenceList).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
        using var assemblies = compileReferences.Count == 0 ? null : new AssemblyReferences(compileReferences, name, referenceList is not null);
        var bound = KernBinder.BindUnits(units, library, assemblies?.Assemblies, referenceList is not null);
        var image = KernIlEmitter.Emit(bound, name, parsedVersion);

        var output = Directory.CreateDirectory(outputPath).FullName;
        staging = Path.Combine(output, ".kern-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        var assemblyName = name + ".dll";
        var configName = name + ".runtimeconfig.json";
        using (var file = File.Create(Path.Combine(staging, assemblyName)))
            image.WriteContentTo(file);
        if (!library)
            File.WriteAllText(Path.Combine(staging, configName),
                "{\"runtimeOptions\":{\"tfm\":\"net8.0\",\"framework\":{\"name\":\"Microsoft.NETCore.App\",\"version\":\"8.0.0\"}}}");

        var copies = new List<string>();
        foreach (var reference in references)
        {
            var fullPath = Path.GetFullPath(reference);
            var fileName = Path.GetFileName(fullPath);
            if (string.Equals(fileName, assemblyName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, configName, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"Reference '{reference}' conflicts with an output file.");
            if (Path.GetRelativePath(output, fullPath) == fileName)
                continue;
            File.Copy(fullPath, Path.Combine(staging, fileName));
            copies.Add(fileName);
        }
        foreach (var copy in copies)
            File.Move(Path.Combine(staging, copy), Path.Combine(output, copy), overwrite: true);
        File.Move(Path.Combine(staging, assemblyName), Path.Combine(output, assemblyName), overwrite: true);
        if (library)
            File.Delete(Path.Combine(output, configName));
        else
            File.Move(Path.Combine(staging, configName), Path.Combine(output, configName), overwrite: true);

        if (!run)
            return 0;
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false
        };
        start.ArgumentList.Add(Path.Combine(output, assemblyName));
        using var process = Process.Start(start) ?? throw new IOException("Failed to start dotnet.");
        process.WaitForExit();
        return process.ExitCode;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
        or BadImageFormatException or ParseException or CompilationException or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
    finally
    {
        if (staging is not null && Directory.Exists(staging))
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
