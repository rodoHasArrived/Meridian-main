#!/usr/bin/env bash
set -Eeuo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

export CI="${CI:-true}"
export DOTNET_CLI_TELEMETRY_OPTOUT="${DOTNET_CLI_TELEMETRY_OPTOUT:-1}"
export DOTNET_GENERATE_ASPNET_CERTIFICATE="${DOTNET_GENERATE_ASPNET_CERTIFICATE:-false}"
export DOTNET_NOLOGO="${DOTNET_NOLOGO:-true}"
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE="${DOTNET_SKIP_FIRST_TIME_EXPERIENCE:-1}"
export MERIDIAN_DISABLE_DOCKER_TESTS="${MERIDIAN_DISABLE_DOCKER_TESTS:-true}"

selected_lane="quality-gate"
local_jobs="auto"
cold_outputs=false

usage() {
  cat <<'EOF'
Usage: bash scripts/ci.sh [--lane <lane>] [--jobs <auto|1|2>] [--cold]

Local aggregates prepare browser assets before the .NET lane consumes them.
--jobs controls lane workers; --cold uses fresh .NET build outputs (dependency caches remain).

Lanes:
  quality-gate      Run the full local PR gate (default).
  verify-fast       Run .NET and browser workstation lanes.
  verify-dotnet     Run restore, format, .NET build, and .NET tests.
  verify-browser    Run dashboard install, tests, and bundle build.
  verify-docs       Run docs, source, AI, and roadmap validation.
  verify-workflows  Run lane manifest and workflow hygiene validation.
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --lane)
      if [[ $# -lt 2 ]]; then
        echo "--lane requires a value." >&2
        exit 2
      fi
      selected_lane="$2"
      shift 2
      ;;
    --jobs)
      if [[ $# -lt 2 || ! "$2" =~ ^(auto|1|2)$ ]]; then
        echo "--jobs requires auto, 1, or 2." >&2
        exit 2
      fi
      local_jobs="$2"
      shift 2
      ;;
    --cold)
      cold_outputs=true
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown argument: $1" >&2
      usage >&2
      exit 2
      ;;
  esac
done

python_cmd=""
for candidate in python3 python; do
  if command -v "$candidate" >/dev/null 2>&1; then
    # Preserve an available interpreter for an actionable report when neither
    # candidate meets the shared minimum, while preferring one that can run CI.
    if [[ -z "$python_cmd" ]]; then
      python_cmd="$candidate"
    fi
    if "$candidate" build/python/prerequisites.py --python-version-ok >/dev/null 2>&1; then
      python_cmd="$candidate"
      break
    fi
  fi
done

if [[ -z "$python_cmd" ]]; then
  echo "Python is required to check Meridian CI prerequisites." >&2
  echo "Install Python from https://www.python.org/downloads/ and add python3 or python to PATH." >&2
  exit 127
fi

# Composite runs own their children and evidence roots. Hosted leaf lanes retain
# their existing artifact paths and commands.
if [[ "$selected_lane" == "quality-gate" || "$selected_lane" == "verify-fast" ]]; then
  export MERIDIAN_CI_PYTHON="$python_cmd"
  aggregate_args=(--lane "$selected_lane" --jobs "$local_jobs")
  if [[ "$cold_outputs" == true ]]; then
    aggregate_args+=(--cold)
  fi
  exec "$python_cmd" build/scripts/ci/local_gate.py "${aggregate_args[@]}"
fi
if [[ "$local_jobs" != auto || "$cold_outputs" == true ]]; then
  echo "--jobs and --cold apply only to quality-gate and verify-fast." >&2
  exit 2
fi

# An unset shard means the complete lane. A malformed one must stop the lane rather than
# silently run everything, or nothing, under a shard's name.
parse_lane_shard() {
  local variable="$1" lane="$2" value="${!1:-}"
  if [[ -z "$value" ]]; then
    echo 0
    return
  fi
  if [[ "$selected_lane" != "$lane" ]]; then
    echo "${variable} applies only to ${lane}." >&2
    return 2
  fi
  if [[ ! "$value" =~ ^([1-9][0-9]*)/([1-9][0-9]*)$ ]] || (( BASH_REMATCH[1] > BASH_REMATCH[2] )); then
    echo "${variable} must be INDEX/TOTAL with 1 <= INDEX <= TOTAL." >&2
    return 2
  fi
  echo "${BASH_REMATCH[1]}"
}
dotnet_shard_index="$(parse_lane_shard MERIDIAN_CI_DOTNET_SHARD verify-dotnet)" || exit 2
browser_shard_index="$(parse_lane_shard MERIDIAN_CI_BROWSER_SHARD verify-browser)" || exit 2

export MERIDIAN_CI_ARTIFACT_ROOT="${MERIDIAN_CI_ARTIFACT_ROOT:-artifacts}"
if [[ -n "${MERIDIAN_CI_ISOLATION_KEY:-}" ]]; then
  # MSBuild imports these environment properties, including during dotnet format.
  # Use Meridian's layout so the QuantScript sidecar resolves the same outputs.
  export UseArtifactsOutput=false
  export MeridianBuildIsolationKey="$MERIDIAN_CI_ISOLATION_KEY"
fi
if [[ -z "${MERIDIAN_BROWSER_RESULTS_DIR:-}" ]]; then
  # The dashboard runner resolves this from src/Meridian.Ui/dashboard (npm --prefix), so a
  # relative artifact root would place browser evidence under the dashboard instead of the
  # repository-root artifacts/ tree that the shard upload and verdict read.
  case "$MERIDIAN_CI_ARTIFACT_ROOT" in
    /*) browser_results_root="$MERIDIAN_CI_ARTIFACT_ROOT" ;;
    *) browser_results_root="$PWD/$MERIDIAN_CI_ARTIFACT_ROOT" ;;
  esac
  export MERIDIAN_BROWSER_RESULTS_DIR="$browser_results_root/test-results/browser"
fi
ci_summary_dir="${MERIDIAN_CI_ARTIFACT_ROOT}/ci-summary/${selected_lane}"
ci_steps_tsv="${ci_summary_dir}/steps.tsv"
ci_summary_md="${ci_summary_dir}/summary.md"
handoff_summary_json="${ci_summary_dir}/ai-handoff-docs-automation-summary.json"
handoff_summary_md="${ci_summary_dir}/ai-handoff-docs-automation-summary.md"
mkdir -p "$ci_summary_dir" "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs" "${MERIDIAN_CI_ARTIFACT_ROOT}/test-results/dotnet"
rm -f "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/"*.log "${MERIDIAN_CI_ARTIFACT_ROOT}/test-results/dotnet/ci-dotnet-test-summary.json"
: > "$ci_steps_tsv"

write_ci_summary() {
  local status=$?
  set +e
  local summary_args=(
    --lane "$selected_lane"
    --exit-code "$status"
    --steps-tsv "$ci_steps_tsv"
    --output "$ci_summary_md"
    --dotnet-summary-json "${MERIDIAN_CI_ARTIFACT_ROOT}/test-results/dotnet/ci-dotnet-test-summary.json"
    --failed-step-report "${ci_summary_dir}/failed-step.md"
  )
  for log_path in "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/"*.log; do
    if [[ -f "$log_path" ]]; then
      summary_args+=(--build-log "$log_path")
    fi
  done
  if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    summary_args+=(--github-step-summary "$GITHUB_STEP_SUMMARY")
  fi
  "$python_cmd" build/scripts/ci/summarize-ci-artifacts.py "${summary_args[@]}" >/dev/null || true
  if [[ -n "${ci_step_log:-}" ]]; then
    rm -f "$ci_step_log"
  fi
  exit "$status"
}
trap write_ci_summary EXIT

# In GitHub Actions a failed step otherwise leaves only "Process completed with exit code 1" on
# the checks page. The running step's output is also kept (outside the uploaded artifacts) so
# that, when it fails, report-failed-step.py can annotate its finding and add it to the lane
# summary. Local runs keep their output unchanged.
# Each scripts/ci.sh process gets its own capture file. Script tests that run scripts/ci.sh inherit
# RUNNER_TEMP, and with one fixed name per lane their run_step deleted the outer lane's capture
# while its step was still running, so every failed script-test step was reported as "printed
# nothing" (cicd-optimization-029).
ci_step_log=""
if [[ "${GITHUB_ACTIONS:-}" == true ]]; then
  ci_step_log="$(mktemp "${RUNNER_TEMP:-/tmp}/meridian-ci-${selected_lane}-step.XXXXXX")"
fi
ci_failed_step_report="${ci_summary_dir}/failed-step.md"
rm -f "$ci_failed_step_report"

run_step() {
  local name="$1"
  shift
  if [[ "$ci_overlap" == true ]]; then
    start_overlapped_step "$name" "$@"
    return 0
  fi
  local start status
  start=$(date +%s)
  echo "::group::${name}"
  set +e
  if [[ -n "$ci_step_log" ]]; then
    "$@" 2>&1 | tee "$ci_step_log"
    status=${PIPESTATUS[0]}
  else
    "$@"
    status=$?
  fi
  set -e
  local end
  end=$(date +%s)
  local duration=$((end - start))
  printf '%s\t%s\t%s\n' "$name" "$status" "$duration" >> "$ci_steps_tsv"
  echo "::endgroup::"
  if [[ -n "$ci_step_log" ]]; then
    if [[ "$status" -ne 0 ]]; then
      "$python_cmd" build/scripts/ci/report-failed-step.py --annotate \
        --lane "$selected_lane" --step "$name" --exit-code "$status" \
        --log "$ci_step_log" --report "$ci_failed_step_report" || true
    fi
    rm -f "$ci_step_log"
  fi
  return "$status"
}

# Between begin_overlap and finish_overlap, run_step starts its command in the background instead of
# waiting for it. finish_overlap waits for all of them, then replays each step's output in order and
# records its own duration and exit code, so one run reports every failure among them. Only for steps
# that write nothing another of them reads. MERIDIAN_CI_OVERLAP_STATIC=1 turns it on (hosted CI);
# otherwise the same steps run one at a time, which keeps local runs inside their memory budget.
ci_overlap=false
ci_overlap_dir=""
ci_overlap_names=()
ci_overlap_pids=()

begin_overlap() {
  if [[ "${MERIDIAN_CI_OVERLAP_STATIC:-}" == 1 ]]; then
    ci_overlap_dir="$(mktemp -d)"
    ci_overlap_names=()
    ci_overlap_pids=()
    ci_overlap=true
  fi
}

start_overlapped_step() {
  local name="$1" index="${#ci_overlap_names[@]}"
  shift
  ci_overlap_names+=("$name")
  (
    set +e
    start=$(date +%s)
    "$@" > "$ci_overlap_dir/$index.log" 2>&1
    status=$?
    printf '%s %s\n' "$status" "$(($(date +%s) - start))" > "$ci_overlap_dir/$index.result"
  ) &
  ci_overlap_pids+=("$!")
}

finish_overlap() {
  [[ "$ci_overlap" == true ]] || return 0
  ci_overlap=false
  local index name status duration first_failure=0
  for index in "${!ci_overlap_names[@]}"; do
    name="${ci_overlap_names[$index]}"
    wait "${ci_overlap_pids[$index]}" || true
    # A step that was killed before it could record a result has failed.
    status=1
    duration=0
    if [[ -f "$ci_overlap_dir/$index.result" ]]; then
      read -r status duration < "$ci_overlap_dir/$index.result" || status=1
    fi
    echo "::group::${name}"
    cat "$ci_overlap_dir/$index.log" || true
    # The lane's own exit can follow a step that passed, and other steps can follow one that failed,
    # so ci_triage.step_section reads the outcome from this exact line.
    printf '\nOverlapped step finished with exit code %s.\n' "$status"
    printf '%s\t%s\t%s\n' "$name" "$status" "$duration" >> "$ci_steps_tsv"
    echo "::endgroup::"
    if [[ "$status" -ne 0 ]]; then
      if [[ -n "$ci_step_log" ]]; then
        "$python_cmd" build/scripts/ci/report-failed-step.py --annotate \
          --lane "$selected_lane" --step "$name" --exit-code "$status" \
          --log "$ci_overlap_dir/$index.log" --report "$ci_overlap_dir/$index.md" || true
        if [[ -f "$ci_overlap_dir/$index.md" ]]; then
          cat "$ci_overlap_dir/$index.md" >> "$ci_failed_step_report"
        fi
      fi
      if [[ "$first_failure" -eq 0 ]]; then
        first_failure="$status"
      fi
    fi
  done
  rm -rf "$ci_overlap_dir"
  return "$first_failure"
}

verify_toolchain_dotnet() {
  run_step "Verify .NET SDK" dotnet --info
  run_step "Verify Python" "$python_cmd" --version
}

verify_toolchain_browser() {
  run_step "Verify Node.js" node --version
  run_step "Verify npm" npm --version
  run_step "Verify Python" "$python_cmd" --version
}

verify_toolchain_docs() {
  run_step "Verify Python" "$python_cmd" --version
}

verify_dotnet() {
  # The host includes the generated workstation at MSBuild evaluation time.
  # Aggregate runs produce it in the browser lane; hosted runs download the
  # same-run artifact before entering this lane. Standalone runs prepare it.
  run_step "Prepare workstation assets for .NET" \
    "$python_cmd" build/scripts/ensure-workstation-assets.py
  verify_toolchain_dotnet

  run_step "Restore .NET solution" \
    dotnet restore Meridian.sln -p:EnableWindowsTargeting=true

  # Hosted CI runs the test roster as several runner shards (MERIDIAN_CI_DOTNET_SHARD=K/N).
  # The static checks and the web-host build are whole-tree facts, so the first shard owns
  # them once; an unsharded run, including every local run, still performs all of them.
  if [[ "$dotnet_shard_index" -le 1 ]]; then
    verify_dotnet_static
  else
    echo "Shard ${MERIDIAN_CI_DOTNET_SHARD}: static checks and the web-host build run in shard 1."
  fi

  local test_output_args=()
  if [[ -n "${MERIDIAN_CI_ISOLATION_KEY:-}" ]]; then
    test_output_args+=(--isolation-key "$MERIDIAN_CI_ISOLATION_KEY")
  fi
  run_step "Run .NET non-integration test projects" \
    "$python_cmd" build/scripts/ci/run-dotnet-ci-tests.py \
      --configuration Release \
      --filter "Category!=Integration&Category!=Performance" \
      --results-dir "${MERIDIAN_CI_ARTIFACT_ROOT}/test-results/dotnet" \
      --summary-output "${MERIDIAN_CI_ARTIFACT_ROOT}/test-results/dotnet/ci-dotnet-test-summary.md" \
      --json-output "${MERIDIAN_CI_ARTIFACT_ROOT}/test-results/dotnet/ci-dotnet-test-summary.json" "${test_output_args[@]}"
}

verify_dotnet_static() {
  run_step "Verify .NET formatting" \
    dotnet format whitespace Meridian.sln --verify-no-changes --verbosity minimal --no-restore

  run_step "Validate warning suppression inventory" \
    "$python_cmd" build/scripts/ci/check-warning-suppressions.py

  run_step "Enforce ApiClientService caller ratchet" \
    "$python_cmd" build/scripts/ci/check-apiclient-callers.py

  run_step "Enforce no-new-god-file ratchet" \
    "$python_cmd" build/scripts/ci/check-file-size.py

  run_step "Enforce consolidated-helper duplication ratchet" \
    "$python_cmd" build/scripts/ci/check-duplicate-helpers.py

  run_step "Enforce inline SHA-256 hashing ratchet" \
    "$python_cmd" build/scripts/ci/check-inline-sha256.py

  run_step "Enforce posture-environment test serialization" \
    "$python_cmd" build/scripts/ci/check-posture-env-serialization.py

  run_step "Enforce server-derived ActionOrigin at endpoints" \
    "$python_cmd" build/scripts/ci/check-action-origin-derivation.py

  run_step "Enforce declared file-store concurrency postures" \
    "$python_cmd" build/scripts/ci/check-store-concurrency-posture.py

  run_step "Enforce ledger-book-native accounting scope" \
    "$python_cmd" build/scripts/ci/check-ledger-book-scope.py

  run_step "Enforce ledger dimension coverage across surfaces" \
    "$python_cmd" build/scripts/ci/check-ledger-dimension-coverage.py

  run_step "Build web workstation .NET lane" \
    bash -c 'set -euo pipefail; dotnet build Meridian.WebWorkstation.slnf -c Release --no-restore -p:EnableWindowsTargeting=true -p:UseAppHost=false 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/web-workstation-build.log"'
}

verify_browser() {
  run_step "Validate browser evidence reader" node --test \
    src/Meridian.Ui/dashboard/scripts/vitest-evidence.test.mjs \
    src/Meridian.Ui/dashboard/scripts/merge-vitest-shards.test.mjs
  verify_toolchain_browser

  run_step "Install dashboard dependencies from lockfile" \
    bash -c 'set -euo pipefail; npm --prefix src/Meridian.Ui/dashboard ci --include=optional 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/dashboard-install.log"'

  run_step "Generate UI contracts" \
    bash -c 'set -euo pipefail; "$0" build/scripts/generate-ui-api-routes-ts.py 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/ui-api-routes-check.log"; "$0" build/scripts/generate-workspace-catalog-ts.py 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/workspace-catalog-check.log"' "$python_cmd"

  # Hosted CI runs the dashboard tests as several runner shards (MERIDIAN_CI_BROWSER_SHARD=K/N).
  # Lint, the strict typecheck and the production bundle are whole-tree facts, so the first
  # shard owns them once; an unsharded run, including every local run, still performs all.
  if [[ "$browser_shard_index" -le 1 ]]; then
    # These run before the tests because they fail in seconds to a minute and the tests take
    # about eleven. The build comes first: it opens with the five-second governance scan.
    begin_overlap
    run_step "Build dashboard bundle" \
      bash -c 'set -euo pipefail; npm --prefix src/Meridian.Ui/dashboard run build 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/dashboard-build.log"'

    run_step "Lint dashboard source" \
      bash -c 'set -euo pipefail; npm --prefix src/Meridian.Ui/dashboard run lint 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/dashboard-lint.log"'

    run_step "Enforce strictNullChecks on dashboard source" \
      bash -c 'set -euo pipefail; npm --prefix src/Meridian.Ui/dashboard run typecheck:strict 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/dashboard-typecheck-strict.log"'
    finish_overlap
  else
    echo "Shard ${MERIDIAN_CI_BROWSER_SHARD}: lint, strict typecheck and the bundle build run in shard 1."
  fi

  local test_shard_args=""
  if [[ -n "${MERIDIAN_CI_BROWSER_SHARD:-}" ]]; then
    test_shard_args=" -- --shard ${MERIDIAN_CI_BROWSER_SHARD}"
  fi
  run_step "Run dashboard tests" \
    bash -c 'set -euo pipefail; npm --prefix src/Meridian.Ui/dashboard run test'"$test_shard_args"' 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/dashboard-test.log"'

  if [[ "$browser_shard_index" -le 1 ]]; then
    # Assets are CI products. Validate the complete built tree instead of
    # requiring its hashed filenames to have been committed by a contributor.
    run_step "Validate workstation bundle" \
      "$python_cmd" build/scripts/ci/check-workstation-assets.py
  fi

}

verify_docs() {
  verify_toolchain_docs

  # TypeScript resolves an ambiguous star export by exporting neither declaration, so a
  # duplicated DTO silently disappears from '@/types' rather than conflicting.
  run_step "Validate dashboard type barrel" \
    "$python_cmd" build/scripts/ci/check-dashboard-type-barrel.py --summary

  # The barrel gate proves each TypeScript name is declared once; it cannot tell whether that
  # declaration still matches the C# record the API serialises. The dashboard casts parsed JSON to
  # its interface, so a renamed or newly-nullable C# member reaches the browser as a silently
  # missing field rather than a compile error.
  run_step "Validate C#/TypeScript contract parity" \
    "$python_cmd" build/scripts/ci/check-contract-type-parity.py

  # An alert whose expr names a series the exporter never emits can never fire, and a
  # runbook link that does not resolve strands the responder. Both used to be invisible.
  run_step "Validate observability contract" \
    "$python_cmd" build/scripts/ci/validate-observability-contract.py --summary

  # The shipped sample config is what operators copy first. A provider value that is not a
  # DataSourceKind member throws at startup because the converter fails closed, and a
  # secret-shaped key teaches users to keep credentials in JSON the sample itself disclaims.
  run_step "Validate sample config data sources" \
    "$python_cmd" build/scripts/ci/check-sample-config-datasources.py

  # The contract gate is static. It cannot tell whether a rule fires on the condition it
  # claims, which is where every monitoring regression here has actually lived, so promtool
  # runs the rule unit tests and `docker compose config` renders the deployed stacks.
  # --allow-missing-tools keeps a local run useful; CI installs both and must not pass it.
  local monitoring_tool_policy=()
  if [[ -z "${GITHUB_ACTIONS:-}" ]]; then
    monitoring_tool_policy+=(--allow-missing-tools)
  fi
  run_step "Validate monitoring deployment" \
    "$python_cmd" build/scripts/ci/validate-monitoring-deployment.py --summary "${monitoring_tool_policy[@]}"

  run_step "Validate status docs delivery claims" \
    bash -c '"$0" scripts/check_status_delivery_claims.py && "$0" -m unittest tests/scripts/test_check_status_delivery_claims.py' "$python_cmd"

  run_step "Validate status doc staleness" \
    "$python_cmd" scripts/check_status_doc_staleness.py

  run_step "Enforce no-new-raw-evidence ratchet" \
    "$python_cmd" build/scripts/ci/check-evidence-footprint.py

  # The agent validator needs PyYAML. Check for it here and name the install command
  # rather than pip-installing: this script runs against a developer's own interpreter,
  # and silently mutating it is worse than a failure that says what to do. The hosted
  # lanes install it explicitly instead.
  run_step "Check docs automation dependencies" \
    bash -c '"$0" -c "import yaml" 2>/dev/null || { echo "PyYAML is required by build/scripts/docs/validate-agent-definitions.py." >&2; echo "  $0 -m pip install --requirement build/scripts/docs/requirements.txt" >&2; exit 1; }' "$python_cmd"

  # Automatic documentation checks have one owner. The standalone documentation
  # workflow is a manual refresh; these checks must also gate every ordinary PR.
  run_step "Run docs rules engine" \
    "$python_cmd" build/scripts/docs/rules-engine.py --rules build/rules/doc-rules.yaml --summary

  run_step "Check Codex memory" \
    "$python_cmd" build/scripts/docs/check-codex-memory.py --summary
  run_step "Validate Codex task memory receipt" \
    "$python_cmd" build/scripts/docs/check-codex-memory.py --task .codex/memory/tasks/example.yml --receipt --summary
  run_step "Validate Codex goal memory receipt" \
    "$python_cmd" build/scripts/docs/check-codex-memory.py --goal .codex/memory/goals/example.yml --receipt --summary
  run_step "Run Codex memory regression tests" \
    "$python_cmd" -m unittest build.scripts.docs.tests.test_check_codex_memory

  # Keep the early validator and its regression fixtures for actionable feedback;
  # the shared generation profile also validates definitions before producing docs.
  run_step "Validate portable skill packages" \
    bash -c '"$0" build/scripts/docs/validate-skill-packages.py && "$0" -m unittest tests/scripts/test_validate_skill_packages.py' "$python_cmd"

  run_step "Validate Claude agent definitions" \
    bash -c '"$0" build/scripts/docs/validate-agent-definitions.py && "$0" -m unittest tests/scripts/test_validate_agent_definitions.py' "$python_cmd"

  run_step "Validate provider-validation script tests" \
    bash -c '"$0" -m unittest tests/scripts/test_generate_dk1_pilot_parity_packet.py && "$0" -m unittest tests/scripts/test_prepare_dk1_operator_signoff.py' "$python_cmd"

  run_step "Validate TODO registry contract" \
    bash -c '"$0" build/scripts/docs/scan-todos.py --json-output docs/status/todo-scan-results.json && "$0" build/scripts/docs/validate-todo-registry.py --scan-json docs/status/todo-scan-results.json --registry docs/source/todo-registry.json --enforce-prefix docs/source/' "$python_cmd"

  run_step "Validate AI contract drift" \
    "$python_cmd" build/scripts/docs/check-ai-contract-drift.py \
      --canonical docs/ai/contract-policy.json \
      --mirror docs/ai/copilot/contract-policy.mirror.json \
      --mirror docs/ai/claude/contract-policy.mirror.json \
      --routing-rules docs/ai/codex/prompt-route-rules.json \
      --routing-host-doc docs/ai/codex/README.md \
      --routing-host-doc docs/ai/assistant-workflow-contract.md

  run_step "Validate AI navigation freshness" \
    "$python_cmd" build/scripts/docs/check-ai-navigation-freshness.py \
      --navigation-json docs/ai/generated/repo-navigation.json \
      --max-age-days 14

  run_step "Validate lane vocabulary" \
    "$python_cmd" build/scripts/docs/check-known-lanes.py

  run_step "Validate AI handoff checklist schema" \
    "$python_cmd" build/scripts/docs/run-docs-automation.py \
      --scripts check-ai-handoff-strict,prompt-route-linter,handoff-packet-generator,check-handoff-packet-schema,check-ai-routing-parity \
      --json-output "$handoff_summary_json" \
      --summary-output "$handoff_summary_md"

  # Documentation Automation and isolated repair consume the same explicit
  # catalog. Required diagrams need the root npm toolchain as well as Python.
  run_step "Verify documentation Node.js" node --version
  run_step "Verify documentation npm" npm --version
  run_step "Install documentation diagram dependencies from lockfile" \
    bash -c 'set -euo pipefail; npm ci --no-fund --no-audit 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/docs-install.log"'

  run_step "Generate maintained documentation" \
    "$python_cmd" build/scripts/run-maintained-generation.py \
      --docs-only --report "${MERIDIAN_CI_ARTIFACT_ROOT}/docs/generation.json"

  run_step "Compare dashboard readiness deltas vs previous commit" \
    "$python_cmd" build/scripts/ci/check-doc-health-delta.py \
      --output "${MERIDIAN_CI_ARTIFACT_ROOT}/docs/dashboard-delta.json"

  run_step "Check reviewed generated documentation freshness" \
    "$python_cmd" build/scripts/ci/check-generated-output.py

  run_step "Enforce mode escalation policy" \
    "$python_cmd" build/scripts/docs/check-mode-escalation.py \
      --route-json docs/status/prompt-route-lint-report.json \
      --summary-json "$handoff_summary_json" \
      --summary

  run_step "Enforce validation-floor guard for AI/docs changes" \
    "$python_cmd" build/scripts/docs/check-validation-floor.py \
      --summary-json "$handoff_summary_json" \
      --route-json docs/status/prompt-route-lint-report.json \
      --summary

  run_step "Validate adapter readiness automation tests" \
    bash -c '"$0" -m unittest tests/scripts/test_adapter_readiness.py tests/scripts/test_render_adapter_readiness.py' "$python_cmd"

  run_step "Check provider capability matrix covers every adapter folder" \
    bash -c '"$0" build/scripts/docs/check-provider-capability-matrix.py --summary && "$0" -m unittest tests/scripts/test_check_provider_capability_matrix.py' "$python_cmd"
}

verify_workflows() {
  verify_toolchain_docs

  run_step "Validate Actions syntax with actionlint" actionlint -shellcheck= -pyflakes=
  run_step "Check script test dependencies" "$python_cmd" -c 'import yaml; import PIL'

  run_step "Validate lane manifest" \
    "$python_cmd" build/scripts/ci/check-lane-manifest.py --summary

  run_step "Validate lane vocabulary" \
    "$python_cmd" build/scripts/docs/check-known-lanes.py

  run_step "Validate workflow hygiene" \
    bash -c 'set -euo pipefail; "$0" build/scripts/ci/check-workflow-hygiene.py 2>&1 | tee "${MERIDIAN_CI_ARTIFACT_ROOT}/build-logs/workflow-hygiene.log"' "$python_cmd"

  # A skipped test reports the same green as a passing one, so every skip must name an
  # owner, a category, and a review date that expires.
  run_step "Validate test skip register" \
    "$python_cmd" build/scripts/ci/check-test-skip-register.py --summary

  # A route or task that honestly refuses because nothing implements it (501, "not executed")
  # must be owned by a roadmap row or a reasoned baseline entry, so the gap cannot go stale.
  run_step "Validate unimplemented surfaces are roadmap-tracked" \
    "$python_cmd" build/scripts/ci/check-unimplemented-surfaces.py --summary

  # Audit finding P9: ~65 of 75 tests/scripts suites were wired to no CI lane and several
  # had rotted unnoticed. The runner gates every suite except the tracked quarantine list
  # in build/scripts/ci/script-test-quarantine.json, which it prints on every run.
  # Hosted runners have four cores; Meridian CI sets four module processes. Local runs keep two.
  run_step "Run repo script test suite (quarantine-aware)" \
    "$python_cmd" build/scripts/ci/run-script-tests.py --workers "${MERIDIAN_CI_SCRIPT_TEST_WORKERS:-2}"
}

# Check the whole selected lane before its first restore, build, or dependency install.
# Doctor and setup use this same definition, including supported versions and package fixes.
run_step "Check shared prerequisites" \
  "$python_cmd" build/python/prerequisites.py --lane "$selected_lane"

case "$selected_lane" in
  verify-dotnet)
    verify_dotnet
    ;;
  verify-browser)
    verify_browser
    ;;
  verify-docs)
    verify_docs
    ;;
  verify-workflows)
    verify_workflows
    ;;
  *)
    echo "Unknown CI lane '$selected_lane'." >&2
    usage >&2
    exit 2
    ;;
esac

echo "Meridian CI lane '$selected_lane' completed successfully."
