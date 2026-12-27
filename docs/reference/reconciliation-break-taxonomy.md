# Reconciliation Break Taxonomy (Versioned)

**Status:** active
**Owner:** financial-operations
**Reviewed:** 2026-12-08

Meridian classifies a reconciliation break in more than one place. Read this page with the layer
you are looking at in mind:

| Layer | Source | Answers |
| --- | --- | --- |
| Kernel taxonomy | `Meridian.FSharp.Ledger` (`ReconciliationClassification.fs`, `LedgerInterop.ClassifyBreakFacts`) | Which canonical class and reason codes a break has |
| Statement tolerance profile | `StatementToleranceProfileStore` | Whether a broker or custodian statement row matches internal records at all |
| Statement break classifier | `StatementBreakClassifier` | For a statement break: its type, severity, materiality, recommended action, and whether it becomes a case |
| Case SLA | `ReconciliationSlaCalculator` | When a queued case is due, warned and breached |

```mermaid
flowchart LR
    Row[Statement row] --> Tol{Within tolerance profile?}
    Tol -- yes --> Match[Match link]
    Tol -- no --> Cls[Statement break classifier]
    Cls --> Sev[Type, severity, materiality, action]
    Sev --> Case{Material, unresolved and severity at least Medium?}
    Case -- yes --> Queue[Break queue case with SLA]
    Case -- no --> Evidence[Retained as evidence only]
```

## Kernel taxonomy

`Meridian.FSharp.Ledger` classifies reconciliation breaks through a **closed, versioned model** so
governance, UI and API layers can consume stable outputs.

### Taxonomy version

- `reconciliation-break-taxonomy/v1`

### Canonical break classes

- `Timing`
- `Quantity`
- `Price`
- `Instrument`
- `CashFlow`
- `CorporateAction`
- `MappingError`

### Reason codes (v1)

- `TimingOutsideTolerance`
- `SettlementDateMissing`
- `QuantityMismatch`
- `QuantitySignMismatch`
- `PriceMismatch`
- `PriceMissing`
- `InstrumentIdentifierMismatch`
- `InstrumentMissing`
- `CashAmountMismatch`
- `CashCurrencyMismatch`
- `CorporateActionTypeMismatch`
- `CorporateActionFactorMismatch`
- `MappingKeyNotFound`
- `MappingConflict`
- `UnsupportedBreakTypeFallback`
- `NoDeterministicSignalFallback`

### Migration strategy for unknown/new break types

When upstream producers emit break types outside the known taxonomy:

1. The kernel keeps processing (no throw / no null classification).
2. Classification safely falls back to:
   - `BreakClass = MappingError`
   - `ReasonCodes` including `UnsupportedBreakTypeFallback`
3. Outputs remain stable for UI/API consumers while new break categories are evaluated for a future taxonomy version.

### Interop surface

`LedgerInterop.ClassifyBreakFacts` returns stable DTOs:

- `TaxonomyVersion`
- `BreakClass`
- `PrimaryReasonCode`
- `ReasonCodes`
- `IsFallback`

`LedgerInterop.ToBreakRecordClassificationDtos` maps persisted `BreakRecord` rows into governance/API-safe canonical payloads with stable identifiers and classification metadata.

This allows governance experiences to remain compatible while F# internals evolve under explicit version upgrades.

## Statement break severity

`StatementBreakClassifier` (in `Meridian.FinancialOperations.Reconciliation`) handles breaks from
statement reconciliation. Severity values come from `ReconciliationBreakSeverity`: `Info`, `Low`,
`Medium`, `High`, `Critical`. The statement classifier assigns only `Low`, `Medium` and `High`.

| Break type | Material when | Severity if material | Severity if not | Recommended action |
| --- | --- | --- | --- | --- |
| `SecurityMappingBreak` | the field is not optional metadata | `High` | `Low` | map security |
| `AccountMappingBreak` | the field is not optional metadata | `High` | `Low` | request broker clarification |
| `CurrencyMismatch` | statement and internal currencies differ | `High` | `Low` | review cash posting |
| `MissingInternalPosition`, `MissingBrokerPosition`, `PositionQuantityVariance` | absolute quantity variance ≥ `0.0001` | `High` | `Low` | request broker clarification |
| `CashBalanceVariance` | absolute variance ≥ `0.01` | `High` | `Low` | review cash posting |
| `MissingInternalTransaction`, `MissingBrokerTransaction` | absolute variance ≥ `0.01` | `Medium` | `Low` | inspect ledger transaction |
| `FeeOrTaxVariance` | absolute variance ≥ `0.01` | `Medium` | `Low` | inspect ledger transaction |
| `TransactionTimingVariance` | always | `Medium` | — | verify settlement date |

