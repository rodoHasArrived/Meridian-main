"""Which migration numbers two branches both claim, and which would be applied out of order.

Two pull requests can each add migration 097 under different file names. Git merges both without a
conflict, and the second merge leaves two scripts with one number on `main`. `new-migration`
avoids numbers it can see, but two people can still pick one before either opens a pull request.

Everything here works on file names, so callers can use a Git tree, a GitHub file list or a fixture.
"""
from __future__ import annotations

import json
import re
from collections import defaultdict
from pathlib import PurePosixPath

REGISTRY = "database/schema-control.json"
RESERVATIONS = "database/migration-reservations.json"


def migration_sets(registry_text: str, reservations_text: str) -> list[dict]:
    """Registered migration directories with their number pattern and whether order is enforced."""
    patterns = {item["id"]: item["ordinal_pattern"] for item in json.loads(reservations_text)["migration_sets"]}
    return [{"id": item["id"], "directory": item["directory"].rstrip("/"),
             "pattern": re.compile(patterns[item["id"]]), "ordered": bool(item.get("track_ordinals"))}
            for item in json.loads(registry_text)["migration_sets"] if item["id"] in patterns]


def printable(value: str) -> str:
    """File names and titles come from pull requests; keep terminal control characters out of output."""
    return "".join(character if character.isprintable() else "?" for character in value or "")


def number_of(path: str, sets: list[dict]) -> tuple[dict, int] | None:
    parent, name = str(PurePosixPath(path).parent), PurePosixPath(path).name
    for item in sets:
        if parent == item["directory"] and name.endswith(".sql"):
            match = item["pattern"].match(name)
            return (item, int(match.group("ordinal"))) if match else None
    return None


def review(base_paths: list[str], added: dict[str, list[str]], sets: list[dict],
           retired: dict[str, set[int]] | None = None) -> dict:
    """Compare the migrations each change adds with the base and with each other.

    `added` maps a label (a pull request, or "this branch") to the paths it adds. Several labels may
    add the same file, as a stack does; only different file names for one number collide.
    """
    on_base: dict[tuple[str, int], set[str]] = defaultdict(set)
    highest: dict[str, int] = defaultdict(int)
    for path in base_paths:
        found = number_of(path, sets)
        if found:
            on_base[found[0]["id"], found[1]].add(PurePosixPath(path).name)
            highest[found[0]["id"]] = max(highest[found[0]["id"]], found[1])
    claims: dict[tuple[str, int], dict[str, set[str]]] = defaultdict(lambda: defaultdict(set))
    ordered = {item["id"]: item["ordered"] for item in sets}
    below = []
    for label, paths in added.items():
        for path in paths:
            found = number_of(path, sets)
            name = PurePosixPath(path).name
            if not found or name in on_base[found[0]["id"], found[1]]:
                continue
            set_id, number = found[0]["id"], found[1]
            claims[set_id, number][name].add(label)
            if ordered[set_id] and number < highest[set_id]:
                below.append({"set": set_id, "number": number, "file": name, "by": label, "highestOnBase": highest[set_id]})
    collisions = []
    for (set_id, number), names in sorted(claims.items()):
        taken = sorted(on_base[set_id, number])
        if len(names) > 1 or taken:
            collisions.append({"set": set_id, "number": number, "onBase": taken,
                               "files": {name: sorted(labels) for name, labels in sorted(names.items())}})
    used: dict[str, int] = dict(highest)
    for set_id, number in claims:
        used[set_id] = max(used.get(set_id, 0), number)
    next_free = {}
    for set_id in sorted(ordered):
        number = used.get(set_id, 0) + 1
        while number in (retired or {}).get(set_id, ()):
            number += 1
        next_free[set_id] = number
    order = {set_id: [{"number": number, "by": sorted({label for labels in names.values() for label in labels})}
                      for (claimed, number), names in sorted(claims.items()) if claimed == set_id]
             for set_id in sorted({key[0] for key in claims}) if ordered[set_id]}
    return {"collisions": collisions, "belowHighest": below, "nextFree": next_free,
            "landingOrder": {set_id: rows for set_id, rows in order.items() if len(rows) > 1}}


def unavailable_numbers(reservations_text: str) -> dict[str, set[int]]:
    """Reserved and retired numbers per set; neither may be handed out as the next free one."""
    return {item["id"]: {row["ordinal"] for key in ("reservations", "retired") for row in item.get(key, [])}
            for item in json.loads(reservations_text)["migration_sets"]}


def render(result: dict) -> list[str]:
    lines = []
    for row in result["collisions"]:
        lines.append(f"  {row['set']} {row['number']:03d} is claimed more than once (Git reports no conflict):")
        lines += [f"      {printable(name)}  already on the base" for name in row["onBase"]]
        lines += [f"      {printable(name)}  {', '.join(labels)}" for name, labels in row["files"].items()]
    for row in result["belowHighest"]:
        lines.append(f"  {row['set']} {row['number']:03d} ({row['by']}) is below {row['highestOnBase']:03d}, already on the base: "
                     "a database that applied the higher one refuses to start.")
    for set_id, rows in result["landingOrder"].items():
        lines.append(f"  {set_id} must land in number order: "
                     + ", then ".join(f"{row['number']:03d} ({', '.join(row['by'])})" for row in rows))
    return lines
