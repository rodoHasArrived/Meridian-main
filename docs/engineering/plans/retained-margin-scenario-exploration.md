# Explore revised margin scenarios on retained baselines

**Status:** Implemented on the task branch; validation and independent human review required

**Owner:** Risk / financial scenario engineering

**Reviewed:** 2026-12-20

**Time zone:** America/Phoenix

**Baseline:** `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`

**Branch:** `codex/financial-scenario-resilience-20261220`

**Classification:** Level 2; independent human financial review required; do not merge.

## Implementation contract

The selected batch lets an analyst change hypothetical assumptions while holding the account
evidence fixed, then compare the resulting retained scenarios. It extends the existing margin
stress workflow and its linear model; it introduces no portfolio, pricing or accounting engine.

1. Execute revised scenarios and optional hypothetical proposals from a retained run's complete
   baseline set, without consulting current statement evidence. Preserve the source run ID,
   baseline values, timestamps, fingerprints and owner scope in a new run.
2. Compare explicitly selected scenarios from two retained runs only after verifying compatible
   model identity/version, identical account populations, owners, currencies and baseline
   evidence. Changed sources produce an explanation with no financial deltas.
3. Connect saved assumptions, frozen-baseline selection, revision and comparison to the browser
   Margin Control workflow through shared contracts and permissioned APIs.
4. Preserve historical artifacts under concurrent retention and cancellation. Baseline integrity
   checks precede reuse or comparison; reproducible results are required before reuse or any
   comparison deltas. Old runs remain readable without reinterpretation.

### Financial semantics and acceptance

- Inputs are retained reported account observations; shocks, financing rates and maintenance
  percentages are hypothetical assumptions. Outputs remain hypothetical model estimates.
- `LinearAccountStressModel` remains the calculation owner and its model ID/version remain
  unchanged. Supported linear positions, signed values, constant financing principal, simple
  annual interest, day-count choice, partial coverage and unsupported instruments keep their
  existing meanings and limitations.
- `SourceRunId` is optional. Omission preserves latest-evidence execution. Providing it selects
  all baselines from that retained run. Combining it with account selectors is rejected so the
  caller cannot silently change the frozen population. Revised proposals are explicit request
  inputs; previous proposals are not implicitly reapplied.
- Reuse and comparison require the current supported model version. Legacy results remain
  readable and their existing verification behavior remains available; no migration rewrites them.
- The comparison is **candidate minus reference**, per account and native currency. It evaluates
  already-retained scenarios; it does not estimate causality or attribute nonlinear effects.
  Different horizons and day-count assumptions remain inspectable, so deltas describe the whole
  selected scenarios rather than a purported isolated rate effect.
- Unknown headroom or financing remains null. Partial position coverage stays visible beside
  both results. Currency totals never combine USD with EUR or imply shared collateral/funding.
- Both retained records must be visible under the current caller's owner grants. No source ID,
  fingerprint or successful scenario grants order, transfer, borrowing, approval or posting rights.
- Cancellation before retention publishes no partial run. Once a complete artifact has been
  published, post-commit durability completes without cancelling that publication.

### Independent fixture

One synthetic USD account holds an investment reported at 150,000 and a financing principal of
50,000, with reported equity 100,000 and cash -50,000. The cash debit represents the same reported
margin loan, not a second liability. At a modeled long maintenance rate of 25%:

| Scenario | Stressed assets | Debt | Stressed equity | Maintenance | Headroom |
| --- | ---: | ---: | ---: | ---: | ---: |
| Reference: -20% | 120,000 | 50,000 | 70,000 | 30,000 | 40,000 |
| Revised: -30% on the same retained baseline | 105,000 | 50,000 | 55,000 | 26,250 | 28,750 |
| Candidate minus reference | -15,000 | 0 | -15,000 | -3,750 | -11,250 |

If later source evidence reports assets of 180,000 and equity of 130,000, a new latest-evidence
-30% scenario gives equity 76,000. It must not replace the frozen-baseline result of 55,000, and
it cannot be shown as a comparable assumption-only delta against the original run.

