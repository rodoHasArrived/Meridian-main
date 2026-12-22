#!/usr/bin/env python3
"""Meridian — public family record (stdlib only, offline).

The nine public families are the API contract; the physical folders under `components/` are an
implementation detail (`core` at 105 exports is precisely why the split exists). This script is the
one place that assignment is computed, so a family count can never disagree with the manifest again:
`docs/METRICS.md` claimed nine families covering all 303 exports while its own table summed to 284,
and nothing failed.

  python scripts/generate_families.py            # print a summary
  python scripts/generate_families.py --write     # (re)write api/families.json + README tables
  python scripts/generate_families.py --check     # exit 1 on drift, unclassified or phantom exports

Sources of truth, in order:
  _ds_manifest.json   which symbols exist on the namespace (the census)
  api/<family>.js     which family each symbol belongs to (the public contract)
  STABILITY (below)   published API maturity
  component-contracts.json and behavior coverage   product projections and adoption contracts
"""
import hashlib, json, re, sys, pathlib
from functools import lru_cache

from project_compatibility import companion, dependencies

ROOT = pathlib.Path(__file__).resolve().parent.parent
OUT = ROOT / "api" / "families.json"
README = ROOT / "api" / "README.md"
NAMES_RE = re.compile(r"var NAMES = \[([^\]]*)\];")
SRC_RE = re.compile(r"^components/(\w+)/(?:[^/]+/)*([\w.]+)\.(?:jsx|tsx|js)$")
FAMILY_DESCRIPTIONS = {
    "primitives": "Low-level interaction and layout surfaces: buttons, inputs, form composition, and overlays",
    "coordination": "The operating-language spine — workspace context, time context, object identity, linked selection, continuity, and composition",
    "data": "Tabular and set-oriented surfaces: DataGrid, filters, selection toolbars, bulk action, data-state switching, saved views, optimistic editing, and selection comparison",
    "analytics": "Analytical figures and geometry: the figure contract, plate grid, comparison and domain visualizations, annotations, and cursor coordination",
    "evidence": "Why the selected value or object is in this state: sources, coverage, provenance, calculation derivation, value authority, materiality, condition, severity, and operator annotations",
    "decision": "What changes if a proposed action occurs, and whether it may proceed: decision flow, guards, change review, version conflict, resolution, attestation, and instruction state",
    "accounting": "Ledger, basis, period, posting, assurance, tie-out, and rollforward surfaces — the accounting domain",
    "trading": "Order, blotter, depth, and tape surfaces — the trading domain",
    "shell": "Workstation chrome: navigation, topbar, status bar, session and role surfaces, global search, and workspace layout",
}

# Maturity register. Anything absent is `stable`. A release-candidate export is public and
# supported but may still change shape inside a minor — the Salt core/lab distinction, declared
# here rather than implied by how new a file looks.
STABILITY = {
    "EvidenceRail": "release-candidate",
    "EVIDENCE_SECTIONS": "release-candidate",
    "ConsequenceRail": "release-candidate",
    "CONSEQUENCE_KINDS": "release-candidate",
    "DecisionSnapshot": "release-candidate",
    "DecisionSnapshotPanel": "release-candidate",
    "SnapshotHooks": "release-candidate",
    # 4.3 — new in this line, shape may still move inside the minor
    "Assurance": "release-candidate",
    "ASSURANCE_STAGES": "release-candidate",
    "AssuranceChip": "release-candidate",
    "CertificationMatrix": "release-candidate",
    "LocalDate": "release-candidate",
    "LocalDateText": "release-candidate",
    "OptimisticCell": "release-candidate",
    "OptimisticProvider": "release-candidate",
    "OptimisticRowBar": "release-candidate",
    "OptimisticHooks": "release-candidate",
    "SelectionCompare": "release-candidate",
    "SelectionCompareProvider": "release-candidate",
    "SelectionCompareHooks": "release-candidate",
    "CompareToggle": "release-candidate",
    "CompareTray": "release-candidate",
    "CompareSheet": "release-candidate",
    "AnnotationLayer": "release-candidate",
    "AnnotationProvider": "release-candidate",
    "AnnotationAnchor": "release-candidate",
    "AnnotationPanel": "release-candidate",
    "AnnotationHooks": "release-candidate",
}

