---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-FSHARP-LEDGER
path: src/Meridian.FSharp.Ledger
status: active
owner_lane: Accounting and Ledger
last_reviewed: 2026-12-21
---

# src/Meridian.FSharp.Ledger

`FundEconomics` accruals round to 2 decimals with away-from-zero midpoint rounding, the same policy as `LedgerCurrencyRounding.RoundCurrency(decimal)` for posted ledger amounts. The kernels take no currency, so they do not apply per-currency minor units.

## Purpose

FSharp Ledger contains deterministic ledger models, accounting calculations, reconciliation matching, and reconciliation-case workflow rules.

## Layer responsibility

Fund review combines a pre-fee NAV with explicit fee and waterfall inputs. Reconciliation supports retained break identities and grouped settlement proposals within one scope. See the [financial decision guide](../../docs/integrations/fsharp-integration.md#replaying-and-reviewing-financial-decisions).

This layer should express ledger calculations in functional form while keeping persistence and UI concerns outside the project.

## Key folders and files

- `Meridian.FSharp.Ledger.fsproj` - F# ledger project boundary.
- `StatementReturns.fs` joins complete UTC days and reviewed statement periods, classifies overlapping
  cash activity and checks each closing cash balance and dated cash control. A nonzero residual blocks
  publication. Pass only accepted external movements to the return kernels.
- `TransferMatching.fs` classifies retained cash observations for account, owner and household returns.
  A unique complete pairing of declared transfers is required within each connected group of candidates.
  Each edge spans at most five calendar days. Supply all authorized observations before projecting the
  measurement scope and dates. Preserve ordinary deposits, withdrawals and transfers in transit.
- `TradeAccounting.fs` - signed fill allocation, lot basis and commission slices, and gross
  realized P&L. Backtests split commissions proportionally. Paper execution charges the
  closing leg on a reversal. Both supply amounts in the instrument's settlement units.
- `PortfolioValuation.fs` prices a complete set of signed positions, separates currency
  and price gains, and combines accrued interest, functional cash, liabilities and fees.
  Supply every expected position with its own stable key. Use a missing price or FX
  observation to withhold the entire NAV and return keyed failures. A supplied zero
  price represents an approved write-down. FX is functional units per local unit.
  Use one closing FX rate per currency across lots. Historical acquisition rates
  can differ and are reflected in each lot's functional basis.
- `CorporateActions.fs` applies split ratios, cash distributions and raw historical
  adjustments. The host determines eligibility and effective dates. A split preserves
  retained carrying basis. Only a split changes adjusted volume.
- `ClosingMarks.fs` - compare independent raw closes and assess valuation dates, price
  positivity and confidence. The primary close stays authoritative. Disagreement or an
  unrepresentable difference lowers confidence. A future session always needs review.
  `EvaluateTier` can advance past a documented stale mark with explicit permission
  only when it also meets the confidence threshold.
- `PeriodManagement.fs` replays calendars and closes with retained IDs and ordered timestamps.
- `AccrualTypes.fs` - direct-lending accrual entry validation and deterministic period summaries.
- `WorkflowTransitions.fs` - which step may follow which for journal approvals, ledger report packs, operator report packs and corporate-action cases. The two report-pack lifecycles differ on purpose.
- `ReconciliationBreakRules.fs` - classify strategy breaks and governance severity from portfolio and ledger check results. C# supplies source metadata and balance availability, maps the decisions to contract enums and owns identity, queue updates and persistence.
- `ReconciliationMatching.fs` - best-first assignment and one-to-many split search shared by the reconciliation engines. Pure; hosts supply candidates, tolerances and any extra acceptance check.
- `SnapshotMatching.fs` - which positions and cash rows from different sources match: exact groups, scored pairs, splits and reference hints. Pure; the host supplies rows, tolerances and business-day distance.
- `StatementMatching.fs` - which broker statement positions, cash balances and transactions match internal rows, and which need review. Pure; the host supplies rows, tolerances and the statement window.
- `ReconciliationCaseWorkflow.fs` - pure transition legality and provider-ledger tolerance checks for reconciliation cases.
- `ReturnMeasurement.fs` - W10-PERF-001 return kernels: time-weighted (sub-periods break at external flows; a flow date without a valuation falls back to a labeled `LinkedModifiedDietz` approximation), single-period Modified Dietz, and money-weighted XIRR (Actual/365) that finds every root and returns `ReviewRequired` with candidates when there are none or several. Mixed currency blocks a figure, unposted inputs make it `ProForma`, and translation is explicit at each item's as-of rate. Pure; callers filter inputs to scope and period.
- Ledger calculation modules and functional domain types.

## Important workflows

Use this module for ledger calculations and deterministic reconciliation rules that support reconciliation and governed reporting. Keep repositories, hash persistence, provider clients, endpoint handlers, and UI composition in C# layers.

`WaterfallMarkPriceSource.SelectAsync` reports the first available tier and how many
tiers were consulted. `CrossCheckedMarkPriceSource` supplies an independent raw close
from the same symbol and session when available. It compares against the primary
before rounding any evidence for display. `ValuationFreshnessPolicy` applies its
configured age limit and minimum confidence to the selected mark. Missing dates,
future dates and unknown confidence cannot authorize a valuation.

## API contract notes

- `LedgerInterop.ClassifyBreakFacts` trims string fields before mapping DTOs into `RawBreakFacts`, so classification is stable for equivalent break facts that differ only by surrounding whitespace.
- `LedgerInterop.ValidateJournalEntry` queries the caller's posted-id sets in place; it builds a set only when handed a plain sequence, so posting cost no longer grows with the number of ids already posted.
- `LedgerInterop.ValidateAccrualEntry` and `BuildAccrualSummary` expose direct-lending accrual
  validation and period summaries to C# services without adding persistence concerns to this
  project.
- `ReconciliationCaseWorkflowInterop` exposes C#-friendly transition and provider-ledger checks while keeping the lifecycle rule table pure. The shared Accounting casework lifecycle maps legacy review flows onto `Investigating`, `Resolved`, `SignedOff`, and privileged `Reopened` states so browser, WPF, and repository wrappers use one deterministic transition table.

## Diagrams

See `DIA-ASSURANCE-LOOP` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-FSHARP-LEDGER -->
| Roadmap item | Title |
| --- | --- |
| `W4-RECON-001` | Portfolio ledger reconciliation readiness |
| `W4-RPT-001` | Governed report pack readiness |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-FSHARP-LEDGER -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj /p:FSharpTestSlice=Ledger --logger "console;verbosity=normal" /p:EnableWindowsTargeting=true /p:NodeReuse=false
```

## Change rules

Keep ledger calculations deterministic and evidence-friendly.

## Related docs

- `docs/source/generated/source-roadmap-traceability.md`
- `docs/ai/claude/CLAUDE.fsharp.md`
