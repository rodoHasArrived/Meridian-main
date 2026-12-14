# External financial connectivity review: treasury cash basis

**Status:** Strategic review and prioritization input
**Owner:** core-team
**Reviewed:** 2026-12-06
**Baseline:** `d3e3233915e7bf594f89395fecfc3087ea3df403`, origin/main. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted.

This review continues the [5 December review](financial-connectivity-review-2026-12-05.md), which named treasury cash and settlement evidence as the next batch. It records what the source showed, the opportunities considered, and why the per-currency cash basis was implemented first. The accompanying pull request carries the implementation and validation results.

## What external cash meant before this change

Meridian receives cash observations from several kinds of institution: bank statements (camt.053, BAI2, OFX, CSV), Plaid balances, broker account snapshots and custodian statements. They all arrive at the same place, an account balance snapshot with its own date, currency, cash balance and an optional reported pending settlement. Two read paths turned those snapshots into the treasury figures operators see.

| Path | Behaviour at the baseline | Consequence |
|---|---|---|
| Shared read model, `FundOperationsWorkspaceReadService.BuildCashFinancingSummaryAsync` | Added every account's cash balance and labelled the sum with the requested currency. An account with no snapshot contributed zero. | A USD 100 account and a EUR 50 account read as "150 USD". An account that had never reported was indistinguishable from an empty one. |
| WPF, `CashFinancingReadService.GetAsync` | Same cross-currency sum. Pending settlement was computed as securities value minus NAV plus cash, which is always zero because NAV is defined there as cash plus securities. | The desktop pending-settlement figure could never be anything but zero, while the source-reported value was ignored. |
| Reporting cuts, `BuildPortfolioReportingCuts` | The consolidated cut and each account-tag cut repeated the cross-currency sum. Tag cuts hard-coded pending settlement to zero. The live view then stated that cash "is available with no pending settlement". | The browser Reporting screen showed the same mixed total, with an affirmative statement about settlement that no source had made. |

## Opportunities considered

Evidence labels: **verified** means read in source at the baseline during this review; **carried** means taken from the 5 December review without re-verification; **hypothesis** means a product idea with no defect behind it.

| # | Opportunity | Beneficiary and owner | Evidence | Smallest useful step and main cost |
|---|---|---|---|---|
| 1 | Report external cash per currency; total only the reporting currency | Treasury, accounting · shared read model | verified, table above | One shared calculator consumed by both clients. Cost: totals for mixed-currency funds become smaller and need an explanation beside them. |
| 2 | Carry source-reported pending settlement to both clients; unknown stays unknown | Treasury, operations · shared read model | verified | Nullable field on the account row. Cost: none beyond contract parity. |
| 3 | Separate an unobserved account from a reported zero | Operations · shared read model | verified | Count unobserved accounts per currency. Cost: none. |
| 4 | Per-currency cash in cross-fund consolidation | Controller · reporting | verified: `BuildCrossFundConsolidationRow` sums cash, pending settlement and shadow NAV across funds under one currency label | Reuse the calculator per consolidation row. Cost: shadow NAV has the same problem and needs an FX decision. |
| 5 | Per-currency securities value and shadow NAV in tag cuts | Portfolio manager · reporting | verified: tag cuts sum `SecuritiesMarketValue` and `NetAssetValue` across account currencies | Needs a valuation-currency rule; cash alone was separable. |
| 6 | Convert other-currency cash with an explicit, dated FX basis | Treasury · FX and valuation | hypothesis | Requires a rate source, rate date and provenance on the total. Decision needed on which rate is authoritative. |
| 7 | Freshness policy for balance observations | Operations · treasury | inference: the treasury projections apply no age test to account snapshots, while live views have a freshness policy for market ticks | This change reports the date range only. A threshold is a policy choice per account type. |
| 8 | Bound the latest snapshot by the workspace as-of date | Accountant · PortfolioRecords | inference from `GetLatestBalanceSnapshotAsync(accountId)` taking no date | Add an as-of overload. Cost: two storage implementations. |
| 9 | Bank snapshot tab: nullable pending settlement | Treasury · shared contract | verified: `BankAccountSnapshot.PendingSettlement` is `?? 0m` | Contract change touching both clients. |
| 10 | Currency-labelled amounts in the WPF fund ledger view | Desktop operator · WPF | verified: `FundLedgerViewModel.ApplyCashSummary` formats with the machine culture's symbol regardless of `summary.Currency` | Small, but needs Windows test evidence. |
| 11 | Margin balance from broker observations in the treasury summary | Treasury, risk · shared read model | verified: `CashFinancingSummary.MarginBalance` is the literal `0m` in both paths | Join the brokerage margin read model; needs a decision on which account snapshots are authoritative. |
| 12 | Broker balance fields: unknown versus zero | Portfolio manager · brokerage sync | verified: `BrokerageBalanceSnapshotDto` amounts are non-nullable; the Interactive Brokers path leaves `MarginBalance` at its default, Alpaca derives it from negative cash | Trace one adapter's wire decoding first; `IsComplete` and `CompletenessIssues` already exist on the portfolio snapshot. |
| 13 | Discover independently registered brokerage read capabilities | Operator · host | carried | Project read-only registrations into the existing catalog. |
| 14 | Reconcile one broker financing charge to its ledger expense | Accountant · reconciliation | carried | Statement import plus a matching rule; needs a fee taxonomy. |
| 15 | Bank-to-broker transfer tracing across period close | Operations · reconciliation | carried | Needs reference matching beyond amount and date. |
| 16 | Structured export of cash positions by currency | Controller · reporting | verified: structured exports emit `totalCash` only | Add rows per position. |
| 17 | Liquidity view combining reported cash, reported pending settlement and the run-derived cash ladder, per currency | Treasury · shared read model | hypothesis; both inputs now carry a currency | Requires a rule for confirmed versus projected movements. |
| 18 | Cash coverage as a close-readiness input | Controller · close governance | hypothesis | An unobserved account at period end could block or warn. Policy decision. |
| 19 | Economic-vintage comparison for research | Quant · research | carried | Prototype on the typed FRED path. |
| 20 | Wise camt.053, New York Fed SOFR, ECB FX reference series | Treasury, research | carried from the expansion shortlist | Item 6 would make the ECB series the natural first consumer. |

