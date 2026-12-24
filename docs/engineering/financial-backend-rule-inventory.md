# Financial backend rule inventory

**Status:** every listed pair has a disposition; historical AssetOperations metadata is tracked in issue #4452
**Owner:** Application, Financial Operations, Instruments, Portfolio Records, and Storage

This inventory tracks the six local/PostgreSQL pairs in issue #2612. Shared rule owners do not
replace authorization, persistence transactions, concurrency control, or deployment safeguards.
Contracts listed here describe coverage, not proof that every possible behavior is equivalent.

| Capability and callers | Shared rule owners and backend mechanics | Contract coverage and remaining disposition |
| --- | --- | --- |
| FundStructure: `IFundStructureService`, including fund setup and scope reads | `FundStructureProjector`, `FundStructureCashFlowReadService`, `FundStructurePolicyService`, `OwnershipGraphValidation`, and `FundStructureCommandRules`. PostgreSQL reads are tenant-filtered before projection; local fund records pass through the migration gate. | `FundStructureScopeContractTests` and `FundStructureProjectionContractTests` exercise both services using a store double; `FundStructureScopePostgresTests` exercises the real store and strict tenant scope. Retain the unknown, inactive, conflicting and empty-scope regressions from #3330. |
| FundAccount: `IFundAccountService`, `IAccountManagementService`, `IAccountQueryService` | `AccountOperationRules` owns status admission and sync-entry/margin normalization; `AccountReadinessAssembler`, readiness/reconciliation checks, statement validation, and closing-balance authority own the shared decisions. Local snapshot updates use a lock; PostgreSQL retains atomic store updates. A different margin snapshot is refused at an occupied effective time. Cross-account statement identities are refused. | `FundAccountServiceContractTests` has local and real-PostgreSQL runners for correlated sync, concurrent margin-time collisions, statement ownership and feed-evidence replay. PostgreSQL preserves frozen superseded line authority for new tracked deliveries; old rows with mutable source authority cannot prove it and fail closed. |
| Banking: `IBankingService`, `IBankTransactionSource` | `PaymentCommandRules`, `OperationsOriginGuard`, and `PaymentBankEvidenceFactory`. The PostgreSQL store owns transactional compare-and-swap; local state uses its lock. | `BankingServiceContractTests` runs against local and PostgreSQL services with a store double, and `PostgresBankingIntegrityTests` exercises real PostgreSQL, including competing terminal decisions and concurrent evidence replay. A shared concurrent contract also checks conflicting evidence under one identity against both actual backends. `BankingServiceContractTests.Transitions` adds competing reviews of one payment, evidence that arrives while a payment is being approved, and unknown payments or evidence kinds, against both actual backends. |
| MoneyMarketFund: `IMoneyMarketFundService`, `IMmfLiquidityService` | `MmfLiquidity` owns the inactive/override/WAM classification and `MmfSearchRules` owns reference filters and ordinal name/security-ID ordering before pagination. Each adapter materializes its own records. | `MmfLiquidityContractTests` exercises both backends, including real PostgreSQL and paginated ordering. |
| DirectLending: `IDirectLendingService`, durable command/query services | Shared service support, amount precision, schedule and F# aggregate rules. Durable posting, remittance receipts and transaction boundaries remain backend-specific. | `DirectLendingPrecisionContractTests` exercises both backends with PostgreSQL persistence, including selected retry and missing-resource cases. New amendment events use a null effective date when the request provides none, rather than inventing one; retained events are unchanged. `DirectLendingPrecisionContractTests.Concurrency` adds concurrent creation of one loan ID, creation without an ID, concurrent accrual retries, competing accruals for one date, and the servicing projections and history rebuild. |
| AssetOperations: `IAssetOperationsProjectionStore`, `IInstrumentPositionProjectionStore` | `InstrumentPositionProjectionRules` owns admission, semantic payload equality, identity, role and version decisions, and current-state/lineage hydration. Each store owns materialization and persistence. PostgreSQL retains position lineage separately from the mutable current position. | `InstrumentPositionProjectionStoreTests` covers selected shared admission, position and role transitions, historical economic-state cutoffs, same-day state revisions, and standalone lineage retention with real PostgreSQL. The forward migration backfills surviving lineage but cannot recover previously overwritten standalone lineage. Other history cases have their disposition in issue #4452. |

Bank transaction seeding remains separately implemented because it writes synthetic fixture records
through different stores. Both use the same fixed random seed, transaction kinds, amount rounding,
and positive-count validation; it is not the payment-approval or bank-evidence authority.

