import importlib.util
import io
import json
import os
from pathlib import Path
import tempfile
import shutil
import subprocess
import sys
import types
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('scan_commit_secrets', ROOT / 'build/scripts/ci/scan-commit-secrets.py')
SCANNER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(SCANNER)


def applies(condition, github, release_evidence=False):
    """Evaluate the small subset of GitHub expressions used by the secret-scan steps."""
    source = condition.replace('${{', '').replace('}}', '').replace('&&', ' and ').replace('||', ' or ')
    source = source.replace('!=', '<>').replace('!', ' not ').replace('<>', '!=')
    source = source.replace('inputs.release-evidence', 'release_evidence')
    return eval(source.strip(), {'__builtins__': {}}, {  # noqa: S307 - reviewed workflow text only
        'github': types.SimpleNamespace(**github), 'release_evidence': release_evidence,
        'startsWith': lambda value, prefix: value.startswith(prefix), 'always': lambda: True})


class CommitSecretScanTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(self.temp.cleanup)
        self.report = Path(self.temp.name) / 'result.sarif'
        self.sha = 'a' * 40

    def git_output(self, command, **kwargs):
        return self.sha if command[-1] == 'HEAD' else 'false'

    def test_shallow_checkout_cannot_claim_complete_scan_coverage(self):
        with patch.object(SCANNER.subprocess, 'check_output', side_effect=[self.sha, 'true']), patch.object(SCANNER.subprocess, 'run') as run:
            with self.assertRaisesRegex(ValueError, 'shallow'): SCANNER.scan('gitleaks', self.sha, self.report)
            run.assert_not_called()

    def sarif(self, results=()):
        return json.dumps({'version': '2.1.0', 'runs': [{'tool': {'driver': {'name': 'gitleaks'}}, 'results': list(results)}]})

    def test_scans_exact_history_and_merge_changes_without_a_push_payload(self):
        seen = []

        def execute(command, **kwargs):
            self.assertIn('--redact', command)
            seen.append(next(arg for arg in command if arg.startswith('--log-opts=')))
            Path(next(arg for arg in command if arg.startswith('--report-path=')).split('=', 1)[1]).write_text(self.sarif())
            return types.SimpleNamespace(returncode=0)
        with patch.object(SCANNER.subprocess, 'check_output', side_effect=self.git_output), patch.object(SCANNER.subprocess, 'run', side_effect=execute):
            self.assertEqual(SCANNER.scan('gitleaks', self.sha, self.report), 0)
        self.assertEqual(seen, [f'--log-opts=--full-history --diff-merges=remerge {self.sha}',
                                f'--log-opts=--full-history --min-parents=3 -m {self.sha}',
                                f'--log-opts=--full-history --min-parents=2 --diff-merges=first-parent --no-renames {self.sha}'])
        evidence = json.loads(self.report.read_text())
        self.assertEqual(evidence['version'], '2.1.0')
        self.assertEqual([run['properties']['meridianScanPass'] for run in evidence['runs']],
                         [name for name, _ in SCANNER.PASSES])
        self.assertEqual(list(Path(self.temp.name).iterdir()), [self.report], 'per-pass reports are folded into one file')

    def test_a_failing_pass_still_runs_every_pass_and_keeps_all_evidence(self):
        calls = []

        def execute(command, **kwargs):
            calls.append(command)
            first = '--diff-merges=remerge' in ' '.join(command)
            Path(next(arg for arg in command if arg.startswith('--report-path=')).split('=', 1)[1]).write_text(
                self.sarif([{'ruleId': 'x'}] if first else []))
            return types.SimpleNamespace(returncode=2 if first else 0)
        with patch.object(SCANNER.subprocess, 'check_output', side_effect=self.git_output), patch.object(SCANNER.subprocess, 'run', side_effect=execute):
            self.assertEqual(SCANNER.scan('gitleaks', self.sha, self.report), 2)
        self.assertEqual(len(calls), len(SCANNER.PASSES))
        runs = json.loads(self.report.read_text())['runs']
        self.assertEqual([(run['properties']['meridianExitCode'], run['results']) for run in runs],
                         [(2, [{'ruleId': 'x'}]), (0, []), (0, [])])
        self.assertEqual(list(Path(self.temp.name).iterdir()), [self.report])

    def test_any_later_pass_failing_fails_the_scan(self):
        # Scanner error, findings with a success code, or no fresh evidence in any one pass.
        for index in range(1, len(SCANNER.PASSES)):
            marker = SCANNER.PASSES[index][1]
            for outcome in ('error', 'findings', 'missing'):
                def execute(command, **kwargs):
                    path = Path(next(arg for arg in command if arg.startswith('--report-path=')).split('=', 1)[1])
                    if not any(arg == f'--log-opts={marker} {self.sha}' for arg in command):
                        path.write_text(self.sarif())
                        return types.SimpleNamespace(returncode=0)
                    if outcome == 'error':
                        return types.SimpleNamespace(returncode=1)
                    if outcome == 'findings':
                        path.write_text(self.sarif([{'ruleId': 'x'}]))
                    return types.SimpleNamespace(returncode=0)
                with self.subTest(index=index, outcome=outcome), patch.object(SCANNER.subprocess, 'check_output', side_effect=self.git_output), patch.object(SCANNER.subprocess, 'run', side_effect=execute):
                    if outcome == 'error':
                        self.assertEqual(SCANNER.scan('gitleaks', self.sha, self.report), 1)
                    else:
                        with self.assertRaises((ValueError, FileNotFoundError)): SCANNER.scan('gitleaks', self.sha, self.report)
                        self.assertFalse(self.report.exists(), 'no combined evidence without every pass')

    def test_rejects_mismatched_checkout_before_scanning(self):
        with patch.object(SCANNER.subprocess, 'check_output', return_value='b' * 40), patch.object(SCANNER.subprocess, 'run') as run:
            with self.assertRaisesRegex(ValueError, 'checkout'): SCANNER.scan('gitleaks', self.sha, self.report)
            run.assert_not_called()

    def test_propagates_leak_and_scanner_failures(self):
        for code in (1, 2):
            with patch.object(SCANNER.subprocess, 'check_output', side_effect=self.git_output), patch.object(SCANNER.subprocess, 'run', return_value=types.SimpleNamespace(returncode=code)):
                self.assertEqual(SCANNER.scan('gitleaks', self.sha, self.report), code)

    def test_old_report_cannot_hide_missing_fresh_evidence(self):
        self.report.write_text('{"version":"2.1.0","runs":[{}]}')
        with patch.object(SCANNER.subprocess, 'check_output', side_effect=self.git_output), patch.object(SCANNER.subprocess, 'run', return_value=types.SimpleNamespace(returncode=0)):
            with self.assertRaises(FileNotFoundError): SCANNER.scan('gitleaks', self.sha, self.report)

    def test_findings_cannot_pass_with_success_exit_code(self):
        def execute(command, **kwargs):
            Path(next(arg for arg in command if arg.startswith('--report-path=')).split('=', 1)[1]).write_text(self.sarif([{'ruleId': 'example'}]))
            return types.SimpleNamespace(returncode=0)
        with patch.object(SCANNER.subprocess, 'check_output', side_effect=self.git_output), patch.object(SCANNER.subprocess, 'run', side_effect=execute):
            with self.assertRaisesRegex(ValueError, 'findings'): SCANNER.scan('gitleaks', self.sha, self.report)

    def test_merge_groups_and_tags_use_the_commit_scanner(self):
        import yaml
        workflow = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        self.assertIn('merge_group', workflow['on'])
        steps = workflow['jobs']['secret-scan']['steps']
        scan = next(step for step in steps
                    if 'scan-commit-secrets.py' in step.get('run', '') and '--base' not in step['run'])
        self.assertIn("github.event_name == 'merge_group'", scan['if'])
        self.assertIn("startsWith(github.ref, 'refs/tags/')", scan['if'])
        install = next(step for step in steps if step.get('name') == 'Install verified gitleaks')
        self.assertIn('sha256sum -c -', install['run'])
        self.assertLess(steps.index(install), steps.index(scan))

    def test_full_history_events_get_the_longer_timeout_and_others_keep_ten_minutes(self):
        # cicd-optimization-005: the three-pass full-history scan took about 28 minutes locally, so
        # 10 minutes cancelled the nightly every night. Only the commit-scanner events get the longer bound.
        import yaml
        workflow = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        job = workflow['jobs']['secret-scan']
        scan = next(step for step in job['steps']
                    if 'scan-commit-secrets.py' in step.get('run', '') and '--base' not in step['run'])
        self.assertEqual(job['timeout-minutes'], '${{ (' + scan['if'] + ') && 60 || 10 }}')

    def test_nightly_scans_only_history_reachable_from_main(self):
        # ci-health-014: the action's schedule mode runs git log --all, so an unmerged branch
        # turned main's nightly red. The commit scanner limits history to the scanned commit.
        import yaml
        workflow = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        self.assertIn('schedule', workflow['on'])
        steps = workflow['jobs']['secret-scan']['steps']
        action = next(step for step in steps if step.get('uses', '').startswith('gitleaks/gitleaks-action@'))
        scan = next(step for step in steps
                    if 'scan-commit-secrets.py' in step.get('run', '') and '--base' not in step['run'])
        evidence = next(step for step in steps if step.get('uses', '').startswith('actions/upload-artifact@'))
        nightly = {'event_name': 'schedule', 'ref': 'refs/heads/main'}
        self.assertFalse(applies(action['if'], nightly))
        self.assertTrue(applies(scan['if'], nightly))
        self.assertTrue(applies(evidence['if'], nightly))
        source = (ROOT / 'build/scripts/ci/scan-commit-secrets.py').read_text(encoding='utf-8')
        self.assertNotIn('--all', source)
        self.assertEqual([opts for _, opts in SCANNER.PASSES],
                         ['--full-history --diff-merges=remerge', '--full-history --min-parents=3 -m',
                          '--full-history --min-parents=2 --diff-merges=first-parent --no-renames'])

    def test_every_event_gets_exactly_one_scanner_and_only_range_scans_filter_history(self):
        import yaml
        workflow = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        steps = workflow['jobs']['secret-scan']['steps']
        checkout = next(step for step in steps if step.get('uses', '').startswith('actions/checkout@'))
        install = next(step for step in steps if step.get('name') == 'Install verified gitleaks')
        evidence = next(step for step in steps if step.get('uses', '').startswith('actions/upload-artifact@'))
        scanners = {
            'action': next(step for step in steps if step.get('uses', '').startswith('gitleaks/gitleaks-action@')),
            'range': next(step for step in steps if '--base' in step.get('run', '')),
            'complete': next(step for step in steps
                             if 'scan-commit-secrets.py' in step.get('run', '') and '--base' not in step['run']),
        }
        self.assertFalse(any('continue-on-error' in step for step in steps))
        main, tag = 'refs/heads/main', 'refs/tags/v0.1.0'
        cases = [('pull_request', 'refs/pull/1/merge', False, 'range'), ('push', main, False, 'range'),
                 ('push', tag, False, 'complete'), ('push', tag, True, 'complete'),
                 ('merge_group', 'refs/heads/gh-readonly-queue/main/pr-1', False, 'complete'),
                 ('schedule', main, False, 'complete'), ('schedule', main, True, 'complete'),
                 ('workflow_dispatch', main, False, 'action'), ('workflow_dispatch', main, True, 'complete'),
                 ('workflow_dispatch', tag, False, 'complete')]
        for event, ref, release, expected in cases:
            github = {'event_name': event, 'ref': ref}
            with self.subTest(event=event, ref=ref, release=release):
                self.assertEqual([name for name, step in scanners.items() if applies(step['if'], github, release)],
                                 [expected])
                self.assertEqual(applies(checkout['with']['filter'], github, release),
                                 'blob:none' if expected == 'range' else '')
                for step in (install, evidence):
                    self.assertEqual(applies(step['if'], github, release), expected != 'action')

    def test_range_scan_reads_event_boundaries_through_the_environment(self):
        import yaml
        workflow = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        step = next(step for step in workflow['jobs']['secret-scan']['steps'] if '--base' in step.get('run', ''))
        self.assertNotIn('${{', step['run'])
        for name, pull_request, push in (('SCAN_BASE', 'base.sha', 'github.event.before'),
                                         ('SCAN_HEAD', 'head.sha', 'github.sha')):
            self.assertIn(f'"${name}"', step['run'])
            self.assertEqual(step['env'][name], "${{ github.event_name == 'pull_request' && "
                             f'github.event.pull_request.{pull_request} || {push} }}}}')


