using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace Kern.Compiler;

public sealed record ComptimeExportEntry(
    string Kind,
    string? Module,
    string Name,
    string[] TypeParameters,
    ComptimeParamEntry[] ConstParameters,
    ComptimeParamEntry[] Parameters,
    string? ReturnType);

public sealed record ComptimeParamEntry(string Name, string Type);

public sealed record ComptimeMetadataPayload(
    int Version,
    string Compiler,
    ComptimeExportEntry[] Exports,
    string[] TemplateSources);

public static class ComptimeMetadata
{
    public const string ResourceName = "Kern.Comptime";
    public const int FormatVersion = 2;
    private static readonly byte[] Magic = "KRNC"u8.ToArray();

    /// <summary>
    /// Extracts a minimal self-contained Kern source unit containing only module, imports,
    /// and public comptime / value-generic declarations from the given source text.
    /// </summary>
    public static string? ExtractTemplateSource(string sourceText, CompilationUnitSyntax unit)
    {
        var hasTemplateFn = unit.Functions.Any(f =>
            f.Visibility == MemberVisibility.Public &&
            (f.IsComptime || f.GenericParameters.Any(p => p.IsConst)));
        var hasTemplateStruct = unit.Aggregates.Any(a =>
            a.Visibility == MemberVisibility.Public &&
            a.GenericParameters.Any(p => p.IsConst));
        if (!hasTemplateFn && !hasTemplateStruct)
            return null;

        var wantedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in unit.Functions)
            if (f.Visibility == MemberVisibility.Public && (f.IsComptime || f.GenericParameters.Any(p => p.IsConst)))
                wantedNames.Add(f.Name.Text);
        foreach (var a in unit.Aggregates)
            if (a.Visibility == MemberVisibility.Public && a.GenericParameters.Any(p => p.IsConst))
                wantedNames.Add(a.Name.Text);

        var lines = sourceText.Split('\n');
        int ToOffset(SourcePosition pos)
        {
            var offset = 0;
            for (var i = 0; i < pos.Line - 1 && i < lines.Length; i++)
                offset += lines[i].Length + 1;
            return Math.Clamp(offset + Math.Max(0, pos.Column - 1), 0, sourceText.Length);
        }

        var sb = new StringBuilder();
        if (unit.Module is { } mod)
            sb.Append("module ").Append(mod.Name).AppendLine();
        if (unit.Imports is { Count: > 0 } imports)
        {
            foreach (var imp in imports)
            {
                sb.Append("import ").Append(imp.Target);
                if (imp.Alias is { } alias)
                    sb.Append(" as ").Append(alias.Text);
                sb.AppendLine();
            }
        }
        sb.AppendLine();

        // Scan top-level tokens to slice exact verbatim declarations by name.
        using var reader = new StringReader(sourceText);
        var lexer = new KernLexer(reader);
        var tokens = new List<Token>();
        while (lexer.Read() is { } tok && tok.Kind != TokenKind.EOF)
        {
            if (tok.Kind is TokenKind.Whitespace or TokenKind.Comment)
                continue;
            tokens.Add(tok);
        }

        var idx = 0;
        while (idx < tokens.Count)
        {
            if (tokens[idx] is { Kind: TokenKind.Keyword, Text: "module" or "import" })
            {
                var line = tokens[idx].Position.Line;
                idx++;
                while (idx < tokens.Count && tokens[idx].Position.Line == line)
                    idx++;
                continue;
            }

            var declStart = idx;
            var braceDepth = 0;
            var isPublic = false;
            var isComptime = false;
            var isStruct = false;
            string? declName = null;
            var hasConstGeneric = false;
            var angleDepth = 0;

            while (idx < tokens.Count)
            {
                var t = tokens[idx];
                if (braceDepth == 0)
                {
                    if (t is { Kind: TokenKind.Keyword, Text: "public" })
                        isPublic = true;
                    else if (t is { Kind: TokenKind.Keyword, Text: "comptime" })
                        isComptime = true;
                    else if (t is { Kind: TokenKind.Keyword, Text: "struct" })
                        isStruct = true;
                    else if (t is { Kind: TokenKind.Operator, Text: "<" })
                        angleDepth++;
                    else if (t is { Kind: TokenKind.Operator, Text: ">" } && angleDepth > 0)
                        angleDepth--;
                    else if (angleDepth > 0 && t is { Kind: TokenKind.Keyword, Text: "const" })
                        hasConstGeneric = true;
                    else if (declName is null && t.Kind == TokenKind.Identifier && wantedNames.Contains(t.Text))
                        declName = t.Text;
                }

                if (t.Kind == TokenKind.LeftBrace)
                    braceDepth++;
                else if (t.Kind == TokenKind.RightBrace)
                {
                    braceDepth--;
                    if (braceDepth == 0)
                    {
                        idx++;
                        break;
                    }
                }
                idx++;
            }

            if (isPublic && declName is not null && (isComptime || (hasConstGeneric && (isStruct || !isStruct))))
            {
                var startOff = ToOffset(tokens[declStart].Position);
                var endTok = tokens[idx - 1];
                var endOff = ToOffset(endTok.Position) + endTok.Text.Length;
                if (startOff < endOff && endOff <= sourceText.Length)
                {
                    sb.AppendLine(sourceText[startOff..endOff]);
                    sb.AppendLine();
                }
            }
        }

