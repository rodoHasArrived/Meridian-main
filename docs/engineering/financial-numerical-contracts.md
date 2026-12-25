# Financial numerical contracts

**Status:** active
**Placement:** supporting
**Owner:** Accounting and Financial Operations
**Reviewed:** 2026-12-23

This page records the server-side numerical contracts that keep a correct-looking `decimal` from
carrying the wrong financial meaning. It covers currency minor units, percentage-of-par quotation,
reporting-currency totals, cross-currency comparison, statement values and imported return statistics. The browser presentation rules are in
[Financial Values and Amount Passports](financial-value-pattern.md).

## Currency minor units

The single ISO 4217 precision table is `Meridian.Contracts.Ledger.CurrencyMinorUnits`, and
`LedgerCurrencyRounding.RoundCurrency(amount, currency)` rounds to it using midpoint
`AwayFromZero`. Most currencies have 2 decimals; JPY and KRW have 0, KWD and BHD have 3, and CLF and UYW
have 4. The retired BYR has 0.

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
| `FeeScheduleAccrualEventProducer` and `FundEconomicsJournalFactory` | Management fee, performance fee and expense accrual drafts, in the fund's currency |
| `CorporateActionDividendEventProducer` | Declared dividend and withholding-tax drafts |
| `EuropeanDistributionWaterfall` and `PartnershipWaterfallProjector` | GP catch-up, carried interest and investor shares. The LP side or the last investor takes the residual. |
| `AccountingConfigurationService` posting-rule dry run | `PercentageOfSourceAmount` formula lines and weighted allocation slices. The last slice takes the residual. |
| `DailyPortfolioPricingProjector` | Cost basis, market value and the fair-value adjustment of a daily valuation, in the book's base currency |
| `SecurityMasterAccountingEventService` | Expected fixed-coupon accrual and coupon cash, which reconciliation compares against custodian cash |
| `DepreciationScheduleCalculator` | Period depreciation charges. The register fixes each asset's precision when it is first registered; assets registered before that rule keep 2 decimals for life. The last period takes the residual. |
| `AccountCashForecastEngine` | Projected and FX-converted forecast cash, the exactness check on observed cash and balances, and the receipt-stress magnitude and reserve checks |
| `ShortLotJournalProjector` and `ShortCarryProjector` | Short cover cost, borrow fees and payments in lieu |
| `Bai2StatementConnector` | Balances and transactions converted from BAI2 minor units |
| `LedgerTaxLotReliefProjector` and long tax-lot disposals | Sale proceeds, their split over lots, and wash-sale amounts. Each disposal retains its decimals (`proceeds_decimals`; none means 2), so history replays under the rule it was posted with. |
| `FinancialArrangementBuilder` and `FinancialArrangementReamortization` | The regular repayment of an interest-only-then-equal-principal loan, and of equal principal recast after an amendment. The last repayment takes the residual. |
| `FinancialArrangementBreakEvenSolver` | The solved upfront fee, and the bound on the solve's residual: one minor unit per cash date |

Direct lending rounds one-off amounts, which are prepayment penalties and projected interest payments,
to the loan currency's own unit. Daily interest, PIK and commitment-fee accruals keep 2 decimals in every
currency, including yen. This is deliberate (owner decision, 2026-12-25): rounding every day to whole yen
repeats the same error daily. A 1,000,000 yen loan at 1.63% would accrue 16,425 yen a year instead of
16,300. A payment in whole yen can therefore leave less than one yen of interest outstanding. Loans support
USD, EUR, GBP, JPY and Other, so the `numeric(24,2)` columns hold every amount.

Daily valuations rounded to 2 decimals in every currency until December 2026. Drafts and journals saved
then are not rewritten. A yen holding can therefore still carry a fraction of a yen, and its next
valuation adjustment clears it. That one adjustment can itself have a fraction.

A weight resolved from a percentage formula is a ratio, not money. It keeps the historical
2-decimal rounding.