def git_supports_remerge_diff():
    if shutil.which('git') is None:
        return False
    version = subprocess.run(['git', 'version'], capture_output=True, text=True).stdout.split()[2]
    return tuple(int(part) for part in version.split('.')[:2] if part.isdigit()) >= (2, 36)


@unittest.skipIf(shutil.which('git') is None, 'needs git')
class RangeScanTests(unittest.TestCase):
    """cicd-optimization-020: a pull request scan reads every new commit, not one first-parent API page."""

    # Stands in for gitleaks: records git's own output for the requested log options, and like
    # gitleaks fails when git writes to stderr or a marker is found.
    FAKE = """import json, os, subprocess, sys
args = dict(a.split('=', 1) for a in sys.argv[1:] if a.startswith('--') and '=' in a)
log = subprocess.run(['git', 'log', '-p', '-U0', *args['--log-opts'].split()], capture_output=True, text=True)
open(os.environ['FAKE_LOG'], 'w').write(log.stdout + '\\n' + subprocess.run(
    'git config --get-all gc.auto; git config --get-all maintenance.auto', shell=True, capture_output=True, text=True).stdout)
if log.stderr:
    sys.exit(1)
commits = subprocess.run(['git', 'rev-list', '--count', *(a for a in args['--log-opts'].split() if a not in (
    '--no-renames', '--text'))], capture_output=True, text=True).stdout.strip()
print(os.environ.get('FAKE_COUNT') or commits, 'commits scanned.', file=sys.stderr)
found = '+LEAK' in log.stdout
results = [{'ruleId': 'fixture', 'partialFingerprints': {'commitSha': 'c' * 40}, 'locations': [{'physicalLocation': {
    'artifactLocation': {'uri': 'a\\n::error::`x'}, 'region': {'startLine': 3}}}]}] if found else []
if os.environ.get('FAKE_NO_REPORT') != '1':
    json.dump({'version': '2.1.0', 'runs': [{'results': results}]}, open(args['--report-path'], 'w'))
sys.exit(2 if found else 0)
"""

    def git(self, *args):
        return subprocess.run(['git', '-C', self.repo, *args], check=True, capture_output=True, text=True).stdout.strip()

    def commit(self, name, text):
        Path(self.repo, name).write_text(text + '\n', encoding='utf-8')
        self.git('add', '-A')
        self.git('commit', '-q', '-m', name)
        return self.git('rev-parse', 'HEAD')

    def setUp(self):
        temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temp.cleanup)
        self.repo = str(Path(temp.name) / 'repo')
        Path(self.repo).mkdir()
        self.out = Path(temp.name)
        self.binary = self.out / 'gitleaks'
        self.binary.write_text(f'#!{sys.executable}\n{self.FAKE}', encoding='utf-8')
        self.binary.chmod(0o755)
        self.report, self.log = self.out / 'result.sarif', self.out / 'log.txt'
        self.git('init', '-q', '-b', 'main')
        for key, value in (('user.email', 'ci@example.invalid'), ('user.name', 'ci'), ('commit.gpgsign', 'false')):
            self.git('config', key, value)
        self.commit('root.txt', 'OLD_MARKER')
        # A pull request that merges another branch and carries more commits than one API page.
        self.git('checkout', '-q', '-b', 'merged-in')
        self.commit('merged.txt', 'MERGED_IN_MARKER')
        self.git('checkout', '-q', '-b', 'pr', 'main')
        self.commit('first.txt', 'FIRST_MARKER')
        self.git('merge', '-q', '--no-ff', 'merged-in', '-m', 'merge')
        for index in range(35):
            self.commit('many.txt', f'MANY_MARKER_{index}')
        self.head = self.git('rev-parse', 'HEAD')
        self.git('checkout', '-q', 'main')
        self.base = self.commit('main.txt', 'MAIN_ONLY_MARKER')
        self.git('merge', '-q', '--no-ff', 'pr', '-m', 'Merge pull request')

    def scan(self, base=None, head=None, **environment):
        cwd = os.getcwd()
        os.chdir(self.repo)
        try:
            with patch.dict(os.environ, {'FAKE_LOG': str(self.log), 'GITHUB_STEP_SUMMARY': str(self.out / 'summary.md'),
                                         **environment}):
                return SCANNER.scan_range(str(self.binary), base or self.base, head or self.head, self.report)
        finally:
            os.chdir(cwd)

    def test_reads_merged_in_and_late_commits_but_not_the_base(self):
        self.assertEqual(self.scan(), 0)
        log = self.log.read_text(encoding='utf-8')
        for marker in ('FIRST_MARKER', 'MERGED_IN_MARKER', 'MANY_MARKER_0', 'MANY_MARKER_34'):
            self.assertIn(f'+{marker}', log)
        for marker in ('OLD_MARKER', 'MAIN_ONLY_MARKER'):
            self.assertNotIn(marker, log)
        self.assertTrue(log.endswith('\n0\nfalse\n'), 'automatic maintenance must be off while gitleaks reads the log')
        run = json.loads(self.report.read_text(encoding='utf-8'))['runs'][0]
        self.assertEqual(run['properties']['meridianCommitCount'], 37)
        self.assertIn('all 37 non-merge commits', (self.out / 'summary.md').read_text(encoding='utf-8'))

    def test_a_merge_push_reads_the_commits_it_brought_to_main(self):
        # The action's first-parent, no-merges range contained zero commits for this push.
        merge = self.git('rev-parse', 'HEAD')
        self.assertEqual(self.git('rev-list', '--no-merges', '--first-parent', f'{self.base}..{merge}'), '')
        self.assertEqual(self.scan(head=merge), 0)
        self.assertIn('+MERGED_IN_MARKER', self.log.read_text(encoding='utf-8'))

    def test_a_renamed_file_is_read_in_full_at_its_new_path(self):
        self.git('mv', 'first.txt', 'moved.txt')
        self.git('commit', '-q', '-m', 'rename')
        self.assertEqual(self.scan(base=self.git('rev-parse', 'HEAD^'), head=self.git('rev-parse', 'HEAD')), 0)
        log = self.log.read_text(encoding='utf-8')
        self.assertIn('+++ b/moved.txt', log)
        self.assertIn('+FIRST_MARKER', log)

    def test_content_git_treats_as_binary_is_still_read(self):
        base = self.git('rev-parse', 'HEAD')
        self.commit('hidden.txt', 'ATTRIBUTE_MARKER')
        self.commit('.gitattributes', '*.txt -diff')
        head = self.commit('nul.dat', 'NUL_MARKER\0')
        self.assertEqual(self.scan(base=base, head=head), 0)
        log = self.log.read_text(encoding='utf-8')
        self.assertIn('+ATTRIBUTE_MARKER', log)
        self.assertIn('+NUL_MARKER', log)

    def test_a_finding_fails_and_is_named_without_starting_a_workflow_command(self):
        head = self.commit('leak.txt', 'LEAK')
        with patch('sys.stdout', new_callable=io.StringIO) as output:
            self.assertEqual(self.scan(head=head), 2)
        self.assertEqual(output.getvalue(), 'Secret finding: ' + 'c' * 40 + ':a\\n::error::\'x:fixture:3\n')
        self.assertIn('fixture:3', (self.out / 'summary.md').read_text(encoding='utf-8'))

    def test_unusable_boundaries_and_missing_evidence_fail_closed(self):
        self.git('checkout', '-q', '--detach', self.base)
        with self.assertRaisesRegex(ValueError, 'not part of the checked-out commit'):
            self.scan()
        self.git('checkout', '-q', 'main')
        for base in ('', '0' * 40, 'main'):
            with self.subTest(base=base), self.assertRaisesRegex(ValueError, 'full base commit SHA'):
                SCANNER.scan_range(str(self.binary), base, self.head, self.report)
        with self.assertRaises(subprocess.CalledProcessError):
            self.scan(base='d' * 40)
        self.report.write_text('{"version":"2.1.0","runs":[{}]}', encoding='utf-8')
        with self.assertRaises(FileNotFoundError):
            self.scan(FAKE_NO_REPORT='1')

    def test_a_scan_that_read_fewer_commits_than_the_range_fails(self):
        with patch('sys.stderr', new_callable=io.StringIO) as output:
            self.assertEqual(self.scan(FAKE_COUNT='14'), 1)
        self.assertIn("read ['14'] commits, not 37", output.getvalue())
        self.assertIn('Incomplete: gitleaks read', (self.out / 'summary.md').read_text(encoding='utf-8'))

    def test_a_git_log_that_dies_partway_fails_even_when_gitleaks_reports_success(self):
        # Gitleaks ignores git's exit code. The wrapper prints everything, then exits like a killed git.
        tools = self.out / 'tools'
        tools.mkdir()
        wrapper = tools / 'git'
        wrapper.write_text(f'#!/bin/sh\n"{shutil.which("git")}" "$@" || exit $?\n'
                           'case " $* " in *" log -p "*) exit 137 ;; esac\n', encoding='utf-8')
        wrapper.chmod(0o755)
        with patch('sys.stderr', new_callable=io.StringIO) as output:
            self.assertEqual(self.scan(PATH=f"{tools}{os.pathsep}{os.environ['PATH']}"), 1)
        self.assertIn("git log did not finish (exit codes: ['137'])", output.getvalue())

    def test_commits_without_readable_content_do_not_fail_the_count(self):
        base = self.git('rev-parse', 'HEAD')
        self.git('commit', '-q', '--allow-empty', '-m', 'empty')
        self.git('rm', '-q', 'first.txt')
        self.git('commit', '-q', '-m', 'delete only')
        self.commit('kept.txt', 'KEPT_MARKER')
        # Real gitleaks reports 1 for this range: it does not count empty or delete-only commits.
        self.assertEqual(self.scan(base=base, head=self.git('rev-parse', 'HEAD'), FAKE_COUNT='1'), 0)

    def test_shallow_history_is_refused(self):
        with patch.object(SCANNER.subprocess, 'check_output', return_value='true'), \
                self.assertRaisesRegex(ValueError, 'shallow'):
            SCANNER.scan_range('gitleaks', self.base, self.head, self.report)

    def test_an_empty_event_field_is_not_a_request_for_the_complete_scan(self):
        for arguments in (['--base', '', '--head', ''], ['--base', self.base]):
            with self.subTest(arguments=arguments), patch('sys.argv', ['scan', '--binary', 'x', *arguments]), \
                    patch('sys.stderr', new_callable=io.StringIO), patch.object(SCANNER, 'scan') as complete:
                with self.assertRaises((ValueError, SystemExit)):
                    SCANNER.main()
                complete.assert_not_called()


