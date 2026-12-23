# Priced bond opportunity screen (2026-12-22)

Reviewed baseline: `origin/main` at `de21a0725c5186461bc2b80d65616d18d609cb3a`. This review extends the
[2026-12-10 bond review](bond-opportunity-origination-2026-12-10.md) and the
[2026-12-17 discovery review](investment-discovery-review-2026-12-17.md); their evidence tables are not
repeated. Behaviour is specified in
[Bond workflows](../../operators/bond-workflows.md#price-and-order-matching-bonds).

The opportunities are engineering judgments, not evidence of customer demand. Growth,
margins and earnings yield for equities ([#4580](https://github.com/rodoHasArrived/Meridian-main/pull/4580))
merged after this baseline and is included in the branch. This batch does not change Strategy Builder discovery.

Question: a credit researcher can find bonds by maturity, issuer and rating. Can they ask which of them
yield enough today, over what funding cost, and which cannot be priced at all?

## What the baseline can and cannot support

| Pass | Finding |
| --- | --- |
| A Universe | `BondScreeningService` matches current retained references by canonical id. Not a historical universe. |
| B Economics | `BondWorkflowService` calculates yield, yield to worst, spread and duration for one bond from one quote. **No screen reads those figures.** |
| C Quantitative | Strategy Builder discovery covers daily bars. Bond quotes are sparse observations, not bar series. |
| D Fixed income | A researcher had to pick bonds before seeing any yield, then price up to ten by hand. |
| E Rules | Bond filters are typed but cover terms and ratings only. The saved filter is one slot in one browser. |
| F Comparison | Strong: common face and settlement, retained inputs. It takes a shortlist chosen without prices. |
| G Ranking | None for bonds. |
| H Monitoring | None for bonds. Strategy Builder screens have daily monitoring. |
| I Portfolio | Holdings are account-scoped, while the bond screen is company-scoped. No restriction could be applied. |
| J Evidence | `BondMarketDataService` retains provider, category, basis, time and expiry. Provider disagreement was visible only one bond at a time. |
| K Handoff | A shortlist reached the comparison without dates or quotes, which had to be chosen again. |
| L New | The parts of a priced screen all existed; nothing joined them. |

How much quote coverage real deployments retain is unmeasured. The screen reports it per run.

## Opportunity portfolio

| # | User and question | Smallest useful step; owner | Data and limits | Effort | Verdict |
| --- | --- | --- | --- | --- | --- |
| 1 | Credit researcher: which matching bonds yield enough? | Criteria on workflow figures; bond workflow calculates | Retained quotes; one settlement date | M | **Selected** |
| 2 | Credit researcher: what is left after my funding cost? | Subtract an entered same-currency rate | An assumption, not a financing model | S | **Selected** |
| 3 | Data steward: do providers agree that it qualifies? | Evaluate each provider's latest quote | Never averaged or chosen | S | **Selected** |
| 4 | PM: what did we see, and what changed since? | Retained study and explained recheck; study store | Recheck is on demand | M | **Selected** |
| 5 | Credit analyst: compare on what I just reviewed | Carry dates and quotes into the comparison | Ambiguous quotes stay unchosen | S | **Selected** |
| 6 | PM: which candidates add to an issuer I hold? | Join accepted account holdings | Needs account scope in the screen | M | Next |
| 7 | Researcher: tell me when a study changes | Daily recheck through the existing monitor pattern | Scope and failure history | M | Next |
| 8 | Desktop researcher: same screen in WPF | View over the shared routes | Needs a Windows host | M | Next |
| 9 | Rates researcher: rich or cheap to a fitted curve? | Residual to a fitted issuer or sector curve | Enough same-date peers | L | Later |
| 10 | Credit analyst: does the issuer cover its interest? | Reported EDGAR ratio through the issuer link | Reuses #4580; link coverage unmeasured | M | Later |
| 11 | Loan analyst: same question for loans | Separate loan screen; loan projection | Private terms; few retained quotes | L | Later |
| 12 | Researcher: carry and roll-down over a horizon | Reprice at a horizon date on an unchanged curve | Needs an explicit curve assumption | M | Later |
| 13 | Researcher: inflation-linked bonds too | Retain real or nominal basis with each quote | Observation contract change | M | Later |
| 14 | Multi-asset PM: rank bonds with equities | None | Yields are not alike | M | Rejected |
| 15 | Researcher: one composite rating | None | No reviewed cross-agency mapping | S | Rejected |
| 16 | Researcher: fill a missing quote from a model price | None | Would present an estimate as evidence | M | Rejected |

## Ranked priorities and the simpler alternative

1. **Priced criteria (1).** *Simpler:* sort by the coupon or by the provider's own yield. Rejected: a coupon
   is not a yield, and provider yields use different conventions.
2. **Provider disagreement (3).** *Simpler:* use the newest quote. Rejected: it silently prefers whichever
   provider published last, and can hide that the result depends on it.
3. **Retained study and recheck (4).** *Simpler:* save the filters. Rejected: filters alone cannot show what
   was seen or why a bond left.
4. **Handoff with evidence (5).** *Simpler:* pass the ids, as before. Rejected: the comparison could then
   price a bond on something other than what selected it.
5. **Yield over funding (2).** *Simpler:* let the researcher raise the yield floor. Adequate for one
   currency, but it hides the assumption; storing the rate with the study keeps it visible.
6. **Holdings overlap (6).** *Simpler:* an excluded-issuer list, delivered here. It is exact and
   informational, but does not know what an account holds.
7. **Scheduled recheck (7).** *Simpler:* recheck on demand, delivered here.

## Delivered

Items 1 to 5 across the service, routes, store and browser: **Accounting → Security Master → Screen bond
opportunities**, then **Price and order matching bonds**. No calculation was added; every figure comes from
the existing bond workflow. The existing terms screen, comparison and routes behave as before.

## Acceptance scenarios

Tests are in `BondOpportunityEndpointsTests` over HTTP with the real screen, quote store, workflow and
study store, synthetic bonds, and yields solved by hand from one or two cash flows.

| Scenario | Test |
| --- | --- |
| 1 Several criteria, expected candidates | `Screen_WithYieldAndFundingCriteria_...` |
| 2 Missing metric and explicit policy | `Screen_AppliesTheMissingDataPolicy_...` |
| 3 Shared ticker | `Screen_WithYieldAndFundingCriteria_...` (Alpha and Beta) |
| 4 Later information excluded | `Screen_ReadsOnlyQuotesKnownAndTimedByTheCutoffs_...`, `Screen_WhenPricedTermsAreNotTheVersionThatMatched_...` |
| 5 Basis not substituted | `Screen_WithoutADiscountCurve_DoesNotMoveAQuoteToAnotherSettlementDate`. The raw and adjusted price case is `StrategyBuilderDiscoveryEndpointsTests` (existing); bond quotes have no adjusted series. |
| 6, 7, 8 Restart, explained change, reproducible study | `Journey_ScreenRetainRestartRecheckAndCompare_...` |
| 9 Restriction without an action | `Screen_FlagsAnExcludedOrUnknownIssuer_...` |
| 10 Cancellation and incomplete populations | `Screen_WhenCancelledPartWay_...`, `Screen_RefusesAPopulationItCannotEvaluateWhole` |

The journey test screens, saves, restarts, rechecks with one bond joining, one leaving and one losing its
quote, reopens the study unchanged, and prices the shortlist in the existing comparison on the same quotes.

## Follow-up delivered (2026-12-23)

Items 6, 7 and 8 were then built on the same branch: overlap with an account's accepted holdings, weekday
rechecks that report to the operator inbox, and the desktop page. Tests are in
`BondHoldingsOverlapServiceTests`, `BondOpportunityEndpointsTests` (`.Monitor.cs`),
`WorkstationEndpointsTests.BondHoldingsOverlap` and `BondOpportunityViewModelTests`.

## Recommended next batch

Carry and roll-down over a chosen horizon (12), then inflation-linked bonds (13), which first need the
real or nominal basis retained with each quote. A desktop bond comparison would complete the hand-off there.