`AccountCashForecastEngine` used a private table until December 2026. It lacked CLF, UYW and BYR and
rounded all three to 2 decimals. Forecasts saved then are not rewritten; see
[Forecasts saved with the former CLF, UYW and BYR rounding](../operators/account-oversight.md#forecasts-saved-with-the-former-clf-uyw-and-byr-rounding).

`Bai2StatementConnector` also used a private table until then. It lacked only BYR, so BYR statement
amounts were divided by 100. Statements imported earlier keep the amounts saved with them.

`currencyMinorUnits` in the dashboard's `exact-decimal.ts` is the one remaining copy of the
table, because the browser cannot call the C# rule. `exact-financial-value.test.ts` reads the C#
source and fails if any currency code has a different precision in the dashboard.

The dashboard's `format.ts` uses the same function. Until December 2026 it took decimals from the
browser's `Intl` data, which gives 0 for IQD, HUF, IDR, COP, PKR and others that have decimals in ISO
4217. The FX policy form suggested the same value, and the server refused it.

Until December 2026 those two arrangement repayments were rounded to 2 decimals in every currency, so a
JPY loan could have fractional yen repayments. Other equal-principal and level-payment schedules are
not rounded to the minor unit in any currency; the cash-flow engine keeps 8 decimals. In a currency
with no minor unit, a very small loan over many periods, such as JPY 10 over 12, is now refused with
`PrincipalScheduleExceedsPrincipal`, because whole-yen repayments would exceed the principal.

Arrangement evidence files hold the calculated schedule. A file
saved before the correction fails to verify, with `EvidenceReplayMismatch`, if its currency does not
have 2 decimals and the rounding changed a repayment. The file itself is not altered. Files in
2-decimal currencies, and loans that divide evenly, still verify.

The break-even fee was also rounded to 2 decimals in every currency until December 2026. Break-even
results are not saved. A fee added to a loan is stated in its terms as an amount, so an evidence file
saved with an earlier fee keeps that amount and still verifies.

Saved asset and liability runs are not recalculated and stay readable. Comparing one saved before the
correction with one saved after it can report such a loan as a liability revision, although its terms
did not change. The builder version is the same in both.

`ArrangementAmortizedCostPreview` discounts the later payments at full precision to get the carrying
amount on each payment date, then rounds it once to the shared minor unit. A period's interest is the
closing amount plus cash less the opening amount, so rounding does not build up. Each period is checked
against the yield to within about two minor units at ordinary yields. A loan at par with one coupon and
no deferred fee stays at its contractual principal and amortizes nothing.

Until December 2026 it rounded each period's interest and rolled the rounded balance forward. That
compounds rounding at the loan's yield, in every currency. Most loans moved by a few minor units, but
a long loan at a high rate could end whole currency units out. The last period absorbed it, or the
schedule was refused with `ScheduleDoesNotReconcile`. The yield and the totals are the same under both
methods. Rows can differ, and previews are never saved.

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

The shadow-book comparison in the same reconciliation follows the same rule line by line. A custodian
position whose value is stated in another currency still has its quantity compared. Conflicts that no
primary check covers raise their own blocked check, `SHADOW_BOOK_…_CURRENCY_MISMATCH`.

Total equity needs a securities value. When the ledger snapshot reports none and the provider holds
positions, the check blocks with `INTERNAL_TOTAL_EQUITY_INCOMPLETE` instead of comparing cash with
equity. A provider portfolio with no positions establishes the zero.

## Reporting-currency totals

A total labelled with one currency adds only amounts in that currency. No exchange rate is in scope
for these read models, so other currencies are named in their own amounts and left out.
`ReportingCurrencyScope` applies this rule, which `TreasuryCashBasis` already applied to cash.

| Consumer | What is left out, and where it is named |
|----------|-----------------------------------------|
| Fund-operations cross-fund rows | Accounts and runs in other currencies, accounts with no balance, and accounts with cash but no securities value. Named in `ReadinessSummary`, which is also an export column. |
| Fund-operations tag cuts | Accounts in other currencies. Named in `ShadowNavNote`. |
| Fund-operations run totals, strategy cuts, P&L slices and analytics | Runs whose ledger is in another currency. Named in the cash-financing highlights and the consolidated cut's `ShadowNavNote`. |
| Family-office balance sheet | Accounts and ledger liabilities in other currencies. Listed in `OtherCurrencyBalances`, with evidence reported as `Partial`. |
| Direct-lending collateral coverage | Collateral valued in another currency. Named in `Detail`; coverage asks for review when no comparable collateral exists. |

Runs recorded before the ledger currency was retained declare none. They keep counting in the
requested currency, and cross-fund rows say how many were assumed.

In the family-office asset list, cost and gain are absent when no source reported them. The net-worth
share is absent for a holding outside the base currency. A short holding has a negative value, and
household liabilities include what is owed on run-held shorts at their current value.

## Statement values and contract units

- **Stated position value.** A bond is marked per 100 face and an option per underlying share, so
  quantity × price is not their value. Statement matching uses `MarketValue` when the row has one.
  Otherwise it uses the value broker connectors carry in `CashAmount`, unless its sign contradicts the
  position. Only then does it use quantity × price. For example, 100,000 face at 101.25 with a stated
  101,250 is 101,250, not 10,125,000.
- **Option fills.** Alpaca fills carry no net amount, so cash is derived. Ten contracts at 5.25 on a
  100-share contract are 5,250, not 52.50. The multiplier comes from the broker's own valuation of the
  same contract in the snapshot. Without one, an option root made only of letters is a standard
  contract of 100. A valuation counts only when the mark is precise enough to single out one
  multiplier. An adjusted contract, whose root ends in a digit, is refused with
  `ALPACA_OPTION_MULTIPLIER_UNRESOLVED`.
- **Group separators.** .NET ignores where group separators fall, so "1234,56" parsed as 123456. The
  statement parser now requires correct group sizes. It tries the profile culture, then the invariant
  culture, and otherwise refuses the row.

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
- **Bank-cash reconciliation.** `ReconciliationCashMovementInput` drops `BankTransactionDto.Currency`.
- **Retained report cuts.** `ReportPackRunReadService` labels every retained cut `USD` and adds them
  across funds. Retained report lines carry no currency, so a fix needs a contract field.
- **Balance history without a securities value.** Brokerage performance measures such a snapshot as
  cash-only equity, and a test pins that choice. If the account did hold securities, the first full
  valuation appears as a gain. The owner should decide whether a missing value may still mean none.
- **Minor units in ledger kernels.** Unless the table above lists them, daily mark-to-market, recurring fees, depreciation, distribution
  waterfalls and explicit disposal prices round to 2 decimals although the book currency is known.
- **Posting-rule line currency.** `GeneratedPostingLineDto.Currency` defaults to `USD`. A rule
  line that omits its currency is labelled USD even when the dry-run event is in another currency.
  Changing the default changes the serialized contract, so it needs a compatibility decision.
- **FX translation.** `FxTranslationService` has no production caller. It rounds to 2 decimals and
  subtracts amounts in two different currencies to produce its "adjustment".