On a 365-day Actual/365 horizon, 50,000 principal at 5% costs 2,500; at 7.5% it costs 3,750.
When both scenarios specify these respective costs, the comparison financing-cost change is
1,250. Stressed equity excludes projected financing expense; separately reported after-financing
headroom subtracts that expense once.

### Explicit exclusions

No change to instrument classification, historical fingerprints, pricing formulas, model v3,
production limits, actual balances, accounting recognition, trading eligibility, source intake,
broker integrations, settlement calculations or database schemas. No Monte Carlo calibration,
historical factor replay, cross-currency conversion, new sensitivity engine or WPF presentation
is claimed. The shared API is available for a later desktop consumer.

## Discovery and selection

The [dated opportunity assessment](financial-scenario-opportunities-20261220.md) records the
architecture, lifecycle, independent investigative passes, fourteen financial challenges,
twenty-four opportunities, six ranked priorities, active-work overlap and rejected alternatives.
It distinguishes inspected existing functionality from tests executed for this batch.

The selected opportunities are O01–O04, with O05's retention protection. Their common user
question is: **how do changed assumptions alter modeled financial resilience when observations
are held fixed?** Current-source repricing remains the default. Frozen execution makes the
alternative explicit and comparable without duplicating financial state authority.

## Implemented behavior and ownership

| Item | Before | After / files and symbols | Acceptance and status |
| --- | --- | --- | --- |
| Frozen revision | `RunAsync` always queried current source snapshots | `MarginStressScenarioService.RetainedBaselines.cs`: `ResolveRunBaselinesAsync` resolves a server-side saved run, requires complete authorized/consistent inputs and current model, reuses its entire baseline set | No source read, source bytes unchanged, distinct output/lineage; fully implemented |
| Comparison | Saved results could be read separately without eligibility checks or paired deltas | `MarginStressScenarioService.Comparison.cs`: `CompareAsync` requires explicit scenario choices and compatible evidence; all deltas candidate minus reference | Same-source -15k equity and -11,250 headroom; incompatible runs return no deltas; fully implemented |
| Application workflow | Opening a run displayed output but did not restore authoring or fix the next baseline | Dashboard `margin-control-center-screen.stress*.tsx`, `stress-authoring.ts`, shared `WorkstationEndpoints.MarginStress.cs`, typed API/DTOs | Restore all assumptions/proposals/note, explicitly choose saved baseline, revise/retain/compare; browser/shared API implemented; desktop UI excluded |
| Historical retention | Existence check preceded replace-capable atomic writer | `MarginStressRunStore.SaveAsync` uses unique complete staging then `File.Move(..., overwrite:false)`, cleans staging, checks cancellation before publish | Concurrent same-ID saves cannot replace a result; complete winner or refusal; implemented with platform/fault-injection limits below |

The comparison returns complete reference/candidate account results alongside deltas. The
browser formats server values and shows both sets of assumptions, coverage and limitations; it
does not calculate financial outcomes. Proposals retain their existing same-run comparison and
can be restored/revised explicitly; cross-run comparison selects the account scenario outcomes,
not arbitrary proposed portfolios.

### HTTP contract

- Existing `POST /api/workstation/reconciliation/margin-control/stress-runs` accepts optional
  `sourceRunId`. Omit it for latest evidence. It must be a valid retained server ID; clients cannot
  submit replacement baseline balances. `accounts` cannot narrow a saved source population.
- New `POST /api/workstation/reconciliation/margin-control/stress-runs/compare` accepts
  `referenceRunId`, `referenceScenarioName`, `candidateRunId`, `candidateScenarioName`.
  It returns `Comparable` or `NotComparable` with explanations. The latter has empty account and
  currency delta collections. Corrupt input is a validation error; hidden/missing runs return a
  generic not-found result. Blank or MIXED account currency is not a comparable monetary unit.
  Incompatible pairs are refused before result recomputation; no financial deltas are returned.
- Existing permission, tenant/company, current owner-registry and rate-limit guards apply.
  Both saved owner sets must be visible; source selection never grants broader access.

### Operator procedure

1. Open **Margin Control → Stress scenarios (hypothetical)** and inspect the latest-evidence scope. Define shocks
   and optional financing/maintenance assumptions. Retain the initial analysis if it will be reused.
