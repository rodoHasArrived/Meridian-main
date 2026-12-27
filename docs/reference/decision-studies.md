# Decision study contracts

The offline [decision study command](../examples/decision-studies/README.md) accepts the
case-sensitive JSON representation of `Meridian.Strategies.DecisionAnalysis.DecisionStudy`.
`DecisionStudyCalculator.Evaluate` returns a `StudyResult` with the original `StudyScope`,
model identifier, advisory flag and results for the supplied sections. Every section uses
the same decision cutoff, evidence version and currency. An invalid section rejects the
whole request. No study has posting, order admission or broker authority.

| Section | Input | Output |
| --- | --- | --- |
| Questions | Each DataQuestion gives two conditional pairs of net payoffs, the probability of A and resolution costs. | InformationValue rows sort by descending net resolution value, then ordinal identifier. A zero-probability interpretation cannot cause a decision change. |
| Withdrawal | WithdrawalCase contains matching arrays of PortfolioStep observations with signed financing costs, settlements, margin and exposure. | WithdrawalResult includes each PortfolioPath summary and signed differences for net profit and minimum free cash. Positive changes favor withdrawal on that measure. |
| Short | ShortCase gives remaining horizon, share count, flat reference mark, target, annual borrow rate, day basis, distributions and incremental exit cost. | ShortResult includes the net value of holding, the highest affordable annual rate and break-even cover price. |
| Amendment | AmendmentCase contains dated AmendmentStep rows with current and proposed receipts, common movements and discount factors. | AmendmentResult separates present value, the existing cash deficit, the change in deficit, the absolute fee required and the unpaid balance after crediting the offer. |
| Dependency | DependencyCase contains mutually exclusive Disruption states and annual backup costs. | DependencyResult reports the annual price supported by modeled avoided losses. Each DisruptionResult shows remaining shortfalls under both configurations. |

See [record declarations and validation](../../src/Meridian.Strategies/DecisionAnalysis/DecisionStudy.cs)
and the [complete example](../examples/decision-studies/scenario.json).

## Connected workstations

Select a linked fund account in **Trading → Positions → Decision studies** in the browser or
**Fund Accounts → Decision studies** on Windows. Select **Portfolio reconstruction** first
to inspect holdings. **Refresh and evaluate** reads the configured institution on demand.
**Use snapshot** reuses current execution evidence. The browser accepts one question, payment
or disruption at a time and converts percent fields to fractions. The Windows editor accepts
the full assumptions object below, including arrays. Enter rates as fractions there.

Both clients call `POST /api/workstation/trading/decision-study`. This synthetic example
evaluates a short only if the linked account actually holds that short.

```json
{
  "fundAccountId": "11111111-1111-1111-1111-111111111111",
  "refresh": true,
  "assumptions": {
    "short": {
      "symbol": "ABC", "target": 94, "days": 90, "basis": 360,
      "dividendPerShare": 1, "incrementalExitCost": 0, "assumedAnnualRate": 0.24
    }
  }
}
```

An empty `assumptions` object returns the reconstructed portfolio alone. All sections are
optional. The [input records](../../src/Meridian.Ui.Shared/Services/BrokerDecisionStudy.cs)
use camel case on the wire. The server rejects injected balances, order instructions,
unknown assumptions, missing required terms and expired observations.

| Section | Account evidence | Operator supplies |
| --- | --- | --- |
| `short` | Current equity short, quantity, mark and matching provider borrow rate when supplied | Target, horizon, 360 or 365 basis, dividends and incremental exit cost. Supply an explicit fallback rate when absent, including for Alpaca. |
| `withdrawal` | Retained cumulative equity fills by run must explain every position. No working orders or missing marks. | Accessible run ID, uniform price change, margin fraction, annual short rate, days and exit cost. The single-period projection unwinds at current marks, applies the shock to retained exposure and charges simple financing on opening shorts over 365 days. |
| `questions` | Account currency and evidence cutoff | Discrepancy IDs, probabilities, conditional net payoffs and costs. The operator determines the economic effect of each interpretation. |
| `amendment` | Opening account cash | Loan ID, floor, offered fee and dated cash flows with discount factors. |
| `dependency` | Usable cash capped by account cash and settled cash, floored at zero. Blocked transfers give zero. | Annual price, loss per unfunded unit and mutually exclusive states with accessible fractions and usable backup funds. Supply `assumedSettledCash` if settlement is unknown. |

The response includes `portfolio.scope`, an evidence digest, totals, marks, provider, reconciliation
status, applicable rate and liquidity sources, and advisory results. A digest identifies the
inputs. It does not retain a historical portfolio. The freshness window defaults to 30 seconds
from the oldest observation. Future observations fail. Cash plus signed market values must
match equity within 0.01 in a single currency.

### Provider and permission boundaries

* The server resolves the stored account link. Active Alpaca execution uses the existing
  double-read broker and order reconciliation service. Only its ready snapshot supports
  withdrawal or order review. Reconciled US options can contribute to portfolio totals.
* Other registered portfolio adapters, including a configured Robinhood read-only bridge,
  can supply complete equity observations on refresh. Incomplete snapshots, including an
  IB session snapshot without an explicit completeness assertion, are unavailable. This
  path neither imports accounting transactions nor enables order reviews.
* Both endpoints require an authenticated tenant and company. Preview requires account
  trade visibility. Refresh additionally requires trade execution or order management
  access under the existing brokerage sync policy. A withdrawal requires strategy access
  and visibility of that run. Confirmation requires scoped trade execution permission.

### Review and execution

Only a nonpositive remaining return on a whole-share US equity short can produce a
`review`. The review is limited to a market buy to cover the full reconciled position.
The server requires an enabled, validated Alpaca route matching the account and environment,
a healthy connection and no conflicting working or pending order. This feature changes no
gateway settings. An evaluation never sends an order.

