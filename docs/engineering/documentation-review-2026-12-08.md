# Documentation review — 2026-12-08

**Status:** dated review; selected corrections verified against source within the stated scope
**Owner:** core-team
**Reviewed:** 2026-12-08

This record reviews documentation at `origin/main` `34a51890` (PR #4064). It is not a roadmap and
changes no delivery status; the [roadmap registry](../roadmap/README.md) stays authoritative. The
root README had just been rebuilt (#4061, #4064), so this pass concentrated on the documents behind
it.

## Assessment

The documentation system is extensive and well governed: audience lanes, registries, generated
views with freshness checks, and consistent "implemented is not accepted" language. Its weaknesses
were drift in hand-written reference and architecture pages and gaps where nothing checks prose
against source:

- Architecture diagrams had dependency arrows that contradicted the project files.
- One documented CLI command (`--recommend-providers`) has no implementation, and appeared in the
  root README.
- Some financial documentation described superseded or narrower behavior than the code enforces.
- About a dozen active pages still instructed contributors to move retired material into
  `archive/docs/`, which was removed on 2026-11-25.
- No document listed the host's full command-line surface, and no check tied documented flags to
  source.

Method: five read-only passes (setup and configuration, providers, architecture, accounting, testing
and CI), each run by an AI agent. They are not independent human review. Every finding acted on
below was re-checked against the named source file before editing.

## Corrections made

| Area | Correction | Source checked |
| --- | --- | --- |
| CLI | `--recommend-providers` removed from README, HELP and Common Workflows examples; documented as parsed but unhandled. Default market-data source corrected to `Synthetic` | `CliArguments.cs` (no consumer of `RecommendProviders`), `AppConfig.cs` |
| Demo security posture | Start guide now states that the demo sets `MDC_AUTH_MODE=optional` and `MDC_ANONYMOUS_ROLE=Admin` when unset, binds to loopback, and exits 3 when not seeded | `DemoWorkspaceCli.cs` |
| Environment | `MDC_SYNTHETIC_MODE` maps to `Synthetic:Enabled`; `MDC_AUTH_MODE` values and defaults; `MERIDIAN_DEMO` added | `ConfigEnvironmentOverride.cs`, `AuthenticationMode.cs`, `DemoWorkspaceLayout.cs` |
| Architecture | Layer graph re-derived from `ProjectReference` items (UI arrows reversed, `Meridian.Ui` is a folder, WPF and Application edges completed); module-map arrows from Application to Execution, Reporting and UI removed; nonexistent `BoundedChannelPolicy` replaced with `EventPipelinePolicy` presets; seventh export profile (`runmat`); ProviderSdk namespace count 29 | `src/*/*.csproj`, `EventPipelinePolicy.cs`, `ExportProfile.cs` |
| Providers | Capability matrix covers 24 adapter folders including `Ecb` and `NewYorkFed`; StockSharp hook described as resolving a type absent from this repository; Polygon streaming has no depth; adapter paths and NYSE client corrected; five search providers added; validation matrix no longer routes to an archived board or a missing table; order-terms refusal (#4032) added to Alpaca and IB runbooks | `ProviderCapabilityDescriptorCatalog.cs`, `HostedBrokerageGatewayServiceCollectionExtensions.cs`, `PolygonMarketDataClient.cs`, `BrokerOrderTerms.cs` |
| Accounting | Tax-lot relief rounds to 2 decimals regardless of currency (added as a known gap); `MultiCurrencyJournalProjector` marked superseded; the synthetic automated fill-posting grant documented as the one exception to human-origin posting; journal validation rules completed; period reopen documented; stale bond-exposure gap removed (fixed in #4022) | `LedgerTaxLotReliefProjector.cs`, `LedgerCurrencyRounding.cs`, `MultiCurrencyJournalProjector.cs`, `AccountingPostingCommandValidator.cs`, `JournalValidation.fs`, `LockedAccountingPeriodBook.cs` |
| CI and testing | Golden Path WPF job runs only on manual dispatch; `verify-workflows` prerequisites; CodeQL no longer runs on `main` pushes (#4051); gated-test skips, CodeQL `build-mode: none` and the Golden Path WPF trigger added to the [validation and evidence map](../testing/validation-evidence-map.md) from #4065; `buildctl gated-tests` surfaced in Engineering | `golden-path-validation.yml`, `prerequisites.py`, `codeql.yml` |
| Retired-material policy | Removed instructions to move files into `archive/docs/` from 12 active pages | `docs/README.md#retired-material-policy` |
| Links | Broken internal links in `docs/` reduced from 30 to 2 | `repair-links.py` |

## Tooling changes

- `build/scripts/docs/check-cli-flag-docs.py` (new, with tests) fails when a documented `Meridian`
  invocation uses a flag no C# source file declares. It runs in the `quick`, `core` and `full`
  docs-automation profiles. It checks flag names only, not behavior.
- `repair-links.py` now percent-decodes link targets, so links into `Meridian%20Design%20System/`
  resolve instead of being reported broken.

## Not changed — follow-up candidates

Ranked by financial and operational consequence:

1. **Tax-lot relief rounding (code).** Non-2-decimal currencies get 2-decimal proceeds and cost
   basis. Needs a methodology decision and Level 2 review; now listed in
   [financial numerical contracts](financial-numerical-contracts.md#known-gaps).
2. **`--recommend-providers` and `--help` text (code).** Either implement the command or remove it
   from `HelpCommand`; also add `workstation` to the `--mode` line and the missing help topics. See
   [CLI Reference known gaps](../reference/cli-reference.md#known-help-text-gaps). Open PR #4043
   regenerates `--help providers` and is the natural place to coordinate.
3. **Demo governance wording.** The demo console says governance stores are "in-memory" while the
   docs say `MERIDIAN_USE_INMEMORY_GOVERNANCE` selects file-backed stores. Confirm which stores each
   path uses before changing either.
4. **Ledger journal store reference.** `ledger-journal-store.md` lists only early migrations; it
   omits the idempotency indexes (`V_ledger_013`) and the immutability and database-level balance
   triggers (`V_ledger_030`).
5. **Report-pack artifact list** in `ledger-architecture.md` omits cash-flow, partners' capital,
   GL detail and P&L-by-strategy files and the conditional evidence files.
6. **Reconciliation break severity** rules are missing from the break taxonomy reference.
7. **Statement tolerance profiles (#4001)** are documented only in the API reference, not in the
   reconciliation operator procedures.
8. **`src/Meridian.ProviderSdk/README.md`** still says thirty files; it is under source-hash review
   and is being edited by open PRs #4050 and #4057, so it was left alone here.
9. **Lifecycle metadata.** `validate-docs-structure.py` reports 630 lifecycle warnings across 242
   documents; add metadata when a document is next touched rather than in one churn-heavy pass.

## Overlaps with other work

#4065 merged while this review was in progress. Its validation and evidence map became the single
home for "what a check establishes"; this review's draft table was folded into it rather than kept
as a second copy. Its `check-guide-references.py` (two guides, options from `--help` text) and the
new `check-cli-flag-docs.py` (all docs, flags declared in source) are complementary; neither
detects a flag that is declared but unhandled.

### Open pull requests

`docs/reference/provider-capability-matrix.md` is also edited by #4043 and #4044, and
`docs/HELP.md` by #4043. The edits here touch different lines, but adjacent table rows may need a
trivial merge.

## Second pass (same day, at `b23a2351`)

A follow-up pass at `origin/main` `b23a2351` (PR #4066) worked through the follow-up list above and
looked for losses the first pass could not see. The same method applied: AI-run, re-checked against
the named source before editing, not independent human review.

### Corrections made

| Area | Correction | Source checked |
| --- | --- | --- |
| API reference (merge loss) | Restored three hand-written sections that later merges dropped while every docs check stayed green: statement tolerance profiles (#4001, dropped by #4017), portfolio analytical classifications (#3983, dropped by #4005) and journal file import (#4010, dropped by #4011). Routes, permissions and error codes re-checked | `StatementToleranceProfileEndpoints.cs`, `AnalyticalClassificationEndpoints.cs`, `UiApiRoutes.cs`, error-code literals |
| Ledger journal store (item 4) | Migration section rewritten: filename ordering, the shared `008` ordinal, `Reapply` drift policy and the repeatable `038` script, scaffolding through `schema-control.py`, all 81 scripts grouped by area, and a new section on database-enforced immutability, balance and aggregate seals (`013`, `030`, `031`, `083`), including the `031` upgrade refusal for empty or unbalanced retained entries | `LedgerMigrationRunner.cs`, `PostgresMigrationRunner.cs`, `V_ledger_013`/`030`/`031`/`083` |
| Report packs (item 5) | Complete artifact list: cash-flow and partners' capital statements, GL detail, P&L by strategy and symbol, the four conditional evidence files, header-only behavior, manifest contents and how the signature is computed | `LedgerReportPackBuilder.cs`, `LedgerStatementControlPack.cs` |
| Break severity (item 6) | Taxonomy page now separates the kernel taxonomy, tolerance profiles, the statement break classifier and case SLA; adds the severity and materiality matrix, case-creation rule, fixed materiality thresholds, default SLA hours and a flow diagram | `StatementBreakClassifier.cs`, `ReconciliationSlaCalculator.cs`, `ReconciliationRunService.cs`, `StatementToleranceProfiles.cs` |
| Tolerance profiles (item 7) | Operator procedure for choosing and changing profiles: preview, reason, loosening confirmation (no enforced second reviewer), version recording, legacy-file import and recovery set | `StatementToleranceProfileStore.cs`, `settings-statement-tolerance-profiles.tsx` |
| Demo governance wording (item 3) | Resolved: the docs are right. Fund accounts and fund structure persist to `governance/*.json` under the data root; the demo banner's "in-memory" means "no database". Start guide now says so. The banner text itself is unchanged | `PortfolioRecordsServiceRegistration.cs`, `StorageFeatureRegistration.cs`, `DemoWorkspaceCli.cs` |
| Blueprint migration names | The incentive-fee and commitment blueprints named `V_ledger_029`/`030`/`031` files at ordinals that shipped as other scripts and were never reserved. Replaced with placeholders, the shipped `V_ledger_054` name and dated correction notes | `database/migration-reservations.json`, migrations on disk |

### Tooling changes

- `check-api-reference-routes.py` (new, with tests) is a ratchet over `api-reference.md`. It resolves
  routes mapped through `UiApiRoutes` constants and fails when a route recorded in
  `api-reference-route-baseline.json` is still mapped but no longer documented. Run against
  `b23a2351` it reports exactly the 13 routes of the three lost sections.
- `check-migration-doc-references.py` (new, with tests) fails when authored Markdown names a ledger
  migration file that is neither on disk nor reserved.
- Both run in the `quick`, `core` and `full` docs-automation profiles.

### Finding not acted on: API documentation coverage

The coverage report grades API endpoints 100% (481 of 481), but it counts only literal routes. Of
roughly 900 routes mapped in source, about 640 are mapped through `UiApiRoutes` constants and are
not named anywhere in `api-reference.md`. The new ratchet prevents losing documented routes; it
does not close that gap. Options are a generated route inventory from `UiApiRoutes` (cheap, but
says nothing about behavior) or hand-written sections per workflow. Either is a separate change.

### Remaining follow-ups

Items 1, 2, 8 and 9 above are unchanged. Also:

- The demo banner line `governance stores: in-memory` could say `file-backed (no database)`.
  That is a source change in `DemoWorkspaceCli.cs` and was left out of this documentation pass.
- The statement break classifier uses fixed materiality thresholds that no configuration changes.
  Whether those should follow the tolerance profile is a product and accounting decision.


## Third pass (same day, at `67c23d3a`)

A third pass at `origin/main` `67c23d3a` (PR #4068) covered areas the first two did not:
deployment and monitoring documentation, security documentation, HTTP routes cited in operator
guides, the historical ADR set, and backticked repository paths across the canonical lanes. Same
method: AI-run read-only audits, each finding re-checked against the named source before editing;
not independent human review.

### Verified correct (no change)

- **Operator and start guides cite only mapped routes.** 178 route citations (132 unique) in
  `docs/operators/`, `docs/start/`, `HELP.md`, the CLI reference and the root README were resolved
  against about 1,600 mapped routes, including `MapGroup` prefixes and `UiApiRoutes` constants.
  The nine unmatched citations were prefix families, a wildcard, an external Intuit URL and a
  group passed into a helper; none was stale.
- **Deployment and monitoring docs.** Health routes and k8s probe paths, every SLO's metric, target,
  window and alert against `SloDefinitionRegistry.cs` and `alert-rules.yml`, tracing configuration
  and span names, rate limits and lockout values, CSRF names, the default loopback binding, the
  release workflow and PostgreSQL payload facts in Deployment Packaging, and the recovery script
  parameters in Failover and Recovery all match source. No document presents `deploy/` as a
  supported production path.
- **Secret scan of `docs/`.** No keys, tokens, credentialed URLs or private-network URLs. Account
  identifiers in mockups are synthetic fixtures.

### Corrections made

| Area | Correction | Source checked |
| --- | --- | --- |
| Threat model | Configuration routes described as ungated; they require `ViewConfig`/`ModifyConfig` (group gate plus per-mutation `ModifyConfig`). RBAC coverage restated: GET routes are ratcheted by `EndpointReadDeclarationTests` (empty tolerance list); mutation routes are not | `ConfigEndpoints.cs`, `ProviderEndpoints.cs`, `EndpointReadDeclarationTests.cs` |
| Threat model | Packaging `list` described as unconstrained; list, contents, delete and download all resolve paths within the packages root. Residual item removed and moved to the hardening list | `PackagingEndpoints.cs` (`TryResolvePathWithinBase`) |
| Threat model | Authentication default now names `MDC_AUTH_MODE` values and the packaged/customer-build rule (required even in Development/Test); packaging endpoint path corrected; `8080` attributed to the experimental manifests | `AuthenticationMode.cs`, `PackagingEndpoints.cs`, `deploy/README.md` |
| Security backlog | Four moved source paths (endpoint authorization, login sessions, rate-limiter registration, immutable audit log) | `EndpointAuthorization.cs`, `LoginSessionService.cs`, `UiEndpoints.cs`, `ComplianceServices.cs` |
| OMS/EMS reference | Contracts path corrected to `Meridian.Workstation.Abstractions` (namespace unchanged) and the endpoint file named | `OmsIntegrationContracts.cs`, `OmsIntegrationEndpoints.cs` |
| Docs automation | The dashboard catalog listed `.md`/`.json` pairs for provider validation, kernel readiness and contract compatibility; those `docs/status/` files are now compatibility redirects without sidecars. Rows now name the hand-maintained references; on-demand outputs (metrics dashboard, issue-creation summary) are marked as not committed | `docs/status/*.md`, `run-docs-automation.py`, `generate-metrics-dashboard.py` |
| Historical ADRs | The historical index gains a column routing each record to the maintained page that carries its topic today, with two verified notes: `EventPipelinePolicy` is the current channel-policy type, and broker adapters implement `IBrokerageGateway`, bridged to the ADR-015 `IOrderGateway` by `BrokerageGatewayAdapter` | `EventPipelinePolicy.cs`, `IBrokerageGateway.cs`, `BrokerageGatewayAdapter.cs` |
| Paths | Dashboard-relative paths in the browser scenarios guide and a structural proposal made repository-relative | `src/Meridian.Ui/dashboard/src/` |

The threat model and security backlog changes describe security controls and should get a
security-aware human read before merge.

### Tooling changes

- `check-doc-path-references.py` (new, with tests) fails when a canonical document names a
  backticked repository path that does not exist, is not ignored by Git and is not a CI-delivered
  output. Fifty intentional absences, mainly the legacy-path routing tables in the Operators and
  Reference indexes, are recorded in `doc-path-reference-baseline.json`. It found the stale paths
  corrected above. It runs in the `quick`, `core` and `full` profiles, and
  `tests/scripts/test_check_doc_path_references.py` runs its suite, plus a whole-tree assertion, in
  the script-test lane.

### Not changed — follow-up candidates

1. **Docker health check (source, `PRD-013`).** `deploy/docker/Dockerfile` probes `/health`, which
   requires a signed-in principal, so the check likely fails whenever authentication is required;
   `/healthz` is the anonymous liveness route. The k8s `startupProbe` uses `/healthz` where
   `/startupz` exists. Both are manifest changes under `PRD-013`, not documentation.
2. **`SLO-PC-001` instrumentation note.** A comment in `deploy/monitoring/alert-rules.yml` says no
   production code constructs `AutoResubscribePolicy`, but collector mode does
   (`CollectorModeRunner.cs`). Which run modes feed the gauge was not traced; either the comment or
   the SLO page's "awaiting instrumentation" list is out of date. *(Resolved in the fourth pass: the
   comment was wrong; the SLO page never listed `SLO-PC-001` as awaiting instrumentation.)*
3. **Readiness dashboards read redirect stubs.** The pilot, governance and evidence-continuity
   generators still list `docs/status/provider-validation-matrix.md`,
   `kernel-readiness-dashboard.md` and `contract-compatibility-matrix.md` as evidence inputs, which
   are now compatibility redirects. Their signals may be weaker than their labels suggest.
4. **Mutation-route authorization ratchet.** GET routes have a declaration ratchet; mutation routes
   do not. A matching test would let the threat model state coverage instead of hedging it.
5. **Route citations in operator guides** are currently all valid, but nothing checks them. The
   resolver used in this pass would need `MapGroup`-through-helper resolution and a prefix-family
   convention before it could run as a check without false positives.
6. **Evidence file identity headers.** A raw `git show` patch under
   `docs/testing/evidence/wal-checksum-2026-10-07/` carries committer name and email headers. The
   same data is in Git history, and the evidence manifest pins the file's hash, so it was left
   unchanged; redacting it would need a manifest re-seal.
7. Items 1, 2, 8 and 9 from the first pass and the API route coverage gap remain open.

## Fourth pass (same day, at `e7447fe4`)

A fourth pass at `origin/main` `e7447fe4` (PR #4086) covered the merges since the third pass
(#4072 to #4086), the module READMEs reported as hash-drifted, the AI guidance route tables, and
three open follow-ups from the third pass (route-citation checking, `SLO-PC-001`, and the Docker
health check). Same method: three read-only AI audits, each finding re-checked against the named
source before editing. This is not independent human review.

### Verified correct (no change)

- The retirements in #4072 and #4074 left no live documentation pointing at removed packages or
  types; both PRs updated their own docs.
- No document claims the Docker `HEALTHCHECK` works under authentication. `deploy/README.md`
  already marks container health as open under `PRD-013`.
- `docs/operators/setup-assistant.md` fully covers the Setup Assistant routes from #4018, and
  `storage-design.md` accurately describes the guarded retention apply from #4049.

### Corrections made

| Area | Correction | Source checked |
| --- | --- | --- |
| AI API guidance | `CLAUDE.api.md` listed 14 routes that no mapping serves: a whole `/api/backtesting/*` family, `/api/strategies/list` and `register`, six `/api/portfolio/*` routes, `/api/metrics`, `/api/config/data-source`, `/api/config/data-sources/{id}/toggle` and `/api/backfill/schedules/{id}/trigger`. It also said the API runs only in `--mode desktop`. Tables rebuilt from mapped routes with checked methods; backtests now route to the strategy-builder/designer run routes and the `/api/workstation/runs/*` read model; workstation mode, probe-route authentication, configuration permissions and the retention routes added; five service locations moved to `Meridian.Platform` | `UiApiRoutes.cs`, `StrategyLifecycleEndpoints.cs`, `WorkstationEndpoints.*.cs`, `StartupOrchestrator.cs`, `src/Meridian.Platform/` |
| Security backlog | SEC-008 named `POST /api/compliance/approvals/{id}/decision`; the route is `/api/compliance/approval-requests/{id}/decisions` | `ComplianceEndpoints.cs` |
| Evidence fabric | The vault manifest was placed at `/api/workstation/evidence/vault/{vaultId}/manifest`; it is `GET /workstation/evidence/vault/{vaultId}`, outside `/api`, with its permissions and `409` stale-proof refusal | `EvidenceEndpoints.cs` |
| API reference | The API map named four types that do not exist (`StatusHttpServer`, `TieredStorageManager`, `SchemaVersionManager`, `StockSharpMarketDataClient`), called the 994-line Polygon streaming client a stub, and gave the UI client `BackfillService` as backfill orchestration; now `PrometheusMetrics`/`StatusEndpoints`, `TierMigrationService`, `BackfillCoordinator`/`HistoricalBackfillService`, and Polygon trades-and-quotes without depth. The `/api/storage/lifecycle/*` routes from #4049 were added. `/api/storage/symbol/path` lacked its `{symbol}` segment; `/api/options/screen` was missing; `POST /api/options/refresh` now documents its `OptionsChainResponse` shape and `400`/`404`/`503` outcomes (#4079) | `UiApiRoutes.cs`, `OptionsEndpoints.cs`, `OptionVisualizationEndpoints.cs`, `PolygonMarketDataClient.cs`, `BackfillCoordinator.cs` |
| Conflict contract | Example `instance` path corrected to `/api/ledger/journal-automation/monthly-schedules` | `UiApiRoutes.cs` |
| CLI | `--provider-capabilities` (#4043) and `--security-master-ingest --provider nasdaq-trader` (#4044) added to the CLI reference; the unimplemented `--recommend-providers` removed from the HELP example block, where it would fall through to normal startup | `ProviderCapabilitiesCommand.cs`, `SecurityMasterCommands.cs`, `CliArguments.cs` |
| Credentials | The sample configuration told readers to set `NASDAQ_API_KEY` for Nasdaq Data Link backfill; the backfill adapter reads only `NASDAQ_DATA_LINK_API_KEY` or `NASDAQ__APIKEY` (`NASDAQ_API_KEY` reaches only search and corporate actions). Sample comments and the environment-variable reference corrected | `NasdaqDataLinkHistoricalDataProvider.cs`, `ProviderFactory.cs`, `NasdaqDataLinkSymbolSearchProvider.cs`, `NasdaqDataLinkCorporateActionProvider.cs` |
| `SLO-PC-001` | The alert-rules comment said nothing constructs `AutoResubscribePolicy`. Collector and desktop modes do (not workstation, backfill or `--simulate-feed`), and only depth-integrity failures drive its breaker. Comment, SLO page and runbook now state that coverage limit: a quiet alert is not evidence every provider is connected | `CollectorModeRunner.cs:329`, `DesktopModeRunner.cs`, `AutoResubscribePolicy.cs`, `PrometheusMetrics.cs` |
| Runbook | `GET /health` and `/health/detailed` need a signed-in principal (`ViewDiagnostics` for detailed); only the probe routes and `/metrics` are anonymous. Crash recovery now resolves on `/readyz`. Disk-space response gains the guarded retention workflow: preview, dry-run, apply, holds and receipts | `StatusEndpoints.cs`, `MonitoringEndpointExemptions.cs`, `StorageLifecycleEndpoints` |
| Options | The options domain page described only screening; the chain explorer from #4079 is now documented | `options-screen.chain.tsx`, `options-screen.tsx` |
| Module READMEs | MCP: 14 guidance and audit tools and six `mdc://` resources were undocumented, and the purpose omitted strategy-run reads. Storage: a nonexistent `GovernedLedgerPostingTarget` class (the type is `DurableLedgerPostingTarget`) and a sentence naming two of eleven linked business folders. Key-folder lists completed for Execution, Risk (including `AccountEntitlementRule` and `KillSwitchSweepTripHandler`), Strategies, Backtesting and Ui.Shared. Root README MCP row updated | `src/Meridian.Mcp/Tools/*.cs`, `Resources/*.cs`, `GovernedLedgerPostingTarget.cs`, `Meridian.Storage.Accounting.csproj` |
| Replay | `CLAUDE.storage.md` gains the `JsonlReplayer` UTC date window that backtests use since #4039 | `JsonlReplayer.cs`, `BacktestEngine.cs:481` |

Reviewed source hashes were refreshed for `SRC-MCP`, `SRC-RISK`, `SRC-STRATEGIES` and
`SRC-BACKTESTING`, whose READMEs were reviewed in full. Storage, Execution, Ledger and Ui.Shared
READMEs were corrected but only partly read, so their hashes were left drifted.

### Tooling changes

- `check-doc-route-citations.py` (new, with tests) closes third-pass follow-up 5. It fails when a
  canonical document, including `docs/ai/claude`, cites an `/api/...` route that no mapping in `src/`
  resolves. It combines the `MapGroup`-aware declaration resolver from
  `render-endpoint-reference.py` with `UiApiRoutes` and local route constants, matches parameter
  segments against concrete values, and allows literal route-family prefixes. On `e7447fe4` it
  checked 1,377 citations and found the stale routes above; two intentional misses (a dated
  changelog entry and a helper-mounted route the resolver cannot see) are in
  `doc-route-citation-baseline.json`. It runs in the `quick`, `core` and `full` profiles, and
  `tests/scripts/test_check_doc_route_citations.py` runs its suite plus a whole-tree assertion.

### Not changed — follow-up candidates

1. **Docker health check (source, `PRD-013`)** and the k8s `startupProbe` remain as in the third
   pass. Compose overrides the image check with `/readyz` and `/healthz`, so only a bare
   `docker run` is affected.
2. **API route coverage.** The reference documents 260 of about 900 mapped `/api` routes; the
   ratchet stops loss but does not close the gap.
3. **Module READMEs.** Ledger's key-files list covers about 6 of 195 files (fund dealing, shadow
   NAV, equalization and waterfall code are not described). Storage's key-folder list omits
   `Query/`, `Lifecycle/`, `FixedIncome/`, `MoneyMarket/`, `Tenancy/`, `Migrations/` and `Columnar/`.
   The Storage, Execution and Ui.Shared READMEs (1,100 to 4,700 lines) need a full prose review
   before their hashes are refreshed. `src/Meridian.ProviderSdk/README.md` still waits on #4050/#4057.
4. Items 1, 2 and 9 of the first pass (tax-lot rounding, `--recommend-providers`, lifecycle
   metadata), the mutation-route authorization ratchet and the evidence-file identity headers
   remain open.

