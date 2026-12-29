# Whole quantities for target weights

**Status:** active operator guide. **Owner:** core-team. **Reviewed:** 2026-12-22.

Turn target weights into whole quantities that settled cash can pay for. The answer is a proposal: nothing is
ordered, reserved, posted or retained. To combine several strategies' targets first, use **Rebalance plan across
strategy sleeves**.

| Where | How |
| --- | --- |
| Browser | **Portfolio** → **Whole quantities for target weights** |
| Desktop | **Portfolio** → **Whole quantities** |
| API | `POST /api/portfolio/whole-unit-allocation/preview` |
| QuantScript | `AllocateWholeUnits(request)`; see the [example](../examples/quant-script/README.md#turn-weights-into-whole-quantities) |

Browser and desktop send the same table to the same host service, so they give the same answer.

## Asset table

Write one header line, then one line per asset, separated by commas. Do not use thousands separators. Lines starting
with `#` are ignored.

```text
asset, weight, price, held, bid, ask, minimum fee, settles
AAPL, 40%, 201.50, 0, 201.48, 201.52, 1, 2026-12-23
MSFT, 30%, 415.10, 5, 415.05, 415.15, 1, 2026-12-23
```

| Column | Meaning | If empty |
| --- | --- | --- |
| `asset`, `weight`, `price` | Required. The weight is a share of cash plus current holdings: `40%` or `0.4`. The price values the position. | Refused |
| `held` | Units held now; negative when short | 0 |
| `bid`, `ask` | Sales trade at the bid, purchases at the ask | `price` |
| `increment`, `multiplier` | Smallest tradable quantity; currency value of one price point | 1 |
| `min`, `max` | Limits on the quantity held afterwards | No limit |
| `accrued` | Accrued interest per unit, paid on purchase and received on sale | 0 |
| `fee per unit`, `fee rate` | Proportional fees | 0 |
| `minimum fee`, `order fee` | Smallest proportional fee on an order; flat charge added to every order | 0 |
| `purchase tax` | Transaction tax on purchases, such as stamp duty | 0 |
| `gain tax`, `cost` | Tax rate on gains, and the average cost it applies to, quoted like `price` | 0; `cost` is required to sell a taxed holding |
| `settles` | Date a trade would settle. Give it for every asset or none. | All trades settle together |
| `price time` | When this price was observed, with an offset (`2026-12-22T21:00:00Z`) | **Prices observed at** |

## Price age

The host refuses prices older than **Oldest price accepted**, prices dated in the future, and prices with no time. It
measures age from its own clock in elapsed hours, so allow for weekends and holidays. **Do not check how old the prices
are** turns the check off, and the answer says so.

## Sales, settlement and shorts

- Holdings are sold only when **Holdings may be sold** is on.
- Purchases use settled cash. With **Sale proceeds may pay for purchases**, a purchase can also use proceeds that settle
  on or before the date it settles.
- Short positions need two limits. **Cash held against shorts** is at least 100% of their value, so short proceeds are
  never spent. It must be covered on every settlement date you give, not only at the end. **Largest gross exposure** caps the total of long and short values.

## Read the answer

**Distance from target** is the total gap between final and target value across every asset and cash, plus fees, spread
and tax. Lower is closer. The table compares the answer with rounding down, and with rounding down and then filling.

| Outcome | What to do |
| --- | --- |
| The limits cannot all hold | Relax a limit or add cash. Nothing is partly filled. |
| Fix the inputs | Correct the listed lines or fields. |
| The solver is not available on this host | Restore the `Highs.Native` package. The rounding methods are still shown. |
| No proven answer in time | Use fewer assets or remove small per-order fees. The preview stops after 10 seconds. |
| The answer failed its check and is withheld | Do not trade on it. Report the inputs. |

## Not covered

Market impact, price moves between the quote and the trade, borrow availability and fees, dividends owed on shorts, tax
on short positions, and choosing tax lots. Gain tax uses the average cost, gives no credit for losses, and is set aside
in cash at once. Use `OptimizeLotRelief(request)` to choose lots. The screens and API take at most 120 assets; a script can use 250.