2. In retained history, open the desired run. Inspect per-account observation dates, currency,
   financial inputs, unsupported rows and model limitations.
3. Choose **Revise on this baseline**. All saved scenario
   assumptions, proposals and note populate the editor; the source run remains visible.
4. Change the assumptions and execute. Choose retention to create another write-once run.
   **Use latest account evidence** deliberately clears the frozen source choice.
5. Select a reference run/scenario and a candidate run/scenario, then **Compare scenarios**. Read the executed
   assumptions before interpreting deltas. Missing metrics remain unavailable; separate currencies
   remain separate. A refusal explains the evidence/population/model mismatch.
6. Open either original at any time. Verification remains a separate action: it checks original
   assumptions and reports current evidence drift. Neither comparison nor verification changes it.

Account/operating-context changes cancel or invalidate pending editor/result/comparison requests.
The workflow has no order, transfer, borrowing, posting, approval or production-limit command.

## Compatibility, recovery and rollback

`SourceRunId` is an optional trailing DTO field omitted from JSON when null. Existing request
constructors and latest-source behavior remain compatible. Baseline fingerprints, model v3 math,
saved original fields and legacy verify behavior are unchanged. Current model identity/version
is required for revised execution; unsupported legacy artifacts remain readable without being
rewritten or silently reinterpreted.

Rebuild assembly consumers with the shared contracts. The optional constructor extension is
source/JSON compatibility, not a promise that independently swapped old binary callers have an
unchanged constructor ABI.

Each derived run has a fresh identity and a full copy of the immutable analysis inputs, so its
calculation does not require the source file to be re-read later. Lineage identifies its origin;
it is not a mutable pointer to current financial state. Retrieval of both saved runs is sufficient
to repeat a compatible comparison, but no separate comparison artifact is persisted.

Final JSON publication is create-only. Cancellation before publication leaves no successful
partial record and staging cleanup is attempted. After the final rename, directory synchronization
finishes without caller cancellation. A disk/durability failure after rename may leave a complete
run even when the call failed; inspect retained history before retrying. Abrupt process/power loss
and post-rename disk fault injection were not demonstrated by the concurrency tests. Staging files
do not appear in the retained JSON listing.

Rollback removes the new browser/API consumers and optional-field producers without changing
financial records or database schemas. Retain the JSON history; older applications can ignore
additive lineage. Do not delete historical evidence or rewrite its model version as a rollback.

## Independent review and limitations

An independent automated reviewer traced scope checks, input/result consistency, nullable
arithmetic, financial units, source isolation, cancellation and final create-only publication.
No material backend defect was found. Its suggested blank/MIXED currency and malformed/self
lineage cases were added as direct tests. This is automated critique, not required human approval.

The model still uses reported account observations and simplified maintenance assumptions. It
does not establish actual broker requirements, available borrowing, complete source populations,
simultaneous cross-account observation times, or applicability to every non-OCC instrument.
Partial modeled results stay partial. Existing local fingerprints detect inconsistency but do
not provide externally anchored audit assurance. Neither the existing proposal model nor this
comparison includes costs, taxes or slippage. No Windows UI runtime, general Monte Carlo,
historical factor replay, nonlinear derivative portfolio stress or regulatory-capital model is
claimed by this delivery.

## Validation evidence

Validation used .NET SDK 10.0.405, Node 24.24.0 and Python 3.12.16 on Linux, synthetic statement
artifacts and isolated temporary run stores. No live account, external financial service or
production database was used. The final successful financial test run rebuilt the affected
production graph and test assembly with zero warnings/errors, then executed **168 tests: 168
passed, zero failed, zero skipped**. Its TRX counters confirm all 168 executed; this is not a
zero-test or discovery-only receipt.

### Financial and application checks

