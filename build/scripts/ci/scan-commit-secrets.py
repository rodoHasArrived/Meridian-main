#!/usr/bin/env python3
"""Scan the exact merge-group or tag commit without relying on a push commits payload.

Every commit reachable from the scanned commit is scanned, in three passes:

* ``--diff-merges=remerge``: every ordinary commit's own patch, plus, for two-parent merges, the
  difference between Git's automatic re-merge of the parents and the recorded merge (the
  conflict resolution and any other hand edit made in the merge);
* ``--min-parents=3 -m``: octopus merges, for which ``remerge`` shows nothing, against every
  parent;
* ``--min-parents=2 --diff-merges=first-parent --no-renames``: every merge against its first
  parent, without rename detection. A clean merge can carry content that was only ever scanned
  under a path ``.gitleaks.toml`` allowlists to a path it does not (one branch renames the file,
  the other edits it). The first two passes show nothing for such a merge; this pass shows the
  file at its new path in full, as ``-m`` did. ``--no-renames`` keeps a rename from hiding the
  content and keeps Git's rename-limit warnings off stderr.

``-m`` on every merge (diffing against every parent) re-scans each branch's whole delta against
the other parent and did not finish within the job's timeout on Meridian's history
(cicd-optimization-005).
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import subprocess

# Each pass is (name, gitleaks --log-opts without the commit). Every pass is required evidence.
PASSES = (
    ('commits-and-two-parent-merge-resolutions', '--full-history --diff-merges=remerge'),
    ('octopus-merges-against-every-parent', '--full-history --min-parents=3 -m'),
    ('merges-against-first-parent-without-renames',
     '--full-history --min-parents=2 --diff-merges=first-parent --no-renames'),
)


def _scan_pass(binary: str, commit: str, log_opts: str, report: Path) -> int:
    report.unlink(missing_ok=True)
    result = subprocess.run([binary, 'git', '--redact', '--config', '.gitleaks.toml',
                             '--exit-code=2', '--report-format=sarif', f'--report-path={report}',
                             f'--log-opts={log_opts} {commit}', '.'], check=False)
    return result.returncode


def _load_evidence(report: Path) -> dict:
    evidence = json.loads(report.read_text(encoding='utf-8'))
    if evidence.get('version') != '2.1.0' or not evidence.get('runs'):
        raise ValueError('Gitleaks did not emit a SARIF scan result.')
    if any(run.get('results') for run in evidence['runs']):
        raise ValueError('Gitleaks reported findings despite a successful exit code.')
    return evidence


def scan(binary: str, commit: str, report: Path) -> int:
    if not re.fullmatch(r'[0-9a-f]{40}', commit):
        raise ValueError('A full coordinator commit SHA is required.')
    head = subprocess.check_output(['git', 'rev-parse', 'HEAD'], text=True).strip()
    if head != commit:
        raise ValueError('Secret scan checkout does not match the requested commit.')
    if subprocess.check_output(['git', 'rev-parse', '--is-shallow-repository'], text=True).strip() != 'false':
        raise ValueError('Complete secret scanning requires fetch-depth: 0; shallow history is insufficient.')
    report.parent.mkdir(parents=True, exist_ok=True)
    report.unlink(missing_ok=True)
    # This also scans tag pushes whose webhook contains an empty commits array. Gitleaks exits 1
    # when git writes to stderr (for example a Git too old for --diff-merges=remerge), so an
    # unsupported option fails the scan instead of producing a partial pass.
    # Every pass always runs, so a failing night's evidence lists every pass's findings.
    runs, failure, schema = [], 0, None
    for name, log_opts in PASSES:
        part = report.with_name(f'{report.stem}.{name}{report.suffix}')
        code = _scan_pass(binary, commit, log_opts, part)
        if code:
            failure = failure or code
            evidence = json.loads(part.read_text(encoding='utf-8')) if part.exists() else {'runs': []}
        else:
            evidence = _load_evidence(part)
        schema = schema or evidence.get('$schema')
        for run in evidence.get('runs', []):
            run.setdefault('properties', {})['meridianScanPass'] = name
            run['properties']['meridianLogOpts'] = f'{log_opts} {commit}'
            run['properties']['meridianExitCode'] = code
        runs.extend(evidence.get('runs', []))
        part.unlink(missing_ok=True)
    if runs:
        report.write_text(json.dumps({'version': '2.1.0', '$schema': schema, 'runs': runs}, indent=1),
                          encoding='utf-8')
    if failure:
        return failure
    if summary := os.environ.get('GITHUB_STEP_SUMMARY'):
        with open(summary, 'a', encoding='utf-8') as output:
            output.write(f'### Secret Scan\n\nScanned commit `{commit}` and its complete reachable history, '
                         'including merge resolutions, octopus merges and merges against their first parent. No findings.\n')
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--binary', required=True)
    parser.add_argument('--report', type=Path, default=Path('artifacts/security/commit-secrets.sarif'))
    args = parser.parse_args()
    return scan(args.binary, os.environ['GITHUB_SHA'], args.report)


if __name__ == '__main__':
    raise SystemExit(main())
