#!/usr/bin/env python3
"""Runs TlaLink `links check` or `links inspect` for the sqlqglife model against Microsoft.Health.Fhir.SqlServer.

Usage: scripts/links.py check|inspect [extra TlaLink options, for example --format text --binding sqlqglife::CteInput]
Env:   TLALINK_DLL (required) TlaLink.dll built from microsoft/tlalink.
       TLA2TOOLS   (required) tla2tools.jar 1.8.0 or later; TlaLink parses the model with its SANY.
       TLALINK_JAVA_HOME (optional) JDK for SANY; TlaLink otherwise uses JAVA_HOME.
The C# compiler context (sources, references, defines) is read from MSBuild on every run, so restore and build
Microsoft.Health.Fhir.SqlServer once before the first run.
"""
import json
import os
import pathlib
import subprocess
import sys

HERE = pathlib.Path(__file__).resolve().parent
SCOPE = HERE.parent / "formal" / "scope.json"
REPO = pathlib.Path(subprocess.run(["git", "-C", str(HERE), "rev-parse", "--show-toplevel"],
                                   capture_output=True, text=True, check=True).stdout.strip())
PROJECT = REPO / "src" / "Microsoft.Health.Fhir.SqlServer" / "Microsoft.Health.Fhir.SqlServer.csproj"


def msbuild(*args: str) -> str:
    return subprocess.run(["dotnet", "msbuild", str(PROJECT), "-nologo", *args],
                          cwd=REPO, capture_output=True, text=True, check=True).stdout.strip()


def compiler_context() -> list:
    tfm = (msbuild("-getProperty:TargetFrameworks") or msbuild("-getProperty:TargetFramework")).split(";")[0]
    data = json.loads(msbuild("-t:ResolveReferences", f"-p:TargetFramework={tfm}",
                              "-getItem:Compile", "-getItem:ReferencePath",
                              "-getProperty:DefineConstants", "-getProperty:IntermediateOutputPath"))
    sources = [i["FullPath"] for i in data["Items"]["Compile"] if pathlib.Path(i["FullPath"]).exists()]
    intermediate = PROJECT.parent / data["Properties"]["IntermediateOutputPath"]
    # Generated files (assembly info, global usings) are compiled from obj/ but are not Compile items.
    sources += [str(p) for p in sorted(intermediate.resolve().glob("*.cs")) if str(p) not in sources]
    references = [i["FullPath"] for i in data["Items"]["ReferencePath"] if pathlib.Path(i["FullPath"]).exists()]
    defines = [d.strip() for d in data["Properties"]["DefineConstants"].split(";") if d.strip()]
    args = ["--framework-references", "explicit"]
    args += [a for s in sources for a in ("--source", s)]
    args += [a for r in references for a in ("--reference", r)]
    args += [a for d in defines for a in ("--define", d)]
    return args


def main() -> int:
    if len(sys.argv) < 2 or sys.argv[1] not in ("check", "inspect"):
        print(__doc__, file=sys.stderr)
        return 2
    dll = os.environ.get("TLALINK_DLL")
    jar = os.environ.get("TLA2TOOLS")
    if not dll or not jar:
        print("set TLALINK_DLL to TlaLink.dll and TLA2TOOLS to tla2tools.jar", file=sys.stderr)
        return 2
    extra = sys.argv[2:]
    cmd = ["dotnet", dll, "links", sys.argv[1], "--annotation-version", "4", "--scope", str(SCOPE),
           "--target", "sqlqglife", "--jar", jar]
    if "--format" not in extra:
        cmd += ["--format", "summary"]
    cmd += extra + compiler_context()
    env = dict(os.environ, TLALINK_ASSEMBLY_NAME="Microsoft.Health.Fhir.SqlServer")
    return subprocess.run(cmd, cwd=REPO, env=env).returncode


if __name__ == "__main__":
    sys.exit(main())
