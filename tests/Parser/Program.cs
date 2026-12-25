using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Kern.Compiler;

static CompilationUnitSyntax Parse(string source) => new KernParser(new KernLexer(new StringReader(source))).Parse();

static void ExpectParseFail(string label, string source, string expectedSubstring)
{
    try
    {
        _ = Parse(source);
        throw new Exception($"[{label}] expected ParseException containing '{expectedSubstring}', but parsing succeeded.");
    }
    catch (ParseException ex) when (ex.Message.Contains(expectedSubstring, StringComparison.Ordinal)) { }
}

static void ExpectCompileFail(string label, string source, string expectedSubstring)
{
    try
    {
        var unit = Parse(source);
        var bound = KernBinder.BindUnits([unit], library: false);
        _ = KernIlEmitter.Emit(bound, "test");
        throw new Exception($"[{label}] expected compilation failure containing '{expectedSubstring}', but succeeded.");
    }
    catch (Exception ex) when (ex is ParseException or CompilationException && ex.Message.Contains(expectedSubstring, StringComparison.Ordinal)) { }
}

static string CompileAndRun(string source, string name = "test", IReadOnlyList<string>? refs = null)
{
    var dir = Path.Combine(Path.GetTempPath(), "kern-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var srcPath = Path.Combine(dir, name + ".kern");
        var outDir = Path.Combine(dir, "out");
        File.WriteAllText(srcPath, source);
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(KernBinder).Assembly.Location);
        start.ArgumentList.Add("build");
        if (refs is not null)
        {
            foreach (var r in refs)
            {
                start.ArgumentList.Add("--reference");
                start.ArgumentList.Add(r);
            }
        }
        start.ArgumentList.Add("-o");
        start.ArgumentList.Add(outDir);
        start.ArgumentList.Add(srcPath);
        using var build = Process.Start(start)!;
        var bOut = build.StandardOutput.ReadToEnd();
        var bErr = build.StandardError.ReadToEnd();
        build.WaitForExit();
        if (build.ExitCode != 0)
            throw new Exception($"Build failed ({name}):\n{bOut}{bErr}");

        if (refs is not null)
        {
            foreach (var r in refs)
                File.Copy(r, Path.Combine(outDir, Path.GetFileName(r)), overwrite: true);
        }

        var run = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        run.ArgumentList.Add(Path.Combine(outDir, name + ".dll"));
        using var proc = Process.Start(run)!;
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new Exception($"Run failed ({name}):\n{stdout}{stderr}");
        return stdout.Trim();
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }
}

// 1. Removed C# legacy syntax must be rejected with clear diagnostics.
ExpectParseFail("class rejected", "class Foo {}", "User-defined 'class' declarations are not supported");
ExpectParseFail("ref struct rejected", "ref struct Foo {}", "'ref struct' declarations are not supported");
ExpectParseFail("virtual rejected", "struct Foo { virtual fn bar() {} }", "'virtual' is not supported");
ExpectParseFail("override rejected", "struct Foo { override fn bar() {} }", "'override' is not supported");
ExpectParseFail("operator rejected", "struct Foo { static operator +(a: Foo, b: Foo): Foo { return a } }", "Operator declarations are not supported");
ExpectParseFail("property rejected", "struct Foo { x: i32 { get; set; } }", "Property declarations are not supported");
ExpectParseFail("indexer rejected", "struct Foo { self[i: i32]: i32 { get { return i } } }", "Indexer declarations are not supported");
ExpectParseFail("ctor rejected", "struct Foo { Foo() {} }", "Constructors are not supported");
ExpectParseFail("init rejected", "struct Foo { init() {} }", "Constructors are not supported");
ExpectParseFail("ref field rejected", "struct Foo { ref: i32 }", "Expected");
Console.WriteLine("Legacy C# rejection checks passed.");

// 2. Core syntax: struct literals, methods, extension functions, enum, interface.
var coreUnit = Parse("""
module Core
public struct Point {
    public x: i64
    public y: i64
    public fn add(other: Point): Point { return Point { x: self.x + other.x, y: self.y + other.y } }
}
public fn (self: Point) sum(): i64 { return self.x + self.y }
enum Color: u8 { Red = 1, Blue = 2 }
interface IProducer<T> { fn produce(): T }
fn main() {}
""");
if (coreUnit.Aggregates.Count != 1 || coreUnit.Enums.Count != 1 || coreUnit.Interfaces.Count != 1)
    throw new Exception("Unexpected declaration counts.");
var coreOut = CompileAndRun("""
public struct Point {
    public x: i64
    public y: i64
    public fn add(other: Point): Point { return Point { x: self.x + other.x, y: self.y + other.y } }
}
public fn (self: Point) sum(): i64 { return self.x + self.y }
fn main() {
    var p = Point { x: 3, y: 4 }.add(Point { x: 10, y: 20 })
    print(p.sum())
}
""", "core");
if (coreOut != "37")
    throw new Exception($"Expected '37', got '{coreOut}'.");
Console.WriteLine("Core struct literal, method, and extension checks passed.");

