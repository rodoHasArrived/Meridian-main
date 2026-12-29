#!/usr/bin/env python3
"""Generate the DK1 pilot readiness dashboard.

Usage:
    python3 generate-pilot-readiness-dashboard.py \
      --output docs/status/pilot-readiness-dashboard.md \
      --json-output docs/status/pilot-readiness-dashboard.json
    python3 generate-pilot-readiness-dashboard.py --summary
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any, Optional, Sequence

from dashboard_rendering import (
    build_text_signal_dashboard,
    load_canonical_json,
    render_markdown_from_json,
    render_text_signal_dashboard_body,
    text_signal_dashboard_summary,
    write_canonical_json,
)

from dk1_signoff_evidence import RUN_ROOT, latest_dk1_signoff


DATA_SOURCES = [
    "docs/reference/provider-validation-matrix.md",
    "docs/status/evidence/dk1-pilot-parity-runbook.md",
    RUN_ROOT,
    "src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs",
    "src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs",
    "src/Meridian.Ui.Shared/Services/Dk1TrustGateReadinessService.cs",
    "artifacts/pilot-acceptance/latest/pilot-readiness.json",
    "scripts/dev/*dk1*",
    "tests/scripts/test_*dk1*",
    "src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs",
]

PILOT_ACCEPTANCE_ARTIFACT = "artifacts/pilot-acceptance/latest/pilot-readiness.json"

EXPECTED_STAGE_SEQUENCE = [
    "TrustedData",
    "ResearchRun",
    "RunComparison",
    "PaperPromotion",
    "PaperSession",
    "PortfolioLedgerReview",
    "Reconciliation",
    "GovernedReportPack",
]

EXPECTED_WAVE_CLAIMS_BY_STAGE = {
    "TrustedData": ["W2", "W3", "W4"],
    "ResearchRun": ["W3"],
    "RunComparison": ["W3"],
    "PaperPromotion": ["W2", "W3"],
    "PaperSession": ["W2"],
    "PortfolioLedgerReview": ["W3", "W4"],
    "Reconciliation": ["W3", "W4"],
    "GovernedReportPack": ["W4"],
}

REQUIRED_LEDGER_ARTIFACT_ROUTES = {
    "ledger-journal": "/ledger/journal",
    "ledger-trial-balance": "/ledger/trial-balance",
}

CHECKS = [
    {
        "id": "pilot-acceptance-artifact",
        "category": "Golden Path Evidence",
        "label": "Pilot acceptance artifact proves all eight golden-path stage gates",
        "paths": [PILOT_ACCEPTANCE_ARTIFACT],
        "terms": [
            '"allStagesReady": true',
            '"readyStageCount": 8',
            '"stageGates"',
            '"evidenceGraph"',
            '"GovernedReportPack"',
        ],
        "weight": 4,
        "remediation": (
            "Run PilotAcceptanceHarnessTests to regenerate the pilot readiness artifact "
            "before claiming golden-path readiness."
        ),
    },
    {
        "id": "provider-matrix",
        "category": "Provider Evidence",
        "label": "Pilot provider matrix covers Alpaca, Robinhood, Yahoo, and Wave 1 status",
        "paths": ["docs/reference/provider-validation-matrix.md"],
        "terms": ["Alpaca", "Robinhood", "Yahoo", "Wave 1"],
        "weight": 2,
        "remediation": "Keep Wave 1 provider evidence requirements current in the reference matrix.",
    },
    {
        "id": "parity-runbook",
        "category": "Provider Evidence",
        "label": "DK1 parity runbook names generated packet and run-date artifact requirements",
        "paths": ["docs/status/evidence/dk1-pilot-parity-runbook.md"],
        "terms": [
            "dk1-pilot-parity-packet",
            "operator sign-off",
            "artifacts/provider-validation/_automation",
        ],
        "weight": 2,
        "remediation": "Document the packet and sign-off binding workflow in the DK1 runbook.",
    },
    {
        "id": "kernel-signoff",
        "category": "Operator Sign-off",
        "label": "Latest DK1 run has verified packet-bound operator sign-off",
        "weight": 3,
        "remediation": "Retain the latest run's Wave 1 summary, reviewed packet, and bound sign-off file.",
    },
    {
        "id": "automation-scripts",
        "category": "Automation",
        "label": "Provider validation, packet generation, and sign-off scripts are present",
        "paths": [
            "scripts/dev/run-wave1-provider-validation.ps1",
            "scripts/dev/generate-dk1-pilot-parity-packet.ps1",
            "scripts/dev/prepare-dk1-operator-signoff.ps1",
        ],
        "weight": 2,
        "remediation": "Restore the DK1 provider-validation automation scripts or update the runbook.",
    },
    {
        "id": "packet-tests",
        "category": "Automation",
        "label": "DK1 packet and sign-off scripts have focused regression tests",
        "paths": [
            "tests/scripts/test_generate_dk1_pilot_parity_packet.py",
            "tests/scripts/test_prepare_dk1_operator_signoff.py",
        ],
        "weight": 2,
        "remediation": "Add focused Python tests for the DK1 packet and sign-off generators.",
    },
    {
        "id": "readiness-handoff",
        "category": "Trading Readiness",
        "label": "Pilot posture is consumed by the shared trading readiness lane",
        "paths": [
            "docs/status/evidence/dk1-pilot-parity-runbook.md",
            "src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs",
            "src/Meridian.Ui.Shared/Services/TradingOperatorReadinessService.cs",
            "src/Meridian.Ui.Shared/Services/Dk1TrustGateReadinessService.cs",
        ],
        "terms": [
            "UiApiRoutes.WorkstationTradingReadiness",
            "Resolve<Dk1TrustGateReadinessService>",
            "IsOperatorSignoffComplete",
            "OperatorWorkItemKindDto.ProviderTrustGate",
            "operator sign-off",
        ],
        "weight": 2,
        "remediation": "Keep the DK1 trust-gate handoff wired into the shared trading readiness contract.",
    },
    {
        "id": "readiness-handoff-procedure",
        "category": "Trading Readiness",
        "label": "DK1 runbook documents where operators inspect the trust gate",
        "paths": ["docs/status/evidence/dk1-pilot-parity-runbook.md"],
        "terms": ["/api/workstation/trading/readiness", "operator sign-off", "-PacketPath"],
        "weight": 1,
        "remediation": "Document the trading readiness endpoint and the packet-bound operator sign-off in the DK1 runbook.",
    },
]


def build_dashboard(root: Path) -> dict:
    payload = build_text_signal_dashboard(
        root=root,
        dashboard="pilot-readiness",
        title="Pilot Readiness Dashboard",
        description=(
            "Tracks whether DK1 pilot evidence, packet-bound operator sign-off, "
            "the trading readiness handoff, and local golden-path acceptance "
            "artifact remain present and synchronized."
        ),
        checks=[
            {**check, **latest_dk1_signoff(root)} if check["id"] == "kernel-signoff" else check
            for check in CHECKS
        ],
    )
    payload["pilot_acceptance_artifact"] = load_pilot_acceptance_artifact(root)
    apply_pilot_acceptance_artifact_consistency(payload)
    return payload


def load_pilot_acceptance_artifact(root: Path) -> dict[str, Any]:
    root = root.resolve()
    artifact_path = root / PILOT_ACCEPTANCE_ARTIFACT
    relative_path = artifact_path.relative_to(root).as_posix()
    if not artifact_path.is_file():
        return {
            "status": "not_generated",
            "path": relative_path,
            "detail": (
                "Run PilotAcceptanceHarnessTests to generate the golden-path "
                "pilot readiness artifact."
            ),
            "stage_gates": [],
            "evidence_edge_count": 0,
        }

    try:
        artifact = json.loads(artifact_path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        return {
            "status": "unreadable",
            "path": relative_path,
            "detail": f"Could not read pilot readiness artifact: {exc}",
            "stage_gates": [],
            "evidence_edge_count": 0,
        }

    return load_pilot_acceptance_artifact_from_payload(artifact, relative_path)


def load_pilot_acceptance_artifact_from_payload(
    artifact: dict[str, Any],
    relative_path: str,
) -> dict[str, Any]:
    ledger_artifact_refs = load_ledger_artifact_refs(artifact)
    stage_gates = [
        {
            "stage": str(gate.get("stage", "")),
            "label": str(gate.get("label", "")),
            "status": str(gate.get("status", "")),
            "evidence_ids": [str(item) for item in gate.get("evidenceIds", [])],
            "blockers": [str(item) for item in gate.get("blockers", [])],
            "wave_claims": [
                str(item)
                for item in gate.get("waveClaims", gate.get("wave_claims", []))
            ],
            "validation": str(gate.get("validation", "")),
        }
        for gate in artifact.get("stageGates", [])
        if isinstance(gate, dict)
    ]
    stage_names = [gate["stage"] for gate in stage_gates]
    missing_stages = [stage for stage in EXPECTED_STAGE_SEQUENCE if stage not in stage_names]
    blocked_stage_count = sum(
        1
        for gate in stage_gates
        if gate["status"] != "Ready" or gate["blockers"]
    )
    derived_ready_stage_count = sum(
        1
        for gate in stage_gates
        if gate["status"] == "Ready" and not gate["blockers"]
    )
    reported_ready_stage_count = int(artifact.get("readyStageCount", 0))
    reported_total_stage_count = int(artifact.get("totalStageCount", len(stage_gates)))
    count_mismatch = (
        reported_ready_stage_count != derived_ready_stage_count
        or reported_total_stage_count != len(stage_gates)
    )
    all_stages_ready = (
        bool(stage_gates)
        and not missing_stages
        and blocked_stage_count == 0
        and derived_ready_stage_count == len(stage_gates)
        and artifact.get("allStagesReady", False) is True
        and not count_mismatch
    )
    consistency_issues: list[str] = []
    if missing_stages:
        consistency_issues.append("Missing required stages: " + ", ".join(missing_stages))
    if blocked_stage_count:
        consistency_issues.append(f"{blocked_stage_count} stage gate(s) are blocked or require review.")
    if count_mismatch:
        consistency_issues.append(
            "Top-level readiness counts do not match the stage gate details."
        )
    wave_claim_issues = wave_claim_consistency_issues(stage_gates)
    if wave_claim_issues:
        all_stages_ready = False
        consistency_issues.extend(wave_claim_issues)
    if artifact.get("allStagesReady", False) is True and not all_stages_ready:
        consistency_issues.append(
            "Top-level allStagesReady=true is inconsistent with the stage gate details."
        )

    evidence_graph = [
        {
            "from_evidence_id": str(edge.get("fromEvidenceId", "")),
            "to_evidence_id": str(edge.get("toEvidenceId", "")),
            "relationship": str(edge.get("relationship", "")),
        }
        for edge in artifact.get("evidenceGraph", [])
        if isinstance(edge, dict)
    ]
    self_edge_count = sum(
        1
        for edge in evidence_graph
        if edge["from_evidence_id"] and edge["from_evidence_id"] == edge["to_evidence_id"]
    )
    if self_edge_count:
        all_stages_ready = False
        consistency_issues.append(f"{self_edge_count} evidence graph self-edge(s) detected.")

    ledger_artifact_issues = []
    if artifact.get("ledgerEvidenceId"):
        ledger_artifact_issues = ledger_artifact_consistency_issues(ledger_artifact_refs)
        if ledger_artifact_issues:
            all_stages_ready = False
            consistency_issues.extend(ledger_artifact_issues)

    return {
        "status": "loaded",
        "path": relative_path,
        "generated_at_utc": artifact.get("generatedAtUtc"),
        "all_stages_ready": all_stages_ready,
        "ready_stage_count": derived_ready_stage_count,
        "total_stage_count": len(stage_gates),
        "reported_ready_stage_count": reported_ready_stage_count,
        "reported_total_stage_count": reported_total_stage_count,
        "missing_stages": missing_stages,
        "blocked_stage_count": blocked_stage_count,
        "consistency_issues": consistency_issues,
        "stage_gates": stage_gates,
        "evidence_graph": evidence_graph,
        "evidence_edge_count": len(evidence_graph),
        "evidence_self_edge_count": self_edge_count,
        "ledger_artifact_refs": ledger_artifact_refs,
        "ledger_artifact_count": len(ledger_artifact_refs),
        "key_evidence": {
            "provider_evidence_id": artifact.get("providerEvidenceId"),
            "dataset_evidence_id": artifact.get("datasetEvidenceId"),
            "research_run_id": artifact.get("researchRunId"),
            "paper_session_id": artifact.get("paperSessionId"),
            "replay_verification_audit_id": artifact.get("replayVerificationAuditId"),
            "portfolio_evidence_id": artifact.get("portfolioEvidenceId"),
            "ledger_evidence_id": artifact.get("ledgerEvidenceId"),
            "reconciliation_run_id": artifact.get("reconciliationRunId"),
            "report_pack_id": artifact.get("reportPackId"),
        },
    }


def wave_claim_consistency_issues(stage_gates: Sequence[dict[str, Any]]) -> list[str]:
    issues: list[str] = []
    for gate in stage_gates:
        stage = str(gate.get("stage", ""))
        expected_claims = EXPECTED_WAVE_CLAIMS_BY_STAGE.get(stage)
        if expected_claims is None:
            continue

        actual_claims = [str(claim) for claim in gate.get("wave_claims", [])]
        if actual_claims != expected_claims:
            actual_text = ", ".join(actual_claims) if actual_claims else "none"
            issues.append(
                f"{stage} W2-W4 claims are {actual_text}; expected {', '.join(expected_claims)}."
            )

        if actual_claims and gate.get("status") != "Ready" and not gate.get("blockers", []):
            issues.append(
                f"{stage} carries W2-W4 claims but records no blocker for its non-ready status."
            )

    return issues


def load_ledger_artifact_refs(artifact: dict[str, Any]) -> list[dict[str, Any]]:
    return [
        {
            "artifact_id": str(item.get("artifactId", "")),
            "kind": str(item.get("kind", "")),
            "path": item.get("path"),
            "route": item.get("route"),
            "generated_at": item.get("generatedAt"),
            "hash": item.get("hash"),
            "retained": bool(item.get("retained", False)),
        }
        for item in artifact.get("ledgerArtifactRefs", [])
        if isinstance(item, dict)
    ]


def ledger_artifact_consistency_issues(
    ledger_artifact_refs: Sequence[dict[str, Any]],
) -> list[str]:
    issues: list[str] = []
    for kind, route_suffix in REQUIRED_LEDGER_ARTIFACT_ROUTES.items():
        if not any(
            artifact.get("kind") == kind
            and str(artifact.get("route") or "").endswith(route_suffix)
            and not artifact.get("path")
            and not artifact.get("hash")
            for artifact in ledger_artifact_refs
        ):
            issues.append(
                f"Ledger artifact ref {kind} is missing a route-only {route_suffix} reference."
            )
    return issues


def apply_pilot_acceptance_artifact_consistency(payload: dict[str, Any]) -> None:
    artifact = payload.get("pilot_acceptance_artifact", {})
    if artifact.get("status") != "loaded" or not artifact.get("consistency_issues"):
        return

    consistency_issues = artifact.get("consistency_issues", [])
    for check in payload.get("checks", []):
        if check.get("id") != "pilot-acceptance-artifact":
            continue

        missing_terms = [
            *check.get("missing_terms", []),
            "consistent stage gates and evidence graph",
        ]
        if any(str(issue).startswith("Ledger artifact") for issue in consistency_issues):
            missing_terms.append("route-only ledger artifact refs")

        check["status"] = "gap"
        check["score"] = 0
        check["missing_terms"] = missing_terms
        check["detail"] = " ".join(consistency_issues)
        check["remediation"] = (
            "Regenerate the pilot readiness artifact and verify stage gates, counts, "
            "evidence graph edges, and route-only ledger artifact refs before claiming "
            "golden-path readiness."
        )
        break

    checks = payload.get("checks", [])
    passed_weight = sum(int(check.get("score", 0)) for check in checks)
    total_weight = sum(int(check.get("weight", 0)) for check in checks)
    payload["passed_weight"] = passed_weight
    payload["total_weight"] = total_weight
    payload["score_percent"] = round((passed_weight / total_weight) * 100, 1) if total_weight else 0.0
    payload["summary"] = {
        "check_count": len(checks),
        "passed_checks": sum(1 for check in checks if check.get("status") == "pass"),
        "gap_checks": sum(1 for check in checks if check.get("status") != "pass"),
        "missing_source_count": sum(
            len(check.get("missing_patterns", [])) for check in checks
        ),
        "missing_term_count": sum(len(check.get("missing_terms", [])) for check in checks),
    }


def _format_evidence_ids(evidence_ids: Sequence[str], *, limit: int = 3) -> str:
    if not evidence_ids:
        return "-"

    head = [f"`{item}`" for item in evidence_ids[:limit]]
    if len(evidence_ids) > limit:
        head.append(f"+{len(evidence_ids) - limit} more")
    return ", ".join(head)


def _format_graph_endpoint(value: str) -> str:
    return f"`{value}`" if value else "-"


def _format_optional_artifact_ref(value: Any) -> str:
    return f"`{value}`" if value else "-"


def render_pilot_acceptance_artifact_section(payload: dict[str, Any]) -> str:
    artifact = payload.get("pilot_acceptance_artifact", {})
    lines = ["## Pilot Acceptance Artifact", ""]
    if artifact.get("status") != "loaded":
        lines.extend(
            [
                "| Field | Value |",
                "| --- | --- |",
                f"| Status | {artifact.get('status', 'not_generated')} |",
                f"| Path | `{artifact.get('path', PILOT_ACCEPTANCE_ARTIFACT)}` |",
                f"| Detail | {artifact.get('detail', 'No pilot artifact loaded.')} |",
                "",
            ]
        )
        return "\n".join(lines)

    key_evidence = artifact.get("key_evidence", {})
    lines.extend(
        [
            "| Field | Value |",
            "| --- | --- |",
            f"| Status | {artifact.get('status')} |",
            f"| Path | `{artifact.get('path')}` |",
            f"| Generated | {artifact.get('generated_at_utc', '-')} |",
            f"| Stages ready | {artifact.get('ready_stage_count', 0)}/{artifact.get('total_stage_count', 0)} |",
            f"| All stages ready | {artifact.get('all_stages_ready', False)} |",
            f"| Evidence graph edges | {artifact.get('evidence_edge_count', 0)} |",
            f"| Evidence graph self-edges | {artifact.get('evidence_self_edge_count', 0)} |",
            f"| Dataset evidence | `{key_evidence.get('dataset_evidence_id', '-')}` |",
            f"| Paper session | `{key_evidence.get('paper_session_id', '-')}` |",
            f"| Portfolio evidence | `{key_evidence.get('portfolio_evidence_id', '-')}` |",
            f"| Ledger evidence | `{key_evidence.get('ledger_evidence_id', '-')}` |",
            f"| Ledger artifact refs | {artifact.get('ledger_artifact_count', 0)} |",
            f"| Report pack | `{key_evidence.get('report_pack_id', '-')}` |",
            "",
        ]
    )

    ledger_artifacts = artifact.get("ledger_artifact_refs", [])
    if ledger_artifacts:
        lines.extend(
            [
                "### Ledger Artifact Refs",
                "",
                "| Kind | Route | Path | Hash |",
                "| --- | --- | --- | --- |",
            ]
        )
        for ledger_artifact in ledger_artifacts:
            lines.append(
                f"| {ledger_artifact.get('kind', '')} | "
                f"{_format_optional_artifact_ref(ledger_artifact.get('route'))} | "
                f"{_format_optional_artifact_ref(ledger_artifact.get('path'))} | "
                f"{_format_optional_artifact_ref(ledger_artifact.get('hash'))} |"
            )
        lines.append("")

    lines.extend(
        [
            "### Stage Gates",
            "",
            "| Stage | W2-W4 claims | Status | Evidence | Validation |",
            "| --- | --- | --- | --- | --- |",
        ]
    )
    for gate in artifact.get("stage_gates", []):
        wave_claims = gate.get("wave_claims", [])
        wave_claim_text = ", ".join(wave_claims) if wave_claims else "-"
        lines.append(
            f"| {gate.get('label', gate.get('stage', ''))} | {wave_claim_text} | {gate.get('status', '')} | "
            f"{_format_evidence_ids(gate.get('evidence_ids', []))} | {gate.get('validation', '')} |"
        )

    lines.extend(
        [
            "",
            "### Evidence Graph",
            "",
            "| From | Relationship | To |",
            "| --- | --- | --- |",
        ]
    )
    for edge in artifact.get("evidence_graph", []):
        lines.append(
            f"| {_format_graph_endpoint(edge.get('from_evidence_id', ''))} | "
            f"{edge.get('relationship', '')} | "
            f"{_format_graph_endpoint(edge.get('to_evidence_id', ''))} |"
        )

    blockers = [
        blocker
        for gate in artifact.get("stage_gates", [])
        for blocker in gate.get("blockers", [])
    ]
    consistency_issues = artifact.get("consistency_issues", [])
    lines.extend(["", "### Artifact Follow-up", ""])
    if consistency_issues:
        for issue in consistency_issues:
            lines.append(f"- {issue}")
    elif blockers:
        for blocker in blockers:
            lines.append(f"- {blocker}")
    else:
        lines.append("No stage blockers were recorded in the latest pilot artifact.")

    lines.append("")
    return "\n".join(lines)


def render_pilot_readiness_dashboard_markdown(payload: dict[str, Any]) -> str:
    body = render_text_signal_dashboard_body(payload)
    footer = "\n---\n\n_This dashboard is auto-generated. Do not edit manually._\n"
    artifact_section = "\n" + render_pilot_acceptance_artifact_section(payload)
    if footer in body:
        body = body.replace(footer, artifact_section + footer)
    else:
        body = body.rstrip() + artifact_section

    return render_markdown_from_json(
        json_payload=payload,
        render_body=lambda _: body,
        data_sources=DATA_SOURCES,
    )


def verify_pilot_reports(root: Path) -> None:
    """Check the Golden Path upload without regenerating missing or stale files."""
    source = root / PILOT_ACCEPTANCE_ARTIFACT
    summary = source.with_suffix(".md")
    dashboard = source.with_name("pilot-readiness-dashboard.json")
    markdown = dashboard.with_suffix(".md")
    for path in (source, summary, dashboard, markdown):
        if path.is_symlink() or not path.is_file() or not path.stat().st_size:
            raise ValueError(f"Missing, empty or non-regular pilot report: {path.name}")

    artifact = load_pilot_acceptance_artifact(root)
    if artifact["status"] != "loaded" or not artifact["all_stages_ready"]:
        raise ValueError("Pilot evidence is unreadable, incomplete or inconsistent")
    pack = artifact["key_evidence"]["report_pack_id"]
    lines = summary.read_text(encoding="utf-8").splitlines()
    if not pack or f"- Report pack: `{pack}`" not in lines:
        raise ValueError("Pilot Markdown does not identify the harness report pack")

    for gate in artifact["stage_gates"]:
        claims = ", ".join(gate["wave_claims"])
        prefix = f"| {gate['stage']} | {claims} | {gate['status']} |"
        if not any(line.startswith(prefix) for line in lines):
            raise ValueError(f"Pilot Markdown lacks the expected {gate['stage']} stage row")

    canonical = load_canonical_json(dashboard)
    if not isinstance(canonical, dict) or canonical.get("pilot_acceptance_artifact") != artifact:
        raise ValueError("Dashboard JSON does not match the pilot harness evidence")
    if markdown.read_text(encoding="utf-8") != render_pilot_readiness_dashboard_markdown(canonical):
        raise ValueError("Dashboard Markdown does not match its canonical JSON")


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Generate the DK1 pilot readiness dashboard.")
    parser.add_argument("--output", "-o", type=Path, help="Markdown output path.")
    parser.add_argument("--json-output", "-j", type=Path, help="JSON output path.")
    parser.add_argument("--root", "-r", type=Path, default=Path("."), help="Repository root.")
    parser.add_argument("--summary", "-s", action="store_true", help="Print a CLI summary.")
    parser.add_argument("--verify-pilot-reports", action="store_true",
                        help="Verify existing Golden Path reports without writing outputs.")
    return parser


def main(argv: Optional[Sequence[str]] = None) -> int:
    args = _build_parser().parse_args(argv)
    root = args.root.resolve()
    if not root.is_dir():
        print(f"Error: root directory does not exist: {root}", file=sys.stderr)
        return 1
    if args.verify_pilot_reports:
        if args.output or args.json_output or args.summary:
            print("Verification cannot be combined with generation options.", file=sys.stderr)
            return 1
        try:
            verify_pilot_reports(root)
        except (OSError, ValueError, TypeError, KeyError, AttributeError) as error:
            print(f"Pilot report verification failed: {error}", file=sys.stderr)
            return 1
        return 0
    if args.output and not args.json_output:
        print(
            "Error: --output requires --json-output so markdown is rendered from canonical JSON.",
            file=sys.stderr,
        )
        return 1

    payload = build_dashboard(root)

    if args.json_output:
        write_canonical_json(payload, args.json_output)
        print(f"JSON dashboard written to {args.json_output}")

    if args.output:
        canonical = load_canonical_json(args.json_output)
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(
            render_pilot_readiness_dashboard_markdown(canonical),
            encoding="utf-8",
        )
        print(f"Markdown dashboard written to {args.output}")

    if args.summary or (not args.output and not args.json_output):
        print(text_signal_dashboard_summary(payload))

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