| Check | Verified result / scope |
| --- | --- |
| Retained service, linear model, proposals/cures, retention and owned HTTP workflow | 110 passing cases across the service, model, proposal, store and endpoint classes |
| Existing combined bond scenario/revaluation regression | 27 passing cases across two classes |
| Existing multi-period ALM funding stress | 16 passing cases |
| Existing daily liquidity ladder | 15 passing cases |
| New retained-exploration tests | 35 executed/passed cases in the new service partial; independently derived money, drift, ownership, compatibility, corruption, currency, missing values, legacy and cancellation assertions |
| New store tests | 3 executed/passed cases: independent concurrent stores, immutable existing ID and precancellation; included in the 168 total |
| Expanded shared HTTP tests | 3 existing tests extended and passed, including owned create/open/revise/retain/compare/reopen and 403/404 refusal paths |
| Browser/component/HTTP adapter regression | 61 passed, zero failed/skipped/pending across five files; 15 new tests; includes axe on restored/executed/compared component workflow |
| Browser production build | Passed full TypeScript, Vite (3,656 modules), 77 canonical design assets and workstation governance with zero new violations |
| Targeted TS lint | Zero errors or warnings |
| Separate contracts project | 817 executed/passed, zero failed/skipped; build succeeded with the same 492 existing XML-documentation warnings observed in the baseline contracts build |

The 35 service cases and 3 store cases are subsets of 168, not additional counts. The real HTTP
workflow exercised the shared endpoint, authorization, actual model and actual isolated JSON
store. Browser component tests used controlled API responses. A live browser connected to the
real backend was not exercised, so the two forms of evidence must not be conflated.

Exact successful financial command, from the repository root:

```bash
DOTNET_PROCESSOR_COUNT=2 DOTNET_GCHeapHardLimit=0x180000000 \
python3 build/python/cli/buildctl.py test \
  --project tests/Meridian.Tests/Meridian.Tests.csproj \
  --configuration Release --verbosity minimal \
  --profile session:scenario-baseline-tests --queue \
  --property EnableWindowsTargeting=true \
  --property BuildInParallel=false --property UseSharedCompilation=false \
  --filter 'FullyQualifiedName~MarginStress|FullyQualifiedName~LinearAccountStressModelTests|FullyQualifiedName~BondPortfolioCombinedStress|FullyQualifiedName~AssetLiabilityFundingStressTests|FullyQualifiedName~PortfolioCashLadderLiquidityTests' \
  --run-id retained-scenarios-20261220-04 \
  --results-directory artifacts/test-results \
  --logger 'trx;LogFileName=retained-scenarios.trx'
```

The receipt is `.ai/validation-runs/retained-scenarios-20261220-04.json`; the TRX is
`artifacts/test-results/retained-scenarios-20261220-04/retained-scenarios.trx`. These are local
validation artifacts, not committed financial evidence. Earlier attempts are not passes: an
intermediate test overload ambiguity was corrected; compiler processes then hit exit 137 or a
3 GiB heap limit; the 6 GiB/two-processor run compiled but exhausted workspace disk during native
dependency copy. After removing only this task's extracted SDK download and clean temporary
baseline-audit worktree, normal build/test execution completed. No analyzer, test or hook was
disabled. The successful incremental build took 20.84 seconds and the 168 tests approximately
2 seconds; these are environment observations, not product-throughput benchmarks.

The complete contracts test project also passed, with the TRX counters independently inspected:

```bash
DOTNET_PROCESSOR_COUNT=2 DOTNET_GCHeapHardLimit=0x180000000 \
python3 build/python/cli/buildctl.py test \
  --project tests/Meridian.Contracts.UnitTests/Meridian.Contracts.UnitTests.csproj \
  --configuration Release --verbosity minimal \
  --profile session:scenario-baseline-contracts --queue \
  --property EnableWindowsTargeting=true \
  --property BuildInParallel=false --property UseSharedCompilation=false \
  --run-id retained-contracts-20261220-01 \
  --results-directory artifacts/test-results \
  --logger 'trx;LogFileName=retained-contracts.trx'
```

Its receipt is `.ai/validation-runs/retained-contracts-20261220-01.json` and TRX is
`artifacts/test-results/retained-contracts-20261220-01/retained-contracts.trx`.
The two .NET runs and browser run total **1,046 passed, zero failed and zero skipped**.

Exact consolidated browser command, from `src/Meridian.Ui/dashboard`:

