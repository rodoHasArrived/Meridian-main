#!/usr/bin/env python3
"""Keep the CodeQL language reports together for each pull request.

GitHub compares each upload with every configured language on the base branch.
A green matrix job that omitted a language can still leave the aggregate neutral.
Submit both categories whenever shipped code could have changed. Documentation
and the tests/ tree excluded by the shared query configuration can skip both.
Unknown paths, empty diffs and changes to the workflow itself analyze both.
"""
from __future__ import annotations

import argparse
import importlib.util
import sys
from pathlib import Path, PurePosixPath

DETECTOR_PATH = Path(__file__).resolve().parent / "detect-dotnet-changes.py"
LANGUAGES = ("csharp", "javascript-typescript")
# Mirrors the paths-ignore entry in .github/codeql/codeql-config.yml.
TESTS_ROOT = "tests"


def _load_detector():
    spec = importlib.util.spec_from_file_location("detect_dotnet_changes", DETECTOR_PATH)
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


DETECTOR = _load_detector()


def irrelevant_to(language: str, path: str) -> bool:
    """All configured languages share the same comparison boundary."""
    if language not in LANGUAGES:
        raise ValueError(f"Unknown CodeQL language: {language}")
    parts = PurePosixPath(path).parts
    return DETECTOR.is_documentation(path) or (
        len(parts) > 1 and parts[0] == TESTS_ROOT and ".." not in parts
    )


def requires_analysis(language: str, paths: list[str]) -> bool:
    return not paths or any(not irrelevant_to(language, path) for path in paths)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", required=True)
    parser.add_argument("--head", required=True)
    parser.add_argument("--language", required=True, choices=LANGUAGES)
    parser.add_argument("--github-output", type=Path, required=True)
    args = parser.parse_args()
    paths = DETECTOR.changed_paths(args.base, args.head)
    required = requires_analysis(args.language, paths)
    with args.github_output.open("a", encoding="utf-8") as output:
        output.write(f"analyze={'true' if required else 'false'}\n")
    print(f"Inspected {len(paths)} changed paths; CodeQL {args.language} required: {required}")


if __name__ == "__main__":
    main()
