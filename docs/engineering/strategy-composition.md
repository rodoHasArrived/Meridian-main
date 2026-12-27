# Strategy composition

How a Strategy Builder definition ranks a group of instruments, reuses expressions, builds and
reduces a trade in stages, limits its parameters, and checks financial units. Definitions are
research: they are simulated on stored daily bars and are not connected to paper or live execution.

- Models: `src/Meridian.Backtesting.Sdk/Strategies/Composed/StrategyComposition.cs`
- Expansion: `src/Meridian.Backtesting.Sdk/Strategies/Composed/StrategyDefinitionExpansion.cs`
- Execution: `ComposedStrategy.Selections.cs` and `ComposedStrategy.Stages.cs` in the same folder
- Units: `src/Meridian.Backtesting.Sdk/Strategies/Composed/StrategyUnits.cs`
- Browser form: `src/Meridian.Ui/dashboard/src/screens/strategy-builder-composition.tsx`
- Tests: `tests/Meridian.Backtesting.Tests/ComposedStrategyCompositionTests.cs`,
  `tests/Meridian.Backtesting.Tests/StrategyBuilderCompositionStudyTests.cs`,
  `src/Meridian.Ui/dashboard/src/screens/strategy-builder-composition.test.tsx`

## Why the existing definition was extended

Before this, a definition could name instruments, derive series and act through trade rules and
rebalances. Three things stood in the way of more sophisticated strategies:

| Limit | Effect |
|---|---|
| Every expression named its instruments one by one | Ranking N instruments took N hand-written copies of each series and could not be written at all, since nothing compared them |
| A trade was all in or all out | No additions, partial profit-taking or trailing stop |
| Every value was a bare number | `A.close > A.volume` was accepted, and a sweep ranked parameter sets that made no sense |

| Option | Outcome |
|---|---|
| Extend the definition, and expand the new shorthand to the existing series and expressions | **Chosen.** Validation, revisions, research identity, sweeps, walk-forward and both clients keep working on the same artifact. Only selection and trade stages needed new execution code |
| A second engine or expression language for cross-sectional strategies | Rejected. It would duplicate missing-data rules, fills, evidence and storage, and a strategy could not mix the two |
| Hand-written strategy classes for each kind | Rejected. They cannot be edited, compared or swept as data |
| Use QuantScript for anything beyond simple rules | Remains available, but a script is opaque to validation and unit checks. A script can run a definition with `Backtest.UseStrategy(new ComposedStrategy(definition))` |

## Groups and per-member series

```json
{
  "groups": [ { "name": "sectors", "members": [
    { "instrument": "XLK" }, { "instrument": "XLE", "from": "2019-01-02" } ] } ],
  "series": [
    { "name": "momentum", "forEach": "sectors", "expression": "pct_change(member.close, 126)" },
    { "name": "breadth", "expression": "cs_mean(sectors, member.momentum > 0)" } ]
}
```

A `forEach` series is calculated once per member. Its expression reads the instrument as `member`;
other expressions read a result as `XLK.momentum`, or `member.momentum` where `member` means
something. It runs, and appears in results, as an ordinary series named `XLK__momentum`. The
validation response lists every expanded series, and the form shows them under the summary.

`from` and `to` give point-in-time membership. Outside them a member is absent from every
cross-section and cannot be selected. Its own series still advance, so their windows are full on
the day it joins.

| Function | Result |
|---|---|
| `cs_mean`, `cs_median`, `cs_sum`, `cs_max`, `cs_min`, `cs_stdev`, `cs_count` | One value for the group |
| `cs_rank`, `cs_percentile`, `cs_zscore` | The member's place in its group; only where `member` is available |

A cross-section uses the members that have a value that day. A rolling function is allowed only in
a series, as before, so rank a rolling value by giving it a series first.

## Components

A component is a named expression with arguments. An argument can be a value or an instrument
(`instrument.close`). It is expanded where it is called, so it can contain rolling functions. A
component can call only those above it, which rules out recursion.

## Selections

A selection ranks a group and holds the best members at target weights.

