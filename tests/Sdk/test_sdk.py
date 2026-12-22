"""Exercise a packed SDK: python3 tests/Sdk/test_sdk.py <local-nuget-feed>."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import xml.sax.saxutils

feed = str(Path(sys.argv[1]).resolve())
sdk = "Kern.Sdk/" + os.environ.get("KERN_VERSION", "0.1.5")
with tempfile.TemporaryDirectory(prefix="kern sdk ") as temporary:
    root = Path(temporary)
    env = os.environ.copy()
    env["NUGET_PACKAGES"] = str(root / "packages")
    (root / "NuGet.Config").write_text('<configuration><packageSources><clear/><add key="local" value="' + xml.sax.saxutils.escape(feed, {'"': '&quot;'}) + '"/></packageSources></configuration>')
    sdks = subprocess.check_output(["dotnet", "--list-sdks"], text=True).splitlines()
    sdk8 = [line.split()[0] for line in sdks if line.startswith("8.")]
    if sdk8:
        (root / "global.json").write_text('{"sdk":{"version":"' + sdk8[-1] + '","rollForward":"disable"}}')

    def dotnet(*args, ok=True):
        result = subprocess.run(["dotnet", *args], cwd=root, env=env, text=True, capture_output=True)
        assert (result.returncode == 0) == ok, (args, result.stdout, result.stderr)
        return result.stdout + result.stderr

    project = root / "App.kernproj"
    project.write_text('<Project Sdk="' + sdk + '"><PropertyGroup><OutputType>Exe</OutputType><AssemblyName>Demo</AssemblyName></PropertyGroup></Project>')
    (root / "main.kern").write_text('fn main() { print(answer()) }')
    other = root / "other.kern"
    other.write_text('fn answer(): i64 { return 42 }')
    (root / "bin").mkdir()
    (root / "bin/ignored.kern").write_text('this is not Kern')
    dotnet("build", str(project))
    assembly = root / "bin/Debug/net8.0/Demo.dll"
    assert assembly.exists()
    assert assembly.with_suffix(".pdb").exists()
    assert dotnet(str(assembly)).strip() == "42"
    assert dotnet("run", "--project", str(project)).strip().endswith("42")
    other.write_text('fn answer(): i64 { return absent }')
    errors = dotnet("build", str(project), ok=False)
    assert "other.kern(1," in errors and "Unknown variable 'absent'" in errors, errors
    other.write_text('fn answer( {')
    errors = dotnet("build", str(project), ok=False)
    assert "other.kern(1," in errors and "Expected" in errors, errors
    other.write_text('fn answer(): i64 { return 1 } fn main() {}')
    errors = dotnet("build", str(project), ok=False)
    assert "other.kern(1," in errors and "Duplicate function 'main'" in errors, errors
    other.write_text('fn answer(): i64 { return 43 }')
    dotnet("build", str(project))
    assert dotnet(str(assembly)).strip() == "43"
    dotnet("clean", str(project))
    assert not assembly.exists()
    assert not assembly.with_suffix(".pdb").exists()
    project.write_text('<Project Sdk="' + sdk + '"><PropertyGroup><OutputType>Library</OutputType><Version>2.3.4-beta</Version></PropertyGroup></Project>')
    (root / "main.kern").unlink()
    dotnet("build", str(project))
    assert (root / "bin/Debug/net8.0/App.dll").exists()
    assert (root / "bin/Debug/net8.0/App.pdb").exists()
    assert not (root / "bin/Debug/net8.0/App.runtimeconfig.json").exists()
    ver_check = root / "VerCheck.csproj"
    ver_check.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>')
    (root / "Program.cs").write_text('System.Console.WriteLine(System.Reflection.AssemblyName.GetAssemblyName(@"' + str(root / "bin/Debug/net8.0/App.dll") + '").Version);')
    assert dotnet("run", "--project", str(ver_check)).strip().endswith("2.3.4.0")
print("SDK checks passed.")