After an explicit operator confirmation the client posts `fundAccountId`, `reviewId`,
`evidenceVersion` and `confirmMarketBuy: true` to
`/api/workstation/trading/decision-study/confirm`. The server binds the single-use review
to the operator, scope, snapshot and expiry. A newer eligible review for that account
replaces the previous one. A restart invalidates reviews. The existing order manager
applies risk, audit and approval controls. A pending approval (HTTP 202) is still parked.
Release rechecks the original evidence. If it expired, retire the escalation and refresh.
After an uncertain response check orders and approvals before taking another action.
No transfer, loan amendment, strategy shutdown or accounting posting runs through this path.

## Connected economic comparisons

### Deploy a read-only pilot

The economic comparison extension is **off by default**. Use a host and matching browser or Windows client from the same build. Before activation, assign the pilot account grants, configure the host's ASP.NET Core Data Protection key ring for persistent, access-controlled storage and set the data directory retention policy. A temporary key ring cannot reopen receipts after restart. Hosts sharing a data directory need the same protected key ring and application discriminator. Restrict both to the service identity. Plan for receipt growth and remove expired files under the institution's evidence policy.

1. Start in an isolated environment with an explicitly saved brokerage account link and a read-only provider or paper account. Inferred and legacy links without an immutable link ID cannot be used. Reconcile the account and verify its provider, external identifier and environment.
2. Set the environment variable `MERIDIAN_ECONOMIC_STUDIES_ENABLED=true` for the host process and restart the workstation host. This enables previews and receipt access for existing authorized users. Keep trading and routing switches unchanged. The host is the enforcement point. A disabled host refuses the new comparisons and receipt reads.
3. In Trading → Positions → Decision studies or Windows Fund Accounts → Decision studies, choose a comparison. Use a current reconciled snapshot or choose **Refresh and evaluate** to read the linked institution with the additional scoped refresh permission. Use decimal fractions in the Windows assumptions editor and percentages in browser fields labeled with %.
4. Check the observed provider, cutoff, cash source, holdings, model version and digest. Copy the receipt ID. Reopen using **Open economic receipt** with the same linked account. On Windows enter the ID in the template and choose **Use snapshot**. Reopening reads only historical evidence and cannot refresh or initiate a trade.
5. Test denial without the account grant, with the wrong company and after relinking. Check that a stale observation fails and that the older receipt remains marked historical after restart with persistent keys. Disable the switch and restart to roll back. Existing receipt files are preserved. Other decision studies use their existing controls.

The host binds each protected receipt to the operator, tenant, company, fund account, provider, external account, environment, immutable link ID and receipt ID. The receipt under `workstation/economic-studies` contains the reconstructed portfolio, evidence times and digest, assumptions, model and outputs. It cannot recreate the original raw broker response. A missing or inaccessible receipt cannot establish that a transaction occurred. Changing accounts or grants requires a new authorized read. The economic comparisons have no confirmation or submission path.

### Evidence and assumptions

Use one section inside `assumptions.economics` per request. Never combine a comparison or a receipt lookup with another study. The server supplies USD cash and positions. Usable cash is the lower of reported cash and settled cash. When the latter is missing, supply `assumedSettledCash` explicitly. Restricted, incomplete and negative-cash evidence blocks evaluation. Reconciled execution accounts must have no reserving orders. Read-only observations do not establish order reconciliation. The model is advisory and cannot establish that specific rights, limits or prices are contractually valid.

| Section | What the comparison measures |
| --- | --- |
| capital | Two simultaneous proposed commitments with candidate priority at 0%, 40% and 100% size. The operator's margin budget cannot exceed broker excess liquidity. Missing excess liquidity blocks comparison. Both the supplied borrowing limit and a zero-borrowing stress use the same observed cash. Existing holdings already affect broker headroom. |
| collateral | The broker price and operator price for one observed short equity produce alternative same-day hypothetical delivery and funding amounts. Price times absolute shares supplies exposure. This is a single-position proxy with assumed agreement terms. When the alternate call is positive, compare full delivery with the cost of funding the undisputed amount plus a fee. A missing clause blocks the challenge. Neither price replaces a retained observation. |
| credit | Two quarterly cash flows, comparing the proposed cash fraction with an all-cash coupon for quarter one, with and without the offered fee. Quarter two pays cash. Only combinations that maintain the floor appear. Principal and terms are assumed. |
| redemption | A fully settled long equity book is treated as liquid. Compare selling equities with a facility draw after using cash. Include each plan's full modeled costs, the departing share and the two remaining cohorts' shares. A missing authority reference blocks the corresponding plan. These are hypothetical weights and rights. |

A sample capital request follows. Replace the account ID with an authorized link. Each amount is USD and the annual rate is a fraction.

```json
{
  "fundAccountId": "11111111-1111-1111-1111-111111111111",
  "refresh": true,
  "assumptions": {
    "economics": {
      "assumedSettledCash": 100,
      "capital": {
        "incumbentCash": 80, "incumbentMargin": 80, "incumbentProfit": 30, "incumbentCost": 2,
        "candidateCash": 50, "candidateMargin": 50, "candidateProfit": 20, "candidateCost": 1,
        "borrowLimit": 5, "annualRate": 0.06, "marginBudget": 100, "days": 2
      }
    }
  }
}
```

For a receipt, send the same account ID, `refresh: false` and only `{"receiptId":"<saved-guid>"}` as assumptions. The [offline benchmark](../operators/economic-scenarios.md) remains separate. No comparison changes investigation priority, accounting, orders, or agreement terms.
