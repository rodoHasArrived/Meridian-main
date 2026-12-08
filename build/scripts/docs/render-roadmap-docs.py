#!/usr/bin/env python3
"""Render deterministic roadmap registry documentation."""

from __future__ import annotations

import os
from pathlib import Path

# v3 generates status narrative and references from v2 structured fields, retaining v2's
# shared wave/rank order. See docs/roadmap/schema-versioning.md for the migration contract.
ROADMAP_RENDERER_VERSION = "3.0.0"

from common import (
    build_arg_parser,
    generated_header,
    load_data,
    markdown_table,
    repo_path,
    repo_root,
    roadmap_item_sort_key,
    write_manifest,
    write_text_if_changed,
)


def load_roadmap(root: Path) -> tuple[dict, dict, list[Path]]:
    data_dir = root / "docs" / "roadmap" / "data"
    program = load_data(data_dir / "program-state.yml")
    items = load_data(data_dir / "roadmap-items.yml")
    inputs = sorted(data_dir.glob("*.yml"))
    return program, items, inputs


def render_summary(root: Path, program: dict, roadmap: dict, inputs: list[Path]) -> str:
    items = sorted(roadmap.get("items", []), key=roadmap_item_sort_key)
    schema_versions = [
        f"{program.get('schema', {}).get('id')}@{program.get('schema', {}).get('version')}",
        f"{roadmap.get('schema', {}).get('id')}@{roadmap.get('schema', {}).get('version')}",
    ]
    rows = [
        [
            item.get("id"),
            item.get("title"),
            item.get("status"),
            item.get("health"),
            item.get("priority"),
            item.get("owner_lane"),
        ]
        for item in items
    ]
    return (
        generated_header("build/scripts/docs/render-roadmap-docs.py", schema_versions, [repo_path(path, root) for path in inputs], ROADMAP_RENDERER_VERSION)
        + "\n# Roadmap Summary\n\n"
        + f"Snapshot date: {program.get('program', {}).get('snapshot_date', '-')}\n\n"
        + markdown_table(["ID", "Title", "Status", "Health", "Priority", "Owner lane"], rows)
        + "\n"
    )


def render_register(root: Path, program: dict, roadmap: dict, inputs: list[Path]) -> str:
    items = sorted(roadmap.get("items", []), key=roadmap_item_sort_key)
    schema_versions = [f"{roadmap.get('schema', {}).get('id')}@{roadmap.get('schema', {}).get('version')}"]
    parts = [
        generated_header("build/scripts/docs/render-roadmap-docs.py", schema_versions, [repo_path(path, root) for path in inputs], ROADMAP_RENDERER_VERSION),
        "\n# Roadmap Register\n",
        f"\nSnapshot date: {program.get('program', {}).get('snapshot_date', '-')}\n",
    ]
    for item in items:
        parts.append(f"\n## {item.get('id')} - {item.get('title')}\n")
        parts.append(
            markdown_table(
                ["Field", "Value"],
                [
                    ["Wave", item.get("wave")],
                    ["Status", item.get("status")],
                    ["Health", item.get("health")],
                    ["Priority", item.get("priority")],
                    ["Owner lane", item.get("owner_lane")],
                    ["Evidence posture", item.get("evidence_posture")],
                    ["Last reviewed", item.get("last_reviewed")],
                ],
            )
        )
        parts.append("\n\n### Current Summary\n\n")
        if "status_note" in item:
            parts.append(f"{item.get('id')}: {item.get('status')}; health {item.get('health')}; evidence {item.get('evidence_posture')}. ")
            parts.append(str(item.get("status_note", "")))
            parts.append("\n\n### Status References\n\n")
            parts.append(f"- Decisions: {', '.join(item.get('decision_ids', [])) or 'none recorded'}\n")
            prs = [f"[#{number}](https://github.com/rodoHasArrived/Meridian-main/pull/{number})" for number in item.get("pr_references", [])]
            parts.append(f"- PR references (not inferred acceptance): {', '.join(prs) or 'none recorded'}\n")
            detail = item.get("status_detail", "")
            if detail:
                target = Path(os.path.relpath(root / detail, root / "docs/roadmap/generated")).as_posix()
                parts.append(f"- [Retained implementation detail and boundaries]({target})\n")
            for evidence in item.get("evidence", []) or []:
                target = evidence.get("path") if isinstance(evidence, dict) else None
                if target:
                    relative = Path(os.path.relpath(root / target, root / "docs/roadmap/generated")).as_posix()
                    parts.append(f"- Evidence: [{target}]({relative})\n")
        else:
            parts.append(str(item.get("current_summary", "-")))
        parts.append("\n\n### Exit Criteria\n\n")
        for criterion in item.get("exit_criteria", []) or []:
            parts.append(f"- {criterion}\n")
        parts.append("\n### Source Modules\n\n")
        for module in item.get("source_modules", []) or []:
            parts.append(f"- `{module}`\n")
    return "".join(parts)


README_SNAPSHOT_START = "<!-- BEGIN AUTO-GENERATED: README-ROADMAP-SNAPSHOT -->"
README_SNAPSHOT_END = "<!-- END AUTO-GENERATED: README-ROADMAP-SNAPSHOT -->"

