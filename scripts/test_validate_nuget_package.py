"""Exercise the release validator using the ordinary no-build package and SDK-built fixtures."""

import hashlib
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path
from unittest.mock import patch

from validate_nuget_package import validate_package

ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "src/Clc.Configuration/Clc.Configuration.csproj"
VALIDATOR = ROOT / "scripts/validate_nuget_package.py"
DLL = "lib/net10.0/Clc.Configuration.dll"


def check(package, version, error=None):
    sidecar = package.with_suffix(".nupkg.sha256")
    if error:
        sidecar.write_text("stale checksum")
    result = subprocess.run(
        [sys.executable, str(VALIDATOR), "--package", str(package), "--version", version],
        capture_output=True, text=True,
    )
    output = result.stdout + result.stderr
    if error:
        assert result.returncode != 0 and error in output, output
        assert not sidecar.exists(), f"Rejected package retained {sidecar}"
    else:
        assert result.returncode == 0, output
        digest = hashlib.sha256(package.read_bytes()).hexdigest()
        assert sidecar.read_bytes() == f"{digest}  {package.name}\n".encode("utf-8")
    print(f"{package.name}: {error or 'valid checksum'}", flush=True)


def check_repacked_package(original, replacement, version, work):
    package = work / "repacked" / original.name
    package.parent.mkdir()
    original_bytes = original.read_bytes()
    replacement_bytes = replacement.read_bytes()
    package.write_bytes(original_bytes)

    class RepackAfterInspection(zipfile.ZipFile):
        def __exit__(self, *exc):
            super().__exit__(*exc)
            if exc[0] is None:
                replacement.replace(package)

    with patch.object(zipfile, "ZipFile", RepackAfterInspection):
        validate_package(package, version)

    assert package.read_bytes() == replacement_bytes
    digest = hashlib.sha256(original_bytes).hexdigest()
    sidecar = package.with_suffix(".nupkg.sha256")
    assert sidecar.read_bytes() == f"{digest}  {package.name}\n".encode("utf-8")
    print(f"{package.name}: checksum covers the inspected bytes after repack", flush=True)


def pack(directory, version, *properties, reference_dll=None):
    with tempfile.TemporaryDirectory(dir=directory) as artifacts:
        subprocess.run(
            ["dotnet", "pack", str(PROJECT), "-c", "Release", "--artifacts-path", artifacts,
             "--output", str(directory), "-p:RestoreLockedMode=true", f"-p:Version={version}",
             f"-p:PackageVersion={version}", *properties], cwd=ROOT, check=True,
        )
        if reference_dll is not None:
            reference = Path(artifacts) / "obj/Clc.Configuration/release/ref/Clc.Configuration.dll"
            reference_dll.write_bytes(reference.read_bytes())
    return directory / f"Clc.Configuration.{version}.nupkg"


def run(ordinary, ordinary_version, work):
    check(ordinary, ordinary_version)
    for version in ("0.0.0-local", "9.8.7-smoke.4", "0.0.0-ci.431.2"):
        properties = ["-p:IncludeSourceRevisionInInformationalVersion=false"] if version == "0.0.0-local" else []
        package = pack(work, version, *properties)
        check(package, version)
        if version == "9.8.7-smoke.4":
            with zipfile.ZipFile(package) as archive:
                smoke_dll = archive.read(DLL)

    # Hold the release filename, nuspec and all other entries fixed, changing only the payload.
    version = "1.2.3"
    reference_dll = work / "reference.dll"
    package = pack(work, version, reference_dll=reference_dll)
    check(package, version)
    with zipfile.ZipFile(package) as archive:
        files = {name: archive.read(name) for name in archive.namelist()}
    bad = work / "invalid" / package.name
    bad.parent.mkdir()

    def reject(entries, error):
        with zipfile.ZipFile(bad, "w") as archive:
            for name, data in entries:
                archive.writestr(name, data)
        check(bad, version, error)

    reject([(name, data) for name, data in files.items() if name != DLL], "exactly one")
    reject((files | {DLL: b"invalid DLL"}).items(), "Invalid packaged assembly")
    # Drop trailing PE section data while leaving the version metadata readable.
    reject((files | {DLL: files[DLL][:-2048]}).items(), "Truncated or invalid PE section")
    check_repacked_package(package, bad, version, work)
    reject((files | {DLL: smoke_dll}).items(), "found '9.8.7-smoke.4")
    reject((files | {DLL: reference_dll.read_bytes()}).items(), "Package contains a compiler reference assembly")
    reader = ROOT / "scripts/PackageAssemblyValidator/bin/Release/net10.0/PackageAssemblyValidator.dll"
    reject((files | {DLL: reader.read_bytes()}).items(), "Unexpected assembly identity")
    reject([*files.items(), (DLL.upper(), files[DLL])], "exactly one")
    reject([*files.items(), (DLL, files[DLL])], "exactly one")
    nuspec = next(name for name in files if name.endswith(".nuspec"))
    reject((files | {nuspec: files[nuspec].replace(b"Central Library Consortium", b"Other")}).items(),
           "Unexpected package authors")

    for prop, error in [
        ("GenerateAssemblyInformationalVersionAttribute=false", "Missing AssemblyInformationalVersion"),
        ("InformationalVersion=invalid", "found 'invalid"),
    ]:
        check(pack(work, version, f"-p:{prop}"), version, error)

    # NuGet normally omits build metadata from the nuspec. Exercise the validator's
    # exact comparison when the expected version itself includes a metadata component.
    build_version = version + "+build.7"
    with zipfile.ZipFile(pack(work, version, f"-p:InformationalVersion={build_version}")) as archive:
        files[DLL] = archive.read(DLL)
    reject(files.items(), "found '1.2.3+build.7")
    files[nuspec] = files[nuspec].replace(b"<version>1.2.3</version>", b"<version>1.2.3+build.7</version>")
    with_metadata = work / f"Clc.Configuration.{build_version}.nupkg"
    with zipfile.ZipFile(with_metadata, "w") as archive:
        for name, data in files.items():
            archive.writestr(name, data)
    check(with_metadata, build_version)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="clc-package-validation-") as directory:
        run(Path(sys.argv[1]).resolve(), sys.argv[2], Path(directory))
