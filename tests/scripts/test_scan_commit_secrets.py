import importlib.util
import json
from pathlib import Path
import tempfile
import shutil
import subprocess
import types
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location('scan_commit_secrets', ROOT / 'build/scripts/ci/scan-commit-secrets.py')
SCANNER = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(SCANNER)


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
        scan = next(step for step in steps if 'scan-commit-secrets.py' in step.get('run', ''))
        self.assertIn("github.event_name == 'merge_group'", scan['if'])
        self.assertIn("startsWith(github.ref, 'refs/tags/')", scan['if'])
        self.assertIn('sha256sum -c -', scan['run'])

    def test_full_history_events_get_the_longer_timeout_and_others_keep_ten_minutes(self):
        # cicd-optimization-005: the three-pass full-history scan took about 28 minutes locally, so
        # 10 minutes cancelled the nightly every night. Only the commit-scanner events get the longer bound.
        import yaml
        workflow = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        job = workflow['jobs']['secret-scan']
        scan = next(step for step in job['steps'] if 'scan-commit-secrets.py' in step.get('run', ''))
        self.assertEqual(job['timeout-minutes'], '${{ (' + scan['if'] + ') && 60 || 10 }}')

    def test_nightly_scans_only_history_reachable_from_main(self):
        # ci-health-014: the action's schedule mode runs git log --all, so an unmerged branch
        # turned main's nightly red. The commit scanner limits history to the scanned commit.
        import yaml
        workflow = yaml.load((ROOT / '.github/workflows/ci.yml').read_text(encoding='utf-8'), Loader=yaml.BaseLoader)
        self.assertIn('schedule', workflow['on'])
        steps = workflow['jobs']['secret-scan']['steps']
        action = next(step for step in steps if step.get('uses', '').startswith('gitleaks/gitleaks-action@'))
        scan = next(step for step in steps if 'scan-commit-secrets.py' in step.get('run', ''))
        evidence = next(step for step in steps if step.get('uses', '').startswith('actions/upload-artifact@'))
        self.assertIn("github.event_name != 'schedule'", action['if'])
        self.assertIn("github.event_name == 'schedule'", scan['if'])
        self.assertIn("github.event_name == 'schedule'", evidence['if'])
        source = (ROOT / 'build/scripts/ci/scan-commit-secrets.py').read_text(encoding='utf-8')
        self.assertNotIn('--all', source)
        self.assertEqual([opts for _, opts in SCANNER.PASSES],
                         ['--full-history --diff-merges=remerge', '--full-history --min-parents=3 -m',
                          '--full-history --min-parents=2 --diff-merges=first-parent --no-renames'])


def git_supports_remerge_diff():
    if shutil.which('git') is None:
        return False
    version = subprocess.run(['git', 'version'], capture_output=True, text=True).stdout.split()[2]
    return tuple(int(part) for part in version.split('.')[:2] if part.isdigit()) >= (2, 36)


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
