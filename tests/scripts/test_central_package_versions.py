import unittest
import xml.etree.ElementTree as ET
import os
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parents[2]
CENTRAL_PACKAGES = REPO_ROOT / "Directory.Packages.props"
BUILD_PROPS = REPO_ROOT / "Directory.Build.props"


class CentralPackageVersionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        root = ET.parse(CENTRAL_PACKAGES).getroot()
        cls.properties = {
            item.tag: item.text
            for item in root.findall("./PropertyGroup/*")
            if item.text is not None
        }
        cls.versions = {
            item.attrib["Include"]: item.attrib["Version"]
            for item in root.findall(".//PackageVersion")
        }

    def test_nsubstitute_is_the_only_mocking_library(self) -> None:
        # ci-health-021: Moq 4.21 pulls Castle.Core 5.2.1, whose proxies cannot call interface
        # default members, and every NSubstitute substitute shares that proxy graph. Keep Moq
        # out entirely and never pin Castle.Core onto the affected line.
        # SubstituteProxyCompatibilityTests checks the resolved Castle.Core at test time.
        self.assertNotIn("Moq", self.versions)
        self.assertIn("NSubstitute", self.versions)
        castle = self.versions.get("Castle.Core")
        if castle is not None:
            major, minor = (int(part) for part in castle.split(".")[:2])
            self.assertLess((major, minor), (5, 2), "Castle.Core 5.2.x breaks interface default members")
        offenders = []
        for directory in ("src", "tests", "benchmarks", "build"):
            for path in (REPO_ROOT / directory).rglob("*"):
                if "bin" in path.parts or "obj" in path.parts or "node_modules" in path.parts:
                    continue
                if path.suffix in {".csproj", ".fsproj", ".props", ".targets"}:
                    root = ET.parse(path).getroot()
                    if any(item.attrib.get("Include") == "Moq" for item in root.iter("PackageReference")):
                        offenders.append(str(path.relative_to(REPO_ROOT)))
                elif path.suffix in {".cs", ".fs"}:
                    text = path.read_text(encoding="utf-8", errors="replace")
                    if any(line.strip() in {"using Moq;", "global using Moq;", "using Moq.Protected;"}
                           for line in text.splitlines()):
                        offenders.append(str(path.relative_to(REPO_ROOT)))
        self.assertEqual(offenders, [], "Use NSubstitute; Moq must not be referenced")

    def test_microsoft_extensions_pins_keep_reviewed_compatible_patch_overrides(self) -> None:
        # The Microsoft.Extensions family moves together on one reviewed patch line.
        # Mixing patch levels makes Hosting's dependency floors restore as NU1109
        # package downgrades, so every pinned member must share the same version.
        approved_patch_overrides: dict[str, str] = {}
        packages = [
            "Microsoft.Extensions.Configuration",
            "Microsoft.Extensions.Configuration.Json",
            "Microsoft.Extensions.Configuration.Binder",
            "Microsoft.Extensions.Configuration.EnvironmentVariables",
            "Microsoft.Extensions.Configuration.CommandLine",
            "Microsoft.Extensions.DependencyInjection",
            "Microsoft.Extensions.DependencyInjection.Abstractions",
            "Microsoft.Extensions.Hosting",
            "Microsoft.Extensions.Hosting.Abstractions",
            "Microsoft.Extensions.Caching.Memory",
            "Microsoft.Extensions.Logging",
            "Microsoft.Extensions.Logging.Abstractions",
            "Microsoft.Extensions.Logging.Debug",
            "Microsoft.Extensions.Options",
            "Microsoft.Extensions.Options.ConfigurationExtensions",
        ]

        for package in packages:
            with self.subTest(package=package):
                expected = approved_patch_overrides.get(package, "10.0.16")
                self.assertEqual(self.versions[package], expected)

        self.assertEqual(self.versions["Microsoft.Extensions.ObjectPool"], "10.0.16")

    def test_json_stack_pins_match_system_text_json_transitives(self) -> None:
        self.assertEqual(self.versions["System.Text.Json"], "10.0.7")
        # K4os.Compression.LZ4.Streams 1.3.9+ requires System.IO.Pipelines >= 11.0.0 (NU1109 below
        # it); System.Text.Json 10.0.7 only needs >= 10.0.7, so the higher pin satisfies both.
        self.assertEqual(self.versions["System.IO.Pipelines"], "11.0.0")
        self.assertEqual(self.versions["K4os.Compression.LZ4.Streams"], "1.3.10")

    def test_quantconnect_lean_stays_on_net9_compatible_line(self) -> None:
        self.assertEqual(self.properties["QuantConnectLeanVersion"], "2.5.17414")

        packages = [
            "QuantConnect.Lean",
            "QuantConnect.Lean.Engine",
            "QuantConnect.Common",
            "QuantConnect.Indicators",
        ]

        for package in packages:
            with self.subTest(package=package):
                self.assertEqual(self.versions[package], "$(QuantConnectLeanVersion)")
                self.assertNotEqual(self.versions[package], "2.5.17677")

    def test_aspnet_test_host_has_central_pin(self) -> None:
        self.assertEqual(self.versions["Microsoft.AspNetCore.Mvc.Testing"], "10.0.16")
        self.assertEqual(self.versions["Microsoft.AspNetCore.TestHost"], "10.0.16")

    def test_security_transitive_pins_cover_current_audit_fixes(self) -> None:
        self.assertEqual(self.properties["CentralPackageTransitivePinningEnabled"], "true")
        self.assertEqual(self.versions["Snappier"], "1.3.1")

    def test_nuget_audit_suppression_is_advisory_specific(self) -> None:
        """Every suppression must name one advisory and carry its accepted-risk metadata.

        This previously pinned the exact GHSA-xhg6-9j5j-w4vf entry, so removing a suppression
        whose advisory no longer applies — the outcome the policy wants — failed the suite. Assert
        the property that must always hold instead; no suppressions at all is valid and preferred.
        """
        root = ET.parse(BUILD_PROPS).getroot()
        advisory_suppressions = [
            item for item in root.findall(".//MeridianNuGetAuditSuppression")
        ]
        suppressions = [
            item.attrib["Include"]
            for item in root.findall(".//NuGetAuditSuppress")
        ]

        for item in advisory_suppressions:
            include = item.attrib["Include"]
            self.assertRegex(
                include,
                r"^https://github\.com/advisories/GHSA-[\w-]+$",
                "a suppression must name exactly one advisory by URL, never a package or wildcard",
            )
            for field in ("Owner", "Justification", "RatchetPlan"):
                element = item.find(field)
                self.assertIsNotNone(element, f"{include} is missing {field}")
                self.assertTrue(
                    (element.text or "").strip(),
                    f"{include} has an empty {field}",
                )

        # The indirection exists so suppressions can only be added through the documented item,
        # and must stay wired whenever any suppression exists.
        if advisory_suppressions:
            self.assertEqual(["@(MeridianNuGetAuditSuppression)"], suppressions)
        else:
            self.assertEqual([], suppressions)

    def test_all_project_package_references_have_central_versions(self) -> None:
        missing: list[str] = []
        excluded_dirs = {"bin", "obj", "node_modules", ".git"}

        project_paths: list[Path] = []
        for current_root, dirnames, filenames in os.walk(REPO_ROOT):
            dirnames[:] = [name for name in dirnames if name not in excluded_dirs]
            project_paths.extend(
                Path(current_root) / filename
                for filename in filenames
                if filename.endswith("proj") and "." in filename
            )

        for project_path in sorted(project_paths):
            root = ET.parse(project_path).getroot()
            for reference in root.findall(".//PackageReference"):
                package = reference.attrib.get("Include")
                if not package:
                    continue

                if reference.attrib.get("Version") or reference.find("Version") is not None:
                    continue

                if package not in self.versions:
                    relative_path = project_path.relative_to(REPO_ROOT).as_posix()
                    missing.append(f"{relative_path}: {package}")

        self.assertEqual([], missing)


if __name__ == "__main__":
    unittest.main()