// 3. Full comptime evaluator: structs, loops, recursion, comptime block, comptime assert.
var comptimeOut = CompileAndRun("""
public struct Pair { public a: i64; public b: i64 }
comptime fn fib(n: i64): i64 {
    if n <= 1 { return n }
    return fib(n - 1) + fib(n - 2)
}
comptime fn make_sum(n: i64): i64 {
    var p = Pair { a: 0, b: 0 }
    var i: i64 = 1
    while i <= n {
        p = Pair { a: p.a + i, b: p.b + i * 2 }
        i += 1
    }
    return p.a + p.b
}
fn main() {
    comptime assert(fib(7) == 13, "fib(7) must be 13")
    comptime assert(make_sum(4) == 30, "sum(4) must be 30")
    const s = make_sum(5)
    const b = comptime {
        var acc: i64 = 0
        var k: i64 = 1
        while k <= 6 {
            acc += k
            k += 1
        }
        acc
    }
    print(s)
    print(b)
}
""", "comptime");
if (comptimeOut.Replace("\r\n", "\n") != "45\n21")
    throw new Exception($"Unexpected comptime output: '{comptimeOut}'.");
ExpectCompileFail("comptime assert fail", "fn main() { comptime assert(2 + 2 == 5, \"bad math\") }", "comptime assertion failed: bad math");
Console.WriteLine("Comptime evaluator checks passed.");

// 4. Value generics + InlineArray(N) runtime checks & negative checks.
ExpectCompileFail("float const generic rejected", "struct S<const X: f64> { a: i32 } fn main() {}", "cannot be used for a const generic parameter");
ExpectCompileFail("zero fixed array rejected", "struct S { a: i32[0] } fn main() {}", "Fixed-size array length must be a positive 32-bit integer");
var vgOut = CompileAndRun("""
struct Vec<T, const N: i32> {
    public data: T[N]
}
fn sum_vec<const N: i32>(v: Vec<i32, N>): i32 {
    var total: i32 = 0
    var i: i32 = 0
    while i < N {
        total += v.data[i]
        i += 1
    }
    return total
}
fn main() {
    var v = Vec<i32, 3> {}
    v.data[0] = 10
    v.data[1] = 20
    v.data[2] = 12
    print(v.data.Length)
    print(sum_vec<3>(v))
}
""", "vg");
if (vgOut.Replace("\r\n", "\n") != "3\n42")
    throw new Exception($"Unexpected value-generic output: '{vgOut}'.");
Console.WriteLine("Value generics and InlineArray runtime checks passed.");

// 5. Cross-assembly Kern.Comptime resource (no CLR method stub for comptime fn).
{
    var dir = Path.Combine(Path.GetTempPath(), "kern-ct-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var libSrc = Path.Combine(dir, "mathlib.kern");
        var libOut = Path.Combine(dir, "lib");
        File.WriteAllText(libSrc, """
module MathLib
public comptime fn triple(n: i64): i64 { return n * 3 }
public struct Vec<T, const N: i32> { public data: T[N] }
public fn sum_vec<const N: i32>(v: Vec<i32, N>): i32 {
    var total: i32 = 0
    var i: i32 = 0
    while i < N { total += v.data[i]; i += 1 }
    return total
}
public fn regular_answer(): i32 { return 7 }
""");
        var buildLib = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        buildLib.ArgumentList.Add(typeof(KernBinder).Assembly.Location);
        buildLib.ArgumentList.Add("build");
        buildLib.ArgumentList.Add("--library");
        buildLib.ArgumentList.Add("-o");
        buildLib.ArgumentList.Add(libOut);
        buildLib.ArgumentList.Add(libSrc);
        using (var p = Process.Start(buildLib)!)
        {
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new Exception($"mathlib build failed: {err}");
        }
        File.Delete(libSrc);
        var libDll = Path.Combine(libOut, "mathlib.dll");

        // Verify Kern.Comptime resource exists and triple/sum_vec are NOT CLR methods.
        using (var fs = File.OpenRead(libDll))
        using (var pe = new PEReader(fs))
        {
            var md = pe.GetMetadataReader();
            var hasRes = md.ManifestResources.Any(h => md.GetString(md.GetManifestResource(h).Name) == ComptimeMetadata.ResourceName);
            if (!hasRes) throw new Exception("Missing Kern.Comptime embedded resource in mathlib.dll.");
            var methodNames = md.MethodDefinitions.Select(h => md.GetString(md.GetMethodDefinition(h).Name)).ToHashSet(StringComparer.Ordinal);
            if (methodNames.Contains("triple") || methodNames.Contains("sum_vec"))
                throw new Exception("comptime fn or value-generic template must not be emitted as a CLR method.");
            if (!methodNames.Contains("regular_answer"))
                throw new Exception("Expected regular_answer CLR method in mathlib.dll.");
        }

        var consumerOut = CompileAndRun("""
import MathLib
fn main() {
    print(triple(14))
    var v = Vec<i32, 3> {}
    v.data[0] = 10
    v.data[1] = 20
    v.data[2] = 12
    print(v.data.Length)
    print(sum_vec<3>(v))
    print(MathLib.Module.regular_answer())
}
""", "consumer", [libDll]);
        if (consumerOut.Replace("\r\n", "\n") != "42\n3\n42\n7")
            throw new Exception($"Unexpected cross-assembly output: '{consumerOut}'.");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }
}
Console.WriteLine("Cross-assembly Kern.Comptime resource checks passed.");

// 6. CLR interop consumption check.
var clrOut = CompileAndRun("""
import System.Collections.Generic
fn main() {
    var list = new List<i64>()
    list.Add(19)
    list.Add(23)
    print(list[0] + list[1])
}
""", "clr");
if (clrOut != "42")
    throw new Exception($"Expected CLR interop '42', got '{clrOut}'.");
Console.WriteLine("CLR interop checks passed.");

Console.WriteLine("All parser, binder, comptime, value-generic, and interop checks passed!");
