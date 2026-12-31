#!/usr/bin/env python3
"""Build and repeat offline provider certification on an exact, clean checkout.

Restore and workstation asset preparation are prerequisites. Execution uses synthetic
loopback endpoints. The output retains stable results separately from measured timings.
Use --reproduce PACKET to rerun the exact source revision of a retained result.
"""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import math
import os
from pathlib import Path
import re
import statistics
import subprocess
import time
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
PROJECT = "tests/Meridian.Tests/Meridian.Tests.csproj"
FILTER = "FullyQualifiedName~Providers.Simulation|FullyQualifiedName~.WireMock_"
EXECUTION_PROJECT = "tests/Meridian.Execution.Tests/Meridian.Execution.Tests.csproj"
SUITES = ((PROJECT, FILTER, "providers"),
          (EXECUTION_PROJECT, "FullyQualifiedName~ProviderSimulationRecoveryTests|FullyQualifiedName~AccountInfoEvidenceSerializationTests", "execution"))
BENCHMARK = ROOT / "tests/Meridian.Tests/Infrastructure/Providers/Simulation/ProviderSimulationBenchmarkTests.cs"
OUTCOMES = {"Passed", "Failed", "Incomplete", "Unsupported", "NotApplicable", "Cancelled", "InfrastructureFailure", "NotEvaluated"}
PURPOSES = {"CapabilityCertification", "NegativeControl", "TransportAssessment"}
NOTICE = "SYNTHETIC OR REVIEWED REPLAY — OFFLINE TEST EVIDENCE ONLY"
# The C# probes own the financial checks. Pin the retained shape independently
# so a missing control, relabelled provider or optional failure cannot improve it.
REQUEST_PLANS = {
    "ibkr": ("IBHistoricalDataProvider", "tws-adjusted-last"),
    "openfigi": ("OpenFigiClient", "mapping-v3"),
    "alphavantage": ("AlphaVantageHistoricalDataProvider", "daily-adjusted"),
    "twelvedata": ("TwelveDataHistoricalDataProvider", "daily-splits"),
    "fred": ("FredHistoricalDataProvider", "sofr-vintage"),
}
PLAN_CONTROLS = {
    "endpoint-measurement", "instrument-class", "credential-entitlement", "parameters",
    "date-window", "credential-batch-limit", "budget-reservation", "economic-basis",
    "pagination-progress", "cancellation-partial", "response-identity", "durable-evidence",
}
EXPECTED_PACKET_ROSTER = {
    "alpaca-historical-v1": "CapabilityCertification",
    "polygon-historical-v1": "CapabilityCertification",
    "polygon-options-v1": "CapabilityCertification",
    "alpaca-standard-options-v1": "CapabilityCertification",
    "fred-contractual-fixing-v1": "CapabilityCertification",
    "edgar-discovery-v1": "CapabilityCertification",
    "declarative-acquisition-v1": "CapabilityCertification",
    "alpaca-brokerage-http-v1": "CapabilityCertification",
    "alpaca-corporate-actions-v1": "CapabilityCertification",
    "bank-transactions-balances-v1": "CapabilityCertification",
    "openfigi-bond-identity-v1": "CapabilityCertification",
    "configuration-authored-scenario-v1": "CapabilityCertification",
    "alpaca-streaming-v1": "CapabilityCertification",
    "cross-provider-reconciliation-v1": "CapabilityCertification",
    "preferred-reviewed-distribution-v1": "CapabilityCertification",
    "fixed-income-independent-oracle-v1": "CapabilityCertification",
    "edgar-admission-known-defects-v1": "NegativeControl",
    "alpaca-contract-known-defects-v1": "NegativeControl",
    "native-transports-v1": "TransportAssessment",
    **{name + "-request-plan-v1": "TransportAssessment" for name in REQUEST_PLANS},
}


def marked_lines(source: str, marker: str) -> int:
    block = source.split(f"// AUTHORING_{marker}_START", 1)[1].split(f"// AUTHORING_{marker}_END", 1)[0]
    return sum(bool(line.strip()) and not line.strip().startswith("//") for line in block.splitlines())


