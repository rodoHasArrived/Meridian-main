# Historical source selection and financial connectivity review

**Baseline** `e06a1bfe657f4a351b847fce18b42b341fa00e22` (#5119). The clean assigned branch
`work` was at `86a1689f20`, with cached origin/main at `b8360e682e`. This review uses
the fetched remote. Paths below are relative to src. SDK means Meridian.ProviderSdk,
Adapters means Meridian.Infrastructure/Adapters, App means Meridian.Application, Shared
means Meridian.Ui.Shared and Web means Meridian.Ui/dashboard/src. Findings describe the
baseline unless explicitly identified as changes. See the [configuration guide](declarative-connectors.md).

## Evidence by investigation

**A. Coupling.** SDK/ProviderIdentity.cs normalizes aliases and preserves unknown IDs.
Adapters/Core/ProviderFactory.Runtime.cs still constructs Alpaca clients in
`CreateAlpacaStreamingClient`. Keep protocol selection local. Move repeated capability
claims to module metadata as adapters migrate. A missing family enum entry need not
prevent discovery. App/Backfill/HistoricalBackfillService.cs has a separate Alpaca
stream reconciliation path whose feed compatibility check must survive generalization.

**B. Identity.** Adapters/Declarative/DeclarativeConnectorRuntime.cs separates
Discover, Activate and CreateProviders. Discover checks duplicates and reuses definition
reads. SDK/Declarative/DeclarativeConnectorEvidence.cs computes an instance revision from
definition, ID, address, environment, secret reference, priority, network policy and
optional settings. The ID alone survives changes. A connection is distinct from accounts
and datasets. A digest identifies configuration, not a vendor data vintage, login session,
secret value or the current contents of Security Master.

**C. Contracts.** SDK/IProviderModule.cs, IProviderModuleCapabilityAvailability.cs and
ProviderModuleCapabilityRegistration.cs allow composition. Adapters/Core has
IHistoricalDataProvider, IHistoricalAcquisitionEvidenceProvider, ICorporateActionProvider
and ISymbolSearchProvider. SDK/IMarketDataClient.cs handles streaming.
Shared/Services/BrokeragePortfolioSyncService.ObservedBalance.cs and
LiveBrokeragePortfolioSyncService.Permissions.cs separate observations from trading
permissions. Keep position, cash, settlement, borrowing, financing quotes, liens and margin
snapshots separate from submission, modification, cancellation and funding commands.
A capability requires a version, supported products, operational state and a separate grant.

**D. Declarative transport.** SDK/Declarative/DeclarativeConnectorDocument.cs validates
schema, endpoints, identity and price basis. DeclarativeJsonPath and DeclarativeCsv
constrain mappings. Adapters/Declarative/DeclarativeHistoricalDataProvider.cs handles
paging and evidence. Corporate actions, FX and rate fixings have separate mappings and
different evidence coverage. Preserve limits on bytes, pages, time and rows. Prefer
dedicated adapters for streaming recovery, signed protocols and transactions. Add
GraphQL, SFTP, database or columnar readers only with a concrete dataset and transport
policy. Keep sample preview offline. Never interpret a mapping as code.

**E. Extensions.** SDK/PluginLoaderService.LoadPluginsAsync scans DLLs and calls
DataSourceRegistry.DiscoverFromAssemblyWithResult. Treat loaded code as host-trusted.
A dependency load context can help version conflicts but offers no permission boundary.
For independently published code prefer a signed manifest, pinned dependencies and a
sandboxed child using authenticated local IPC with version negotiation, bounded frames,
revocable grants and kill deadlines. Test rollback to the previous package and retain
its identity on receipts. This is a proposal.

**F. Lifecycle.** Meridian.Infrastructure/Resilience/ProviderConnectionSupervisor.cs
offers ConnectAsync, MarkConnectionLost, ReconnectAsync, DisconnectAsync and DisposeAsync.
Shared/Services/ProviderConnectionLifecycleService.cs manages configured connections.
Keep token refresh and subscription recovery with adapters. Runtime discovery opens no
socket. CreateProviders activates bar instances eagerly. Existing readers retain their
loaded instances until replaced. Disabling on disk is not immediate revocation.

**G. Scale.** DeclarativeConnectorRuntime pools handlers and shares quotas and in-flight
gates. See DeclarativeConnectorRegistrationTests for 100 registrations, conflicting
budgets and concurrent failures. ResolvedHistoricalSourceReader.ResolveAsync started
ObserveHealthAsync before CompareExchange, allowing concurrent scans to start before one
was retained. The change publishes one lazy task per reader. Sequential health assessment
still scales with instance count. Measure first-read latency separately from registration.

**H. Selection.** Web/screens/data-screen.declarative-resolution.tsx calls
GET /api/providers/declarative-connectors/resolve through Shared/Endpoints/DeclarativeConnectorEndpoints.cs.
App/Backfill/DeclarativeConnectorCatalogService.ResolveAsync discovers sources and reads
receipt health. SDK/HistoricalSourceResolution.cs checks availability, rights, basis,
currency, market and mapping before ranking. Bare names previously connected this decision
to triggerBackfill. Shared/Endpoints/BackfillEndpoints.cs copies PinnedSources into
HistoricalSourcePolicy. HistoricalBackfillService.ResolveRunProvider and
Adapters/Core/Backfill/BackfillWorkerService.CreateSourcePolicyGate route through
SourcePolicyHistoricalDataProvider and ResolvedHistoricalSourceReader.ReadAsync. The
reader refuses contradictory observations and returns a single source with attempts.
Composite routes without policy follow their existing separate rules.

**I. Identity and economics.** App/Backfill/SecurityMasterInstrumentWindowSource.GetWindowsAsync
queries ISecurityIdentityQueryService by ticker and applies ProviderSymbol windows.
Meridian.Storage/SecurityMaster/Migrations/038_security_master_alias_revisions.sql and
062_security_master_identifier_revisions.sql document revision storage. With no unique
security the configured unmapped policy matters. Require refuse for strict identity.
Daily session date, currency including minor units, adjustment and volume presence are
material. Never generalize this bar model to clean versus dirty bond quotes, percent of
par, multiplier-bearing contracts, evaluated marks or executable offers.

**J. Disagreement.** Adapters/Core/CrossProviderValidator.ValidateAsync compares
observations under tolerance policy.
Meridian.DataIntegration/Monitoring/DataQuality/CrossProviderComparisonService.RecordTrade
tracks symbol and event type. UpdatePolicy preserves previous classifications. Corporate actions already distinguish upstream
lineage (#4173). Require economically identical contracts, timestamps, units and bases
before calculating differences. Preserve each dissenting version. Count upstream families
once, keep unknown lineage explicit and route position, cash and settlement exceptions
to review. Consensus has no posting or valuation authority.

**K. Reproduction.** Meridian.Storage/Integrations/FileDeclarativeConnectorEvidenceStore.cs
retains revisions and sealed receipts. SDK DeclarativeConnectorEvidence.Verify checks
bars and FindObservationRevisions detects changes. BackfillProvenanceCapture.RecordResolution
records attempts. HistoricalBackfillService sends admitted events into the pipeline
and uses feed-specific coverage on resume. SourcePolicyBackfillTests checks stored
events. The change differentiates revision-qualified coverage feeds. Exact replay also
requires retained observations, availability times, dataset version, mappings and policy.
Re-fetching from the same configuration cannot guarantee the same observations.

**L. Economics.** App/Backfill/ProviderPricingSchedule.Read and Evaluate model effective
pricing. #4047 and #4366 introduced modeled costs and shared budgets. Use verified coverage
before purchasing gaps. Rank costs only among eligible substitutes. Unknown fees need a
separate decision. Internal-use defaults in HistoricalSourceResolver are unsuitable as
proof of redistribution, retention or derived-use rights.

**M. Operators.** Web/screens/daily-bar-builder.tsx, settings-your-connections.tsx and
data-screen.declarative-resolution.tsx already cover parts of builder and management.
Meridian.Wpf/Views/ProviderPage.xaml, ProviderHealthPage.xaml and AddProviderWizardPage.xaml
are existing desktop surfaces. DEC-UI-LANE-004 pauses desktop expansion. Show registered,
credential-present, authenticated, connected, conformant and licensed as separate facts.
The browser change exposes a copyable configuration pin at selection.

**N. Assistance.** DeclarativeConnectorCatalogService.Validate and
Adapters/Declarative/DeclarativeConnectorPreview.cs provide deterministic checkpoints
for future drafts. Treat specifications and responses as untrusted text. Strip secrets,
require an operator to supply missing economics and approve a tested revision. Generate
fixtures and proposed mappings only. No AI execution or activation in this change.

**O. Trust.** ADR-023 on host credential ownership is proposed. Runtime secret references
and DeclarativeConnectionPolicy.cs are concrete controls. Preserve per-tenant admission
(BackfillProvenanceCapture.CanUseProviderForTenant), restricted network targets and
separate account permissions. A pin cannot authorize a request. Keep production and
test credentials apart, revalidate egress after DNS changes, refuse redirected credential
delivery and review new private-network exceptions independently.

**P. Conformance.** Under tests/Meridian.Tests/Infrastructure/Providers,
Conformance/HistoricalDailyBarConformanceSuite.cs has Stooq and declarative JSON and CSV
implementations. BrokerageAccountSyncConformance covers another capability. Reuse
Declarative/DeclarativeConnectorFixtures.cs for synthetic secrets and transport, with
malformed, partial, delayed and conflicting pages. Run the existing certification lane
(#5107) when adding request shapes. Live compatibility remains unverified.

**Q. Integration choice.** Existing work includes #4050, #4057, #4081, #4088, #4130,
#4296 and #4344. The missing contract was between selection and execution. Adding a
second registry would leave the active consumer unchanged. Open issues #2649, #2729,
#2743, #2744 and #2813 cover credentials, immutable manifests, dual writes, health
ownership and account privacy. Active PRs #5060, #5100 and #5113 concern measurement,
coverage and identifier validation. Avoid editing those vendor paths. These are review
snapshots, not claims that an issue is still reproducible.

## Alternatives and target

| Option | Correctness and trust | Scale and operation | Development, tests and compatibility |
|---|---|---|---|
| Native DI and dedicated transports | Best control over order and session semantics, full process trust | Low overhead, deployment per release | Adapter contract tests, preserve existing modules |
| Existing runtime and small capability services | One eligibility path, independent grants | Lazy discovery, bounded per vendor, local scheduling | Low incremental effort, reusable fixtures, chosen |
| Declarative profiles | Narrow read semantics, strict validation and egress controls | Shared transport, constrained pagination | Configuration-only deployment, fixture replay, chosen for daily bars |
| In-process plugins | Full process privileges | Fast calls, dependency collisions | Trusted builds only, ABI and rollback tests |
| Isolated process SDK | Requires OS isolation, negotiated grants and receipts | Serialization and supervision cost | Language-neutral, substantial protocol and packaging work |
| Distributed workers | Need idempotency, tenant isolation and durable quotas | Higher throughput if measured, complex recovery | High deployment effort, fault injection and replay prerequisites |

Resolve a typed operation against a snapshot of registrations. Join the instance, account
scope, environment, capability version, dataset, effective identifier and authorization.
Check retention, freshness, licensing and cost ceilings before acquiring capacity. Prefer
licensed cached evidence where it satisfies the requirement. Reserve vendor and global
capacity fairly, coalesce only identical authorized work and bound queued demand. Dispatch
through the adapter. Validate units, dates, identity and completeness, retain permitted
source evidence, then publish observations and reconciliation differences independently.
Keep market, receipt and first-available times distinct. Require separate governed actions
for trading and journals. This target extends the above components incrementally.

A UI-only comparison would race the worker. A new optional DTO field could be ignored by
old workers. A qualified pin uses the existing ordered list and cannot match a bare
declarative ID on an old resolver. All revised routes still pass the original eligibility
checks. The protocol reserves @ in pins. Review custom native names before rollout.

## Ranked opportunities

The first column ranks estimated value out of 100. The eight digits score extensibility,
integrity, operator value, developer productivity, reliability, resource efficiency,
security and feasibility from 1 to 5. Weights are 20, 20, 15, 15, 10, 10, 5 and 5 percent.
These are engineering judgments, not benchmark results. Ties share priority. The letter
links to the evidence above. Effort ranges from S (local change) through M (a single user journey),
L (cross-module) and XL (deployment change). Phase order below also respects dependencies.

| Score | Ratings | Pass | Problem and proposed change | Dependency and effort | Integrity and security | Test and compatibility |
|---:|---|---|---|---|---|---|
| 96 | 55545545 | H | Require reviewed instance revision on dispatch to stop configuration drift | Existing policy and digest, M | Preserve economics and grants | Restart and stale fallback, keep bare names |
| 94 | 55545445 | M | Carry and show the reviewed pin so operators can repeat a choice | Evaluation field, S | Refuse missing evidence and expose no secrets | Browser round trip, legacy decisions remain readable |
| 92 | 55545443 | K | Bind research runs to retained observation digests to detect corrections | Receipt and run manifest, L | No silent rewrites, retention check | Replay changed prices, old runs unverified |
| 91 | 44555545 | G | Share health reads across waiters to avoid redundant disk scans | Reader snapshot, S | Keep eligibility independent of health and cancellation | Concurrent callers, same ordering |
| 90 | 54554444 | P | Generate versioned conformance fixtures from declared capabilities to reduce adapter repetition | SDK metadata, M | Reject false semantics, synthetic only | Mutation tests, supplement existing suites |
| 89 | 55445443 | I | Pin identifier windows to avoid remapping old tickers | Security Master revisions, L | No alias substitution, tenant scoped | Overlapping windows, opt-in strict mode |
| 89 | 54554443 | D | Extend preview to verify pagination contracts before activation | Sample pages, M | Reject truncation, no network access | Loop and final cursor, preserve v1 |
| 88 | 45445455 | B | Bind candidate metadata to activated instance to stop stale declarations | Live descriptor, S | Prevent entitlement lending | Swap instance, keep native declarations |
| 88 | 55444453 | C | Split account read capabilities by balance, positions and settlement to limit excess access | Account scope, L | Prevent cash conflation and cross-account access | Partial statements, wrap old sync |
| 88 | 45544543 | L | Subtract verified retained sessions to avoid buying the same period | Coverage and receipt index, L | Require same basis, vintage and reuse rights | Gaps and revocation, conservative misses |
| 86 | 55444353 | L | Require affirmative dataset grants for regulated uses to prevent license inference | Grant store, L | Block unauthorized exports, deny unknown terms | Revocation matrix, audit legacy assumptions first |
| 86 | 45445453 | F | Drain revoked instances so old sessions cannot keep reading | Supervisor and lease, L | Cancel outstanding reads on revocation | Rotate during request, preserve history |
| 86 | 44545543 | G | Bound queued requests across vendors so one cannot starve the rest | Runtime admission, M | Prioritize recovery without overriding grants | Flood and cancel, retain vendor pacing |
| 85 | 44455444 | B | Index discovery failures by instance to avoid repeated scans | Discovery report, S | Keep conflicts visible, no secret reads | Thousand-instance comparison, identical diagnostics |
| 84 | 45544343 | J | Route settlement and cash breaks to review to resolve mismatched dates | Account observations, L | No postings, reviewer permission | Pending versus settled, shadow mode |
| 84 | 54454343 | A | Derive family capability lists from modules to reduce divergent switches | Registration metadata, M | Keep unsupported explicit, trusted modules only | Snapshot parity, preserve aliases |
| 83 | 45444443 | H | Rank eligible sources by marginal cost to avoid expensive retries | Pricing schedule, M | Unknown costs require review, entitlement first | Ties and budgets, default priority unchanged |
| 83 | 45444443 | J | Group daily comparisons by upstream to avoid duplicate votes | Lineage field, M | Keep conflicts, hide sensitive vendor terms | Shared origin, unknown lineage flagged |
| 83 | 45444443 | I | Add price-unit and quotation convention descriptors to block invalid comparisons | Typed economics, M | Reject par versus cash, validate input | Bond cases, unknown stays unknown |
| 83 | 45444443 | K | Retain fixing and action receipts to explain corrections | Evidence schema, M | Separate estimates from quotes, redact payloads | Replay and mutation, additive schema |
| 83 | 55443352 | E | Negotiate isolated read plugins to support other languages | Versioned IPC and containment, XL | Limit grants, validate responses | Crash and protocol fuzzing, optional worker |
| 83 | 45444443 | J | Track quality by revision to avoid penalizing repaired feeds | Receipt history, M | Never override eligibility, restrict metrics access | Drift after change, retain raw history |
| 82 | 45444353 | O | Enforce per-connector destination policy at dispatch to contain redirects | Connection policy, M | Limit credential exposure and spoofed feeds | DNS rebinding fixtures, migrate allowlists |
| 82 | 45444353 | O | Separate order permissions by operation to avoid privilege escalation | Execution governance, L | Require risk approval and audit trail | Negative command matrix, no new grants |
| 81 | 44444543 | G | Coalesce identical reads to reduce duplicate charges | Request fingerprint, L | Include tenant, grant and revision | Different principals, opt-in reads only |
| 81 | 44444543 | F | Deduplicate equivalent live subscriptions to protect venue limits | Stream profiles, L | Separate entitlements and depth feeds | Reconnect and unsubscribe, retain native handles |
| 80 | 44544343 | M | Unify state and entitlement display to distinguish configured from ready | Catalog projection, M | Avoid false authority, mask account IDs | Role matrix, browser only |
| 80 | 44544343 | M | Generate schema forms to avoid bespoke credential screens | Settings schema, M | Separate secret entry from export | Round trip and redaction, retain special flows |
| 75 | 44443352 | E | Sign packages and record rollback identities to recover bad upgrades | Trust roots, L | Verify provenance and revoke keys | Tampering and downgrade, grandfather reviewed builds |
| 71 | 34434442 | G | Lease checkpoint shards when a single host saturates | Durable admission, XL | Idempotent writes and scoped workers | Crash recovery, single host default |
| 71 | 43434442 | L | Recommend coverage purchases to reduce overlap | Cost and quality history, L | No automatic purchases, private estimates | Offline benchmark, opt-in reports |
| 68 | 34353242 | N | Suggest mappings from redacted samples to speed drafting | Preview and review gate, M | No inferred basis or activation, isolate prompts | Ambiguous samples, opt-in drafts |

This batch takes H, M, G and B together. One reviewed choice now survives UI submission,
schedule serialization, eligibility evaluation and fallback. The reader shares a single
receipt scan. Discovery indexes the first failure per instance instead of scanning all
failures per descriptor. Retained replay (K) needs consumption manifests and licensing
review. A simple re-fetch cannot meet its acceptance test. Generating more scaffolding (P)
would add little until evidence requirements are stable.

## Local scale check

A temporary .NET 10 console harness referenced the built SDK and contracts. For each size
it created active raw USD research candidates with unique IDs and ascending priorities.
Three ordered pins selected a mismatched revision first, then the last and second entries.
After five warmups, all 30 calls per size returned those two eligible IDs in order and an
evaluation for every candidate. Stopwatch elapsed time and current-thread allocation
deltas include those assertions. The host was also compiling. This is a local observation,
not a capacity promise. The check excludes discovery, health I/O and external acquisition.

| Candidates | Mean ms | Mean allocated bytes |
|---:|---:|---:|
| 100 | 1.50 | 51,336 |
| 1,000 | 9.16 | 469,856 |
| 5,000 | 58.96 | 2,388,768 |

Retaining all exclusions makes decision size significant at scale. Keep the complete
audit record and page operator views before expanding to fleet-wide queries.

## Remaining roadmap, in dependency order

All phases below are proposals. Each review is independent of the implementer.

| Phase and user outcome | Depends on | Implement and accept when | Review |
|---|---|---|---|
| 1. Identify exactly what a run used | Revision pins | Bind dataset, connector, mapping and availability versions to a run manifest. Replay detects changed input | Research and retention |
| 2. Discover account and data capabilities | 1, SDK modules | Version descriptors and environment/account scope. Two logins for one institution stay distinct | Identity and tenancy |
| 3. Rotate or withdraw connections safely | 2, supervisor | Add leases, drain and fair host budgets. Revocation blocks new work under load | Operations and security |
| 4. Inspect structured feeds | 1, preview | Exercise cursor sequences and retain permitted fixing evidence. Reject truncation before activation | Market data |
| 5. Certify adapters by operation | 2, 4 | Package replay fixtures and negative cases. Two unrelated adapters pass the same capability suite | Validation |
| 6. Explain ranked alternatives | 3, 5 | Add freshness, verified reuse and bounded cost ranking. A cheaper incompatible quote never wins | Licensing and risk |
| 7. Review source conflicts | 1, 6 | Compare equivalent units and group upstream feeds. Dissent survives with no journal mutation | Accounting |
| 8. Control acquisition spend | 3, 6 | Reserve shared budgets and enforce retention deadlines. Concurrent jobs cannot double-spend | Finance and licensing |
| 9. Run isolated adapters | 3, 5, 8 | Evaluate Meridian.ProcessIsolation/WorkerProcessLauncher.cs plus OS restrictions and negotiated IPC. Test child crash and denied secrets | Security |
| 10. Build more connectors in browser | 4, 5 | Generate forms and revision diffs. Export contains references only and cannot activate itself | Operator and privacy |
| 11. Draft mappings with assistance | 10 | Require offline validation and human approval. Adversarial samples confer no rights | Model safety |
| 12. Exchange packages | 5, 9 | Verify signatures and compatibility. Reject tampering and rehearse rollback | Supply chain |
| 13. Scale beyond one host only on measured saturation | 3, 8 | Lease idempotent checkpoints. Worker loss causes no duplicate admission | Reliability |
| 14. Track continuous quality | 1, 7 | Partition signals by revision and upstream. Replay a drift incident without changing entitlements | Data stewardship |
| 15. Suggest coverage improvements | 8, 14 | Show explainable savings on historical demand with no purchase or mutation | Owner and licensing |