        return sb.ToString();
    }

    public static byte[]? Serialize(BoundProgram program)
    {
        var exports = new List<ComptimeExportEntry>();
        foreach (var module in program.Modules)
        {
            foreach (var fn in module.Functions)
            {
                if (fn.Visibility != MemberVisibility.Public)
                    continue;
                if (!fn.IsComptime && !fn.IsValueGenericTemplate)
                    continue;
                exports.Add(new ComptimeExportEntry(
                    Kind: fn.IsComptime ? "comptime_fn" : "value_generic_fn",
                    Module: module.Name,
                    Name: fn.Name,
                    TypeParameters: fn.TypeParameters.Select(p => p.Name).ToArray(),
                    ConstParameters: fn.ConstParameters.Select(p => new ComptimeParamEntry(p.Name, p.ValueType.ToString())).ToArray(),
                    Parameters: fn.Parameters.Select(p => new ComptimeParamEntry(p.Name, p.Type.ToString())).ToArray(),
                    ReturnType: fn.Result.IsVoid ? null : fn.Result.ToString()));
            }
            foreach (var agg in module.Aggregates)
            {
                if (agg.Visibility != MemberVisibility.Public || !agg.IsValueGenericTemplate)
                    continue;
                exports.Add(new ComptimeExportEntry(
                    Kind: "value_generic_struct",
                    Module: module.Name,
                    Name: agg.Name,
                    TypeParameters: agg.TypeParameters.Select(p => p.Name).ToArray(),
                    ConstParameters: agg.ConstParameters.Select(p => new ComptimeParamEntry(p.Name, p.ValueType.ToString())).ToArray(),
                    Parameters: agg.Fields.Select(f => new ComptimeParamEntry(f.Name, f.Type.ToString())).ToArray(),
                    ReturnType: null));
            }
        }

        if (exports.Count == 0 && program.TemplateSources.Count == 0)
            return null;

        var payload = new ComptimeMetadataPayload(
            FormatVersion, "Kern", exports.ToArray(), program.TemplateSources.ToArray());
        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        var result = new byte[Magic.Length + 4 + json.Length];
        Magic.CopyTo(result, 0);
        BitConverter.GetBytes(FormatVersion).CopyTo(result, Magic.Length);
        json.CopyTo(result, Magic.Length + 4);
        return result;
    }

    public static ComptimeMetadataPayload? Deserialize(ReadOnlySpan<byte> data)
    {
        if (data.Length < Magic.Length + 4)
            throw new InvalidDataException("Invalid Kern.Comptime resource: header too short.");
        if (!data[..Magic.Length].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid Kern.Comptime resource: bad magic header.");
        var version = BitConverter.ToInt32(data.Slice(Magic.Length, 4));
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported Kern.Comptime format version {version} (expected {FormatVersion}).");
        return JsonSerializer.Deserialize<ComptimeMetadataPayload>(data[(Magic.Length + 4)..]);
    }

    public static IReadOnlyList<string> LoadTemplateSources(IReadOnlyList<string> referencePaths)
    {
        var result = new List<string>();
        foreach (var path in referencePaths)
        {
            if (!File.Exists(path))
                continue;
            try
            {
                using var stream = File.OpenRead(path);
                using var peReader = new PEReader(stream);
                if (!peReader.HasMetadata)
                    continue;
                var reader = peReader.GetMetadataReader();
                foreach (var handle in reader.ManifestResources)
                {
                    var resource = reader.GetManifestResource(handle);
                    if (reader.GetString(resource.Name) != ResourceName || !resource.Implementation.IsNil)
                        continue;
                    var directory = peReader.PEHeaders.CorHeader!.ResourcesDirectory;
                    var section = peReader.GetSectionData(directory.RelativeVirtualAddress);
                    var content = section.GetReader((int)resource.Offset, section.Length - (int)resource.Offset);
                    var length = content.ReadInt32();
                    if (length <= 0 || length > content.RemainingBytes)
                        continue;
                    var bytes = content.ReadBytes(length);
                    var payload = Deserialize(bytes);
                    if (payload?.TemplateSources is { Length: > 0 } sources)
                        result.AddRange(sources);
                }
            }
            catch (BadImageFormatException) { }
            catch (InvalidDataException) { throw; }
        }
        return result;
    }
}
