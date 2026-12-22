using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace Kern.Compiler;

public sealed record KernDebugDocument(string Path, byte[] Checksum);
public sealed record KernEmission(BlobBuilder Image, BlobBuilder? Symbols);

public sealed class PortableSymbols(IReadOnlyList<KernDebugDocument> sources)
{
    private static readonly Guid Sha256DocumentHash = new("8829d00f-11b8-4213-878b-770e8597ac16");
    private readonly Dictionary<MethodDefinitionHandle, MethodSymbols> methods = new();
    private MethodSymbols? current;

    public BlobBuilder? Image { get; private set; }

    private sealed record SequencePoint(int Offset, int Line, int Column, int Length);
    private sealed record LexicalScope(int Start, int End, IReadOnlyList<BoundVariable> Variables);
    private sealed class MethodSymbols(string path)
    {
        public string Path { get; } = path;
        public StandaloneSignatureHandle Locals { get; set; }
        public List<SequencePoint> Points { get; } = [];
        public List<LexicalScope> Scopes { get; } = [];
    }

    internal void BeginRoutine(BoundRoutine routine) =>
        current = routine.Span.Start is FilePosition file ? new MethodSymbols(Path.GetFullPath(file.Path)) : null;

    internal void Mark(int offset, BoundSpan span)
    {
        if (current is null || span.Start is not FilePosition location || Path.GetFullPath(location.Path) != current.Path ||
            location.Line <= 0 || location.Column <= 0)
            return;
        if (current.Points.LastOrDefault() is { } previous &&
            (previous.Offset == offset || (previous.Line == location.Line && previous.Column == location.Column)))
            return;
        current.Points.Add(new SequencePoint(offset, location.Line, location.Column, Math.Max(span.Length, 1)));
    }

    internal void Scope(int start, int end, IReadOnlyList<BoundVariable> variables) =>
        current?.Scopes.Add(new LexicalScope(start, end, variables));

    internal void EndRoutine(MethodDefinitionHandle method, StandaloneSignatureHandle locals)
    {
        if (current is not null)
        {
            current.Locals = locals;
            methods.Add(method, current);
        }
        current = null;
    }

    internal void Build(ImmutableArray<int> typeSystemRows, MethodDefinitionHandle entryPoint, string name, DebugDirectoryBuilder debug)
    {
        var pdb = new MetadataBuilder();
        var documents = new Dictionary<string, DocumentHandle>(StringComparer.Ordinal);
        foreach (var source in sources.DistinctBy(source => Path.GetFullPath(source.Path)).OrderBy(source => Path.GetFullPath(source.Path), StringComparer.Ordinal))
        {
            var path = Path.GetFullPath(source.Path);
            documents.Add(path, pdb.AddDocument(pdb.GetOrAddDocumentName(path), pdb.GetOrAddGuid(Sha256DocumentHash),
                pdb.GetOrAddBlob(source.Checksum), default));
        }

        for (var row = 1; row <= typeSystemRows[(int)TableIndex.MethodDef]; row++)
        {
            var handle = MetadataTokens.MethodDefinitionHandle(row);
            if (!methods.TryGetValue(handle, out var method) || !documents.TryGetValue(method.Path, out var document))
            {
                pdb.AddMethodDebugInformation(default, default);
                continue;
            }
            pdb.AddMethodDebugInformation(document, method.Points.Count == 0 ? default :
                pdb.GetOrAddBlob(SerializeSequencePoints(method)));
            foreach (var scope in method.Scopes.OrderBy(scope => scope.Start).ThenByDescending(scope => scope.End))
            {
                var first = MetadataTokens.LocalVariableHandle(pdb.GetRowCount(TableIndex.LocalVariable) + 1);
                foreach (var local in scope.Variables)
                    pdb.AddLocalVariable(LocalVariableAttributes.None, local.Ordinal, pdb.GetOrAddString(local.Name));
                pdb.AddLocalScope(handle, default, first, MetadataTokens.LocalConstantHandle(1), scope.Start, scope.End - scope.Start);
            }
        }

        var image = new BlobBuilder();
        var id = new PortablePdbBuilder(pdb, typeSystemRows, entryPoint, IlEmitter.DeterministicContentId).Serialize(image);
        debug.AddCodeViewEntry(name + ".pdb", id, portablePdbVersion: 0x0100);
        debug.AddPdbChecksumEntry("SHA256", ImmutableArray.Create(SHA256.HashData(image.ToArray())));
        Image = image;
    }

    private static BlobBuilder SerializeSequencePoints(MethodSymbols method)
    {
        var blob = new BlobBuilder();
        blob.WriteCompressedInteger(MetadataTokens.GetRowNumber(method.Locals));
        SequencePoint? previous = null;
        foreach (var point in method.Points)
        {
            blob.WriteCompressedInteger(point.Offset - (previous?.Offset ?? 0));
            blob.WriteCompressedInteger(0); // Ending line is the same as the starting line.
            blob.WriteCompressedInteger(point.Length);
            if (previous is null)
            {
                blob.WriteCompressedInteger(point.Line);
                blob.WriteCompressedInteger(point.Column);
            }
            else
            {
                blob.WriteCompressedSignedInteger(point.Line - previous.Line);
                blob.WriteCompressedSignedInteger(point.Column - previous.Column);
            }
            previous = point;
        }
        return blob;
    }
}