## Direct-lending retry disposition

Activation, terms amendments, rate resets, drawdowns, daily accrual, principal and mixed payments, unapplied-cash application,
prepayment penalties, fees, write-offs, collateral, status, PIK and amortization now compare retained
requests for the covered retries. Both backends use the F# servicing aggregate for daily accrual,
including effective-rate bounds. New unapplied-cash application events retain the requested allocation separately
from the calculated allocation. Rate-reset events retain the requested spread separately from the
resolved spread. Older events without that evidence cannot prove request identity.
The durable store still owns command uniqueness, aggregate concurrency and remittance fencing.

Cash application and refund retries are matched before current-status admission, without admitting
new mutations against inactive loans. Refund references retain their existing whitespace-normalized
identity. The durable refund path rechecks retained command identity when a concurrent refund appears
at the duplicate-reference check, while preserving conflicts for a different command. The durable
command API reports a detected retry conflict as a structured result; its
combined service facade raises `DirectLendingCommandException`. The local service also raises that
exception. A local retry carrying a remittance claim fails closed because the local store cannot
prove the durable receipt.

Creation uses a separate duplicate-loan check. When two callers race to create one loan ID, one loan
is kept and every other caller gets the same "already exists" validation error the local service
returns. New daily accruals still use the last-accrual-date guard; a retained retry returns the
original accrual entry. Competing accruals for one date book one entry. A losing caller gets either
the date guard's validation error or `ConcurrencyConflict`, depending on whether it read the loan
before or after the winner saved.

The durable store saves in a serializable transaction. If PostgreSQL rolls one back because another
request changed the loan first, nothing was saved. The service then replays the retained command when
it is the same request, and otherwise reports `ConcurrencyConflict` (HTTP 409) instead of a raw
database error. These contracts race real callers; they do not force every database interleaving.

Concurrent full-principal restructuring retries and competing requests sharing one command ID are
covered against both backends. The contracts verify one retained event, the resulting principal,
and its history rebuild; they do not force every database interleaving.

Local workflow collection reads take snapshots under the same lock as mutations and honor cancellation;
the PostgreSQL store retains its own transaction and query isolation. Both full-rebuild paths replay
retained loan histories before advancing their respective checkpoints. Their legacy checkpoint names
and positions remain backend-specific: local uses the sum of loan versions, while PostgreSQL uses
the durable global event position. PostgreSQL also persists rebuilt aggregate projections; local
replay returns snapshots without replacing its live in-memory state.

Creation rejects an existing explicit loan ID in both services; a request without a loan ID generates
a new ID and is not an idempotent create. Restructuring has its own retained-request matcher because
its replacement terms and principal haircut are part of the command identity. Local collateral,
status, PIK and amortization history retains its legacy event names and payload shape, while PostgreSQL
uses `loan.*` names; the event rebuilder accepts both formats. These history representations are
not interchangeable wire contracts, and retained events must not be renamed to imply otherwise.

## Composition boundary

`StorageFeatureRegistration` selects PostgreSQL when the corresponding store is configured and
otherwise registers local implementations. That selection alone is not production authorization:
the production registration policy rejects non-production-only services. Local FundStructure and
FundAccount bindings use `LocalTenantMigrationGate`, which refuses unpartitioned local records
under strict tenant enforcement and permits the explicitly selected deployment-boundary migration
posture. PostgreSQL tenant checks remain separate from organization/business projection filters.
`LocalTenantCapabilityCompositionTests` covers strict and deployment-boundary local composition;
`ProductionServiceRegistrationPolicyTests` and `ProductionRegistrationGuardServiceTests` cover
production and supported-local registration policy. `PortfolioRecordsCompositionIntegrationTests`
also resolves all six configured and unconfigured bindings and their service aliases. This includes
Direct Lending without a ledger database: accounting account resolution remains unavailable and fails
closed rather than preventing unrelated service composition.

WPF's accounting feature constructs workstation-local JSON-backed FundStructure and FundAccount
services behind the same migration gate; it passes no shared metadata service to FundStructure.
Source inspection does not establish Windows runtime coverage.

## Evidence limits

Focused synthetic contracts have run against local services and isolated real PostgreSQL instances.
The scope and counts for a particular change must be reported with that change; these tests do not
prove live-provider behavior or substitute for production composition, concurrency, or Windows
runtime validation. Every pair above has a disposition. The one behavior still
unresolved, reconstructing overwritten AssetOperations role and position metadata, is tracked in issue
#4452. Both implementations of each pair remain; this inventory does not claim they were merged into one.