## Ranking

| Horizon | Item | Why here |
|---|---|---|
| Now | 1, 2, 3 together | A wrong total in the wrong currency is the most consequential finding, the three share one calculator, and both clients benefit from one change. |
| Next | 4 and 16 | Same calculator, no new decision for cash. |
| Next | 12, then 11 | Unknown-versus-zero at the broker boundary feeds the margin figure; doing 11 first would display a number whose absence cannot yet be told apart from zero. |
| Next | 9 and 10 | Small parity items; 10 needs a Windows run. |
| Later | 6, then 5 | Conversion needs an authoritative rate decision. Until then separate currencies are correct and conversion would be a guess. |
| Later | 7, 8, 14, 15 | Each needs a policy or matching rule from its owner. |
| Experiment | 17, 18, 19 | Product hypotheses to test on synthetic fixtures. |
| Leave unchanged | Snapshot storage and the statement connectors | The observations already carry currency, date, source and reported pending settlement. The defect was in the projections, not the intake. |

## What was implemented

`TreasuryCashBasis` groups account rows by the currency their latest balance was reported in and produces one position per currency. `TotalCash` and `PendingSettlement` on the treasury summary, the workspace header, the consolidated reporting cut and the account-tag cuts now cover the reporting currency only. Other currencies are listed in `CashPositions` and are never converted or added in. Each position states how many accounts have no observation and how many did not report pending settlement, and the summary highlights say so in words. The WPF service uses the same calculator, which replaces its always-zero pending-settlement expression with the source-reported value. The browser Reporting screen lists, under each cut, the cash that its total leaves out.

Invariants the tests hold: the positions partition the reported balances; an unobserved account contributes to no amount; a reported zero is an observation; a snapshot reported in a currency other than the account's base currency is grouped by the reported currency; a single-currency, fully observed fund produces no caveat and the same totals as before.

## Limits

- Nothing is converted. A fund reporting in USD with EUR cash sees the EUR separately; there is no combined figure.
- No freshness threshold is applied. The date range of contributing observations is stated, not judged.
- These are external observations at their own dates. They are not ledger cash and do not post, adjust or reconcile anything.
- Securities value, shadow NAV and cross-fund consolidation still sum across currencies (items 4 and 5).
- The WPF change compiles here but its test project runs on Windows only; that evidence comes from hosted CI.
