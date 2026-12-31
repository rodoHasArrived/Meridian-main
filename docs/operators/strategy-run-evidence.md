# Investigate a strategy run

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-16

**Scope:** browser workstation and read-only host API

A researcher sees an initial loss in Portfolio. Accounting shows no corresponding loss in the
posted book. Before proposing a correction, establish which run, source and date each view used.
A simulated loss can be correct even when there is no accounting entry to find.

## Start with the retained run

1. Use an authorized session in the intended company. In Strategy, select a retained run.
   Record its exact run ID, engine, mode, dates and available strategy and input hashes. A strategy
   name can cover many runs. An unsaved [Builder result](../start/common-workflows.md#4-run-a-backtest)
   has no run ID to investigate. Check the **Market data** column too: a **Mutable** backtest can
   give a different result when rerun because its stored data changed. See
   [how a retained run records its dataset](research-working-sets.md#how-a-retained-run-records-its-dataset).
2. In Portfolio, select the same run. Check attribution, equity curve, cash flow and fills
   separately. A failed request or a response carrying another run ID leaves that source
   unavailable. Other matching results may still display. Keep the warning with your comparison.
3. In Strategy, open the run ledger. The browser route is `/workstation/strategy/run-ledger`. A synthetic
   example of the query is `?runId=example-17&asOf=2026-01-30`. Substitute the actual ID within
   your session and preserve the company context. Use one valid calendar date. Omit `asOf`
   for run end. An empty, repeated or invalid date needs correction.
4. Check both trial balance and journal. The browser requests the **inclusive end of the UTC
   day** for both. The explorer has its own run filter. Its presence alone cannot establish
   that either dated read succeeded. If one read fails, retry the same scope before comparing.
5. For posted activity, open Accounting and independently confirm book, basis, currency, period
   and posting references. Follow [posted balance explanations](posted-balance-explanations.md)
   and [statement reconciliation](reconciliation-operations.md) for differences in the books.

## Check the first loss

For a native backtest opening with 10,000 currency units, a first observed equity of 9,800
already implies a 200 drawdown. Starting the peak at 9,800 instead would hide that loss.

| Observation | Equity | Running peak | Drawdown in currency units | Drawdown fraction |
| --- | ---: | ---: | ---: | ---: |
| First | 9,800 | 10,000 | 200 | 0.02 |
| Second | 10,100 | 10,100 | 0 | 0 |
| Third | 9,595 | 10,100 | 505 | 0.05 |

For these points the peak is the greater of the previous peak and current equity. Subtract
equity from that peak and divide the difference by the positive peak. The API's
`drawdownFromPeakPercent` is a fraction, so 0.05 represents a 5% loss. Portfolio plots it as −5%. For a nonpositive peak the
implementation emits zero for the fraction. That fallback cannot establish that capital was safe.

The ordinary snapshot series can report the first observation as `initialEquity` even though
the native backtest uses initial capital for its starting peak. Check the engine before applying
this example elsewhere. For covered calls the read service joins modeled equity to underlying
cash by date. That cash does not include a reconstructed option cash ledger. A summary-only
archive may retain a headline while lacking enough observations to rebuild the curve.

## Read the evidence behind the view

Use the authenticated client's network inspector. Keep credentials, request headers and raw
account data out of tickets. These GET requests use the selected run ID. The workstation routes
below require `ViewStrategies` or `ManageStrategies`. The portfolio cash-flow handler also
accepts `ViewTrades`. The workstation handlers also check run access. Access to a run alone cannot establish ownership of the accounting book.

| GET path | Inspect |
| --- | --- |
| `/api/workstation/runs/{runId}/equity-curve` | Run ID, dated points and retained drawdown metrics |
| `/api/workstation/runs/{runId}/attribution` | Run ID and attribution for that run |
| `/api/workstation/runs/{runId}/fills` | Run ID and fills, including any symbol restriction |
| `/api/portfolio/{runId}/cash-flows` | Run ID and projection parameters such as currency and bucket days |
| `/api/workstation/runs/{runId}/ledger` | Summary, including any `balanceComparisonUnavailableReason` |
| `/api/workstation/runs/{runId}/ledger/trial-balance` | Array of rows for the request scope. Check `asOf` and any `accountType` filter. |
| `/api/workstation/runs/{runId}/ledger/journal` | Array of entries. Check `asOf` and any inclusive `from` and `to` timestamp filters. |

Two responses need special care.

- **Fills.** When `fillRowsRetained` is false the handler keeps run-wide totals even with a
  `symbol` query. An empty detail array then gives no symbol-level count.
- **Cash flow.** The [projection service](../../src/Meridian.Strategies/Services/CashFlowProjectionService.cs)
  labels amounts with the requested currency (default USD) without converting them. Confirm
  native currency and any FX evidence elsewhere. The ladder starts at `asOf` or run start and
  defaults to seven-day buckets. Totals include all projected entries. Do not use that label or
  those totals as proof of settled cash at the cutoff.

For example, the browser date above becomes `asOf=2026-01-30T23:59:59.9999999Z` on the two
dated reads. A midnight timestamp would omit later entries that day. Preserve the request
alongside the returned arrays. A filtered subset can omit the other side of a comparison.

- **Access denied** — verify the session and permitted scope. Do not broaden the query.
- **404** — check the selected ID, visibility and retained detail. An unavailable curve or
  ledger can produce this response even for a known run.
- **501** — check host service registration. Retrying with a different run cannot supply a
  missing service.
- **Successful but incomplete** — an empty set, missing currency, unavailable basis or missing
  position quantity cannot establish a zero balance. Do not infer currency from the UI locale
  or post an adjustment to fill the gap.

Use the [ledger source selection rules](../architecture/ledger-architecture.md#which-journal-answers-the-question)
to classify the result. Retain the scope, UTC cutoff, source, filters, missing evidence and
redacted errors with the review. A run comparison confers no trading, posting or close approval.

## Maintenance

Check the [route constants](../../src/Meridian.Contracts/Api/UiApiRoutes.cs),
[handlers](../../src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.cs),
[curve calculation](../../src/Meridian.Strategies/Services/StrategyRunReadService.cs) and
[focused browser tests](../engineering/README.md#browser-workstation-slices) when these reads change.

## Investigate accounting evidence

In a paper or live run, open **Accounting evidence** under monitoring. Select current
orders, a finding or a dated observation and choose **Read evidence**. A finding narrows
the investigation by date when available. It does not establish why an order occurred.
An undated finding opens current orders. An observation preserves its identifier,
activation and exact offset timestamp.

The order list covers typed admissions for the run across retained activations.
A restart with zero fills does not release an outstanding order. Expand an attempt
to see its retained state and individual increments. For example, cumulative reports
of 40 and 70 on a 100-share order give increments of 40 and 30, leaving 30 potentially
executable. A confirmed cancellation affects the working remainder only.
Missing charges are unknown. Never infer booked quantity from execution quantity.

The selected time filters durable order records inclusively before grouping. Provider
activity is excluded. Journal references are a separate current read. They identify
the authorized run, book and period. For newly retained exact-origin fills, the
already initialized posting writer may supply a current pending record or a durable
historical acknowledgement. Receipt IDs are confirmation references, not a current
effective booking verdict. For supported synthetic USD cash-equity fills, an exact
pending charge and an independently read trade journal can show a missing commission
during that ledger read. A historical cut does not turn this into historical accounting
evidence; pending and ledger observations are not an atomic snapshot.
Legacy or conflicting evidence remains unknown. No historical or restated accounting
verdict is available. Treat all gaps as outstanding investigation work.
Refresh after a stale page. No action in this panel posts, retries, reconciles or
approves anything. The WPF client does not yet display this panel.

### Current commission evidence

Choose **Current orders** to inspect a synthetic USD equity trade posted through the
canonical v2 paper path. The receipt lists the effective original trade, expected
commission, posted commission and the unpaid difference. A failed handoff describes
the last retained posting attempt. A charge can already have reached the journal
while acknowledgement remains outstanding. Do not submit a second charge.

For example, consider a 100-share buy with fills of 40 at $10 and 30 at $11. With
commissions of $2 and $1.50, the expected cash movement is −$733.50. If only the
second commission is missing, the journals show −$732 and the outstanding commission
is $1.50. With the first acknowledgement and explicit zero other costs, the attempt
shows 70 trade shares, 40 fully booked and 30 incomplete. The other 30 shares are
still potentially executable. A strategy restart reporting zero fills changes none
of those receipts.

After a posting store restart a failed fill can still have its durable event. The
store can discard old acknowledgements during compaction. In that case **Run journal
only** preserves the journal amount without assigning it to an attempt or treating
the fill as acknowledged. A missing publisher snapshot also prevents confirmation
of fully booked shares. Normal accounting startup may block the host while posting
failures remain. The investigation cannot bypass startup or start a store.

Only current, uncorrected receipts for a unique retained paper attempt qualify for
attempt totals. Reused IDs, other fees, a different posting scope, corrections,
unreadable sources or a changing snapshot can leave gaps. An absent row gives no
assurance that a charge was paid. Paper receipts provide no evidence of a provider
statement allocation or settlement.

### Check one retained statement

For current paper orders, enter the **Statement run ID** from reconciliation, then
choose **Read evidence**. Leave the field empty to skip statement reads. Each result
identifies one retained comparison by completion time and artifact digest. A match
requires one source row, one trade journal and its original USD cash line. Check
the attempt, fill and group references. A break instead shows the original case
when its evidence cites the row, hash and ledger record. The view does not follow
later case decisions or certify that this import is the latest.

The signed difference is ledger cash minus statement cash for the trade component.
For example, −330 USD against −300 USD gives −30 USD. A separate unpaid commission
of 1.50 USD remains an independent obligation. Never add it to a statement difference
without an explicit allocation for the fee. No share quantity follows from a cash
ratio. Even a zero difference leaves settlement unverified.

The original execution report must name the same broker activity as the statement.
Conflicting reports that reuse that ID block the link, even on the same attempt.
The amount-break example also requires a retained external ID on the ledger side.
A paper journal carrying only the internal fill GUID cannot supply that ID.
A matched price, date and amount alone cannot establish ownership. Paper reports
without that identifier, historical selections, split groups, FX, bundled charges
and missing source bytes leave gaps. A blank result gives no information about
another account or the existence of a requested import. Access requires the same
signed-in company and statement permission as reconciliation, in addition to the
run, trade, account and ledger checks.

### Read API

`GET /api/workstation/runs/{runId}/accounting-evidence` accepts `asOf` with an explicit
offset, optional `observationId` at that exact cut, `take` (1–100, default 50) and
the returned `cursor`. For a current selection, optional `statementRunId` selects
one retained import. Alternatively, `statementRunIds` selects up to four comma-separated,
distinct retained import IDs; do not supply both parameters. Neither selection is compatible
with historical `asOf`. Each selected import must independently authorize and verify an
allocation for the current page; missing, competing or changed comparisons leave the
combined allocation unknown. This is explicit selection, not automatic discovery or
account-wide statement coverage. The response includes `statementAllocations` with the retained
rule, group or break references, and decimal cash and tolerance strings. Preserve all other parameters between pages. A 409 requires
a fresh read. Pages contain at most 500 fills. More than 50 reports per attempt or
150,000 account events produces an explicit gap. Values are decimal strings. No
complete-population totals are implied. Access requires a signed-in strategy reader
with trade access to the run account. Ledger references require separate book access.


The `currentCommissions` array is limited to current selections with at most 50
distinct fills on the page. Narrow the page with `take` when necessary. A null
attempt or null fully booked quantity means that proof was unavailable. Signed
cash uses debit minus credit. Amounts remain decimal strings in USD. A legacy WAL posted
marker alone does not prove fully booked shares: the positive scoped acknowledgment must
bind the original event and exact effective journal components.

The optional current handoff field is returned only under the existing authorized
book and admitted-attempt identity. Opening the panel does not initialize a posting
writer. The positive acknowledgement format is forward-only: version-three snapshots
carry unpublished receipts until the immutable per-fill file is durable. Older
binaries cannot interpret that snapshot version; retain all WAL, snapshot and receipt
files and roll forward rather than rewriting evidence. A completed receipt does not
prove the fill is still effective after correction or reversal.

### Indexed statement candidates (opt-in)

For a current investigation, `discoverStatements=true` locates up to four new source-evidenced imports
indexed by the exact authorized account and ledger period. It cannot be combined with explicit run IDs
or historical `asOf` queries. Each candidate undergoes the same authorization, source-byte, completed
comparison and allocation checks as a selected ID. The candidate set is re-read before returning
allocations; a missing or conflicting candidate, a fifth candidate, or a changed set leaves allocation
unknown. A candidate without a matching allocation on the current page also leaves the combined
selection unknown. The cursor binds discovery mode, not a frozen candidate set across pages.

Index publication precedes import publication; an interruption can leave an orphan locator which does
not establish evidence. Older unindexed imports are not scanned. The store supports an explicit, authorized one-ID
locator repair for source-verified historical imports; this is not exposed as an operator route and
never upgrades an unverified legacy import. An empty index does not
prove that a statement is absent. This is a bounded locator, not a complete inventory or settlement
authority. Explicit selection remains available.
