#!/usr/bin/env python3
"""Compare synthetic Meridian text-journal balances with an operator-provided Ledger CLI."""

import argparse
import os
import re
import subprocess
import sys
import tempfile
from decimal import Decimal
from pathlib import Path


JOURNAL = """\
2026/01/01 Opening
    Assets:Cash       $100.00
    Equity:Capital    $-100.00

2026/01/02 Interest
    Assets:Cash       $10.00
    Income:Interest   $-10.00

2026/01/03 Correction
    Assets:Cash       $-3.00
    Income:Interest   $3.00
"""

EXPECTED = {
    "Assets:Cash": Decimal("107.00"),
    "Equity:Capital": Decimal("-100.00"),
    "Income:Interest": Decimal("-7.00"),
}
ROW = re.compile(r"^\s*(0|\$-?\d+\.\d{2})\s{2,}(.+?)\s*$")


def parse_meridian(text):
    lines = text.splitlines()
    separators = [index for index, line in enumerate(lines) if line == "--------------------"]
    if len(separators) != 1:
        raise ValueError("Meridian balance report has no unique separator")
    separator = separators[0]
    rows = []
    for line in reversed(lines[:separator]):
        match = ROW.fullmatch(line)
        if match:
            rows.append(match.groups())
        elif rows:
            break
    balances = {}
    for amount, account in reversed(rows):
        if account in balances:
            raise ValueError(f"duplicate Meridian account: {account}")
        balances[account] = Decimal(amount.removeprefix("$"))
    if set(balances) != set(EXPECTED):
        raise ValueError("Meridian returned an incomplete or unexpected account set")
    if separator + 1 >= len(lines) or lines[separator + 1].strip() != "0":
        raise ValueError("Meridian balance report has an unexpected total")
    if sum(balances.values()) != 0:
        raise ValueError("Meridian account balances do not sum to zero")
    return balances


def parse_reference(text):
    balances = {}
    for line in text.splitlines():
        parts = line.split("\t")
        if len(parts) != 2 or parts[0] in balances:
            raise ValueError("malformed or duplicate Ledger balance row")
        if not re.fullmatch(r"-?\d+(?:\.\d{1,2})?", parts[1]):
            raise ValueError("Ledger returned an unsupported amount")
        balances[parts[0]] = Decimal(parts[1])
    if set(balances) != set(EXPECTED):
        raise ValueError("Ledger returned an incomplete or unexpected account set")
    if sum(balances.values()) != 0:
        raise ValueError("Ledger account balances do not sum to zero")
    return balances


def run(command, cwd, environment):
    result = subprocess.run(
        command, cwd=cwd, env=environment, capture_output=True, text=True,
        timeout=30, check=False,
    )
    if result.returncode:
        raise RuntimeError(f"{command[0]} exited {result.returncode}: {result.stderr.strip()}")
    return result.stdout


def verify(dotnet, meridian, ledger):
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as directory:
        root = Path(directory)
        original = root / "synthetic.ledger"
        changed = root / "synthetic-incorrect-correction.ledger"
        original.write_text(JOURNAL, encoding="utf-8")
        changed.write_text(JOURNAL.replace("$-3.00", "$-3.01").replace("$3.00", "$3.01"), encoding="utf-8")
        inherited = ("SystemRoot", "WINDIR")
        environment = {key: os.environ[key] for key in inherited if key in os.environ}
        environment.update(HOME=directory, XDG_CONFIG_HOME=directory, LC_ALL="C", PATH=os.defpath)
        version = run([ledger, "--version"], root, environment).splitlines()
        if not version or not version[0].startswith("Ledger "):
            raise ValueError("the reference executable did not identify itself as Ledger")
        def reference_balances(path):
            return parse_reference(run(
                [ledger, "-f", str(path), "--flat", "--no-total", "--empty",
                 "--format", "%(account)\\t%(quantity(display_total))\\n", "balance"],
                root, environment,
            ))

        def meridian_balances(path):
            return parse_meridian(run(
                [dotnet, meridian, "ledger", "-f", str(path), "balance"],
                root, environment,
            ))

        reference = reference_balances(original)
        reference_incorrect = reference_balances(changed)
        actual = meridian_balances(original)
        incorrect = meridian_balances(changed)
        if reference != EXPECTED or actual != EXPECTED:
            raise ValueError(f"synthetic balance mismatch: expected={EXPECTED}, Ledger={reference}, Meridian={actual}")
        expected_incorrect = EXPECTED | {"Assets:Cash": Decimal("106.99"), "Income:Interest": Decimal("-6.99")}
        if reference_incorrect != expected_incorrect or incorrect != expected_incorrect or incorrect == reference:
            raise ValueError("the deliberately changed balanced correction was not detected")
        return version[0]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", required=True, help="Path to dotnet executable")
    parser.add_argument("--meridian-dll", required=True, help="Path to the built Meridian.dll")
    parser.add_argument("--ledger", required=True, help="Path to a separately installed Ledger CLI")
    args = parser.parse_args()
    try:
        version = verify(str(Path(args.dotnet).resolve()), str(Path(args.meridian_dll).resolve()), str(Path(args.ledger).resolve()))
    except (OSError, RuntimeError, ValueError, subprocess.TimeoutExpired) as error:
        print(f"synthetic ledger comparison failed: {error}", file=sys.stderr)
        return 1
    print(f"synthetic USD comparison passed; altered correction detected; reference: {version}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
