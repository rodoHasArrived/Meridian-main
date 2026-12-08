# Financial numerical contracts

**Status:** active
**Placement:** supporting
**Owner:** Accounting and Financial Operations
**Reviewed:** 2026-12-07

This page records the server-side numerical contracts that keep a correct-looking `decimal` from
carrying the wrong financial meaning. It covers currency minor units, percentage-of-par quotation,
cross-currency comparison and imported return statistics. The browser presentation rules are in
[Financial Values and Amount Passports](financial-value-pattern.md).

## Currency minor units

The single ISO 4217 precision table is `Meridian.Contracts.Ledger.CurrencyMinorUnits`, and
`LedgerCurrencyRounding.RoundCurrency(amount, currency)` rounds to it using midpoint
`AwayFromZero`. Most currencies have 2 decimals; JPY and KRW have 0, KWD and BHD have 3, and CLF has 4.

- The lookup trims and upper-cases the code. `"jpy"` resolves to 0 decimals; it used to fall
  through to the 2-decimal default. Canonical upper-case codes take an allocation-free fast path.
- When the currency of a posted or expected monetary amount is known, round with
  `RoundCurrency(amount, currency)`. The currency-less `RoundCurrency(amount)` (2 decimals) is only
  for flows that have no currency in scope.
- Round final monetary amounts only. Keep intermediate rates, weights and unit prices at full
  precision.

Consumers on this contract:

| Consumer | Amount |
|----------|--------|
| `CapitalCallPlanBuilder` | Per-investor capital-call notices. The last open investor takes the residual. A call amount finer than the currency's minor unit is rejected. |
| `CorporateActionDividendEventProducer` | Declared dividend and withholding-tax drafts |
| `AccountingConfigurationService` posting-rule dry run | `PercentageOfSourceAmount` formula lines and weighted allocation slices. The last slice takes the residual. |
| `SecurityMasterAccountingEventService` | Expected fixed-coupon accrual and coupon cash, which reconciliation compares against custodian cash |

A weight resolved from a percentage formula is a ratio, not money. It keeps the historical
2-decimal rounding.

## Percentage-of-par quotation

A face-value lot is quoted as a percentage of par, so one unit of face at price `P` moves `P / 100`
of money. For example, 100,000 face at 101.25 is 101,250. The paper gateway therefore passes a
value factor of `0.01` for face-value fills to `PaperTradingCostModel`. That is the same factor
`LiveRunMetricsTracker.ValueFactor` uses. Before this, basis-point commission, fees, slippage and
spread cost on paper bond fills were charged on face × price, which is 100 times the principal.

## Cross-currency comparison

Amounts in different currencies are not comparable without FX evidence. In the provider-to-ledger
reconciliation, the cash, securities-market-value and total-equity checks block when the internal
snapshot and the provider declare different currencies:

- `CASH_BALANCE_CURRENCY_MISMATCH`
- `SECURITIES_MARKET_VALUE_CURRENCY_MISMATCH`
- `TOTAL_EQUITY_CURRENCY_MISMATCH`

A blocked check has no provider amount and no variance, so no cross-currency difference is
presented as a break and no coincidental equal number is presented as a match. If either side
leaves its currency undeclared, the historical comparison is kept.

## Imported return statistics

`CanonicalBacktestResultNormalizer.FromLeanResult` parses Lean statistics with the invariant
culture. Before, a de-DE host read `"12.5%"` as 125%.

The annualized return is Lean's own `Compounding Annual Return` when Lean reports it. Otherwise the
total return is compounded over the reported period on a 365-calendar-day basis, the same basis the
native metrics engine uses. For example, 50% over 1,095 days is about 14.47% a year. Periods under
one day, and losses of 100% or more, keep the total return.

## Known gaps

These were found but not changed in this batch. Each needs a methodology or migration decision:

- **Legacy bond coupons.** `AssetOperationsProjectionBuilder.LegacyBond` treats an undeclared
  `FixedCouponRate` as percent, but stored bonds hold both 4.25 and 0.0425. Refusing the projection
  would blank coupons for every bond without a declared unit, so it needs a reviewed cutover.
- **Direct lending precision.** Daily accruals in `ServicingAggregate.fs` round to 2 decimals, and
  the direct-lending tables store `numeric(24,2)`. Fixing this needs a schema migration and a
  versioned servicing formula.
- **Fee drafts.** `FeeScheduleAccrualRequest` and `FundEconomics.fs` carry no currency, so fee
  drafts still round to 2 decimals.
- **Bank-cash reconciliation.** `ReconciliationCashMovementInput` drops `BankTransactionDto.Currency`.
- **Fund-ops and family-office totals.** The fund-ops cross-fund totals, tag totals and the
  family-office balance sheet add account amounts without checking currency.
- **Tax-lot relief rounding.** `LedgerTaxLotReliefProjector` rounds proceeds, cost basis and
  wash-sale amounts with the one-argument `RoundCurrency`, which is always 2 decimals. JPY, KRW, KWD
  and BHD lots therefore get 2-decimal amounts. (Added 2026-12-08; the bond-exposure gap formerly
  listed here was fixed in #4022 — `AggregatePortfolioExposureProvider` now converts marks through
  `PositionPriceQuotations`.)
- **Posting-rule line currency.** `GeneratedPostingLineDto.Currency` defaults to `USD`. A rule
  line that omits its currency is labelled USD even when the dry-run event is in another currency.
  Changing the default changes the serialized contract, so it needs a compatibility decision.
- **FX translation.** `FxTranslationService` has no production caller. It rounds to 2 decimals and
  subtracts amounts in two different currencies to produce its "adjustment".