NOTE = ("Generated from public family ownership, source contracts and reviewed platform mappings. "
        "Availability describes located source. Platform capabilities and evidence differ.")

FAMILY_LAYERS = {
    "primitives": "composites", "coordination": "workstation", "data": "composites",
    "analytics": "analytics", "evidence": "financial", "decision": "patterns",
    "accounting": "financial", "trading": "financial", "shell": "workstation",
}
PRIMITIVE_MODULES = set("""
    Badge Button Checkbox Eyebrow Flex Grid Input Kbd NumberInput PanelSurface ProgressBar
    RadioGroup Select Slider Spinner Stack TextArea Timestamp Toggle Tooltip
""".split())
LAYER_BY_MODULE = {
    "format": "foundations", "localDate": "foundations", "DensityToggle": "workstation",
    "InstrumentChip": "financial", "Delta": "financial", "CoverageMatrix": "analytics",
    "OptimisticCell": "patterns", "SelectionCompare": "patterns", "SavedViews": "patterns",
}
ACCESSIBILITY = {
    "foundations": "Preserve text, contrast and semantic meaning in the consuming renderer.",
    "primitives": "Use semantic controls, accessible names, visible focus, and text for meaningful states.",
    "composites": "Label regions and controls, support complete keyboard interaction, and preserve focus on recovery.",
    "financial": "Make scope, unit, status and numeric sign perceivable without relying on color.",
    "analytics": "Provide a textual summary or data alternative and keyboard access to interactive evidence.",
    "workstation": "Provide named landmarks and navigation, predictable focus, and visible current scope.",
    "patterns": "Expose blockers and outcomes as text, announce state transitions, and return focus after a decision.",
}
FINANCIAL = {
    "financial": "Preserve source, scope, currency, basis and exact values as the component contract requires.",
    "analytics": "Identify axes, time, units and coverage; expose missing or withheld observations.",
    "workstation": "Carry operator scope, environment and freshness across the composition.",
    "patterns": "Use the caller's authorization, affected revision and authoritative outcomes.",
}
PLATFORMS = {
    "browser": "src/Meridian.Ui/dashboard/src/",
    "wpf": "src/Meridian.Wpf/",
}
FIELDS = {"layer", "purpose", "capabilities", "accessibility", "financialSemantics", "limitations",
          "browser", "wpf", "lifecycle", "migration"}


def nonblank(value):
    return isinstance(value, str) and bool(value.strip())


def retired_path(platform, value):
    """A retired module keeps its identity and path in the registry, but the file is gone."""
    relative = pathlib.PurePosixPath(value)
    if (not value.startswith(PLATFORMS[platform]) or relative.as_posix() != value
            or ".." in relative.parts or "\\" in value):
        raise ValueError(f"Invalid {platform} implementation path: {value}")
    repo = ROOT.parent
    if (repo / "Meridian.sln").is_file() and (repo / value).exists():
        raise ValueError(f"Retired {platform} module still exists: {value}")


def platform_paths(platform, paths):
    prefix = PLATFORMS[platform]
    if not isinstance(paths, list) or len(paths) != len(set(paths)):
        raise ValueError(f"{platform} mappings must be a list of distinct implementation paths")
    for value in paths:
        relative = pathlib.PurePosixPath(value)
        if (not value.startswith(prefix) or relative.as_posix() != value
                or ".." in relative.parts or "\\" in value or ".test." in relative.name):
            raise ValueError(f"Invalid {platform} implementation path: {value}")
        repo = ROOT.parent
        if (repo / "Meridian.sln").is_file() and not (repo / value).is_file():
            raise ValueError(f"Missing {platform} implementation: {value}")
    return {"availability": "available" if paths else "unmapped", "paths": paths}


def replacement_chain(retired, present):
    rows = []
    for name, item in sorted(retired.items()):
        replacement, version, source = item["replacement"], item["removedIn"], item["source"]
        if name in present or replacement not in present or not nonblank(version):
            raise ValueError(f"Invalid retired export or successor: {name} → {replacement}")
        if present[replacement]["lifecycle"] != "supported":
            raise ValueError(f"Retired export {name} must point to a supported successor")
        rows.append({"id": f"meridian.{name}", "name": name, "lifecycle": "retired",
                     "retainedSource": source, "removedIn": version, "replacement": f"meridian.{replacement}",
                     "guide": "docs/UPGRADING.md"})
    return rows