1. On a day `when` holds and `everyDays` has passed, members are filtered by `eligible` and ranked by `score`. Ties keep the group's order.
2. `count` members are bought. A member already held stays while it ranks within `keepWithin`. With `shortCount`, members from the other end are sold short; this needs `allowShort`.
3. `exposure` is split in proportion to `weightBy` (equal when absent). What `maxWeight` cuts goes to the others, then to cash. `unfilled: "Cash"` leaves an empty slot's share in cash.
4. Orders move positions to those weights. A member not chosen is sold in full, whatever the tolerance.

A selection owns every position in its group. The validator warns when a rule, rebalance or base
allocation trades the same instrument, and refuses two selections that share one.

Missing data does not cause a trade. A held member whose price, eligibility, score or size is
missing is left alone, keeps its slot and uses up its share of the exposure. If nothing can be
ranked, the decision is journalled as blocked (`no_scores`). A halt stops new selections and does
not sell what is held.

Each decision is journalled with the members held and dropped, their rank, score and weight.

## Staged trades

`scaleIns` add to an open trade and `scaleOuts` close a fraction of what is still open. Each
happens at most once per trade. On a given day exits are checked first, then partial closes, then
additions, and at most one acts. A halt blocks additions but not partial closes. An addition waits
while an order on one of the rule's instruments is working.

Exit and stage conditions can also read `peak_trade_return`, `trade_giveback` (for a trailing stop),
`scale_ins_done` and `scale_outs_done`. Returns are measured on all the money the trade has moved,
so an addition lowers the return already shown.

Reducing a rotation buys back the same share of what it sold.

## State, calendar and financing vocabulary

| Names | Use |
|---|---|
| `latch`, `streak`, `value_when`, `highest_since`, `lowest_since` | State that lasts between days; series only |
| `new_week`, `new_month`, `new_quarter`, `new_year`, `calendar_date` | Calendar events, on the first day that trades. Missing on the first day of the data |
| `levered_carry(asset_yield, financing_rate, leverage)` | Return on own money after financing |
| `yield_to_redemption(price, annual_cash, redemption_value, days)` | Yield on contractual cash to a redemption or call. Quarterly payments and compounding, clean price |

A saved definition that already used one of the new variable names for its own series or parameter
keeps its own meaning. The engine does not charge financing for `levered_carry`; it only informs
the decision. The financing rate can be a parameter or a retained FRED series.

## Parameter rules

`parameterSpecifications` gives a parameter a range, a unit and whether it must be whole.
`parameterConstraints` relates parameters (`exit_days < breakout_days`) and can read nothing else.
A sweep reports a combination that breaks a rule with the reason and does not rank it or count it
as a trial.

## Units

Every built-in name has a unit where one is known: ratio, money, shares, price (money per share) or
days. The validator follows them through each expression and reports comparing, adding or choosing
between different units, sizing a trade with something other than money, and using an amount as a
condition or weight.

Only known units are judged. An instrument constant or undeclared parameter is unknown. A number
that scales a value is also unknown, because `100 * A.close` may mean 100 shares. Findings are
warnings unless `strictUnits` is set. Strict checking makes them errors and treats a scaling number
as carrying no unit.

## Compatibility

New properties are written only when used, so an existing definition keeps its revision, economic
fingerprint, evidence and trial history. A mismatch of units in one now shows as a warning; it still
runs and trades as before.

`tests/Meridian.Backtesting.Tests/Fixtures/composed-strategy.definition.json` is written by the
engine and read by both test suites, so the form and code keep one format. The desktop research
window edits the same definition as JSON.

## Limits

- Daily bars, with orders decided at the close and filled from the next bar.
- A group has at most 200 members, listed in the definition. A group cannot yet be filled from a frozen research population or an index provider.
- Splits inside the window are still refused on unadjusted prices.
- The rules-off baseline switches off trade rules only, so a selection's contribution is part of the baseline.
- Partial closes and additions are not available to selections, which move to target weights instead.
- Strategy Designer documents, which are what paper sessions run, have their own model and do not have these constructs.
