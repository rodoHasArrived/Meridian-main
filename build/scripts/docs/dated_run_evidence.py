"""Read retained evidence from the latest dated run without falling back."""

from __future__ import annotations

import json
import re
from datetime import date, datetime
from decimal import Decimal
from pathlib import Path
from typing import Any

TIMESTAMP = re.compile(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.(\d{1,7}))?(?:Z|[+-]\d\d:\d\d)")


def evidence_timestamp(value: str) -> tuple[datetime, str]:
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


def read_evidence(path: Path) -> tuple[dict[str, Any], bytes]:
    if path.resolve() != path:
        raise ValueError("Evidence files must reside in their dated run directory.")
    try:
        raw = path.read_bytes()
        payload = json.loads(raw.decode("utf-8-sig"), parse_float=Decimal)
    except OSError:
        raise ValueError(f"Cannot read {path.name} for the latest dated run.") from None
    except (UnicodeError, json.JSONDecodeError, ArithmeticError):
        raise ValueError(f"{path.name} is not valid JSON.") from None
    if not isinstance(payload, dict):
        raise ValueError(f"{path.name} must contain a JSON object.")
    return payload, raw


def latest_dated_run(automation: Path) -> Path | None:
    if not automation.is_dir():
        return None
    return max((path for path in automation.iterdir() if _is_run_directory(path)), default=None)