def unique_object(pairs: list[tuple]) -> dict:
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate JSON field in certification evidence")
        result[key] = value
    return result


def members(value, required: str, optional: str = "") -> None:
    required_names, optional_names = set(required.split()), set(optional.split())
    if not isinstance(value, dict) or not required_names <= value.keys() or value.keys() - required_names - optional_names:
        raise ValueError("Missing or unknown certification field")


def token(value) -> bool:
    return isinstance(value, str) and re.fullmatch(r"[A-Za-z0-9_.-]{1,120}", value) is not None


def hex_digest(value, length=64) -> bool:
    return isinstance(value, str) and re.fullmatch(r"[a-fA-F0-9]{" + str(length) + r"}", value) is not None


def content_revision(value) -> bool:
    return isinstance(value, str) and hex_digest(value.removeprefix("sha256:"))


def utc_time(value) -> datetime:
    if not isinstance(value, str):
        raise ValueError("Certification time must be explicit UTC")
    try:
        result = datetime.fromisoformat(value)
    except ValueError as exc:
        raise ValueError("Invalid certification time") from exc
    if result.utcoffset() != timezone.utc.utcoffset(result) or result == datetime.min.replace(tzinfo=timezone.utc):
        raise ValueError("Certification time must be explicit UTC")
    return result


def seed(value) -> bool:
    return type(value) is int and 0 <= value <= 18_446_744_073_709_551_615


def validate_scope(scope: dict, revision: str) -> None:
    members(scope, "ProviderImplementation AdapterVersion ConnectorRevision SourceSchema Feed FrameworkVersion CatalogVersion Environment SimulationClock Seed EvidenceKind DependencyVersions", "ValidThroughUtc")
    if scope["AdapterVersion"] != revision or not hex_digest(revision, 40) or scope["EvidenceKind"] not in {"Synthetic", "ReviewedReplay"}:
        raise ValueError("Offline evidence cannot certify a different adapter revision or live connectivity")
    if any(not token(scope[name]) for name in ("ProviderImplementation", "SourceSchema", "Feed", "FrameworkVersion", "CatalogVersion", "Environment")):
        raise ValueError("Invalid certification scope")
    if scope["ConnectorRevision"] is not None and not content_revision(scope["ConnectorRevision"]):
        raise ValueError("Invalid connector revision")
    dependencies = scope["DependencyVersions"]
    if not isinstance(dependencies, dict) or not 1 <= len(dependencies) <= 32 or any(not token(k) or not token(v) for k, v in dependencies.items()) or not seed(scope["Seed"]):
        raise ValueError("Missing or invalid certification dependencies or seed")
    utc_time(scope["SimulationClock"])
    if scope.get("ValidThroughUtc") is not None:
        utc_time(scope["ValidThroughUtc"])


def validate_scenario(scenario: dict) -> None:
    members(scenario, "Id Version Digest Seed ClockUtc")
    if not token(scenario["Id"]) or type(scenario["Version"]) is not int or scenario["Version"] <= 0 or not hex_digest(scenario["Digest"]) or not seed(scenario["Seed"]):
        raise ValueError("Invalid scenario reference")
    utc_time(scenario["ClockUtc"])


def validate_execution(execution, evidence: list[dict]) -> None:
    if execution is None:
        return
    members(execution, "StartedAtUtc CompletedAtUtc ElapsedMilliseconds Probes")
    if utc_time(execution["CompletedAtUtc"]) < utc_time(execution["StartedAtUtc"]):
        raise ValueError("Invalid certification execution interval")
    probes = execution["Probes"]
    if not isinstance(probes, list) or len(probes) > len(evidence):
        raise ValueError("Invalid certification execution roster")
    names = set()
    for probe in probes:
        members(probe, "Probe ElapsedMilliseconds")
        if probe["Probe"] in names or not any(item["Probe"] == probe["Probe"] for item in evidence):
            raise ValueError("Unknown or duplicate execution probe")
        names.add(probe["Probe"])
    for value in [execution["ElapsedMilliseconds"]] + [probe["ElapsedMilliseconds"] for probe in probes]:
        if type(value) not in (int, float) or not math.isfinite(value) or value < 0:
            raise ValueError("Invalid measured certification duration")


