# Match one bond portfolio to several liability scenarios

Use `AssetLiabilityScenarioMatchingService.ProposeAsync` from the bond workflow services
when the same purchases must fund several possible futures. The existing single-profile
dedication service remains available. This is a read-only .NET analysis. It creates no
orders, positions, journals or retained account snapshots.

## Supply the decision and paths

Pass a UTC economic date and knowledge cutoff, an explicit settlement date, a sourced
opening cash amount and reserve in one currency, and stated clean prices per 100 face.
Each candidate names a Security Master bond and an optional inventory ceiling in face
units. The common lot face defaults to 100. Optional caps constrain new money, total
purchase cost and the fraction of that cost spent on any one security.

Supply every path explicitly, including any base case. Each named path has a versioned
liability profile. Supply any existing receipts or outflows as signed, dated committed
cash in the opening currency. The caller supplies these amounts and must avoid double
counting existing holdings. Haircuts by security are fractions in [0, 1] applied to all
future coupon and principal receipts from purchases. Missing haircuts mean zero loss.
They are stress assumptions, not estimated default probabilities.

```csharp
var matching = services.GetRequiredService<AssetLiabilityScenarioMatchingService>();
var request = new AlmScenarioMatchingRequest(context, new("USD", 0, "synthetic"),
    [new(bondA, 90, 100), new(bondB, 90, 100)],
    [
        new("loss-a", profile, ReceiptHaircuts: new Dictionary<Guid, decimal> { [bondA] = .1m }),
        new("loss-b", profile, ReceiptHaircuts: new Dictionary<Guid, decimal> { [bondB] = .1m })
    ], MaxNewMoney: 180);
var proposal = await matching.ProposeAsync(request, cancellationToken);
```

For example, start on January 1 with two one-year 10% bonds paying semiannually and
a profile requiring 9.50 on July 1 and 199.50 at maturity. Buy 100 face of each for
180 in total. Whichever bond loses 10% of receipts, the pair pays 5 + 4.50 in July
and 105 + 94.50 at maturity. Cash closes at zero on both dates. An extra cent due
in July makes this funding cap infeasible. A simultaneous loss on both bonds is outside
these two paths. Add that scenario explicitly if it matters.

## Interpret the evidence

Meridian resolves recorded terms once per security. QLNet independently rebuilds the
schedule and checks pricing using annual-effective yield. Only fixed or zero-coupon
bullet bonds with agreeing evidence qualify. Unknown or blocked candidates, missing
verification, contingent exercise, floating coupons and mixed currencies prevent a
proposal. Purchase cost is stated clean price plus accrued interest, without fees or
market impact. No settlement-day entitlement is credited.

HiGHS first minimizes new money, then minimizes purchases at that fixed funding amount.
For every date and path the balance is opening cash plus new money less purchase cost,
plus cumulative committed movements and stressed purchased receipts, less cumulative
liabilities. The balance must cover the reserve. Same-day cash nets at close, surplus
earns zero, and borrowing and liquidation are excluded. Each ledger ends at the later
of its last liability or committed movement. Additional bond receipts have no value.

Use purchases only from an `Optimal` result. Inspect every path's closing cash,
profile hash, bond evidence and solver version. Decimal replay checks the full ledger,
limits and objective against the solver within half a cent. Limits are not relaxed.
Optimality depends on the solver's tolerances. Invalid input throws an argument
exception. Missing evidence or an unsuccessful solve returns no proposal. The service
accepts up to 200 candidates, 100 paths and four million dense constraint coefficients.

Run the synthetic checks from the repository root.

```sh
dotnet test tests/Meridian.Tests --filter FullyQualifiedName~AssetLiabilityScenarioMatchingTests
```
