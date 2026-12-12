#!/usr/bin/env python3
"""Build and run an isolated source-linked audit-verification probe.

Production files come from --source-root (the current checkout by default); the
fixture, measurement loop and package pins always come from this script's checkout.
No source is modified and no prebuilt Meridian binaries or fake services are used.
This focused measurement does not validate the normal product project graph.

Examples:
  python3 benchmarks/run-audit-verification-probe.py --output optimized.json
  python3 benchmarks/run-audit-verification-probe.py --source-root /tmp/baseline \
      --corrupt-first-entry --output baseline-corrupt.json

Both runs should use the same runtime, dataset, host and storage medium. The probe
uses warm files, two warmups, one full collection before sampling, one reported
logical processor, and disabled tiered compilation. Process peak working set also
includes setup and warmup. CPU affinity is not forced: on Linux, choose a permitted
CPU and prefix the command with `taskset -c <cpu>` when controlled affinity is needed.
Build diagnostics and errors go to stderr. Probe stdout is retained verbatim in
--output, or sent to stdout when no output path is supplied.
"""

from __future__ import annotations

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET


PRODUCTION_SOURCES = (
    "src/Meridian.Storage/Services/AuditChainService.cs",
    "src/Meridian.Storage/Services/StorageChecksumService.cs",
    "src/Meridian.Storage/Archival/AtomicFileWriter.cs",
    "src/Meridian.Storage/Archival/AtomicFileWriter.Windows.cs",
    "src/Meridian.Contracts/Integrity/Sha256Digest.cs",
    "src/Meridian.Core/Logging/LoggingSetup.cs",
    "src/Meridian.Core/Logging/LoggingOptions.cs",
    "src/Meridian.Core/Logging/ThreadIdEnricher.cs",
    "src/Meridian.Core/Logging/ErrorLogTap.cs",
)
OPTIONAL_SOURCE = "src/Meridian.Storage/Archival/CapturedReadStream.cs"
PROBE_SOURCES = (
    "benchmarks/Meridian.Benchmarks/AuditChainVerificationWorkload.cs",
    "benchmarks/Meridian.Benchmarks/AuditChainVerificationProbe.cs",
)
PACKAGES = (
    "Serilog",
    "Serilog.Sinks.Console",
    "Serilog.Sinks.File",
    "Microsoft.Extensions.Configuration",
    "prometheus-net",
)


def positive_int(value: str) -> int:
    number = int(value)
    if not 1 <= number <= 2_147_483_647:
        raise argparse.ArgumentTypeError("must be between 1 and 2147483647")
    return number


def package_versions(repo_root: Path) -> dict[str, str]:
    document = ET.parse(repo_root / "Directory.Packages.props")
    versions = {}
    for package in document.iter("PackageVersion"):
        name = package.get("Include")
        if name not in PACKAGES:
            continue
        version = package.get("Version")
        if not version or "$(" in version:
            raise ValueError(f"Package {name} needs a literal version in Directory.Packages.props")
        if name in versions and versions[name] != version:
            raise ValueError(f"Package {name} has conflicting versions in Directory.Packages.props")
        versions[name] = version
    missing = set(PACKAGES) - versions.keys()
    if missing:
        raise ValueError(f"Missing package versions: {', '.join(sorted(missing))}")
    return versions