@unittest.skipUnless(git_supports_remerge_diff(), 'needs git 2.36+ for --diff-merges=remerge')
class ScanPassCoverageTests(unittest.TestCase):
    """The two log passes show the same secret-bearing content as -m on every merge (cicd-optimization-005).

    Builds a real repository with: a secret added and later removed on a merged branch; a secret
    written only in a conflict resolution; and a secret written only in an octopus merge.
    """

    def git(self, *args):
        return subprocess.run(['git', '-C', self.repo, *args], check=True, capture_output=True, text=True).stdout

    def write(self, name, text):
        Path(self.repo, name).write_text(text, encoding='utf-8')

    def commit(self, message):
        self.git('add', '-A')
        self.git('commit', '-q', '-m', message)

    def setUp(self):
        temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temp.cleanup)
        self.repo = temp.name
        self.git('init', '-q', '-b', 'main')
        self.git('config', 'user.email', 'ci@example.invalid')
        self.git('config', 'user.name', 'ci')
        self.git('config', 'commit.gpgsign', 'false')
        self.write('f.txt', 'a\nb\nc\n'); self.commit('root')
        # Branch-only secret, removed before the clean merge.
        self.git('checkout', '-q', '-b', 'removed')
        self.write('g.txt', 'BRANCH_ONLY_MARKER\n'); self.commit('add')
        Path(self.repo, 'g.txt').unlink(); self.commit('remove')
        self.git('checkout', '-q', 'main')
        self.git('merge', '-q', '--no-ff', 'removed', '-m', 'clean merge')
        # Conflict resolution that writes content neither parent had.
        self.git('checkout', '-q', '-b', 'side')
        self.write('f.txt', 'a\nSIDE\nc\n'); self.commit('side')
        self.git('checkout', '-q', 'main')
        self.write('f.txt', 'a\nMAIN\nc\n'); self.commit('main')
        subprocess.run(['git', '-C', self.repo, 'merge', '-q', 'side'], capture_output=True)
        self.write('f.txt', 'a\nRESOLUTION_ONLY_MARKER\nc\n'); self.commit('resolve')
        # Octopus merge that writes content none of its parents had.
        for branch in ('p1', 'p2'):
            self.git('checkout', '-q', '-b', branch, 'main')
            self.write(f'{branch}.txt', f'{branch}\n'); self.commit(branch)
        self.git('checkout', '-q', 'main')
        self.write('y.txt', 'y\n'); self.commit('advance main')
        self.git('merge', '-q', '--no-commit', 'p1', 'p2')
        self.write('p1.txt', 'OCTOPUS_ONLY_MARKER\n'); self.commit('octopus')
        self.assertEqual(len(self.git('show', '-s', '--format=%P', 'HEAD').split()), 3)

    def patches(self, log_opts):
        return self.git('log', '-p', '-U0', *log_opts.split(), 'HEAD')

    def test_passes_show_every_secret_bearing_line(self):
        combined = ''.join(self.patches(opts) for _, opts in SCANNER.PASSES)
        for marker in ('BRANCH_ONLY_MARKER', 'RESOLUTION_ONLY_MARKER', 'OCTOPUS_ONLY_MARKER'):
            self.assertIn(f'+{marker}', combined)
            self.assertIn(f'+{marker}', self.patches('--full-history -m'), 'reference: -m on every merge')

    def test_remerge_alone_would_miss_the_octopus_merge(self):
        # Guards the second pass: removing it would silently drop octopus merge content.
        self.assertNotIn('+OCTOPUS_ONLY_MARKER', self.patches(SCANNER.PASSES[0][1]))
        self.assertIn('+OCTOPUS_ONLY_MARKER', self.patches(SCANNER.PASSES[1][1]))