def validate_evidence(item: dict, directory: Path) -> None:
    members(item, "Probe Outcome Code", "ScenarioDigest ReceiptId ExpectedDigest ActualDigest Scenario ConnectorRevision Artifacts Scenarios")
    if not token(item["Probe"]) or not token(item["Code"]) or item["Outcome"] not in OUTCOMES:
        raise ValueError("Invalid probe identity, code or outcome")
    fixture = item.get("ScenarioDigest")
    if (fixture is not None and not hex_digest(fixture)) or (item["Outcome"] == "Passed" and fixture is None):
        raise ValueError("Passing evidence must bind a scenario or independent fixture")
    expected, actual = item.get("ExpectedDigest"), item.get("ActualDigest")
    if (expected is None) != (actual is None) or (expected is not None and (not hex_digest(expected) or not hex_digest(actual))):
        raise ValueError("Invalid independent expected or observed digest")
    for name in ("ReceiptId", "ConnectorRevision"):
        if item.get(name) is not None and not content_revision(item[name]):
            raise ValueError("Invalid retained evidence identity")
    scenario, scenarios = item.get("Scenario"), item.get("Scenarios")
    if scenario is not None:
        validate_scenario(scenario)
        if scenario["Digest"] != fixture:
            raise ValueError("Scenario reference differs from its evidence digest")
    if scenarios is not None:
        if scenario is not None or not isinstance(scenarios, list) or not 2 <= len(scenarios) <= 8:
            raise ValueError("Invalid composite scenario evidence")
        for reference in scenarios:
            validate_scenario(reference)
        if len({reference["Id"] for reference in scenarios}) != len(scenarios):
            raise ValueError("Duplicate composite scenario identity")
        # This is the same compact ordered projection used by ScenarioGroupDigest.
        normalized = [{key: reference[key] for key in ("Id", "Version", "Digest", "Seed", "ClockUtc")}
                      for reference in sorted(scenarios, key=lambda reference: reference["Id"])]
        if hashlib.sha256(json.dumps(normalized, separators=(",", ":")).encode()).hexdigest() != fixture:
            raise ValueError("Composite scenario digest differs from its retained inputs")
    artifacts = item.get("Artifacts")
    if artifacts is not None and (not isinstance(artifacts, list) or not 1 <= len(artifacts) <= 8):
        raise ValueError("Invalid retained evidence roster")
    kinds = set()
    for artifact in artifacts or []:
        members(artifact, "Kind Digest RelativePath")
        kind, artifact_digest = artifact["Kind"], artifact["Digest"]
        if kind not in {"acquisition-receipt", "connector-revision", "scenario"} or kind in kinds or not hex_digest(artifact_digest) or artifact_digest != artifact_digest.lower() or artifact["RelativePath"] != f"evidence/{artifact_digest}.json":
            raise ValueError("Invalid evidence artifact kind, digest or path")
        kinds.add(kind)
        artifact_path = directory / artifact["RelativePath"]
        if not artifact_path.is_file() or not 0 < artifact_path.stat().st_size <= 1_048_576:
            raise ValueError("Missing or oversized retained evidence artifact")
        if hashlib.sha256(artifact_path.read_bytes()).hexdigest() != artifact_digest:
            raise ValueError("Retained evidence artifact changed")
    if (item.get("ReceiptId") is not None) != ("acquisition-receipt" in kinds) or (item.get("ConnectorRevision") is not None) != ("connector-revision" in kinds):
        raise ValueError("Receipt and connector identities must resolve to retained artifacts")


def property_json(text: str, key: str) -> str:
    """Preserve the serializer's exact report bytes when verifying its stable digest."""
    decoder = json.JSONDecoder()
    offset = text.index("{") + 1
    while True:
        while text[offset].isspace() or text[offset] == ",":
            offset += 1
        if text[offset] == "}":
            raise ValueError("Missing packet property")
        name, offset = decoder.raw_decode(text, offset)
        while text[offset].isspace():
            offset += 1
        if text[offset] != ":":
            raise ValueError("Invalid packet property")
        offset += 1
        while text[offset].isspace():
            offset += 1
        start = offset
        _, offset = decoder.raw_decode(text, offset)
        if name == key:
            return text[start:offset]