@lru_cache(maxsize=None)
def behavior_states():
    items = {}
    for file in ("core-behavior-coverage.json", "domain-behavior-coverage.json"):
        coverage = json.loads((ROOT / "tests" / file).read_text(encoding="utf-8"))
        for item in coverage["exports"]:
            if item["name"] in items:
                raise ValueError(f"Duplicate behavioral contract: {item['name']}")
            items[item["name"]] = item.get("applicableStates", [])
    return items


@lru_cache(maxsize=None)
def source_contract(src):
    source = ROOT / src
    guide = companion(source, ".prompt.md")
    declaration = companion(source, ".d.ts")
    imports = dependencies(source)
    for entry in imports:
        if entry["kind"] == "source" and not entry["path"]:
            raise ValueError(f"Unresolved portable dependency in {src}: {entry['specifier']}")
    return {
        "guide": guide.relative_to(ROOT).as_posix() if guide else None,
        "declaration": declaration.relative_to(ROOT).as_posix() if declaration else None,
        "dependencies": [entry.get("path", entry["specifier"]) for entry in imports],
    }


def add_contract(row, contract):
    name, family, source = row["name"], row["family"], row["source"]
    unknown = set(contract) - FIELDS
    if unknown:
        raise ValueError(f"Unknown contract field(s) for {name}: {sorted(unknown)}")
    module = row["module"]
    layer = contract.get("layer", LAYER_BY_MODULE.get(module, "primitives" if module in PRIMITIVE_MODULES
                         else FAMILY_LAYERS.get(family, "unclassified")))
    if layer not in ACCESSIBILITY:
        raise ValueError(f"Unknown architecture layer for {name}: {layer}")
    adoption = contract.get("lifecycle", "experimental" if row["stability"] == "release-candidate" else "supported")
    if adoption not in {"experimental", "supported", "deprecated"}:
        raise ValueError(f"Invalid lifecycle for public export {name}: {adoption}")
    if contract and not all(nonblank(contract.get(k)) for k in ("purpose", "accessibility", "financialSemantics", "limitations")):
        raise ValueError(f"Missing purpose, accessibility, semantics or limitations for {name}")
    capabilities = contract.get("capabilities", [])
    if not isinstance(capabilities, list) or (contract and not capabilities) or not all(map(nonblank, capabilities)):
        raise ValueError(f"Invalid capability list for {name}")
    migration = contract.get("migration")
    if adoption == "deprecated":
        if not isinstance(migration, dict) or set(migration) != {"replacement", "instructions", "removalCondition"} or not all(map(nonblank, migration.values())):
            raise ValueError(f"Deprecated export {name} requires a successor, instructions and removal condition")
    elif migration is not None:
        raise ValueError(f"Only deprecated exports may declare migration: {name}")
    platforms = {platform: platform_paths(platform, contract.get(platform, [])) for platform in PLATFORMS}
    row = row | {
        "id": f"meridian.{name}",
        "layer": layer,
        "lifecycle": adoption,
        "supportedStates": behavior_states().get(name, []),
        "productionStatus": "implemented" if any(lane["paths"] for lane in platforms.values()) else "unmapped",
    }
    if contract:
        row["contract"] = {
            "purpose": contract["purpose"],
            "capabilities": capabilities,
            "implementation": platforms,
            "accessibility": contract["accessibility"],
            "financialSemantics": contract["financialSemantics"],
            "limitations": contract["limitations"],
        }
        if migration is not None:
            row["migration"] = migration
    return row