# Display order, label and Meridian Design System status colour for each registry status.
README_STATUS_ORDER = [
    ("done", "Done", "#2E7655"),
    ("accepted", "Accepted", "#2F648A"),
    ("ready_for_acceptance", "Ready for acceptance", "#7A6B52"),
    ("in_progress", "In progress", "#986717"),
    ("planned", "Planned", "#AAA49A"),
]


def _wave_sort_key(wave: str) -> tuple[int, str]:
    digits = "".join(ch for ch in wave if ch.isdigit())
    return (int(digits) if digits else 10**6, wave)


def render_readme_snapshot(program: dict, roadmap: dict) -> str:
    """Render the README delivery-snapshot block from the roadmap registry."""
    items = roadmap.get("items", []) or []
    known = [status for status, _, _ in README_STATUS_ORDER]
    labels = {status: label for status, label, _ in README_STATUS_ORDER}
    other = sorted({str(item.get("status")) for item in items} - set(known))
    statuses = known + other
    totals = {status: sum(1 for item in items if item.get("status") == status) for status in statuses}
    present = [status for status in statuses if totals[status]]

    pie_vars = {"fontFamily": "IBM Plex Sans, Segoe UI, sans-serif"}
    colours = {status: colour for status, _, colour in README_STATUS_ORDER}
    for index, status in enumerate(present, start=1):
        pie_vars[f"pie{index}"] = colours.get(status, "#606870")
    pie_vars.update(
        {
            "pieStrokeColor": "#F2F0EB",
            "pieOuterStrokeColor": "#D2CDC3",
            "pieTitleTextColor": "#20252B",
            "pieSectionTextColor": "#FFFFFF",
        }
    )
    init = ",".join(f'"{key}":"{value}"' for key, value in pie_vars.items())

    snapshot = program.get("program", {}).get("snapshot_date", "-")
    lines = [
        README_SNAPSHOT_START,
        "<!-- Rendered by build/scripts/docs/render-roadmap-docs.py from docs/roadmap/data/*.yml; edit the registry, not this block. -->",
        "",
        f"Registry snapshot {snapshot}: {len(items)} roadmap items.",
        "",
        "```mermaid",
        f'%%{{init: {{"theme":"base","themeVariables":{{{init}}}}}}}%%',
        "pie showData title Roadmap items by status",
    ]
    lines += [f'    "{labels.get(status, status.replace("_", " ").capitalize())}" : {totals[status]}' for status in present]
    lines += ["```", ""]

    waves: dict[str, list[dict]] = {}
    for item in items:
        waves.setdefault(str(item.get("wave", "-")), []).append(item)
    headers = ["Wave", "Items", "Done or accepted", "Ready or in progress", "Planned", "Lead items"]
    rows = []
    for wave in sorted(waves, key=_wave_sort_key):
        wave_items = sorted(waves[wave], key=roadmap_item_sort_key)
        count = lambda *names: sum(1 for item in wave_items if item.get("status") in names)
        lead = ", ".join(f"`{item.get('id')}`" for item in wave_items[:3])
        if len(wave_items) > 3:
            lead += ", …"
        rows.append(
            [
                wave,
                len(wave_items),
                count("done", "accepted"),
                count("ready_for_acceptance", "in_progress"),
                count("planned"),
                lead,
            ]
        )
    lines.append(markdown_table(headers, rows))
    lines += ["", README_SNAPSHOT_END]
    return "\n".join(lines)


def update_readme_snapshot(root: Path, program: dict, roadmap: dict) -> bool:
    readme = root / "README.md"
    if not readme.exists():
        return False
    content = readme.read_text(encoding="utf-8")
    start = content.find(README_SNAPSHOT_START)
    end = content.find(README_SNAPSHOT_END)
    if start < 0 or end < start:
        return False
    updated = content[:start] + render_readme_snapshot(program, roadmap) + content[end + len(README_SNAPSHOT_END):]
    return write_text_if_changed(readme, updated)


def main() -> int:
    parser = build_arg_parser("Render deterministic roadmap docs.")
    args = parser.parse_args()
    root = repo_root(args.root)
    program, roadmap, inputs = load_roadmap(root)
    output_dir = root / "docs" / "roadmap" / "generated"
    outputs = [
        output_dir / "ROADMAP_SUMMARY.md",
        output_dir / "roadmap-register.md",
    ]
    changed = [
        write_text_if_changed(outputs[0], render_summary(root, program, roadmap, inputs)),
        write_text_if_changed(outputs[1], render_register(root, program, roadmap, inputs)),
    ]
    changed.append(update_readme_snapshot(root, program, roadmap))
    manifest_changed = write_manifest(output_dir / "MANIFEST.json", "build/scripts/docs/render-roadmap-docs.py", inputs, outputs, root, ROADMAP_RENDERER_VERSION)
    if args.summary:
        print(f"roadmap docs rendered: {sum(1 for item in changed if item) + int(manifest_changed)} file(s) changed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