def aggregate_outcome(requirements: list[dict], evidence: list[dict]) -> str:
    by_probe = {item["Probe"]: item["Outcome"] for item in evidence}
    for item in requirements:
        if not isinstance(item.get("Mandatory"), bool) or not isinstance(item.get("Applicable"), bool):
            raise ValueError("Invalid requirement applicability")
        if (by_probe[item["Probe"]] == "NotApplicable") != (not item["Applicable"]):
            raise ValueError("Evidence changed requirement applicability")
    outcomes = [by_probe[item["Probe"]] for item in requirements if item["Mandatory"] and item["Applicable"]]
    if not outcomes:
        return "NotApplicable"
    for outcome in ("Failed", "InfrastructureFailure", "Cancelled"):
        if outcome in outcomes:
            return outcome
    if all(outcome == "Unsupported" for outcome in outcomes):
        return "Unsupported"
    return "Passed" if all(outcome == "Passed" for outcome in outcomes) else "Incomplete"


def validate_request_plan(report: dict, directory: Path) -> None:
    provider = report["Capability"].removesuffix("-request-plan-v1")
    scope = report["Scope"]
    if (provider not in REQUEST_PLANS or report["Purpose"] != "TransportAssessment"
            or scope["EvidenceKind"] != "Synthetic" or scope["SourceSchema"] != "request-plan-v1"
            or (scope["ProviderImplementation"], scope["Feed"]) != REQUEST_PLANS[provider]):
        raise ValueError("Request plan scope mismatch")
    excluded = {"date-window", "economic-basis"} if provider == "openfigi" else {"credential-batch-limit"}
    if ({item["Probe"] for item in report["Requirements"]} != PLAN_CONTROLS
            or any(not item["Mandatory"] or item["Applicable"] != (item["Probe"] not in excluded)
                   for item in report["Requirements"])):
        raise ValueError("Request plan control roster mismatch")
    evidence = {item["Probe"]: item for item in report["Evidence"]}
    if evidence["credential-entitlement"]["Outcome"] == "Passed":
        raise ValueError("Offline request plan cannot prove live entitlement")
    # A failed fixture may stop before it has any observations. Even one
    # successful assertion requires the matching, content-addressed artifact.
    if not any(item["Outcome"] == "Passed" for item in evidence.values()):
        return
    artifacts = evidence["durable-evidence"].get("Artifacts") or []
    if len(artifacts) != 1 or artifacts[0]["Kind"] != "scenario":
        raise ValueError("Missing request plan artifact")
    artifact = artifacts[0]
    if any(item.get("ScenarioDigest") != artifact["Digest"] for name, item in evidence.items() if name not in excluded):
        raise ValueError("Request plan observation digest mismatch")
    facts = json.loads((directory / artifact["RelativePath"]).read_bytes(), object_pairs_hook=unique_object)
    members(facts, "provider AdapterVersion Feed fixtures observations")
    if (facts["provider"] != provider or facts["AdapterVersion"] != scope["AdapterVersion"]
            or facts["Feed"] != scope["Feed"] or not isinstance(facts["fixtures"], list)
            or not isinstance(facts["observations"], list) or not 1 <= len(facts["fixtures"]) <= 8
            or len(facts["fixtures"]) != len(facts["observations"])
            or not all(hex_digest(value) for value in facts["fixtures"] + facts["observations"])):
        raise ValueError("Invalid request plan observations")