def expand_registry(record):
    authored = json.loads((ROOT / "api/component-contracts.json").read_text(encoding="utf-8"))
    contracts = authored["contracts"]
    names = {row["name"] for row in record["exports"]}
    if unknown := set(contracts) - names:
        raise ValueError(f"Platform contracts point to unknown public exports: {sorted(unknown)}")
    rows = [add_contract(row, contracts.get(row["name"], {})) for row in record["exports"]]
    present = {row["name"]: row for row in rows}
    for row in rows:
        if "migration" in row:
            successor = present.get(row["migration"]["replacement"])
            if not successor or successor["lifecycle"] != "supported":
                raise ValueError(f"Deprecated export {row['name']} must migrate to a supported export")
    compatibility = authored["compatibility"]
    identities = set()
    for record_item in compatibility:
        ident = record_item["id"]
        lifecycle = record_item["lifecycle"]
        if (not ident.startswith("meridian.browser.") or ident in identities
                or lifecycle not in ("deprecated", "retired")
                or not nonblank(record_item["replacement"])
                or (lifecycle == "deprecated" and not nonblank(record_item.get("removalCondition")))
                or (lifecycle == "retired" and not nonblank(record_item.get("retiredIn")))):
            raise ValueError(f"Invalid compatibility entry: {ident}")
        identities.add(ident)
        if lifecycle == "deprecated":
            platform_paths("browser", [record_item["path"]])
        else:
            retired_path("browser", record_item["path"])
    retired = json.loads((ROOT / "api/retired-exports.json").read_text(encoding="utf-8"))["exports"]
    return record | {
        "defaults": {
            "familyPurpose": FAMILY_DESCRIPTIONS,
            "layerAccessibility": ACCESSIBILITY,
            "layerFinancialSemantics": FINANCIAL,
            "otherFinancialSemantics": "Financial authority belongs to the caller.",
            "capabilities": "Use the source module's declaration and guide.",
            "limitations": "Unmapped native availability means no reviewed implementation mapping in this registry.",
        },
        "sourceContracts": {source: source_contract(source) for source in sorted({row["source"] for row in rows})},
        "exports": rows,
        "compatibility": compatibility,
        "retiredExports": replacement_chain(retired, present),
    }


def load():
    manifest = json.loads((ROOT / "_ds_manifest.json").read_text(encoding="utf-8"))
    by_source = {c["name"]: c.get("sourcePath", "") for c in manifest["components"]}
    families = {}
    for path in sorted((ROOT / "api").glob("*.js")):
        if path.name == "legacy.js":
            continue
        m = NAMES_RE.search(path.read_text(encoding="utf-8"))
        if not m:
            continue
        names = [n.strip().strip('"') for n in m.group(1).split(",") if n.strip()]
        families[path.stem] = names
    return manifest, by_source, families

def build(manifest, by_source, families):
    owner, multi = {}, []
    for fam in sorted(families):
        for name in families[fam]:
            if name in owner:
                multi.append(f"{name} ({owner[name]} + {fam})")
            else:
                owner[name] = fam
    known = sorted(by_source, key=str)
    phantom = sorted(n for n in owner if n not in by_source)
    rows = []
    for name in known:
        src = by_source[name]
        m = SRC_RE.match(src)
        rows.append({
            "name": name,
            "family": owner.get(name, "unclassified"),
            "domain": m.group(1) if m else None,
            "module": m.group(2) if m else None,
            "source": src,
            "stability": STABILITY.get(name, "stable"),
        })
    unclassified = [r["name"] for r in rows if r["family"] == "unclassified"]
    counts = {}
    for r in rows:
        counts[r["family"]] = counts.get(r["family"], 0) + 1
    record = {
        "generated": "scripts/generate_families.py",
        "note": NOTE,
        "namespace": manifest.get("namespace"),
        "totals": {
            "exports": len(rows),
            "families": len(families),
            "unclassified": len(unclassified),
            "releaseCandidate": sum(1 for r in rows if r["stability"] == "release-candidate"),
        },
        "counts": {k: counts[k] for k in sorted(counts)},
        "unclassified": unclassified,
        "exports": rows,
    }
    return record, phantom, multi

