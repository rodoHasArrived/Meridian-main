# Which receipts protect the reserve?

**Level 2 · Draft for financial and operator review**

The [investigation](financial-workflow-investigation.md) and [portfolio](financial-opportunities.md) chose a single vertical slice. A treasury operator can test which projected credits matter before relying on a planned purchase or payment. Use [the existing account oversight workflow](../operators/account-oversight.md#compare-receipt-delays). No new workspace, dependency, store, permission or execution path.

## Implementation

- The account oversight screen mounts `ReceiptDependencies` inside `NativeFunding` for v4. A deliberate read compares delays independent of the manual preview. The currency table ranks single delays by incremental gap, with evidence drill-down and a joint comparison. Exact decimal strings stay strings. Snapshot changes unmount the result and cancel pending reads.
- `LedgerEndpoints.AccountOversight.cs` uses OversightRead and ExecuteAccountOversightAsync for session, actor, tenant/company, permission and owned account book. It resolves the retained snapshot through IAccountCashForecastService.GetAsync. No caller-supplied amounts, terms, currency, reserve, owner or payment authority. Existing history reads verify replay. Unknown snapshots return 404, unsupported requests 422, unavailable or corrupt history 503.
- `AccountCashForecastEngine.StressReceipts` replays v4 and uses native contributions after allocation and receipt revisions. It checks the residual link, security, source, date, currency and rounded amount. Stable snapshot ID, method native-receipt-deferral-v1, recording cutoff, flow versions and inclusive horizon define the reproduction inputs. No market mark is used as settled cash.
- Start with settled opening plus observed net receipts. Test remaining obligations from the recorded UTC date. For each currency, replay once with all forecast contributions, once without each positive included residual and once without any of those credits. PortfolioCashLadderEngine retains the earliest minimum including opening, nets by day and uses a strict below-reserve breach. Individual effects are nonlinear. The joint bridge checks original cash at the joint trough minus withheld cash by then equals stressed cash. An inconsistent bridge fails closed.
- The reported gap is max(0, reserve − minimum). An increase is the stressed gap less the baseline gap. A zero increase can accompany an earlier breach. A missing closing observation or translation rate does not certify or convert any amount. All other blockers stop the scan. Native amounts use the existing minor-unit convention. A conservative magnitude and reserve guard rejects unsupported precision. Analysis is bounded to limit repeated ladder work. History replay costs still depend on retained history.

## Synthetic case and independent arithmetic

Run from the repository root with the pinned SDK and restored packages.

```sh
dotnet test tests/Meridian.Tests --filter 'FullyQualifiedName~ReceiptStress'
cd src/Meridian.Ui/dashboard
npm ci
npx vitest run src/screens/accounting-screen.account-cash-forecasts.test.tsx src/lib/api/account-oversight.api.test.ts
```

The file-backed service test in `AccountCashForecastTests.ReceiptStress.cs` captures a synthetic USD forecast for October 1–15, 2026, recorded October 8. The USD 100,000 opening and 20,000 reserve belong to one account and book. A 60,000 coupon has a 20,000 gross allocation including 1,000 evidenced withholding. Only 19,000 arrived on October 5. The remaining 40,000 is due October 9. A 30,000 maturity and a 125,000 purchase settlement net on October 12. No extra deductions, other movements or FX assumed.

| USD case | After observed cash | October 9 | October 12 minimum | Reserve gap |
|---|---:|---:|---:|---:|
| Baseline | 119,000 | 159,000 | 64,000 | 0 |
| Defer remaining coupon | 119,000 | 119,000 | 24,000 | 0 |
| Defer maturity | 119,000 | 159,000 | 34,000 | 0 |
| Defer both | 119,000 | 119,000 | −6,000 | 26,000 |

Hand check in thousands of USD — 100 + 19 − 125 = −6. The baseline adds 60 − 20 + 30 = 70. At the trough, 64 − 70 = −6 and 20 − (−6) = 26. Both single increases are zero. Confirm at least one full receipt by the settlement day or review a separate funding contingency, subject to actual restrictions and timing. This is a conditional gap, with no prediction about default or authorization to borrow.

The conventional worksheet needs an allocation reconciliation and four cash paths. Even with the existing manual preview, the operator would need three scenario submissions and four date entries across those submissions from blank forms. The comparison uses one request after selection. This is a count of workflow inputs, with no measured time or savings claim. Tests exercise synthetic retained inputs, API authorization and browser interaction separately. Real evidence intake and human acceptance remain separate.

## Acceptance and subsequent batches

- **Now** — a read-only operator must identify the date, amount, affected currency, joint-only dependency and retained sources, then explain the different full-period baseline without assistance. Reject cross-owner access and missing evidence. Verify unchanged history and no execution capability.
- **Next** — test the same case with treasury and accounting reviewers, including an overdue payable, blocked opening, stale snapshot and same-day settlement. Measure unaided diagnosis, false reassurance, setup effort, scan latency at limits and differences from manual preview. Keep the batch only if users can distinguish conditional gaps from spendable cash.
- **Then** — use stable event keys for opportunities 2, 4 and 14. Require a split coupon, a changed term and a missing journal to reproduce the exact residual and all affected report IDs. Share versioned source and report manifests with 30.
- **After evidence coverage** — add grouped delays and historical collection bands (50) with censoring and missing-source counts. Evaluate 6 and 8 against the same settlement paths and independently verified constraints. Reject any allocation that depends on unauthorized transfers.
- **Longer horizon** — join approved intents to fills, settlements and postings for 3 and 10. Measure traceable amount and orphan count before scoring thesis outcomes. WPF can consume the same read contract after an independent desktop workflow trial.

Independent reviewers should challenge allocation and deduction policy, UTC cutoffs, negative reserves, same-day netting, bounds, history replay, stale corrections, keyboard access and language around recommendations. The result cannot establish intraday liquidity, current evidence completeness, restrictions, future tax, current bank balances or production readiness.

## Validation record

The development build passed after rerunning .NET against the completed dashboard assets. All 404 focused .NET tests passed with no skips, including seven receipt cases, 15 provider Golden Path cases, five currency journal invariants and three tests in PostgreSQL integration classes. The first endpoint fixture failed until it provisioned its synthetic store. The workstation Chromium smoke manifest passed. The broader verify-fast run caught a raw UTC timestamp in the new component. After switching to the shared formatter, all 116 focused browser tests passed across account oversight, forecast interaction, API validation and design-system ratchets. In headless Chromium at 1200 × 850 the forecast panel loaded synthetic C# output through intercepted requests, compared receipts and expanded coupon evidence. It showed 24,000 and 34,000 individual minima, the 26,000 joint gap and the October 12 breach. This was a component exercise with synthetic responses, separate from authenticated endpoint testing. Documentation path, route, roadmap and source README checks passed.

A separate Level 2 AI review found that a historical trough could mask a new shortfall and that very large decimal sums could lose cents. The forward cutoff and magnitude guard address both. The test store must be initialized before capture. See the draft PR for final command results, hosted status and any blocked checks. No live provider, independent human, Windows desktop or release acceptance is implied.
