namespace Kern.Compiler;

internal sealed record FilePosition(int Line, int Column, string Path) : SourcePosition(Line, Column);

internal static class SourceLocations
{
    public static string Format(SourcePosition position) => position is FilePosition file
        ? $"{file.Path}({file.Line},{file.Column}): error KERN0001: "
        : $"{position.Line}:{position.Column}: ";
}

internal sealed class FileTokenStream(ITokenStream inner, string path) : ITokenStream
{
    public Token? Peek() => WithPath(inner.Peek());
    public Token? Read() => WithPath(inner.Read());
    public bool IsEnd() => inner.IsEnd();

    private Token? WithPath(Token? token)
    {
        if (token is not { } value) return null;
        value.Position = new FilePosition(value.Position.Line, value.Position.Column, path);
        return value;
    }
}
