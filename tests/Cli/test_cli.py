"""Exercise the CLI: python3 tests/Cli/test_cli.py <kern executable or compiler DLL>."""
import pathlib
import os
import subprocess
import sys
import tempfile

executable = pathlib.Path(sys.argv[1]).resolve()
command = (["dotnet", str(executable)] if executable.suffix == ".dll" else [str(executable)])

def invoke(*args, cwd, code=0):
    result = subprocess.run(command + list(map(str, args)), cwd=cwd, text=True, capture_output=True)
    assert result.returncode == code, (args, result.returncode, result.stdout, result.stderr)
    return result

with tempfile.TemporaryDirectory(prefix="kern cli ") as directory:
    cwd = pathlib.Path(directory)
    source = cwd / "hello world.kern"
    source.write_text('fn main() { print("first") }')
    assert "build" in invoke(cwd=cwd).stdout
    assert "build" in invoke("--help", cwd=cwd).stdout
    assert "--output" in invoke("build", "--help", cwd=cwd).stdout
    assert "--reference" in invoke("run", "--help", cwd=cwd).stdout
    assert os.environ.get("KERN_VERSION", "0.1.7") in invoke("--version", cwd=cwd).stdout
    invoke("unknown", cwd=cwd, code=1)
    invoke("build", cwd=cwd, code=1)
    invoke("run", source, "--library", cwd=cwd, code=1)
    invoke("build", "missing.kern", cwd=cwd, code=1)
    invoke("build", source, cwd=cwd)
    assembly = cwd / "bin" / "hello world.dll"
    config = cwd / "bin" / "hello world.runtimeconfig.json"
    symbols = assembly.with_suffix(".pdb")
    assert assembly.exists() and config.exists() and symbols.exists()
    first_build = (assembly.read_bytes(), symbols.read_bytes())
    invoke("build", source, cwd=cwd)
    assert (assembly.read_bytes(), symbols.read_bytes()) == first_build
    assert invoke("run", source, cwd=cwd).stdout.strip() == "first"
    source.write_text('fn main() { print("second") }')
    assert invoke("run", source, cwd=cwd).stdout.strip() == "second"
    previous = (assembly.read_bytes(), symbols.read_bytes())
    source.write_text('fn main() { missing() }')
    invoke("run", source, cwd=cwd, code=1)
    assert (assembly.read_bytes(), symbols.read_bytes()) == previous
    source.write_text('fn answer(): Int32 { return 42 }')
    invoke("build", source, "--library", cwd=cwd)
    assert assembly.exists() and not config.exists()
    source.write_text('fn main() { print("custom") }')
    invoke("build", source, "-o", "custom output", cwd=cwd)
    assert (cwd / "custom output" / "hello world.dll").exists()
    if len(sys.argv) > 2:
        reference = pathlib.Path(sys.argv[2]).resolve()
        source.write_text('fn main() { print(Foreign.Arithmetic.Initial) }')
        assert invoke("run", source, "--reference", reference, cwd=cwd).stdout.strip() == "41"
        assert (cwd / "bin" / reference.name).exists()
        invoke("build", source, "--reference", reference, "--reference", reference, cwd=cwd, code=1)
        source.write_text('fn main() { var n: Int32 = -1 Foreign.Arithmetic.RejectNegative(n) }')
        result = subprocess.run(command + ["run", str(source), "--reference", str(reference)],
                                cwd=cwd, text=True, capture_output=True)
        assert result.returncode != 0 and "ArgumentOutOfRangeException" in result.stderr
print("CLI checks passed.")
