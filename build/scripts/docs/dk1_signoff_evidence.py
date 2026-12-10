"""Validate the latest dated DK1 dashboard inputs against the packet-review contract."""

from __future__ import annotations

import json
import re
from datetime import date, datetime
from pathlib import Path
from typing import Any

RUN_ROOT = "artifacts/provider-validation/_automation"
REQUIRED_OWNERS = {"data", "provider reliability", "trading"}
APPROVED_DECISIONS = {"approved", "signed", "complete", "completed"}
TIMESTAMP = re.compile(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.(\d{1,7}))?(?:Z|[+-]\d\d:\d\d)")


def _timestamp(value: str) -> tuple[datetime, str]:
    match = TIMESTAMP.fullmatch(value)
    if match is None:
        raise ValueError("Expected a time-zone-qualified evidence timestamp.")
    # PowerShell writes .NET ticks. Preserve the seventh fractional digit that datetime drops.
    tick = (match.group(1) or "").ljust(7, "0")[-1]
    return datetime.fromisoformat(value), tick


def _is_run_directory(path: Path) -> bool:
    try:
        return date.fromisoformat(path.name).isoformat() == path.name and path.is_dir()
    except ValueError:
        return False


def _load_object(path: Path) -> dict[str, Any]:
    if path.resolve() != path:
        raise ValueError("DK1 evidence files must reside in their dated run directory.")
    try:
        payload = json.loads(path.read_text(encoding="utf-8-sig"))
    except OSError:
        raise ValueError(f"Cannot read {path.name} for the latest dated run.") from None
    except (UnicodeError, json.JSONDecodeError):
        raise ValueError(f"{path.name} is not valid JSON.") from None
    if not isinstance(payload, dict):
        raise ValueError(f"{path.name} must contain a JSON object.")
    return payload


def _path_matches(claim: Any, evidence_path: str) -> bool:
    return isinstance(claim, str) and claim.replace("\\", "/") == evidence_path


def _require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def _review_rows(rows: list[dict[str, Any]], *fields: str) -> list[dict[str, Any]]:
    return [{field: row[field] for field in (*fields, "status", "missingRequirements")} for row in rows]


def _required_decisions(rows: list[dict[str, Any]], packet_time: tuple[datetime, str]) -> dict:
    decisions = {}
    for approval in rows:
        owner = approval["owner"].casefold()
        if owner not in REQUIRED_OWNERS:
            continue
        signer = approval["signedBy"].strip()
        rationale = (approval.get("rationale") or approval.get("reason") or "").strip()
        decision = (approval.get("decision") or approval.get("status") or "").strip().casefold()
        signed_at = _timestamp(approval.get("signedAtUtc") or approval.get("signedAt"))
        _require(
            owner not in decisions and signer and rationale and decision in APPROVED_DECISIONS
            and signed_at >= packet_time,
            "Each required owner must have one valid decision signed at or after packet generation.",
        )
        decisions[owner] = (signer, rationale, decision, signed_at)
    _require(decisions.keys() == REQUIRED_OWNERS, "One or more required operator decisions are missing.")
    return decisions


