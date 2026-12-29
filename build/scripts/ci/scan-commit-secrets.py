#!/usr/bin/env python3
"""Scan exact commits for secrets without relying on a webhook's or the API's commit list.

Pull requests and pushes to main pass ``--base`` and ``--head``. Every ordinary commit reachable
from head and not from base is scanned (``RANGE_LOG_OPTS``), in one pass. The gitleaks action
derived its range from one 30-commit API page and followed first parents only, so it passed
pull requests whose merged-in or later commits it never read (cicd-optimization-020). Hand edits
made inside merge commits are left to the complete scan below, as they were with the action.

Without a range (merge groups, tags, release evidence and the nightly), every commit reachable from the scanned commit is scanned, in three passes:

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

The third pass shows every line a merge brings in, so each "merge main into a branch" re-shows
lines that ``.gitleaksignore`` already clears under the commit that wrote them, under a new
merge fingerprint. A third-pass finding whose path, rule and exact line text equal those of a
fingerprint in ``.gitleaksignore`` is the same finding: Gitleaks decides on the line and the path
alone, so it is set aside, kept in the SARIF run's ``meridianReshownClearedFindings`` with the
fingerprint that clears it, and listed in the step summary. Every other finding still fails the
scan (cicd-optimization-030).
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

# Each pass is (name, gitleaks --log-opts without the commit). Every pass is required evidence.
PASSES = (
    ('commits-and-two-parent-merge-resolutions', '--full-history --diff-merges=remerge'),
    ('octopus-merges-against-every-parent', '--full-history --min-parents=3 -m'),
    ('merges-against-first-parent-without-renames',
     '--full-history --min-parents=2 --diff-merges=first-parent --no-renames'),
)

# --no-renames shows a renamed file in full at its new path, so content cannot leave an allowlisted
# path unseen, and keeps Git's rename-limit warnings off stderr. --text shows files that a NUL byte or
# a .gitattributes `-diff` entry would reduce to "Binary files differ", which gitleaks cannot read.
RANGE_PASS = 'ordinary-commits-in-range'
RANGE_LOG_OPTS = '--full-history --no-merges --no-renames --text'

# The pass whose findings may re-show a line .gitleaksignore already clears (see the module docstring).
RESHOWING_PASS = 'merges-against-first-parent-without-renames'
IGNORE_FILE = Path('.gitleaksignore')
FINGERPRINT = re.compile(r'(?P<commit>[0-9a-f]{40}):(?P<path>.+):(?P<rule>[^:]+):(?P<line>[1-9][0-9]*)')


def _git_environment() -> dict[str, str]:
    """Stop git's automatic maintenance, whose stderr output gitleaks reports as a failed scan.

    A blobless checkout downloads file contents while gitleaks reads the log, and each download can
    trigger maintenance.
    """
    environment = dict(os.environ)
    count = int(environment.get('GIT_CONFIG_COUNT') or 0)
    for offset, (key, value) in enumerate((('gc.auto', '0'), ('maintenance.auto', 'false'))):
        environment[f'GIT_CONFIG_KEY_{count + offset}'] = key
        environment[f'GIT_CONFIG_VALUE_{count + offset}'] = value
    environment['GIT_CONFIG_COUNT'] = str(count + 2)
    return environment


def _scan_pass(binary: str, revisions: str, log_opts: str, report: Path) -> int:
    report.unlink(missing_ok=True)
    result = subprocess.run([binary, 'git', '--redact', '--config', '.gitleaks.toml',
                             '--exit-code=2', '--report-format=sarif', f'--report-path={report}',
                             f'--log-opts={log_opts} {revisions}', '.'],
                            check=False, env=_git_environment())
    return result.returncode


def _load_evidence(report: Path) -> dict:
    evidence = json.loads(report.read_text(encoding='utf-8'))
    if evidence.get('version') != '2.1.0' or not evidence.get('runs'):
        raise ValueError('Gitleaks did not emit a SARIF scan result.')
    if any(run.get('results') for run in evidence['runs']):
        raise ValueError('Gitleaks reported findings despite a successful exit code.')
    return evidence


def _cleared_fingerprints(ignore_file: Path) -> dict[tuple[str, str], list[tuple[str, int]]]:
    """Map (path, rule) to the (commit, line) of every commit-bound fingerprint in .gitleaksignore."""
    cleared: dict[tuple[str, str], list[tuple[str, int]]] = {}
    if not ignore_file.exists():
        return cleared
    for entry in ignore_file.read_text(encoding='utf-8').splitlines():
        if match := FINGERPRINT.fullmatch(entry.strip()):
            cleared.setdefault((match['path'], match['rule']), []).append((match['commit'], int(match['line'])))
    return cleared


def _line_at(commit: str, path: str, line: int, cache: dict[tuple[str, str], list[bytes] | None]) -> bytes | None:
    """Return one line of a file as recorded in a commit, or None when git cannot show it."""
    if (commit, path) not in cache:
        shown = subprocess.run(['git', 'cat-file', 'blob', f'{commit}:{path}'], check=False,
                               capture_output=True, env=_git_environment())
        cache[commit, path] = shown.stdout.splitlines() if shown.returncode == 0 else None
    lines = cache[commit, path]
    return lines[line - 1] if lines is not None and 0 < line <= len(lines) else None


def _set_aside_reshown_cleared(run: dict, ignore_file: Path = IGNORE_FILE) -> list[dict]:
    """Move findings that re-show a cleared line out of a third-pass run's results; return them.

    A finding is set aside only when a .gitleaksignore fingerprint names the same path and rule and
    its commit holds byte-identical text at its line. A finding git cannot show stays a finding.
    """
    cleared = _cleared_fingerprints(ignore_file)
    cache: dict[tuple[str, str], list[bytes] | None] = {}
    kept, reshown = [], []
    for result in run.get('results') or []:
        place = result['locations'][0]['physicalLocation']
        commit = result.get('partialFingerprints', {}).get('commitSha', '')
        path, rule, line = place['artifactLocation']['uri'], result['ruleId'], int(place['region']['startLine'])
        text = _line_at(commit, path, line, cache) if re.fullmatch(r'[0-9a-f]{40}', commit) else None
        cleared_by = next((f'{other}:{path}:{rule}:{other_line}'
                           for other, other_line in cleared.get((path, rule), [])
                           if text and other != commit and _line_at(other, path, other_line, cache) == text), None)
        if cleared_by:
            reshown.append({'fingerprint': f'{commit}:{path}:{rule}:{line}', 'clearedBy': cleared_by})
        else:
            kept.append(result)
    run['results'] = kept
    return reshown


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
    runs, failure, schema, reshown = [], 0, None, []
    for name, log_opts in PASSES:
        part = report.with_name(f'{report.stem}.{name}{report.suffix}')
        code = _scan_pass(binary, commit, log_opts, part)
        if code == 2 and name == RESHOWING_PASS and part.exists():
            evidence = json.loads(part.read_text(encoding='utf-8'))
            for run in evidence.get('runs', []):
                run.setdefault('properties', {})['meridianReshownClearedFindings'] = found = _set_aside_reshown_cleared(run)
                reshown.extend(found)
            # Exit code 2 means findings only; with none left, the pass found nothing new.
            if evidence.get('runs') and not any(run['results'] for run in evidence['runs']):
                code = 0
            part.write_text(json.dumps(evidence, indent=1), encoding='utf-8')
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
    # The path is untrusted: keep each on one line so it cannot start a workflow command.
    listed = [f"- `{json.dumps(item['fingerprint'])[1:-1].replace('`', chr(39))}` re-shows "
              f"`{json.dumps(item['clearedBy'])[1:-1].replace('`', chr(39))}`\n" for item in reshown]
    for line in listed:
        print(f'Merge re-shows a cleared line: {line[2:].strip()}')
    summary = os.environ.get('GITHUB_STEP_SUMMARY')
    if summary and listed:
        with open(summary, 'a', encoding='utf-8') as output:
            output.write(f'### Secret Scan\n\n{len(listed)} merge finding(s) re-show a line `.gitleaksignore` '
                         'already clears at the same path and rule; they do not fail the scan:\n\n')
            output.writelines(listed)
            output.write('\n')
    if failure:
        return failure
    if summary:
        with open(summary, 'a', encoding='utf-8') as output:
            output.write(f'### Secret Scan\n\nScanned commit `{commit}` and its complete reachable history, '
                         'including merge resolutions, octopus merges and merges against their first parent. No new findings.\n')
    return 0


# Gitleaks ignores the exit code of the git it starts, so a log that dies partway passes as a clean
# scan. This stands in front of git on PATH and records how each `git log` ended.
GIT_RECORDER = """#!/bin/sh
"$MERIDIAN_REAL_GIT" "$@"
code=$?
case " $* " in *" log "*) echo "$code" >> "$MERIDIAN_GIT_LOG_EXITS" ;; esac
exit "$code"
"""


def _run_complete_range_scan(binary: str, revisions: str, report: Path) -> tuple[int, str | None]:
    """Return the gitleaks exit code and, if it did not read the whole range, the reason."""
    # Commits that add or change a file. Gitleaks counts exactly these; it has nothing to read in
    # an empty or delete-only commit. NUL cannot occur in a printed path.
    expected = subprocess.check_output(
        ['git', 'log', '--format=%x00', '--name-only', '--diff-filter=d', *RANGE_LOG_OPTS.split(), revisions],
        env=_git_environment()).count(b'\0')
    real_git = shutil.which('git')
    if real_git is None:
        raise FileNotFoundError('git is required.')
    report.unlink(missing_ok=True)
    with tempfile.TemporaryDirectory() as directory:
        recorder, exits = Path(directory, 'git'), Path(directory, 'log-exits')
        recorder.write_text(GIT_RECORDER, encoding='utf-8')
        recorder.chmod(0o755)
        environment = _git_environment() | {
            'PATH': f"{directory}{os.pathsep}{os.environ.get('PATH', '')}",
            'MERIDIAN_REAL_GIT': real_git, 'MERIDIAN_GIT_LOG_EXITS': str(exits)}
        result = subprocess.run(
            [binary, 'git', '--redact', '--no-color', '--config', '.gitleaks.toml', '--exit-code=2',
             '--report-format=sarif', f'--report-path={report}', f'--log-opts={RANGE_LOG_OPTS} {revisions}', '.'],
            check=False, env=environment, stderr=subprocess.PIPE, text=True, errors='replace')
        codes = exits.read_text(encoding='utf-8').split() if exits.exists() else []
    print(result.stderr, end='', file=sys.stderr)
    if not codes or any(code != '0' for code in codes):
        return result.returncode, f'git log did not finish (exit codes: {codes or "none recorded"})'
    counts = re.findall(r'\b(\d+) commits scanned', result.stderr)
    if counts != [str(expected)]:
        return result.returncode, f'gitleaks read {counts or "an unknown number of"} commits, not {expected}'
    return result.returncode, None


def _describe_findings(report: Path) -> list[str]:
    """Name each redacted finding by its .gitleaksignore fingerprint (commit:file:rule:line)."""
    if not report.exists():
        return []
    described = []
    for run in json.loads(report.read_text(encoding='utf-8')).get('runs') or []:
        for result in run.get('results') or []:
            place = result['locations'][0]['physicalLocation']
            fingerprint = ':'.join((result.get('partialFingerprints', {}).get('commitSha', ''),
                                    place['artifactLocation']['uri'], result['ruleId'],
                                    str(place['region']['startLine'])))
            # The path is untrusted: keep it on one line so it cannot start a workflow command.
            described.append(json.dumps(fingerprint)[1:-1].replace('`', "'"))
    return described


def scan_range(binary: str, base: str, head: str, report: Path) -> int:
    for name, revision in (('base', base), ('head', head)):
        if not re.fullmatch(r'[0-9a-f]{40}', revision) or set(revision) == {'0'}:
            raise ValueError(f'A full {name} commit SHA is required, not {revision!r}.')
    if subprocess.check_output(['git', 'rev-parse', '--is-shallow-repository'], text=True).strip() != 'false':
        raise ValueError('Range secret scanning requires fetch-depth: 0; shallow history is insufficient.')
    if subprocess.run(['git', 'merge-base', '--is-ancestor', head, 'HEAD'], check=False).returncode:
        raise ValueError('The scanned head is not part of the checked-out commit.')
    revisions = f'{base}..{head}'
    # Fails when base is missing, so an unknown base never becomes an empty range.
    count = int(subprocess.check_output(['git', 'rev-list', '--count', '--full-history', '--no-merges', revisions],
                                        text=True).strip())
    report.parent.mkdir(parents=True, exist_ok=True)
    code, incomplete = _run_complete_range_scan(binary, revisions, report)
    if incomplete:
        print(f'Incomplete secret scan: {incomplete}', file=sys.stderr)
        code = code or 1
    summary = os.environ.get('GITHUB_STEP_SUMMARY')
    if code:
        findings = _describe_findings(report)
        for finding in findings:
            print(f'Secret finding: {finding}')
        if summary:
            with open(summary, 'a', encoding='utf-8') as output:
                output.write(f'### Secret Scan\n\nThe scan of `{revisions}` failed (exit code {code}).\n\n')
                if incomplete:
                    output.write(f'Incomplete: {incomplete}.\n\n')
                output.writelines(f'- `{finding}`\n' for finding in findings)
        return code
    evidence = _load_evidence(report)
    for run in evidence['runs']:
        run.setdefault('properties', {}).update(
            meridianScanPass=RANGE_PASS, meridianLogOpts=f'{RANGE_LOG_OPTS} {revisions}',
            meridianExitCode=code, meridianCommitCount=count)
    report.write_text(json.dumps(evidence, indent=1), encoding='utf-8')
    if summary:
        with open(summary, 'a', encoding='utf-8') as output:
            output.write(f'### Secret Scan\n\nScanned all {count} non-merge commits in `{revisions}`. No findings.\n')
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--binary', required=True)
    parser.add_argument('--report', type=Path, default=Path('artifacts/security/commit-secrets.sarif'))
    parser.add_argument('--base', help='scan only commits not reachable from this commit; needs --head')
    parser.add_argument('--head', help='last commit of the scanned range; needs --base')
    args = parser.parse_args()
    # An empty value is a missing event field, not a request for the complete scan.
    if (args.base is None) != (args.head is None):
        parser.error('--base and --head must be given together')
    if args.base is not None:
        return scan_range(args.binary, args.base, args.head, args.report)
    return scan(args.binary, os.environ['GITHUB_SHA'], args.report)


if __name__ == '__main__':
    raise SystemExit(main())