def packet_summary(path: Path, revision: str) -> dict:
    if not 0 < path.stat().st_size <= 1_048_576:
        raise ValueError("Certification packet size is invalid")
    raw = path.read_bytes()
    digest = hashlib.sha256(raw).hexdigest()
    if path.stem != digest:
        raise ValueError("Certification packet digest mismatch")
    packet = json.loads(raw, object_pairs_hook=unique_object)
    members(packet, "SchemaVersion Notice SourceRevision ResultDigest Report", "Execution")
    if type(packet["SchemaVersion"]) is not int or packet["SchemaVersion"] != 2 or packet["SourceRevision"] != revision or packet["Notice"] != NOTICE:
        raise ValueError("Certification packet has another schema or checkout revision")
    result_digest = packet.get("ResultDigest", "")
    if not re.fullmatch(r"[a-f0-9]{64}", result_digest):
        raise ValueError("Invalid stable result digest")
    text = raw.decode("utf-8")
    newline = "\r\n" if "\r\n" in text else "\n"
    stable = '{' + newline + '  "SourceRevision": "' + revision + '",' + newline + '  "Report": ' + property_json(text, "Report") + newline + '}'
    if hashlib.sha256(stable.encode("utf-8")).hexdigest() != result_digest:
        raise ValueError("Certification stable result digest mismatch")
    report = packet["Report"]
    members(report, "Capability Evidence Requirements Scope Purpose Outcome")
    if not token(report["Capability"]):
        raise ValueError("Invalid certification capability")
    if report.get("Purpose") not in PURPOSES or report.get("Outcome") not in OUTCOMES:
        raise ValueError("Invalid certification purpose or result")
    evidence, requirements = report["Evidence"], report["Requirements"]
    if not isinstance(evidence, list) or not isinstance(requirements, list) or not evidence or len(evidence) > 256 or len(evidence) != len(requirements):
        raise ValueError("Missing certification requirements or evidence")
    for item in evidence:
        validate_evidence(item, path.parent)
    for item in requirements:
        members(item, "Probe Mandatory Applicable")
        if not token(item["Probe"]):
            raise ValueError("Invalid requirement identity")
    evidence_names = [item["Probe"] for item in evidence]
    required_names = [item["Probe"] for item in requirements]
    if len(set(evidence_names)) != len(evidence_names) or set(evidence_names) != set(required_names):
        raise ValueError("Duplicate or missing requirement evidence")
    if aggregate_outcome(requirements, evidence) != report["Outcome"]:
        raise ValueError("Reported certification outcome contradicts its mandatory evidence")
    scope = report["Scope"]
    validate_scope(scope, revision)
    validate_execution(packet.get("Execution"), evidence)
    if report["Capability"].endswith("-request-plan-v1"):
        validate_request_plan(report, path.parent)
    return {"digest": digest, "resultDigest": result_digest, "capability": report["Capability"],
            "purpose": report["Purpose"], "outcome": report["Outcome"], "evidence": evidence,
            "scope": scope, "execution": packet.get("Execution")}


def validate_packet_roster(packets: list[dict]) -> None:
    retained, duplicates = {}, set()
    for packet in packets:
        capability = packet["capability"]
        if capability in retained:
            duplicates.add(capability)
        retained[capability] = packet["purpose"]
    issues = []
    for label, names in (("missing", EXPECTED_PACKET_ROSTER.keys() - retained.keys()),
                         ("unexpected", retained.keys() - EXPECTED_PACKET_ROSTER.keys()),
                         ("duplicate", duplicates)):
        if names:
            issues.append(label + ": " + ", ".join(sorted(names)))
    for capability in sorted(retained.keys() & EXPECTED_PACKET_ROSTER.keys()):
        if retained[capability] != EXPECTED_PACKET_ROSTER[capability]:
            issues.append(f"wrong purpose: {capability} expected {EXPECTED_PACKET_ROSTER[capability]}, got {retained[capability]}")
    if issues:
        raise ValueError("Certification packet roster mismatch; " + "; ".join(issues))


def negative_controls_passed(packets: list[dict]) -> bool:
    controls = [packet for packet in packets if packet["purpose"] == "NegativeControl"]
    # A control passes when the adapter rejects its invalid input as expected.
    return bool(controls) and all(
        packet["outcome"] == "Passed" and all(probe["Outcome"] == "Passed" for probe in packet["evidence"])
        for packet in controls
    )