def render_readme(record):
    """Generate counts and membership from the same record the JSON gate validates."""
    totals = record["totals"]
    lines = [
        f"**{totals['exports']} exports in {totals['families']} public families**, plus the `legacy` "
        f"compatibility view of the same namespace. **{totals['releaseCandidate']} exports** are "
        "release-candidate maturity; per-export stability is recorded in `families.json`.",
        "", "| Family | Exports | Owns |", "| --- | ---: | --- |",
    ]
    order = [name for name in FAMILY_DESCRIPTIONS if name in record["counts"]]
    order.extend(sorted(set(record["counts"]) - set(order)))
    for family in order:
        description = FAMILY_DESCRIPTIONS.get(family, "See the family barrel and component contracts.")
        lines.append(f"| `{family}` | {record['counts'][family]} | {description} |")
    lines.append(f"| `legacy` | {totals['exports']} (view) | Compatibility view; no additional owned exports |")
    lines += ["", "## Reviewed native implementations", "",
              "| Canonical component | Layer | Purpose | Browser | WPF |",
              "| --- | --- | --- | --- | --- |"]
    for row in record["exports"]:
        if row["productionStatus"] != "implemented":
            continue
        native = ["<br>".join(f"`{p}`" for p in row["contract"]["implementation"][platform]["paths"]) or "Unmapped"
                  for platform in PLATFORMS]
        lines.append(f"| `{row['id']}` | {row['layer']} | {row['contract']['purpose']} | {' | '.join(native)} |")
    lines += ["", "## Retired portable exports", "",
              "| Former name | Removed | Replacement |", "| --- | --- | --- |"]
    for row in record["retiredExports"]:
        lines.append(f"| `{row['name']}` | {row['removedIn']} | `{row['replacement']}` |")
    lines += ["", "## Family membership", ""]
    for family in order:
        names = sorted(row["name"] for row in record["exports"] if row["family"] == family)
        lines += [f"### {family}", "", " · ".join(f"`{name}`" for name in names), ""]
    return "\n".join(lines).rstrip()

def readme_with_record(record):
    text = README.read_text(encoding="utf-8")
    begin, end = "<!-- families:generated:begin -->", "<!-- families:generated:end -->"
    if text.count(begin) != 1 or text.count(end) != 1:
        raise ValueError("api/README.md must contain one families:generated marker pair")
    pre, rest = text.split(begin, 1)
    _, post = rest.split(end, 1)
    return pre + begin + "\n" + render_readme(record) + "\n" + end + post

def main():
    manifest, by_source, families = load()
    record, phantom, multi = build(manifest, by_source, families)
    problems = []
    if record["unclassified"]:
        problems.append(f"{len(record['unclassified'])} export(s) in no family: " + ", ".join(record["unclassified"][:8]))
    if phantom:
        problems.append(f"{len(phantom)} name(s) in a barrel but not on the namespace: " + ", ".join(phantom[:8]))
    if multi:
        problems.append("assigned to two families: " + ", ".join(multi[:8]))

    if problems:
        for problem in problems:
            print("FAIL: " + problem, file=sys.stderr)
        return 1
    try:
        record = expand_registry(record)
    except (OSError, ValueError, KeyError, TypeError) as exc:
        print("FAIL: " + str(exc), file=sys.stderr)
        return 1
    text = json.dumps(record, indent=2, ensure_ascii=False) + "\n"
    readme = None
    if "--write" in sys.argv or "--check" in sys.argv:
        try:
            readme = readme_with_record(record)
        except (OSError, ValueError) as exc:
            problems.append(str(exc))

    if "--write" in sys.argv:
        if problems:
            for problem in problems:
                print("FAIL: " + problem, file=sys.stderr)
            return 1
        OUT.write_text(text, encoding="utf-8")
        README.write_text(readme, encoding="utf-8")
        print(f"wrote {OUT.relative_to(ROOT)} · {record['totals']['exports']} exports across "
              f"{record['totals']['families']} families; README counts and membership updated")
        return 0
    if "--check" in sys.argv:
        for p in problems:
            print("FAIL: " + p, file=sys.stderr)
        if not OUT.exists() or OUT.read_text(encoding="utf-8") != text:
            print("DRIFT: api/families.json — run with --write", file=sys.stderr)
            return 1
        if readme is not None and README.read_text(encoding="utf-8") != readme:
            print("DRIFT: api/README.md — run with --write", file=sys.stderr)
            return 1
        if problems:
            return 1
        print(f"families in sync · {record['totals']['exports']} exports, 0 unclassified")
        return 0
    digest = hashlib.sha256(json.dumps(record["counts"], sort_keys=True).encode()).hexdigest()[:12]
    print(json.dumps(record["totals"], indent=2))
    print(json.dumps(record["counts"], indent=2))
    print("counts digest " + digest)
    for p in problems:
        print("  ! " + p)
    return 0

if __name__ == "__main__":
    sys.exit(main())