def create_project(project_root: Path, repo_root: Path, source_root: Path) -> Path:
    sources = [(source_root, name) for name in PRODUCTION_SOURCES]
    if (source_root / OPTIONAL_SOURCE).is_file():
        sources.append((source_root, OPTIONAL_SOURCE))
    sources.extend((repo_root, name) for name in PROBE_SOURCES)
    for root, name in sources:
        if not (root / name).is_file():
            raise FileNotFoundError(f"Required source file is missing: {root / name}")

    project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    properties = ET.SubElement(project, "PropertyGroup")
    for name, value in {
        "OutputType": "Exe",
        "TargetFramework": "net10.0",
        "ImplicitUsings": "enable",
        "Nullable": "enable",
        "AllowUnsafeBlocks": "true",
        "Optimize": "true",
        "EnableDefaultCompileItems": "false",
    }.items():
        ET.SubElement(properties, name).text = value

    items = ET.SubElement(project, "ItemGroup")
    for root, name in sources:
        ET.SubElement(items, "Compile", Include=str(root / name), Link=name)
    ET.SubElement(items, "Compile", Include="Program.cs")
    for name, version in package_versions(repo_root).items():
        ET.SubElement(items, "PackageReference", Include=name, Version=version)

    ET.indent(project, space="  ")
    project_path = project_root / "AuditVerificationProbe.csproj"
    ET.ElementTree(project).write(project_path, encoding="utf-8", xml_declaration=True)
    (project_root / "Program.cs").write_text(
        "using System.Globalization;\n"
        "using Meridian.Benchmarks;\n\n"
        "await AuditChainVerificationProbe.RunAsync(\n"
        "    int.Parse(args[0], CultureInfo.InvariantCulture),\n"
        "    bool.Parse(args[1]),\n"
        "    int.Parse(args[2], CultureInfo.InvariantCulture));\n",
        encoding="utf-8",
    )
    return project_path


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    parser = argparse.ArgumentParser(
        description="Measure production audit verification using an isolated source-linked project.",
        epilog=(
            "This is not a normal product build. Files are warm; peak working set includes setup. "
            "For Linux CPU pinning, prefix this command with taskset -c <permitted-cpu>. "
            "Retain source revision, machine/storage details and command with the raw JSON."
        ),
    )
    parser.add_argument(
        "--source-root", type=Path, default=repo_root,
        help="checkout providing production sources (default: this script's checkout)",
    )
    parser.add_argument("--entries", type=positive_int, default=100_000)
    parser.add_argument("--corrupt-first-entry", action="store_true")
    parser.add_argument("--repetitions", type=positive_int, default=15)
    parser.add_argument("--output", type=Path, help="retain verbatim probe stdout at this path")
    parser.add_argument("--dotnet", default="dotnet", help="dotnet executable or path")
    args = parser.parse_args()

    source_root = args.source_root.resolve()
    output_path = args.output.resolve() if args.output else None
    dotnet = shutil.which(args.dotnet)
    if dotnet is None:
        parser.error(f"dotnet executable was not found: {args.dotnet}")
    dotnet = str(Path(dotnet).resolve())

    # Do not let a caller's TMPDIR cause project generation inside either checkout.
    temporary_root = Path(tempfile.gettempdir()).resolve()
    if temporary_root.is_relative_to(repo_root) or temporary_root.is_relative_to(source_root):
        parser.error("the system temporary directory must be outside both source checkouts")

    environment = os.environ.copy()
    environment["DOTNET_PROCESSOR_COUNT"] = "1"
    environment["DOTNET_TieredCompilation"] = "0"
    try:
        with tempfile.TemporaryDirectory(prefix="meridian-audit-probe-") as temporary:
            project_root = Path(temporary)
            project_path = create_project(project_root, repo_root, source_root)
            subprocess.run(
                [
                    dotnet, "build", str(project_path), "-c", "Release", "-m:1",
                    "-p:UseSharedCompilation=false", "--nologo",
                ],
                cwd=project_root,
                env=environment,
                stdout=sys.stderr,
                stderr=sys.stderr,
                check=True,
            )
            assembly_path = project_root / "bin/Release/net10.0/AuditVerificationProbe.dll"
            command = [
                dotnet, str(assembly_path), str(args.entries),
                str(args.corrupt_first_entry).lower(), str(args.repetitions),
            ]
            if output_path is None:
                subprocess.run(command, cwd=project_root, env=environment, check=True)
            else:
                output_path.parent.mkdir(parents=True, exist_ok=True)
                print(f"Raw probe output: {output_path}", file=sys.stderr)
                with output_path.open("wb") as output:
                    subprocess.run(
                        command, cwd=project_root, env=environment,
                        stdout=output, stderr=sys.stderr, check=True,
                    )
        return 0
    except subprocess.CalledProcessError as error:
        print(f"Probe command failed with exit code {error.returncode}: {error.cmd}", file=sys.stderr)
        return error.returncode if error.returncode > 0 else 1
    except (OSError, ValueError, ET.ParseError) as error:
        print(f"Probe failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
