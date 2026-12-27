"""Reviewed migration waivers, stored in one file per migration script.

They used to share one list, and every pull request with a waiver appended to its end, so any two of
them conflicted. A waiver now lives at a path derived from the script it covers:
``src/Meridian.Storage/Ledger/Migrations/V_ledger_030__x.sql`` is waived in ``Ledger/V_ledger_030__x.json``.
"""

from __future__ import annotations

import json
import re
from collections.abc import Mapping
from pathlib import Path, PurePosixPath
from typing import Any

from .common import write_json_if_changed

CATEGORIES = ("destructive_changes", "removed_migrations", "removed_migration_sets")
_SAFE_NAME = re.compile(r"[A-Za-z0-9][A-Za-z0-9_.-]*\Z")


def waiver_file(migration_path: str) -> str:
    """Where the waivers of one script belong, relative to the waiver directory."""
    path = PurePosixPath(migration_path)
    if len(path.parts) >= 3 and path.parts[-2] == "Migrations":
        module = path.parts[-3]
        if _SAFE_NAME.match(module) and _SAFE_NAME.match(path.stem):
            return f"{module}/{path.stem}.json"
    name = re.sub(r"[^A-Za-z0-9_.-]+", "-", migration_path).strip("-.")
    if not name:
        raise ValueError("A migration waiver must name the path it covers.")
    return f"Other/{name}.json"


def _document(path: Path) -> dict[str, Any]:
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, UnicodeError, json.JSONDecodeError) as exc:
        raise ValueError(f"Unable to read migration waivers '{path}': {exc}") from exc
    if not isinstance(value, dict):
        raise ValueError(f"Expected a JSON object in migration waivers: {path}")
    return value


def _key(category: str, item: Mapping[str, Any]) -> tuple[str, str, str]:
    return category, str(item.get("path") or ""), str(item.get("rule_id") or "")


def _validate(value: Mapping[str, Any], name: str) -> None:
    unknown = set(value) - {"version", *CATEGORIES}
    if unknown or value.get("version") != 1:
        raise ValueError(f"Migration waiver file '{name}' needs version 1 and only: {', '.join(CATEGORIES)}.")
    for category in CATEGORIES:
        items = value.get(category, [])
        if not isinstance(items, list) or not all(isinstance(item, dict) for item in items):
            raise ValueError(f"'{category}' in migration waiver file '{name}' must list objects.")


def _read_directory(directory: Path) -> dict[tuple[str, str, str], dict[str, Any]]:
    entries: dict[tuple[str, str, str], dict[str, Any]] = {}
    for path in sorted(directory.rglob("*.json")):
        relative = path.relative_to(directory).as_posix()
        value = _document(path)
        _validate(value, relative)
        for category in CATEGORIES:
            items = value.get(category, [])
            for item in items:
                expected = waiver_file(str(item.get("path") or ""))
                if relative != expected:
                    raise ValueError(
                        f"The waiver for '{item.get('path')}' is in '{relative}' and belongs in '{expected}'."
                    )
                if _key(category, item) in entries:
                    raise ValueError(f"Migration waiver file '{relative}' repeats a waiver.")
                entries[_key(category, item)] = item
    return entries


def shared_list(directory: Path) -> Path:
    """The single list used before, beside the directory. Branches from before the split still edit it."""
    return directory.with_name(directory.name + ".json")


def _merged(directory: Path) -> tuple[dict[tuple[str, str, str], dict[str, Any]], list[tuple[str, str, str]]]:
    """All waivers, and the keys that only the shared list holds."""
    entries = _read_directory(directory)
    pending: list[tuple[str, str, str]] = []
    legacy = shared_list(directory)
    if legacy.is_file():
        value = _document(legacy)
        for category in CATEGORIES:
            for item in value.get(category, []) or []:
                if not isinstance(item, dict):
                    continue
                key = _key(category, item)
                if key not in entries:
                    entries[key] = item
                    pending.append(key)
                elif entries[key] != item:
                    raise ValueError(
                        f"'{legacy.name}' and '{directory.name}/{waiver_file(key[1])}' disagree about {key[1]}; "
                        "keep the reviewed text in the per-migration file and delete the other entry."
                    )
    return entries, pending


def load_waivers(path: Path) -> dict[str, Any]:
    """Waivers by category from a directory, from a shared list, or from both."""
    if path.is_file():
        return _document(path)
    if not path.is_dir() and not shared_list(path).is_file():
        raise ValueError(f"Migration waivers not found: {path}")
    entries, _ = _merged(path)
    return {"version": 1, **{
        category: [item for (name, _, _), item in sorted(entries.items()) if name == category]
        for category in CATEGORIES
    }}


def split_waivers(directory: Path) -> list[str]:
    """Move every entry of the shared list into its own file and delete the list. Returns files written."""
    legacy = shared_list(directory)
    if not legacy.is_file():
        return []
    _validate(_document(legacy), legacy.name)  # the list is deleted below, so it must be understood in full
    entries, pending = _merged(directory)  # refuses a contradiction before anything is written
    targets = sorted({waiver_file(path) for _, path, _ in pending})
    for relative in targets:
        document: dict[str, Any] = {"version": 1}
        for category in CATEGORIES:
            items = [item for key, item in sorted(entries.items()) if key[0] == category and waiver_file(key[1]) == relative]
            if items:
                document[category] = items
        write_json_if_changed(directory / relative, document)
    legacy.unlink()
    return targets
