"""Protect the shared database gate's failure handling and untrusted PR boundary."""
import importlib.util
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import threading
import unittest

import yaml


ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github/workflows"
ACTION = ROOT / ".github/actions/service-backed-integrations/action.yml"
ACTION_USES = "./.github/actions/service-backed-integrations"


def load_script(name):
    spec = importlib.util.spec_from_file_location(name.replace("-", "_").removesuffix(".py"),
                                                  ROOT / "build/scripts/ci" / name)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def load_workflow(name):
    return yaml.load((WORKFLOWS / name).read_text(encoding="utf-8"), Loader=yaml.BaseLoader)


class ServiceBackedIntegrationsWorkflowTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.shared = load_workflow("service-backed-integrations.yml")
        cls.ci = load_workflow("meridian-ci.yml")
        cls.production = load_workflow("production-certification.yml")
        cls.job = cls.shared["jobs"]["deterministic-integrations"]
        cls.gate = cls.ci["jobs"]["integration-gate"]
        # The suite commands live in one composite action that both callers run.
        cls.action = yaml.load(ACTION.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        cls.steps = cls.action["runs"]["steps"]
        cls.callers = {"service-backed-integrations.yml": cls.job, "meridian-ci.yml": cls.gate}

    def action_step(self, job):
        steps = [step for step in job["steps"] if step.get("uses") == ACTION_USES]
        self.assertEqual(len(steps), 1)
        return steps[0]

    def test_action_metadata_text_has_no_expressions(self):
        # The runner evaluates ${{ }} in action metadata when it loads the action, where
        # contexts such as `job` are unavailable, so the whole action fails to load.
        for section in ("inputs", "outputs"):
            for name, spec in self.action[section].items():
                self.assertNotIn("${{", spec.get("description", ""), f"{section}.{name}")

    def test_same_implementation_runs_for_pr_merge_group_and_certification(self):
        self.assertIn("pull_request", self.ci["on"])
        self.assertFalse(self.ci["on"]["pull_request"], "Integration coverage applies to PRs targeting any branch")
        self.assertIn("merge_group", self.ci["on"])
        for event in ("pull_request", "merge_group"):
            config = self.ci["on"][event] or {}
            self.assertNotIn("paths", config)
            self.assertNotIn("paths-ignore", config)
        # Certification calls the reusable workflow; Meridian CI's integration-gate runs the same
        # composite action directly, so the check that reports the suites is the job that runs them.
        production = self.production["jobs"]["deterministic-integrations"]
        self.assertEqual(production["uses"], "./.github/workflows/service-backed-integrations.yml")
        self.assertNotIn("service-backed-integrations", self.ci["jobs"])
        for caller in (production, self.gate):
            self.assertNotIn("secrets", caller)
            self.assertNotIn("continue-on-error", caller)
        self.assertEqual(self.action["runs"]["using"], "composite")
        for name, job in self.callers.items():
            with self.subTest(caller=name):
                step = self.action_step(job)
                self.assertEqual(step["id"], "integrations")
                self.assertEqual(step["if"], "steps.changes.outputs.dotnet == 'true'")
                self.assertEqual(step["with"]["postgres-container-id"], "${{ job.services.postgres.id }}")
                self.assertEqual(job["timeout-minutes"], "90")
        self.assertEqual(self.action_step(self.gate)["with"]["artifact-name"], "meridian-ci-integrations")
        # Certification always runs its integrations; only Meridian CI classifies docs-only PRs.
        self.assertNotIn("if", production)
        self.assertNotIn("skip-when-docs-only", production.get("with", {}))
        self.assertNotIn("needs", self.gate, "The integration gate must not queue behind another job.")
        self.assertNotIn("if", self.gate)
        option = self.shared["on"]["workflow_call"]["inputs"]["skip-when-docs-only"]
        self.assertEqual((option["type"], option["default"]), ("boolean", "false"))
        detect = next(step for step in self.job["steps"] if step.get("id") == "changes")
        self.assertEqual(detect["env"]["CLASSIFY"],
                         "${{ inputs.skip-when-docs-only && github.event_name == 'pull_request' }}")
        self.assertIn('if [[ "$CLASSIFY" == "true" ]]', detect["run"])
        self.assertIn("build/scripts/ci/detect-dotnet-changes.py", detect["run"])
        self.assertIn('echo "dotnet=true"', detect["run"])
        for job in self.callers.values():
            self.assertEqual(job["outputs"]["dotnet-required"], "${{ steps.changes.outputs.dotnet }}")
        for key in ("artifact-id", "artifact-name", "receipt-sha256"):
            self.assertEqual(self.job["outputs"][key], "${{ steps.integrations.outputs." + key + " }}")
            self.assertEqual(self.gate["outputs"][key], "${{ steps.evidence.outputs." + key + " }}")
            self.assertEqual(self.ci["on"]["workflow_call"]["outputs"][f"integration-{key}"]["value"],
                             "${{ jobs.integration-gate.outputs." + key + " }}")

    def test_forks_use_event_commit_read_only_token_and_no_production_secrets(self):
        for workflow in (self.shared, self.ci):
            self.assertEqual(workflow["permissions"], {"contents": "read"})
            self.assertNotIn("pull_request_target", workflow["on"])
        self.assertNotIn("secrets", self.shared["on"]["workflow_call"])
        for name, job in self.callers.items():
            with self.subTest(caller=name):
                checkout = next(step for step in job["steps"] if step.get("uses", "").startswith("actions/checkout@"))
                self.assertEqual(checkout["with"]["ref"], "${{ github.sha }}")
                self.assertEqual(checkout["with"]["persist-credentials"], "false")
        for path in (WORKFLOWS / "service-backed-integrations.yml", ACTION):
            self.assertNotRegex(path.read_text(encoding="utf-8"), r"\$\{\{[^}]*\bsecrets\.")

    def test_disposable_postgres_configuration_matches_certification(self):
        # Both callers declare the same service and environment the action relies on.
        self.assertEqual(self.gate["services"], self.job["services"])
        self.assertEqual(self.gate["env"], self.job["env"])
        service = self.job["services"]["postgres"]
        self.assertRegex(service["image"], r"^postgres:17@sha256:[0-9a-f]{64}$")
        self.assertEqual(service["image"], self.production["jobs"]["recovery-drill"]["services"]["postgres"]["image"])
        self.assertEqual(service["env"], {"POSTGRES_USER": "postgres", "POSTGRES_PASSWORD": "meridian-certification", "POSTGRES_DB": "meridian"})
        self.assertEqual(service["ports"], ["5432:5432"])
        self.assertNotIn("volumes", service)
        for option in ('--health-cmd "pg_isready -U postgres -d meridian"',
                       "--health-interval 2s", "--health-timeout 5s", "--health-retries 50"):
            self.assertIn(option, service["options"])
        connections = {name: value for name, value in self.job["env"].items() if name.endswith("_CONNECTION_STRING")}
        domains = ("LEDGER", "ASSET_OPERATIONS", "DIRECT_LENDING", "FUND_ACCOUNTS",
                   "FUND_STRUCTURE", "REPORTING", "SCOPED_ACCESS", "SECURITY_MASTER")
        self.assertEqual(set(connections), {f"MERIDIAN_{domain}_CONNECTION_STRING" for domain in domains})
        self.assertEqual(set(connections.values()), {"Host=localhost;Port=5432;Database=meridian;Username=postgres;Password=meridian-certification"})
        self.assertEqual(self.job["env"]["MERIDIAN_DISABLE_DOCKER_TESTS"], "false")

    def test_restore_and_test_failures_never_short_circuit_the_other_projects(self):
        names = ["meridian", "direct-lending", "demo", "rehearsal"]
        ordered = ([f"restore-{name}" for name in names] + [f"build-{name}" for name in names]
                   + ["databases", "test-integrations"])
        independent = [step for step in self.steps if step.get("id") in set(ordered)]
        self.assertEqual([step["id"] for step in independent], ordered)
        for step in independent:
            # !cancelled() overrides GitHub's implicit success() status check;
            # the sole prerequisite is SDK availability, never another suite's result.
            self.assertEqual(step["if"], "${{ !cancelled() && steps.dotnet.outcome == 'success' }}")
            self.assertNotIn("continue-on-error", step)
            if step["id"] not in {"databases", "test-integrations"}:
                self.assertEqual(step["run"].count("dotnet "), 1)
        projects = {
            "meridian": "tests/Meridian.Tests/Meridian.Tests.csproj",
            "direct-lending": "tests/Meridian.DirectLending.Tests/Meridian.DirectLending.Tests.csproj",
            "demo": "tests/Meridian.Demo.Tests/Meridian.Demo.Tests.csproj",
            "rehearsal": "tests/Meridian.Rehearsal.Tests/Meridian.Rehearsal.Tests.csproj",
        }
        evidence = load_script("integration_evidence.py")
        self.assertEqual(sorted(suite["project"] for suite in evidence.SUITES.values()), sorted(projects.values()))
        for name, path in projects.items():
            restore = next(step for step in independent if step["id"] == f"restore-{name}")
            self.assertEqual(restore["run"], f"dotnet restore {path}")
            # Every suite is built once, before any process starts, so the runner never builds.
            build = next(step for step in independent if step["id"] == f"build-{name}")
            self.assertEqual(build["run"], f"dotnet build {path} -c Release --no-restore")

    def test_runner_attempts_every_process_after_any_failure(self):
        runner = load_script("run-service-backed-integrations.py")
        evidence = runner.load_contract()
        processes = runner.declared_processes(evidence.SUITES, evidence.PRIMARY_DATABASE)
        launched, codes = [], {}

        def prepare(process):
            if process["name"] == "demo-integrations":
                raise ValueError("demo was not built")
            return [process["name"]], {}

        def launch(command, environment, name, lock):
            launched.append(name)
            return 1 if name == "direct-lending-integrations" else 0

        lock = threading.Lock()
        for lane in runner.lanes(processes):
            runner.run_lane(lane, prepare, launch, codes, lock)
        # A failed process and a process that could not be prepared never skip the next one.
        self.assertIn("rehearsal-integrations", launched)
        self.assertEqual(codes["direct-lending-integrations"], 1)
        self.assertEqual(codes["demo-integrations"], runner.PREPARATION_FAILED)
        self.assertEqual(set(codes), {process["name"] for process in processes})

    def test_runner_removes_only_identical_trx_coverage_copies(self):
        runner = load_script("run-service-backed-integrations.py")
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            root = Path(temporary)
            suite = root / "meridian-integrations"
            first, second = b"<coverage line-rate='0.5'/>", b"<coverage line-rate='0.6'/>"
            (suite / "1111").mkdir(parents=True)
            (suite / "1111/coverage.cobertura.xml").write_bytes(first)
            (suite / "2222").mkdir()
            (suite / "2222/coverage.cobertura.xml").write_bytes(second)
            attachments = suite / "_runner_2026-12-22_20_25_56/In/runner"
            attachments.mkdir(parents=True)
            (attachments / "coverage.cobertura.xml").write_bytes(first)
            (attachments / "coverage.cobertura[1].xml").write_bytes(second)
            (suite / "meridian-integrations-remainder_net10.0.trx").write_text("<TestRun/>")
            # A copy with no identical original is the only record of that report: keep it.
            orphan_dir = root / "demo-integrations/_runner_2026-12-22_20_27_39/In/runner"
            orphan_dir.mkdir(parents=True)
            (orphan_dir / "coverage.cobertura.xml").write_bytes(b"<coverage line-rate='0.7'/>")
            rehearsal = root / "rehearsal-integrations/acceptance-rehearsal"
            rehearsal.mkdir(parents=True)
            (rehearsal / "manifest.json").write_text("{}")

            freed = runner.remove_trx_coverage_copies(root)

            self.assertEqual(freed, len(first) + len(second))
            self.assertFalse((suite / "_runner_2026-12-22_20_25_56").exists())
            self.assertEqual((suite / "1111/coverage.cobertura.xml").read_bytes(), first)
            self.assertEqual((suite / "2222/coverage.cobertura.xml").read_bytes(), second)
            self.assertTrue((suite / "meridian-integrations-remainder_net10.0.trx").is_file())
            self.assertTrue((orphan_dir / "coverage.cobertura.xml").is_file())
            self.assertTrue((rehearsal / "manifest.json").is_file())
            self.assertEqual(runner.remove_trx_coverage_copies(root / "missing"), 0)

    def test_runner_removes_coverage_copies_after_every_process_finishes(self):
        source = (ROOT / "build/scripts/ci/run-service-backed-integrations.py").read_text(encoding="utf-8")
        main = source[source.index("def main()"):]
        # Removal runs after all lanes join and before the exit code is chosen, so it also
        # runs when a process failed, and the receipt step never hashes the copies.
        self.assertLess(main.index("thread.join()"), main.index("remove_trx_coverage_copies(args.results_dir)"))
        self.assertLess(main.index("remove_trx_coverage_copies(args.results_dir)"), main.index("failed = ["))

    def test_suites_run_as_declared_processes_one_lane_per_database(self):
        by_id = {step["id"]: step for step in self.steps if "id" in step}
        run = by_id["test-integrations"]["run"]
        self.assertEqual(run, "python build/scripts/ci/run-service-backed-integrations.py "
                              "--results-dir artifacts/test-results/production-certification")
        self.assertFalse((ROOT / "build/scripts/ci/run-meridian-integrations.py").exists())

        evidence = load_script("integration_evidence.py")
        processes = evidence.SUITES["meridian-integrations"]["processes"]
        # The two filter terms are exact complements, so the processes select the suite once.
        terms = sorted(process["filter"] for process in processes.values())
        self.assertEqual(terms, [f"FullyQualifiedName!~{evidence.TAX_LOT_JOURNAL_CLASS}",
                                 f"FullyQualifiedName~{evidence.TAX_LOT_JOURNAL_CLASS}"])
        self.assertTrue(list((ROOT / "tests/Meridian.Tests/Storage").glob("AtomicTaxLotJournalStoreTests*.cs")))
        self.assertEqual(evidence.DATABASES, ("meridian", "meridian_tax_lot", "meridian_companion"))
        for prefix, suite in evidence.SUITES.items():
            if "processes" not in suite:
                self.assertEqual(suite["database"], evidence.COMPANION_DATABASE, prefix)

        # The workflow creates every secondary database and captures evidence for every database.
        create = by_id["databases"]
        self.assertEqual(create["env"]["POSTGRES_CONTAINER_ID"], "${{ inputs.postgres-container-id }}")
        created = create["run"].split("for database in ", 1)[1].split(";", 1)[0].split()
        self.assertEqual(tuple(created), evidence.DATABASES[1:])
        self.assertIn('createdb --username postgres "$database"', create["run"])
        capture = next(step for step in self.steps if "pg_dump" in step.get("run", ""))
        captured = capture["run"].split("for database in ", 1)[1].split(";", 1)[0].split()
        self.assertEqual(tuple(captured), evidence.DATABASES)
        validate = next(step for step in self.steps if "validate-test-results.py" in step.get("run", ""))
        for name in processes:
            self.assertIn(f"--require-trx-prefix meridian-integrations-{name}", validate["run"])
        # Each database's evidence is required by the receipt, never optional.
        self.assertEqual(len(evidence.SCHEMA_FILES), 3 * len(evidence.DATABASES))
        for database in evidence.DATABASES[1:]:
            self.assertIn(f"{database}-database-schema.sql", evidence.SCHEMA_FILES)

        runner = load_script("run-service-backed-integrations.py")
        planned = runner.lanes(runner.declared_processes(evidence.SUITES, evidence.PRIMARY_DATABASE))
        # One lane per database; a lane's processes run in declaration order, one at a time.
        self.assertEqual([[process["name"] for process in lane] for lane in planned], [
            ["meridian-integrations-tax-lot-journal"],
            ["meridian-integrations-remainder"],
            ["direct-lending-integrations", "demo-integrations", "rehearsal-integrations"],
        ])
        for lane in planned:
            self.assertEqual(len({process["database"] for process in lane}), 1)

    def test_runner_isolates_each_process_database_output_and_filter(self):
        runner = load_script("run-service-backed-integrations.py")
        evidence = runner.load_contract()
        environment = {
            "MERIDIAN_LEDGER_CONNECTION_STRING": "Host=localhost;Port=5432;Database=meridian;Username=postgres;Password=x",
            "MERIDIAN_REPORTING_CONNECTION_STRING": "Host=localhost;Database=meridian",
            "UNRELATED": "Database=meridian;",
        }
        isolated = runner.process_environment(environment, "meridian_tax_lot", "/private")
        self.assertEqual(isolated["MERIDIAN_LEDGER_CONNECTION_STRING"],
                         "Host=localhost;Port=5432;Database=meridian_tax_lot;Username=postgres;Password=x")
        self.assertEqual(isolated["MERIDIAN_REPORTING_CONNECTION_STRING"], "Host=localhost;Database=meridian_tax_lot")
        self.assertEqual(isolated["UNRELATED"], "Database=meridian;")
        self.assertEqual({isolated[name] for name in ("TMPDIR", "TMP", "TEMP")}, {"/private"})
        primary = runner.process_environment(environment, "meridian", "/other")
        self.assertEqual(primary["MERIDIAN_LEDGER_CONNECTION_STRING"], environment["MERIDIAN_LEDGER_CONNECTION_STRING"])
        self.assertEqual(primary["TMPDIR"], "/other")
        companion = runner.process_environment(environment, "meridian_companion", "/companion")
        self.assertEqual(companion["MERIDIAN_REPORTING_CONNECTION_STRING"], "Host=localhost;Database=meridian_companion")
        # A process that could not be isolated must not run against the shared database.
        for broken in ({}, {"MERIDIAN_LEDGER_CONNECTION_STRING": "Host=localhost;Database=other"},
                       {"MERIDIAN_LEDGER_CONNECTION_STRING": "Database=meridian;Database=meridian"}):
            with self.subTest(broken=broken), self.assertRaises(ValueError):
                runner.process_environment(broken, "meridian_tax_lot", "/private")

        processes = {process["name"]: process
                     for process in runner.declared_processes(evidence.SUITES, evidence.PRIMARY_DATABASE)}
        results = Path("artifacts/test-results/production-certification")
        commands = {
            name: runner.build_command(process, configuration="Release", results_dir=results,
                                       settings="tests/coverlet.runsettings",
                                       output=Path("/copy") if process["isolated"] else None)
            for name, process in processes.items()
        }
        for name, command in commands.items():
            process = processes[name]
            suite = evidence.SUITES[process["suite"]]
            self.assertEqual(command[:3], ["dotnet", "test", suite["project"]])
            for flag in ("--no-build", "--no-restore"):
                self.assertIn(flag, command)
            self.assertEqual(command[command.index("-c") + 1], "Release")
            self.assertEqual(command[command.index("--collect") + 1], "XPlat Code Coverage")
            self.assertEqual(command[command.index("--settings") + 1], "tests/coverlet.runsettings")
            self.assertEqual(command[command.index("--results-directory") + 1], str(results / process["suite"]))
            self.assertEqual(command[command.index("--logger") + 1], f"trx;LogFilePrefix={name}")
        meridian = evidence.SUITES["meridian-integrations"]
        for name, process in meridian["processes"].items():
            command = commands[f"meridian-integrations-{name}"]
            self.assertEqual(command[command.index("--filter") + 1], f"({meridian['filter']})&({process['filter']})")
        # The companion suites keep the filters they ran with as separate workflow steps.
        filters = {name: command[command.index("--filter") + 1] for name, command in commands.items()}
        self.assertEqual(filters["direct-lending-integrations"], "Category=Integration")
        self.assertEqual(filters["demo-integrations"], "Category=Integration&Category!=LiveProvider")
        self.assertEqual(filters["rehearsal-integrations"], "Category=Integration")
        # Coverage instruments assemblies in place: concurrent processes must not share an output.
        self.assertEqual(commands["meridian-integrations-tax-lot-journal"][-2:], ["--output", "/copy"])
        for name in commands.keys() - {"meridian-integrations-tax-lot-journal"}:
            self.assertNotIn("--output", commands[name])
        with self.assertRaisesRegex(ValueError, "share one built output"):
            runner.declared_processes({
                "a": {"project": "p.csproj", "filter": "x", "database": "one"},
                "b": {"project": "p.csproj", "filter": "y", "database": "two"},
            }, "meridian")
        with self.assertRaisesRegex(ValueError, "declares no database"):
            runner.declared_processes({"a": {"project": "p.csproj", "filter": "x"}}, "meridian")

        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
            built = Path(temporary) / "bin" / "Release" / "net10.0"
            built.mkdir(parents=True)
            with self.assertRaises(ValueError):
                runner.isolated_output(built, "tax-lot-journal")
            (built / "Meridian.Tests.dll").write_text("assembly")
            copy = runner.isolated_output(built, "tax-lot-journal")
            self.assertEqual(copy, built.with_name("net10.0-tax-lot-journal"))
            self.assertEqual((copy / "Meridian.Tests.dll").read_text(), "assembly")
        self.assertEqual(runner.built_output("tests/Meridian.Tests/Meridian.Tests.csproj", "Release"),
                         ROOT / "tests/Meridian.Tests/bin/Release/net10.0")

    def test_rehearsal_bundles_are_written_inside_the_bound_evidence_directory(self):
        runner = load_script("run-service-backed-integrations.py")
        evidence = runner.load_contract()
        rehearsal = next(process for process in runner.declared_processes(evidence.SUITES, evidence.PRIMARY_DATABASE)
                         if process["name"] == "rehearsal-integrations")
        results = Path("artifacts/test-results/production-certification")
        self.assertEqual(runner.suite_environment(rehearsal, results), {
            "MERIDIAN_REHEARSAL_OUTPUT": "artifacts/test-results/production-certification/rehearsal-integrations/acceptance-rehearsal",
        })

    def test_disposable_postgres_durability_is_off_and_verified_before_any_suite(self):
        # Forced clone drops each request an immediate checkpoint; with fsync on, one took 33 s and
        # stalled the shared server past the reporting probe's 2 s deadline and the 30 s teardown
        # timeout. The service is disposable, so the action turns durability off and proves it.
        ids = [step.get("id") for step in self.steps]
        self.assertIn("postgres-durability", ids)
        self.assertLess(ids.index("postgres-durability"), ids.index("databases"))
        self.assertLess(ids.index("postgres-durability"), ids.index("test-integrations"))
        step = self.steps[ids.index("postgres-durability")]
        self.assertEqual(step["env"]["POSTGRES_CONTAINER_ID"], "${{ inputs.postgres-container-id }}")
        run = step["run"]
        self.assertEqual(run.count("for setting in fsync synchronous_commit full_page_writes; do"), 2)
        self.assertIn('psql_service --command "ALTER SYSTEM SET $setting = off"', run)
        self.assertIn('psql_service --command "SELECT pg_reload_conf()"', run)
        self.assertIn('value="$(psql_service --command "SHOW $setting")"', run)
        self.assertIn('if [[ "$value" != "off" ]]; then', run)
        self.assertIn("--set ON_ERROR_STOP=1", run)

    def test_validation_and_evidence_run_even_after_test_failure(self):
        # The docs-only guard sits on each caller's action step; inside the action these steps
        # run whatever happened to the suites.
        guard = "always()"
        for step in self.steps:
            if step.get("run"):
                self.assertEqual(step["shell"], "bash", step["name"])
        validate = next(step for step in self.steps if "validate-test-results.py" in step.get("run", ""))
        self.assertEqual(validate["if"], guard)
        for prefix in ("meridian-integrations", "meridian-integrations-tax-lot-journal",
                       "meridian-integrations-remainder", "direct-lending-integrations", "demo-integrations",
                       "rehearsal-integrations"):
            self.assertIn(f"--require-trx-prefix {prefix}", validate["run"])
        evidence = next(step for step in self.steps if "pg_dump" in step.get("run", ""))
        upload = next(step for step in self.steps if step.get("uses", "").startswith("actions/upload-artifact@"))
        self.assertEqual(evidence["if"], guard)
        self.assertEqual(upload["if"], guard)
        self.assertEqual(upload["with"]["if-no-files-found"], "error")

    def test_companion_gate_runs_the_suites_and_requires_complete_evidence(self):
        self.assertEqual(self.gate["name"], "integration-gate")
        self.assertNotIn("continue-on-error", self.gate)
        # It overrides Meridian CI's workflow-wide Docker opt-out for the service-backed suites.
        self.assertEqual(self.ci["env"]["MERIDIAN_DISABLE_DOCKER_TESTS"], "true")
        self.assertEqual(self.gate["env"]["MERIDIAN_DISABLE_DOCKER_TESTS"], "false")
        step = next(step for step in self.gate["steps"] if step.get("id") == "evidence")
        self.assertEqual(step["if"], "always()")
        self.assertEqual(step["env"], {
            "DOTNET_REQUIRED": "${{ steps.changes.outputs.dotnet }}",
            "INTEGRATION_OUTCOME": "${{ steps.integrations.outcome }}",
            "INTEGRATION_OUTPUTS": "${{ toJSON(steps.integrations.outputs) }}",
        })
        self.assertIs(self.gate["steps"][-1], step)
        script = step["run"].split("<<'PY'\n", 1)[1].rsplit("PY", 1)[0]

        def run_gate(required="true", outcome="success", outputs=None):
            with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
                output = Path(temporary) / "output"
                environment = dict(os.environ, DOTNET_REQUIRED=required, INTEGRATION_OUTCOME=outcome,
                                   INTEGRATION_OUTPUTS=json.dumps(outputs if outputs is not None else complete),
                                   GITHUB_OUTPUT=str(output), GITHUB_STEP_SUMMARY=str(Path(temporary) / "summary.md"))
                result = subprocess.run([sys.executable, "-c", script], env=environment,
                                        capture_output=True, text=True, check=False)
                return result.returncode, output.read_text() if output.exists() else ""

        complete = {"artifact-id": "7", "artifact-name": "meridian-ci-integrations-1-1", "receipt-sha256": "a" * 64}
        code, written = run_gate()
        self.assertEqual(code, 0)
        self.assertEqual(written.splitlines(), [f"{key}={value}" for key, value in complete.items()])
        # The only accepted result without evidence: the job's own classification found a
        # docs-only pull request, so the suites never ran.
        self.assertEqual(run_gate(required="false", outcome="skipped", outputs={})[0], 0)
        for required in ("", "maybe"):
            with self.subTest(required=required):
                self.assertNotEqual(run_gate(required=required)[0], 0)
        for outcome in ("failure", "cancelled", "skipped", ""):
            with self.subTest(outcome=outcome):
                self.assertNotEqual(run_gate(outcome=outcome)[0], 0)
        for key, bad in (("artifact-id", "0"), ("artifact-name", "-bad"), ("receipt-sha256", "A" * 64)):
            with self.subTest(output=key):
                self.assertNotEqual(run_gate(outputs=dict(complete, **{key: bad}))[0], 0)
                self.assertNotEqual(run_gate(outputs={k: v for k, v in complete.items() if k != key})[0], 0)
        self.assertEqual(self.ci["jobs"]["quality-gate"]["needs"],
                         ["verify-dotnet", "verify-browser", "verify-docs-workflows"])

    def test_release_and_reuse_callers_keep_evidence_gate_outputs(self):
        # Meridian CI's integration-gate runs the suites itself, so no caller skips
        # evidence-gate: certification and release callers read its verified outputs.
        self.assertNotIn("service-backed-integrations", self.ci["jobs"])
        self.assertNotIn("caller-verifies-evidence", self.shared["on"]["workflow_call"]["inputs"])
        outputs = self.shared["on"]["workflow_call"]["outputs"]
        self.assertFalse([name for name in outputs if name.startswith("fresh-")])
        for field in ("artifact-id", "artifact-name", "receipt-sha256"):
            self.assertEqual(outputs[field]["value"], "${{ jobs.evidence-gate.outputs." + field + " }}")
        self.assertEqual(self.shared["jobs"]["evidence-gate"]["if"], "always()")

    def test_evidence_gate_accepts_docs_only_only_when_the_caller_opted_in(self):
        step = self.shared["jobs"]["evidence-gate"]["steps"][0]
        self.assertEqual(step["env"]["SKIP_WHEN_DOCS_ONLY"], "${{ inputs.skip-when-docs-only }}")
        script = step["run"].split("<<'PY'\n", 1)[1].rsplit("PY", 1)[0]

        def run_gate(fresh_outputs, opted_in="true", fresh="success", reuse="skipped"):
            with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as temporary:
                environment = dict(os.environ, FRESH_RESULT=fresh, REUSE_RESULT=reuse,
                                   FRESH_OUTPUTS=json.dumps(fresh_outputs), REUSE_OUTPUTS="{}",
                                   SKIP_WHEN_DOCS_ONLY=opted_in,
                                   GITHUB_OUTPUT=str(Path(temporary) / "output"))
                return subprocess.run([sys.executable, "-c", script], env=environment,
                                      capture_output=True, text=True, check=False).returncode

        docs_only = {"dotnet-required": "false", "artifact-id": "", "artifact-name": "", "receipt-sha256": ""}
        self.assertEqual(run_gate(docs_only), 0)
        # A caller that never opted in cannot pass without evidence, nor can a .NET change.
        self.assertNotEqual(run_gate(docs_only, opted_in="false"), 0)
        self.assertNotEqual(run_gate(dict(docs_only, **{"dotnet-required": "true"})), 0)
        self.assertNotEqual(run_gate(docs_only, fresh="failure"), 0)
        self.assertNotEqual(run_gate(docs_only, fresh="skipped", reuse="skipped"), 0)
        complete = {"dotnet-required": "true", "artifact-id": "7", "artifact-name": "meridian-ci-integrations-1-1",
                    "receipt-sha256": "a" * 64}
        self.assertEqual(run_gate(complete), 0)

    def test_reuse_requires_explicit_producer_outputs_and_validated_bytes(self):
        inputs = self.shared["on"]["workflow_call"]["inputs"]
        fields = ("artifact-id", "artifact-name", "receipt-sha256", "result")
        for field in fields:
            self.assertEqual(inputs[f"reuse-{field}"]["default"], "")
            self.assertIn(f"inputs.reuse-{field} == ''", self.job["if"])
        reuse = self.shared["jobs"]["reuse-integrations"]
        for field in fields:
            self.assertIn(f"inputs.reuse-{field} != ''", reuse["if"])
        download = next(step for step in reuse["steps"]
                        if step.get("uses", "").startswith("actions/download-artifact@"))
        self.assertEqual(download["with"]["artifact-ids"], "${{ inputs.reuse-artifact-id }}")
        self.assertNotIn("run-id", download["with"], "Reuse is restricted to this coordinated run.")
        validate = next(step for step in reuse["steps"] if step.get("id") == "receipt")
        self.assertIn("integration_evidence.py reuse", validate["run"])
        upload = next(step for step in reuse["steps"] if step.get("id") == "upload")
        self.assertNotIn("if", upload, "Never retain unvalidated evidence as a passing certification.")
        self.assertEqual(upload["with"]["retention-days"], "${{ inputs.retention-days }}")
        receipt = next(step for step in self.steps if step.get("id") == "receipt")
        # No status function means GitHub's implicit success(): receipts follow passing steps only.
        self.assertNotIn("if", receipt, "Only create passing receipts after all test/schema steps succeed.")
        outputs = self.action["outputs"]
        self.assertEqual(outputs["artifact-id"]["value"], "${{ steps.upload.outputs.artifact-id }}")
        self.assertEqual(outputs["artifact-name"]["value"], "${{ steps.receipt.outputs.artifact-name }}")
        self.assertEqual(outputs["receipt-sha256"]["value"], "${{ steps.receipt.outputs.receipt-sha256 }}")

    def test_standalone_certification_remains_fresh_and_release_passes_receipt(self):
        inputs = self.production["on"]["workflow_call"]["inputs"]
        for field in ("artifact-id", "artifact-name", "receipt-sha256", "result"):
            self.assertEqual(inputs[f"integration-{field}"]["default"], "")
        coordinator = load_workflow("desktop-installer-packaging.yml")
        production = coordinator["jobs"]["production"]
        self.assertIn("ci", production["needs"])
        for field in ("artifact-id", "artifact-name", "receipt-sha256"):
            self.assertEqual(production["with"][f"integration-{field}"],
                             "${{ needs.ci.outputs.integration-" + field + " }}")
        self.assertEqual(production["with"]["integration-result"], "${{ needs.ci.result }}")


if __name__ == "__main__":
    unittest.main()
