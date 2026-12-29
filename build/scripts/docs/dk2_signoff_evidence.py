"""Read the DK2 reconciliation control and its owner decisions for governance reporting."""

from __future__ import annotations

import hashlib
import re
from datetime import timezone
from decimal import Decimal
from pathlib import Path
from typing import Any

from dated_run_evidence import evidence_timestamp, latest_dated_run, read_evidence

RUN_ROOT = "artifacts/dk2-reconciliation"
OWNER_ROLES = {"trading", "governance/fund ops"}
SNAPSHOT_FINGERPRINT = re.compile(r"sha256:[0-9a-f]{64}")
TICKS_PER_HOUR = 36_000_000_000


def _within_variance(observed: Any, maximum: Any) -> bool:
    return (
        type(observed) in (int, Decimal) and type(maximum) in (int, Decimal)
        and Decimal(observed).is_finite() and Decimal(maximum).is_finite()
        and 0 <= observed <= maximum
    )


def _validate_run(run: Path) -> None:
    audit, audit_bytes = read_evidence(run / "reconciliation-evidence.json")
    signoff, _ = read_evidence(run / "dk2-operator-signoff.json")

    strategy_run = audit["strategyRunId"]
    reconciliation_run = audit["reconciliationRunId"]
    fingerprint = audit["reconciliationSnapshotFingerprint"]
    evaluated_at = evidence_timestamp(audit["asOf"])
    created_at = evidence_timestamp(audit["reconciliationRunCreatedAt"])
    if not (
        type(audit["evidenceVersion"]) is int and audit["evidenceVersion"] == 1
        and strategy_run.strip() and reconciliation_run.strip()
        and SNAPSHOT_FINGERPRINT.fullmatch(fingerprint)
        and created_at <= evaluated_at
        and evaluated_at[0].astimezone(timezone.utc).date().isoformat() == run.name
    ):
        raise ValueError("The reconciliation audit must identify an authoritative snapshot in the selected run.")

    open_breaks = audit["openBreakCount"]
    policy = audit["policy"]
    maximum_open = policy["maxOpenBreakCount"]
    maximum_critical = policy["maxCriticalOpenBreakCount"]
    age_ticks = audit["maxObservedBreakAgeTicks"]
    maximum_age_hours = policy["maxBreakAgeHours"]
    if not (
        audit["status"] == "Ready"
        and audit["snapshotWasAuthoritative"] is True
        and audit["waiverRequested"] is False
        and audit["secondaryApprovalRequired"] is False
        and audit["hasInvalidChronology"] is False
        and audit["breachReasons"] == []
        and type(audit["criticalOpenBreakCount"]) is int and audit["criticalOpenBreakCount"] == 0
        and type(open_breaks) is int and type(maximum_open) is int
        and 0 <= open_breaks <= maximum_open
        and type(maximum_critical) is int and maximum_critical >= 0
        and type(age_ticks) is int and type(maximum_age_hours) is int
        and 0 <= age_ticks <= maximum_age_hours * TICKS_PER_HOUR
        and _within_variance(audit["maxObservedAbsoluteVariance"], policy["maxAbsoluteVariance"])
    ):
        raise ValueError(
            "The reconciliation evaluation must be ready within the retained policy limits, "
            "without a waiver, breach, or open critical break."
        )

    if not (
        signoff["contractName"] == "dk2-reconciliation-signoff"
        and type(signoff["schemaVersion"]) is int and signoff["schemaVersion"] == 1
        and signoff["dateStamp"] == run.name
        and signoff["strategyRunId"] == strategy_run
        and signoff["reconciliationRunId"] == reconciliation_run
        and signoff["reconciliationSnapshotFingerprint"] == fingerprint
        and signoff["evidenceSha256"] == hashlib.sha256(audit_bytes).hexdigest()
    ):
        raise ValueError("The DK2 approval record must identify and hash the exact same-run reconciliation audit.")

    approved_roles = set()
    for approval in signoff["approvals"]:
        role = approval["owner"].casefold()
        if not (
            role in OWNER_ROLES and role not in approved_roles
            and approval["decision"].casefold() == "approved"
            and approval["approvedBy"].strip() and approval["approvalEvidence"].strip()
            and evidence_timestamp(approval["approvedAtUtc"]) >= evaluated_at
        ):
            raise ValueError("Each DK2 owner must have one affirmative decision recorded after this evaluation.")
        approved_roles.add(role)
    if approved_roles != OWNER_ROLES:
        raise ValueError("Both Trading and Governance/Fund Ops owner decisions are required.")


def latest_dk2_signoff(root: Path) -> dict[str, Any]:
    root = root.resolve()
    paths = [RUN_ROOT]
    try:
        run = latest_dated_run(root / RUN_ROOT)
        if run is None:
            return {"paths": paths, "validation_error": "No dated DK2 reconciliation evidence was found."}
        paths = [
            (run / filename).relative_to(root).as_posix()
            for filename in ("reconciliation-evidence.json", "dk2-operator-signoff.json")
        ]
        _validate_run(run)
    except ValueError as error:
        return {"paths": paths, "validation_error": str(error)}
    except (KeyError, TypeError, AttributeError, OSError, RuntimeError, ArithmeticError):
        return {"paths": paths, "validation_error": "The latest dated DK2 run contains incomplete or unreadable evidence."}
    return {"paths": paths}