def summarize_run(directory: Path, revision: str, code: int, seconds: float) -> dict:
    packets = [packet_summary(path, revision) for path in sorted(directory.glob("*.json"))
               if path.name != "paired-transport-metrics.json"]
    validate_packet_roster(packets)
    metrics_path = directory / "paired-transport-metrics.json"
    metrics = json.loads(metrics_path.read_text()) if metrics_path.is_file() else None
    if metrics and metrics["sourceRevision"] != revision:
        raise ValueError("Benchmark is from another checkout")
    counts: dict[str, int] = {}
    aggregate_executed = False
    execution_results = []
    for trx in directory.glob("*.trx"):
        tree = ET.parse(trx)
        for element in tree.findall(".//{*}UnitTestResult"):
            result = element.attrib.get("outcome", "Unknown")
            counts[result] = counts.get(result, 0) + 1
            if element.attrib.get("testName", "").endswith("AggregateProviderCertificationTests.RequiredProviderRoster_ProducesDurableOfflineReport"):
                aggregate_executed = result == "Passed"
            if "ProviderSimulationRecoveryTests." in element.attrib.get("testName", ""):
                execution_results.append(result)
    return {"exitCode": code, "elapsedSeconds": seconds, "testCounts": counts,
            "aggregateExecuted": aggregate_executed,
            "executionSuitePassed": bool(execution_results) and all(result == "Passed" for result in execution_results),
            "packets": packets, "pairedMetrics": metrics}


