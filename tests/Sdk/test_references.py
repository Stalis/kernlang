"""Integration checks for project and package references in a packed Kern.Sdk."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile
from xml.sax.saxutils import escape

feed = Path(sys.argv[1]).resolve()
sdk = "Kern.Sdk/" + os.environ.get("KERN_VERSION", "0.1.7")
with tempfile.TemporaryDirectory(prefix="kern references ") as tmp:
    root = Path(tmp).resolve()
    local = root / "feed"
    local.mkdir()
    for item in feed.glob("Kern.Sdk.*.nupkg"):
        (local / item.name).write_bytes(item.read_bytes())
    sdks = subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines()
    sdk8 = [line for line in sdks if line.startswith("8.")]
    assert sdk8, "The test needs a .NET 8 SDK"
    version, sdkroot = sdk8[-1].split(" ", 1)
    fsharp_feed = Path(sdkroot.strip("[] ")) / version / "FSharp/library-packs"
    (root / "global.json").write_text('{"sdk":{"version":"' + version + '","rollForward":"disable"}}')
    (root / "NuGet.Config").write_text('<configuration><packageSources><clear/><add key="local" value="' + escape(str(local)) + '"/><add key="fsharp" value="' + escape(str(fsharp_feed)) + '"/></packageSources></configuration>')
    env = os.environ.copy()
    env["NUGET_PACKAGES"] = str(root / "packages")

    def dotnet(*args, ok=True):
        if args and args[0] == "run":
            dotnet("build", args[2], "-m:1", "--disable-build-servers")
            args = (*args, "--no-build")
        options = ["-p:BuildInParallel=false", "-m:1", "--disable-build-servers"] if args and args[0] in ("build", "pack") else []
        result = subprocess.run(["dotnet", *map(str, args), *options], cwd=root, env=env, text=True, capture_output=True)
        assert (result.returncode == 0) == ok, (args, result.stdout, result.stderr)
        return result.stdout + result.stderr

    def write(path, content):
        p = root / path
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(content)
        return p

    def kern_project(path, references="", output="Library"):
        return write(path, '<Project Sdk="' + sdk + '"><PropertyGroup><OutputType>' + output + '</OutputType></PropertyGroup><ItemGroup>' + references + '</ItemGroup></Project>')

    # Both host languages consume a Kern library through ProjectReference.
    klib = kern_project("Klib/Klib.kernproj")
    write("Klib/lib.kern", 'public fn answer(): Int32 { return 42 }')
    csproj = write("CsUse/CsUse.csproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="../Klib/Klib.kernproj" /></ItemGroup></Project>')
    write("CsUse/Program.cs", 'System.Console.WriteLine(Kern.Klib.answer());')
    assert dotnet("run", "--project", csproj).strip().endswith("42")
    fsproj = write("FsUse/FsUse.fsproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include="Program.fs" /><ProjectReference Include="../Klib/Klib.kernproj" /></ItemGroup></Project>')
    write("FsUse/Program.fs", 'printfn "%d" (Kern.Klib.answer())')
    assert dotnet("run", "--project", fsproj).strip().endswith("42")

    # Kern consumes C#, F#, another Kern project, and a standard framework assembly.
    cs = write("CsLib/CsLib.csproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>')
    write("CsLib/Class1.cs", 'namespace Foreign; public static class Api { public static int Value() => 20; }')
    fs = write("FsLib/FsLib.fsproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include="Library.fs" /></ItemGroup></Project>')
    write("FsLib/Library.fs", 'namespace Other\ntype Api =\n    static member Value() : int = 22\n')
    app = kern_project("App/App.kernproj", '<ProjectReference Include="../CsLib/CsLib.csproj" /><ProjectReference Include="../FsLib/FsLib.fsproj" /><ProjectReference Include="../Klib/Klib.kernproj" />', "Exe")
    write("App/main.kern", 'fn main() { print(Foreign.Api.Value() + Other.Api.Value()) print(Kern.Klib.answer()) print(System.IO.File.Exists("App/main.kern")) }')
    assert dotnet("run", "--project", app).strip().endswith("42\n42\nTrue")
    write("CsLib/Class1.cs", 'namespace Foreign; public static class Api { public static int Value() => 21; }')
    assert dotnet("run", "--project", app).strip().endswith("43\n42\nTrue")

    # Build local packages with different compile/runtime DLLs and a transitive dependency.
    leaf = write("Leaf/Leaf.csproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework><PackageId>Test.Leaf</PackageId><Version>1.0.0</Version></PropertyGroup></Project>')
    write("Leaf/Class1.cs", 'namespace Leaf; public static class Api { public static int Value() => 41; }')
    dotnet("pack", leaf, "-o", local)
    pkg = write("Pkg/Pkg.csproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework><AssemblyName>Pkg</AssemblyName></PropertyGroup><ItemGroup><PackageReference Include="Test.Leaf" Version="1.0.0" /></ItemGroup></Project>')
    write("Pkg/Class1.cs", 'namespace Pkg; public static class Api { public static int Value() => Leaf.Api.Value() + 1; }')
    dotnet("build", pkg, "-c", "Release")
    with zipfile.ZipFile(local / "Test.Package.1.0.0.nupkg", "w") as package:
        package.writestr("Test.Package.nuspec", '<?xml version="1.0"?><package><metadata><id>Test.Package</id><version>1.0.0</version><authors>test</authors><description>test</description><dependencies><group targetFramework="net8.0"><dependency id="Test.Leaf" version="1.0.0" /></group></dependencies></metadata></package>')
        package.write(root / "Pkg/obj/Release/net8.0/ref/Pkg.dll", "ref/net8.0/Pkg.dll")
        package.write(root / "Pkg/bin/Release/net8.0/Pkg.dll", "lib/net8.0/Pkg.dll")
    packaged = kern_project("PackageApp/PackageApp.kernproj", '<PackageReference Include="Test.Package" Version="1.0.0" />', "Exe")
    write("PackageApp/main.kern", 'fn main() { print(Pkg.Api.Value()) }')
    assert dotnet("run", "--project", packaged).strip().endswith("42")
    assert (root / "PackageApp/bin/Debug/net8.0/Pkg.dll").exists()
    assert (root / "PackageApp/bin/Debug/net8.0/Leaf.dll").exists()
    kern_project("PackLib/PackLib.kernproj", '<PackageReference Include="Test.Package" Version="1.0.0" />')
    write("PackLib/lib.kern", 'public fn answer(): Int32 { return Pkg.Api.Value() }')
    csconsumer = write("CsPackage/CsPackage.csproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup><ProjectReference Include="../PackLib/PackLib.kernproj" /></ItemGroup></Project>')
    write("CsPackage/Program.cs", 'System.Console.WriteLine(Kern.PackLib.answer());')
    assert dotnet("run", "--project", csconsumer).strip().endswith("42")
    fsconsumer = write("FsPackage/FsPackage.fsproj", '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup><ItemGroup><Compile Include="Program.fs" /><ProjectReference Include="../PackLib/PackLib.kernproj" /></ItemGroup></Project>')
    write("FsPackage/Program.fs", 'printfn "%d" (Kern.PackLib.answer())')
    assert dotnet("run", "--project", fsconsumer).strip().endswith("42")
    absent = kern_project("Missing/Missing.kernproj", '<PackageReference Include="Missing.Package" Version="1.0.0" />')
    write("Missing/lib.kern", 'fn answer(): Int32 { return 42 }')
    assert "Missing.Package" in dotnet("build", absent, "-m:1", ok=False)
    missing_project = kern_project("MissingProject/MissingProject.kernproj", '<ProjectReference Include="../no-such-project.csproj" />', "Exe")
    write("MissingProject/main.kern", 'fn main() { print(Missing.Api.Value()) }')
    assert "no-such-project.csproj" in dotnet("build", missing_project, ok=False)
    write("PackageApp/main.kern", 'fn main() { var x: i32 = 1 System.Array.Empty() }')
    errors = dotnet("build", packaged, ok=False)
    assert "generic" in errors.lower() or "No supported" in errors, errors
    print("Project and package reference checks passed.")