@unittest.skipUnless(git_supports_remerge_diff(), 'needs git 2.36+ for --diff-merges=remerge')
class RenameAcrossAllowlistCoverageTests(unittest.TestCase):
    """A clean merge can move content scanned only under an allowlisted path to a scanned one.

    Codex review on #3957: one branch renames allowed/c.json to moved/c.json, the other adds a
    secret to allowed/c.json, and the merge is clean. Ordinary commits show the secret only under
    allowed/ (allowlisted) and the rename without content; remerge shows nothing for a clean merge.
    -m showed the line under moved/. The first-parent pass must too, whichever side renamed.
    """

    def git(self, repo, *args):
        return subprocess.run(['git', '-C', repo, *args], check=True, capture_output=True, text=True).stdout

    def build(self, rename_on_merged_branch):
        temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temp.cleanup)
        repo = temp.name
        for args in (('init', '-q', '-b', 'main'), ('config', 'user.email', 'ci@example.invalid'),
                     ('config', 'user.name', 'ci'), ('config', 'commit.gpgsign', 'false')):
            self.git(repo, *args)
        Path(repo, 'allowed').mkdir()
        Path(repo, 'allowed/c.json').write_text('a\nb\nc\nd\ne\nf\n', encoding='utf-8')
        self.git(repo, 'add', '-A'); self.git(repo, 'commit', '-q', '-m', 'root')

        def rename():
            Path(repo, 'moved').mkdir()
            self.git(repo, 'mv', 'allowed/c.json', 'moved/c.json'); self.git(repo, 'commit', '-q', '-m', 'rename')

        def add_secret():
            Path(repo, 'allowed/c.json').write_text('a\nb\nRENAMED_SECRET_MARKER\nd\ne\nf\n', encoding='utf-8')
            self.git(repo, 'commit', '-q', '-a', '-m', 'secret')
        self.git(repo, 'checkout', '-q', '-b', 'side')
        (rename if rename_on_merged_branch else add_secret)()
        self.git(repo, 'checkout', '-q', 'main')
        (add_secret if rename_on_merged_branch else rename)()
        self.git(repo, 'merge', '-q', '--no-ff', 'side', '-m', 'clean merge')
        self.assertIn('RENAMED_SECRET_MARKER', Path(repo, 'moved/c.json').read_text(encoding='utf-8'))
        return repo

    def added_paths(self, repo, log_opts):
        # (path, line) for every added line, with the path taken from the +++ header.
        added, path = set(), None
        for line in self.git(repo, 'log', '-p', '-U0', *log_opts.split(), 'HEAD').splitlines():
            if line.startswith('+++ '):
                path = line[6:] if line.startswith('+++ b/') else None
            elif line.startswith('+') and path:
                added.add((path, line[1:]))
        return added

    def test_secret_moved_out_of_an_allowlisted_path_is_shown_at_its_new_path(self):
        target = ('moved/c.json', 'RENAMED_SECRET_MARKER')
        for rename_on_merged_branch in (True, False):
            with self.subTest(rename_on_merged_branch=rename_on_merged_branch):
                repo = self.build(rename_on_merged_branch)
                self.assertIn(target, self.added_paths(repo, '--full-history -m'), 'reference: -m on every merge')
                self.assertNotIn(target, set().union(*(self.added_paths(repo, opts) for _, opts in SCANNER.PASSES[:2])),
                                 'the first two passes alone miss it (the case this pass exists for)')
                self.assertIn(target, self.added_paths(repo, SCANNER.PASSES[2][1]))