def untracked_source_files(paths: list[str]) -> list[str]:
    # Fixture formats and imported build inputs are open-ended. Restricting known source
    # roots to a suffix allowlist previously missed CSV/text fixtures and response files.
    roots = ("src/", "tests/", "build/", "scripts/", ".github/", "config/", ".config/")
    root_inputs = {"global.json", "nuget.config", "directory.build.rsp", "directory.build.props", "directory.build.targets", "directory.packages.props", ".editorconfig"}
    return [path for path in paths if path.startswith(roots)
            or ("/" not in path and (path.lower() in root_inputs or Path(path).suffix.lower() in {".props", ".targets", ".rsp"}))]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--configuration", choices=("Debug", "Release"), default="Release")
    parser.add_argument("--repeats", type=int, default=2, choices=range(2, 6))
    parser.add_argument("--ibapi-smoke", action="store_true", help="Exercise IBKR through the offline smoke socket. Restore with EnableIbApiSmoke=true first.")
    parser.add_argument("--require-certified", action="store_true", help="Also require every assessed transport to pass.")
    parser.add_argument("--reproduce", type=Path, help="Rerun the exact checkout and stable result named by a retained packet.")
    args = parser.parse_args()
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    dirty = subprocess.check_output(["git", "status", "--porcelain", "--untracked-files=no"], cwd=ROOT, text=True)
    untracked = subprocess.check_output(["git", "ls-files", "--others", "--exclude-standard"], cwd=ROOT, text=True).splitlines()
    untracked_sources = untracked_source_files(untracked)
    if dirty or untracked_sources:
        details = [f"tracked: {line!r}" for line in dirty.splitlines()]
        details.extend(f"untracked source: {path!r}" for path in untracked_sources)
        parser.error("Source changes are not committed; certification requires an exact clean revision, "
                     "including untracked source inputs.\n" + "\n".join(details))
    replay = packet_summary(args.reproduce.resolve(), revision) if args.reproduce else None
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    # Always build the named checkout. --no-build previously allowed stale binaries to inherit HEAD.
    mode = ["-p:EnableIbApiSmoke=true"] if args.ibapi_smoke else []
    for project, _, _ in SUITES:
        result = subprocess.run(["dotnet", "build", project, *mode, "--no-restore", "-c", args.configuration,
                                 "-p:EnableWindowsTargeting=true", "-m:1", "-p:UseSharedCompilation=false",
                                 "-nodeReuse:false"], cwd=ROOT)
        if result.returncode:
            (output / "summary.json").write_text(json.dumps({"sourceRevision": revision, "outcome": "InfrastructureFailure",
                                                           "project": project, "buildExitCode": result.returncode}, indent=2) + "\n")
            return result.returncode
    runs = []
    for index in range(args.repeats):
        directory = output / f"run-{index + 1}"
        directory.mkdir()
        env = os.environ.copy()
        env["MERIDIAN_PROVIDER_CERTIFICATION_DIR"] = str(directory)
        env["MERIDIAN_PROVIDER_CERTIFICATION_SHA"] = revision
        for key in list(env):
            if key.startswith(("ALPACA_", "APCA_", "POLYGON_", "FRED_", "PLAID_", "SEC_", "OPENFIGI_")):
                del env[key]
        start = time.perf_counter()
        exit_code = 0
        for project, test_filter, label in SUITES:
            result = subprocess.run(["dotnet", "test", project, *mode, "--no-build", "--no-restore", "-c", args.configuration,
                                     "--filter", test_filter, "--results-directory", str(directory),
                                     "--logger", f"trx;LogFileName={label}-certification.trx"], cwd=ROOT, env=env)
            exit_code = exit_code or result.returncode
        runs.append(summarize_run(directory, revision, exit_code, time.perf_counter() - start))
    stable_sets = [sorted((p["capability"], p["purpose"], p["resultDigest"]) for p in run["packets"]) for run in runs]
    reproducible = bool(stable_sets[0]) and all(items == stable_sets[0] for items in stable_sets)
    samples = [sample for run in runs if run["pairedMetrics"] for sample in run["pairedMetrics"]["samples"]]
    medians = {name: statistics.median(s["Milliseconds"] for s in samples if s["Transport"] == name)
               for name in ("scripted", "wiremock") if any(s["Transport"] == name for s in samples)}
    outcomes = [{(s["Case"], s["Transport"], s["Repeat"], s["ScenarioDigest"], json.dumps(s["Observed"], sort_keys=True))
                 for s in run["pairedMetrics"]["samples"]} if run["pairedMetrics"] else set() for run in runs]
    pairs_reproduced = all(len(items) == 12 and items == outcomes[0] for items in outcomes)
    executed = all(run["exitCode"] == 0 and run["aggregateExecuted"] and run["executionSuitePassed"] and run["testCounts"].get("Passed", 0) > 0
                   and not any(count for name, count in run["testCounts"].items() if name != "Passed") for run in runs)
    required_pass = all(any(p["purpose"] == "CapabilityCertification" for p in run["packets"])
                        and all(p["outcome"] == "Passed" for p in run["packets"] if p["purpose"] == "CapabilityCertification") for run in runs)
    controls_pass = all(negative_controls_passed(run["packets"]) for run in runs)
    all_assessed_pass = all(p["outcome"] == "Passed" for run in runs for p in run["packets"] if p["purpose"] != "NegativeControl")
    replay_reproduced = replay is None or all(any(p["capability"] == replay["capability"] and p["resultDigest"] == replay["resultDigest"]
                                                for p in run["packets"]) for run in runs)
    source = BENCHMARK.read_text(encoding="utf-8")
    plans = {packet["capability"]: {"outcome": packet["outcome"],
             "controls": {e["Probe"]: e["Outcome"] for e in packet["evidence"]}}
             for packet in runs[0]["packets"] if packet["capability"].endswith("-request-plan-v1")} if reproducible else None
    summary = {"schemaVersion": 2, "requestPlans": plans, "ibApiSmoke": args.ibapi_smoke, "notice": "SYNTHETIC TEST EVIDENCE ONLY", "sourceRevision": revision,
               "runs": runs, "stableResultDigestsReproduced": reproducible, "pairedOutcomesReproduced": pairs_reproduced,
               "requiredCapabilitiesPassed": required_pass, "negativeControlsDetected": controls_pass,
               "requestedFailureReproduced": replay_reproduced, "allAssessedCapabilitiesPassed": all_assessed_pass,
               "pairedMedianMilliseconds": medians,
               "authoringProxyNonblankLines": {"scripted": marked_lines(source, "BASELINE"), "wiremock": marked_lines(source, "WIREMOCK")},
               "authoringTimeMinutes": None,
               "limitations": "The source-line proxy excludes shared framework/fixture/adapter code. Timings are measured execution, never human authoring time. Synthetic runs do not establish live-provider compatibility."}
    (output / "summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    return 0 if executed and reproducible and pairs_reproduced and required_pass and controls_pass and replay_reproduced and (not args.require_certified or all_assessed_pass) else 1


if __name__ == "__main__":
    raise SystemExit(main())