def _validate_run(root: Path, paths: list[str]) -> None:
    summary_path, packet_path, signoff_path = paths
    summary, packet, signoff = (_load_object(root / path) for path in paths)
    run_date = Path(packet_path).parent.name
    packet_time = _timestamp(packet["generatedAtUtc"])
    _require(
        summary["dateStamp"] == packet["dateStamp"] == run_date
        and summary["result"] == packet["sourceResult"] == "passed"
        and _path_matches(packet["sourceSummary"], summary_path)
        and _timestamp(summary["generatedAtUtc"]) <= packet_time,
        "Wave 1 summary and DK1 packet must describe the same successful run.",
    )
    _require(
        packet["status"] == "ready-for-operator-review" and packet["blockers"] == [],
        "The DK1 packet must be ready for operator review without blockers.",
    )

    samples = packet["sampleReview"]
    documents = packet["evidenceDocuments"]
    search = packet["searchDependencyReview"]
    _require(
        type(samples["requiredCount"]) is int
        and 0 < samples["requiredCount"] == len(samples["samples"])
        and not samples.get("missingSampleIds")
        and not samples.get("duplicateSampleIds")
        and len({row["id"] for row in samples["samples"]}) == samples["requiredCount"]
        and all(row["status"] == "ready" and row["missingRequirements"] == [] for row in samples["samples"])
        and len(documents) > 0
        and all(row["status"] == "validated" and row["missingRequirements"] == [] for row in documents)
        and packet["trustRationaleContract"]["status"] == "validated"
        and packet["baselineThresholdContract"]["status"] == "validated"
        and type(search["requiredCount"]) is int
        and 0 < search["requiredCount"] == len(search["dependencies"])
        and search["status"] == "represented"
        and all(
            row["status"] == "represented" and row["missingRequirements"] == []
            for row in search["dependencies"]
        ),
        "The reviewed packet must contain ready samples, validated documents and contracts, and represented dependencies.",
    )
    binding = {
        "status": packet["status"],
        "sourceResult": packet["sourceResult"],
        "requiredSampleCount": samples["requiredCount"],
        "readySampleCount": len(samples["samples"]),
        "evidenceDocumentCount": len(documents),
        "validatedEvidenceDocumentCount": len(documents),
        "trustRationaleContractStatus": packet["trustRationaleContract"]["status"],
        "baselineThresholdContractStatus": packet["baselineThresholdContract"]["status"],
        "requiredSearchDependencyCount": search["requiredCount"],
        "representedSearchDependencyCount": len(search["dependencies"]),
        "searchDependencyReviewStatus": search["status"],
        "validForOperatorReview": True,
        "blockers": [],
        "samples": _review_rows(samples["samples"], "id"),
        "evidenceDocuments": _review_rows(documents, "name", "gate", "path"),
        "searchDependencies": _review_rows(search["dependencies"], "provider"),
    }

    attached = packet["operatorSignoff"]
    for review in (signoff["packetReview"], attached["packetReview"]):
        _require(
            _path_matches(review["path"], packet_path)
            and _path_matches(review["sourceSummary"], summary_path)
            and _timestamp(review["generatedAtUtc"]) == packet_time
            and all(type(review.get(key)) is type(value) and review[key] == value for key, value in binding.items()),
            "The sign-off reviews must bind to this packet's path, timestamp, and review fields.",
        )

    _require(
        attached["status"] == "signed"
        and attached["requiredBeforeDk1Exit"] is True
        and attached["validForDk1Exit"] is True
        and attached["packetBindingStatus"] == "valid"
        and attached["packetBindingMissingRequirements"] == []
        and attached["missingOwners"] == []
        and {owner.casefold() for owner in attached["signedOwners"]} == REQUIRED_OWNERS
        and {owner.casefold() for owner in attached["requiredOwners"]} == REQUIRED_OWNERS
        and _path_matches(attached["sourcePath"], signoff_path),
        "The packet must record complete, bound sign-off from the same run directory.",
    )
    raw_decisions = signoff.get("approvals", signoff.get("signoffs", signoff.get("owners", [])))
    _require(
        _required_decisions(raw_decisions, packet_time) == _required_decisions(attached["approvals"], packet_time),
        "The packet's recorded owner decisions do not match the same-run sign-off file.",
    )


def latest_dk1_signoff(root: Path) -> dict[str, Any]:
    """Return paths and a gap reason for the latest available run, without falling back."""
    root = root.resolve()
    automation = root / RUN_ROOT
    paths = [RUN_ROOT]
    try:
        runs = (path for path in automation.iterdir() if _is_run_directory(path)) if automation.is_dir() else ()
        latest = max(runs, default=None)
        if latest is None:
            return {"paths": paths, "validation_error": "No dated DK1 validation run was found."}
        paths = [
            (latest / filename).relative_to(root).as_posix()
            for filename in ("wave1-validation-summary.json", "dk1-pilot-parity-packet.json", "dk1-operator-signoff.json")
        ]
        _validate_run(root, paths)
    except ValueError as error:
        return {"paths": paths, "validation_error": str(error)}
    except (KeyError, TypeError, AttributeError, OSError, RuntimeError):
        return {"paths": paths, "validation_error": "The latest dated DK1 run contains incomplete or unreadable evidence."}
    return {"paths": paths}