```bash
VITE_CONFIG_NATIVE_IGNORE_WARNING=true ./node_modules/.bin/vitest run \
  src/screens/margin-control-center-screen.stress.test.tsx \
  src/screens/margin-control-center-screen.stress-revisions.test.tsx \
  src/screens/margin-control-center-screen.stress-proposals.test.tsx \
  src/screens/margin-control-center-screen.test.tsx \
  src/lib/api.margin-stress.test.ts \
  --reporter=default --reporter=json \
  --outputFile=/workspace/scratch/c136e8e20ecc/retained-margin-vitest.json

NODE_OPTIONS=--max-old-space-size=6144 VITE_CONFIG_NATIVE_IGNORE_WARNING=true npm run build
node scripts/workstation-governance.mjs
```

Existing proposal/owning-screen tests emitted non-failing React `act` warnings; the new revision
suite did not. The default Node heap was insufficient for TypeScript; the 6 GiB build passed.
Chromium could not launch because `/usr/bin/chromium` referred to a missing binary. Playwright's
normal headless-shell download returned HTTP 403. No screenshot, viewport, live-browser or
Windows desktop result is claimed, and no unexecuted browser harness is included in the PR.

### Repository checks and limits

The complete maintained generation command ran successfully and converged in two passes:

```bash
NODE_OPTIONS=--max-old-space-size=6144 VITE_CONFIG_NATIVE_IGNORE_WARNING=true \
python3 build/python/cli/buildctl.py regen --fix
```

All required generation steps passed. The catalog's optional UML PNG/SVG rendering step could
not run because Docker is absent; that advisory is not represented as a pass. The generated
dependency-manifest change adds the four comparison DTOs and their references only. No schema
or migration is introduced. Reviewed source/README hashes were updated only for Contracts,
Risk, Ui.Shared and the browser dashboard.

The staged whole-change diff caught Markdown hard-break trailing spaces and one terminal blank
line that an unstaged-only check had not included. These were removed before publication. A final
`buildctl.py regen --fix --docs-only` refresh and separate full browser production build then
validated the final formatting-only tree; the pre-push stamp must match that exact tree.

These checks passed:

```bash
git diff --check
python3 build/scripts/ci/check-file-size.py
python3 build/scripts/ci/check-inline-sha256.py
python3 build/scripts/ci/check-test-skip-register.py
python3 build/scripts/ci/check-dashboard-type-barrel.py
python3 build/scripts/ci/check-duplicate-helpers.py
python3 build/scripts/docs/check-doc-route-citations.py --summary
python3 build/scripts/docs/validate-docs-structure.py --top-level engineering --summary
```

Touched C# whitespace verification passed. Documentation structure validation retained 122
existing lifecycle warnings. Global `python3 build/scripts/docs/validate-doc-hashes.py` remains
red: 41 errors outside the four reviewed modules. A pristine worktree at the reviewed baseline
reported 49 errors; comparing the error messages found no new error category from this batch.
The baseline worktree was subsequently removed for disk space, with both validation logs retained.
Unrelated reviewed hashes were not automatically refreshed or falsely attested.

The full solution suite, Windows Desktop Build, real-browser rendering, Docker-dependent
PostgreSQL/integration lanes, abrupt-power-loss and post-rename disk-fault injection were not run
locally. No migration exists to apply. Hosted Meridian CI, CodeQL, Golden Path, Demo Smoke and
other required workflows must be read from their exact published-head results; local targeted
passes do not imply those workflows passed. Independent human review remains required.

### Main movement and final overlap review

Main advanced during the task through #4480 and #4482 to
`7570ddb87d4b286593cb4a8fc9286053e81e7339`. A fresh fetch and diff against the reviewed baseline
found 55 changed paths; only generated `database/manifest/dependencies.json` overlaps exactly
with this batch. These Security Master/backtesting changes were not silently incorporated into
the tested task tree. Integration with current main must preserve both sets of generated
dependencies and run the hosted checks.

The final open-PR inventory contained 14 PRs. Project-level overlaps to preserve in the PR body:
#4428, #4443, #4408, #4479, #4448, #4470, #4469, #4466, #4427, #4396, #4410, #4377 and #4382.
#4383 overlaps only the test project. No open PR owns the selected Risk scenario files.
Additive route/export registries, READMEs and generated manifests still require normal merge
review. `buildctl.py pr-overlap` accepted the connector-derived snapshot, reported these overlaps
and found no removed type declarations or central package versions.