A break becomes a queue case only when it is material, unresolved (`Open`, `Investigating`,
`InReview` or `PartialMatch`, or no status), and at least `Medium`. Low-severity cases are possible
only through a policy with `CreateCasesForLowSeverityBreaks`.

Statement runs can also raise `TOLERANCE_AGGREGATE_EXCEEDED` (category `tolerance-aggregate`): the
run's within-tolerance matches differ by more in total than the profile's `absorbedVarianceCap`. It is
one review break that cites every absorbed match on both sides; the matches stay matched and nothing
posts. It cannot carry an adjusting journal, because it has no single residual. Its case is about the run,
not one record: it links to the run's match summary and its audit trail starts with `ToleranceAggregateCaseCreated`.
`TOLERANCE_AGGREGATE_NOT_COMPARABLE` (same category) means the limit could not be checked: some of those
differences have no FX rate to the base currency. Its amount is the base-currency part only. A
bank-statement run compares in the account's currency, so when that is not the ledger book's base currency
its total is converted at the period-end rate, or raises this break when no dated rate is available.

Points that are easy to misread:

- **The materiality thresholds are fixed.** They come from `StatementBreakWorkflowPolicy.Default`,
  and no host configuration or tolerance profile changes them. A tolerance profile decides whether a
  row matches; it does not change how an unmatched row is classified.
- **Thresholds are in the row's own units.** `0.01` is compared with the amount as reported, in the
  row's currency, not converted to base currency. A currency difference is a separate
  `CurrencyMismatch`, not a variance.
- **Without an internal amount, the statement amount is the variance.** When a row carries only the
  statement side, the absolute variance is the magnitude of the statement amount (or statement
  quantity for position rows).
- **Row kind sets the type.** Cash-balance rows classify as `CashBalanceVariance`, fee rows as
  `FeeOrTaxVariance`, transaction and dividend rows as `MissingInternalTransaction`, position rows
  with no symbol as `SecurityMappingBreak`, and other position rows as `PositionQuantityVariance`.

Other producers set severity directly. Security Master validation maps `Critical` → `Critical`,
`Error` → `High`, `Warning` → `Medium` and `Info` → `Info`; shadow-book valuation breaks are `High`
or `Critical`; and an unrecognized severity string read from a retained run maps to `Medium`.

## Case SLA defaults

When no SLA policy provider supplies a policy, `ReconciliationSlaCalculator.DefaultPolicyFor`
applies:

| Severity | Due after (business hours) | Warning after |
| --- | ---: | ---: |
| `Critical` | 4 | 2 |
| `High` | 8 | 4 |
| `Medium` | 24 | 12 |
| `Low`, `Info` | 40 | 20 |

A case with `Critical` priority is due within 4 business hours whatever its severity. Business hours
run 09:00–17:00 UTC on weekdays unless a calendar resolver supplies holidays. The clock starts when
the occurrence was first observed, pauses while a case is awaiting evidence and has evidence or a
close-evidence comment attached, and stops when the case is resolved or superseded. Sign-off does
not stop it by default.

## Statement tolerance profiles

Tolerance profiles are governed, versioned thresholds for cash, position and transaction matching.
The built-in `statement-default` version 1 allows a cash difference of `0.01` with a five-minute
settlement-time window, a position quantity difference of `0.0001` with no market-value or price
difference, and a transaction cash difference of `0.01` on the same settlement date. A cash rule may
also carry a basis-point tolerance; the allowed difference is then the larger of the absolute and
the basis-point amount. A position rule may do the same for market value, and a stated price
may then differ by the same basis points.

Operators create and revise profiles through **Settings → Operations** or
`/api/reconciliation/tolerance-profiles`; see
[Choose and change tolerance profiles](../operators/statement-reconciliation-report-operations.md#choose-and-change-tolerance-profiles)
and the [API reference](api-reference.md#statement-tolerance-profiles-apireconciliationtolerance-profiles).