class ReshownClearedFindingTests(unittest.TestCase):
    """cicd-optimization-030: a merge that re-shows a line .gitleaksignore already clears does not fail the nightly.

    Builds a real repository: main adds a cleared placeholder line, a branch that predates it
    merges main, and the first-parent pass shows the line again under the merge's own SHA. A
    stand-in gitleaks reports whatever FAKE_FINDINGS names for each pass's log options.
    """

    FAKE = """import json, os, sys
args = dict(a.split('=', 1) for a in sys.argv[1:] if a.startswith('--') and '=' in a)
findings = json.loads(os.environ['FAKE_FINDINGS']).get(args['--log-opts'].rsplit(' ', 1)[0], [])
results = [{'ruleId': rule, 'partialFingerprints': {'commitSha': commit}, 'locations': [{'physicalLocation': {
    'artifactLocation': {'uri': path}, 'region': {'startLine': line, 'snippet': {'text': 'REDACTED'}}}}]}
    for commit, path, rule, line in findings]
json.dump({'version': '2.1.0', 'runs': [{'results': results}]}, open(args['--report-path'], 'w'))
sys.exit(2 if results else 0)
"""
    PLACEHOLDER = 'var KEY = "meridian.prefs.v1";'

    def git(self, *args):
        return subprocess.run(['git', '-C', self.repo, *args], check=True, capture_output=True, text=True).stdout.strip()

    def commit(self, files, message):
        for name, text in files.items():
            Path(self.repo, name).parent.mkdir(parents=True, exist_ok=True)
            Path(self.repo, name).write_text(text, encoding='utf-8')
        self.git('add', '-A')
        self.git('commit', '-q', '-m', message)
        return self.git('rev-parse', 'HEAD')

    def setUp(self):
        temp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(temp.cleanup)
        self.out = Path(temp.name)
        self.repo = str(self.out / 'repo')
        Path(self.repo).mkdir()
        for args in (('init', '-q', '-b', 'main'), ('config', 'user.email', 'ci@example.invalid'),
                     ('config', 'user.name', 'ci'), ('config', 'commit.gpgsign', 'false')):
            self.git(*args)
        self.commit({'root.txt': 'root\n'}, 'root')
        self.git('checkout', '-q', '-b', 'feature')
        self.commit({'feature.txt': 'feature\n'}, 'feature')
        self.git('checkout', '-q', 'main')
        # Line 2 of each file is the placeholder; scaffold/copy.js is the same text at another path.
        self.cleared = self.commit({'scaffold/prefs.js': f'// prefs\n{self.PLACEHOLDER}\n',
                                    'scaffold/copy.js': f'// copy\n{self.PLACEHOLDER}\n'}, 'add placeholder')
        self.git('checkout', '-q', 'feature')
        self.git('merge', '-q', '--no-ff', 'main', '-m', 'Merge main into feature')
        self.merge = self.git('rev-parse', 'HEAD')
        self.ignore = Path(self.repo, '.gitleaksignore')
        self.ignore.write_text(f'# cleared placeholder\n{self.cleared}:scaffold/prefs.js:generic-api-key:2\n', encoding='utf-8')
        self.binary = self.out / 'gitleaks'
        self.binary.write_text(f'#!{sys.executable}\n{self.FAKE}', encoding='utf-8')
        self.binary.chmod(0o755)
        self.report, self.summary = self.out / 'result.sarif', self.out / 'summary.md'

    def scan(self, findings_by_pass):
        options = {opts: [list(finding) for finding in findings_by_pass.get(name, [])] for name, opts in SCANNER.PASSES}
        cwd = os.getcwd()
        os.chdir(self.repo)
        try:
            with patch.dict(os.environ, {'FAKE_FINDINGS': json.dumps(options), 'GITHUB_STEP_SUMMARY': str(self.summary)}):
                return SCANNER.scan(str(self.binary), self.merge, self.report)
        finally:
            os.chdir(cwd)

    def third_pass(self):
        runs = json.loads(self.report.read_text(encoding='utf-8'))['runs']
        return next(run for run in runs if run['properties']['meridianScanPass'] == SCANNER.RESHOWING_PASS)

    def test_the_first_parent_pass_really_re_shows_the_cleared_line_under_the_merge(self):
        patch_text = self.git('log', '-p', '-U0', *SCANNER.PASSES[2][1].split(), 'HEAD')
        self.assertIn(f'commit {self.merge}', patch_text)
        self.assertIn(f'+{self.PLACEHOLDER}', patch_text)

    def test_a_re_shown_cleared_line_is_set_aside_and_listed(self):
        reshown = (self.merge, 'scaffold/prefs.js', 'generic-api-key', 2)
        self.assertEqual(self.scan({SCANNER.RESHOWING_PASS: [reshown]}), 0)
        run = self.third_pass()
        self.assertEqual((run['results'], run['properties']['meridianExitCode']), ([], 0))
        self.assertEqual(run['properties']['meridianReshownClearedFindings'], [{
            'fingerprint': f'{self.merge}:scaffold/prefs.js:generic-api-key:2',
            'clearedBy': f'{self.cleared}:scaffold/prefs.js:generic-api-key:2'}])
        summary = self.summary.read_text(encoding='utf-8')
        self.assertIn(f'`{self.merge}:scaffold/prefs.js:generic-api-key:2` re-shows `{self.cleared}:', summary)
        self.assertIn('No new findings.', summary)

    def test_anything_but_the_same_path_rule_and_line_text_still_fails(self):
        cases = {
            'different line text': (self.merge, 'scaffold/prefs.js', 'generic-api-key', 1),
            # The rename case the first-parent pass exists for: identical text at a path never cleared.
            'same text at another path': (self.merge, 'scaffold/copy.js', 'generic-api-key', 2),
            'another rule': (self.merge, 'scaffold/prefs.js', 'aws-access-token', 2),
            'commit git cannot show': ('f' * 40, 'scaffold/prefs.js', 'generic-api-key', 2),
        }
        for name, finding in cases.items():
            with self.subTest(name):
                self.assertEqual(self.scan({SCANNER.RESHOWING_PASS: [finding]}), 2)
                run = self.third_pass()
                self.assertEqual(len(run['results']), 1)
                self.assertEqual(run['properties']['meridianReshownClearedFindings'], [])

    def test_a_cleared_fingerprint_whose_commit_cannot_be_read_clears_nothing(self):
        self.ignore.write_text(f'{"e" * 40}:scaffold/prefs.js:generic-api-key:2\n', encoding='utf-8')
        self.assertEqual(self.scan({SCANNER.RESHOWING_PASS: [(self.merge, 'scaffold/prefs.js', 'generic-api-key', 2)]}), 2)

    def test_a_new_finding_beside_a_re_shown_one_still_fails_and_is_the_only_result(self):
        reshown = (self.merge, 'scaffold/prefs.js', 'generic-api-key', 2)
        new = (self.merge, 'scaffold/prefs.js', 'generic-api-key', 1)
        self.assertEqual(self.scan({SCANNER.RESHOWING_PASS: [reshown, new]}), 2)
        run = self.third_pass()
        self.assertEqual([result['locations'][0]['physicalLocation']['region']['startLine'] for result in run['results']], [1])
        self.assertEqual(len(run['properties']['meridianReshownClearedFindings']), 1)
        self.assertNotIn('No new findings.', self.summary.read_text(encoding='utf-8'))

    def test_other_passes_are_never_set_aside(self):
        reshown = (self.merge, 'scaffold/prefs.js', 'generic-api-key', 2)
        for name, _ in SCANNER.PASSES[:2]:
            with self.subTest(name):
                self.assertEqual(self.scan({name: [reshown]}), 2)
                run = next(r for r in json.loads(self.report.read_text(encoding='utf-8'))['runs']
                           if r['properties']['meridianScanPass'] == name)
                self.assertEqual(len(run['results']), 1)
                self.assertNotIn('meridianReshownClearedFindings', run['properties'])
