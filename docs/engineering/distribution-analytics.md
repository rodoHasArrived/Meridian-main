# Daily losses and synthetic moment checks

These diagnostics answer different questions. The Portfolio **Worst single days** study replays
the selected book over stored sessions. The local validation probe tests specified synthetic
laws. Neither changes limits, orders, VaR, expected shortfall, approvals or model eligibility.
See the [measurements and verification map](distribution-analytics-evidence.md) for reproducible checks.

## A. Which statistic?

`Meridian.FSharp.Risk.Distribution` uses binary64, zero-based result arrays for orders 1–4,
and explicit units and horizons. `Raw[1]` is the second raw moment, in units squared.
`Count` includes all rows. `PositiveSupport` counts positive-mass rows, including duplicates.
For finite laws, pair every finite value with a finite nonnegative mass. Zero-mass rows are
validated but omitted from the sums. Total mass must be finite and positive. Empty unweighted
data have no mean. A constant has zero deviation and undefined standardized shape.

| Consumer | Denominator and convention | Short or flat series |
|---|---|---|
| Distribution v1 | Empirical population, divisor N. Finite laws use normalized masses. | Unavailable with reason where undefined |
| QuantScript | Bias-corrected sample skew and corrected **excess** | Zero below 3/4 observations respectively or zero variance |
| Research and SelectionBiasStatistics | Population skew and **ordinary** kurtosis. Sharpe uses sample deviation. | Null below 2 or sample deviation ≤ 1e−12 |
| Options overwrite | Monthly central averages divided by powers of sample deviation. Subtracts 3. | Zero below 3/4 or sample deviation < 1e−12 |

For −1, −1, −1, 3, the first four raw moments are (0, 3, 6, 21). The cumulants are
(mean, c₂, c₃, c₄ − 3c₂²) = (0, 3, 6, −6), where c denotes a central moment.
Skew is c₃/σ³, kurtosis c₄/σ⁴ and excess kurtosis κ₄/σ⁴. This gives skew 2/√3,
ordinary kurtosis 7/3 and excess −2/3. The corresponding legacy kurtoses are
4, 7/3 and −1.6875 respectively. Their callers are unchanged.

The observation path uses three linear passes and a fixed number of compensated sums.
It validates rows and locates an origin, computes shifted and raw averages, then centers.
It scales the values and their spread separately by powers of two so that a rare outcome
next to a large value can retain a measurable variance. Masses are rescaled together
so the largest is below 2⁵¹³. With fewer than 2³¹ rows and scaled deviations bounded
by four, even the fourth-power sum fits. When division would yield a subnormal ratio,
the kernel divides significands and combines the exponents with the requested unit power.
No large raw powers are subtracted to estimate small empirical variance. A power outside range
can be missing even when a dimensionless ratio is usable. Inputs that lose mass or observations
in normalization are refused. Finite precision cannot recover lost input digits, resolve every
near cancellation or distinguish tiny absolute differences from rounding noise.

Near the binary64 lower limit, a dimensional fourth power may have very few significant
digits. If the spread scale is 2ᵉ and 4e − 52 < −1,022, fused multiply-add keeps the
first-order rounding errors in the center and products. Derived laws can align powers
using the retained shape and deviation and then round after rescaling. Supplied tuples
have no such extra information. A subnormal source deviation cannot safely be magnified.
The transformed deviation then carries a reason. There is no variance clamp.

Supplied moments use the triangular Bell recurrence with m₀ = 1. To recover raw moment r, sum
C(r−1,j−1)κⱼmᵣ₋ⱼ for j = 1 through r. For the inverse, subtract just the terms through
r−1 from mᵣ. Supply every order through r and use well-conditioned tuples only. Variance,
degeneracy and Pearson checks catch obvious inconsistencies. The comparison allowance on
Pearson’s bound is 64 × 2⁻⁵² times the larger of one and the absolute bound.
When both standardized sides overflow, the equivalent dimensional comparison
|κ₃|/√v ≤ √(κ₄ + 2v²) avoids squaring an enormous skew. Here 2v² is below one ulp of κ₄.
These checks neither prove realizability nor identify a unique law. An affine change scales κᵣ by aʳ
and shifts only the mean. Summation requires declared independence, matching order, horizon
and units. Lack of correlation is insufficient.

## B. What did the trade change?

The existing authorized portfolio read supplies signed positions, multipliers and marks. There
is no new FX conversion. The reader uses stored closes through the study date, the selected
basis and source, existing identity checks and the same adjacent common intervals. A missing
close can remove two moves. Coverage is the share of current gross value with usable evidence. Check exclusions,
skipped sessions, source and adjustment warnings in the same response. Currency is the book’s
declared unit. Without it, amounts remain unlabeled and deltas are withheld. A missing portfolio
denominator still leaves normalized expected shortfall unavailable.

After alignment and valuation, loss is minus the unrounded daily monetary change. The odd
statistics reverse sign. Each retained session counts once, including gains and flats. Position values stay
decimal until the existing risk measurement converts them to binary64. The distribution
reads that same vector and never uses displayed, rounded cells as input. No
tail weighting, notional weighting, annualization or independence shortcut applies. The existing
20-session minimum and tail gate exceed the three/four observations required for historical
skew/kurtosis. Even a long series can be unstable. Smaller skew or excess alone does not imply
less risk. Today’s holdings replayed on old moves are neither realized account history nor a forecast.

With five blocks of USD changes (+1,+1,+1,−3), halving the holding gives mean loss 0 on
both sides, daily deviation √3 and √3/2 (change −√3/2), skew +2/√3 and excess −2/3.
The mean, skew and excess deltas are zero in exact arithmetic. The clients omit a sign on
values that round to zero. A sale to zero keeps the proposal and makes its shape unavailable. An omitted proposal has no second distribution.

For a browser-sized example, `--holdings-example` generates 15 blocks on 60 sessions.
The browser panel received this synthetic service JSON through a local request interception.
A sale of five of ten units reduced the displayed daily deviation by USD 0.87.

![Daily loss table showing USD 1.73 and 0.87 of daily deviation and unchanged shape, with keyboard focus](holdings-loss-distribution.png)

`POST /api/portfolio/loss-study` still requires ViewTrades. The optional distribution shares the
parent’s Series, Holdings and input digest. The unchanged `holdings-loss-study/1` digest covers
price basis, confidence, exclusions, sources, holding values and paired session returns.
It cannot authenticate the output, ownership, currency or every valuation assumption.
The original calculation formats decimal inputs with their stored scale. Keep the request
as sent. For example, the browser sends confidence `0.9`, while the probe uses `0.90`.
Their figures agree but the input identifiers differ.
The service stores nothing. Address links rerun inputs against the currently authorized book
and available data. They do not freeze past results. Kept scenario and period-replay files are
separate. Old JSON omits the new member and shows unavailable. For rollback, hide the two
tables, then stop attaching the block. Revert C and B before removing the kernel. There is no
saved-data migration.

## C. How well did the synthetic run agree?

`AnalyticalLossModel` describes one-year outcomes. Positive amounts are losses. Counts are in
events. Normal loss allows gains and has zero third and fourth cumulants.
For independent trials the cumulants are np, npq, npq(1−2p), npq(1−6pq), q = 1−p.
Poisson cumulants all equal the rate. For independent IID marks, compound cumulant r equals
rate times raw severity moment r. The bounded fixture at rate two with equal marks 1 and 3
can also be split into independent rate-one counts weighted 1 and 3.

| Analytical fixture | κ₁, κ₂, κ₃, κ₄ in successive powers of the stated unit |
|---|---|
| Normal (USD 5, deviation USD 2) | 5, 4, 0, 0 |
| Bernoulli (one trial, p = 1/4) | 1/4, 3/16, 3/32, −3/128 |
| Binomial (100 trials, p = 0.02) | 2, 1.96, 1.8816, 1.729504 |
| Poisson (rate 3) | 3, 3, 3, 3 |
| Compound (rate 2, equal USD 1 and USD 3 marks) | 4, 10, 28, 82 |

For 100 independent borrowers at p = 0.02, fixed USD 100,000 exposure and 60% LGD,
each default costs USD 60,000. The theoretical mean is USD 120,000, variance 7,056,000,000 USD²,
deviation USD 84,000, skew 0.96/1.4 and excess 0.8824/1.96. A single shared default event
with probability 0.02 would preserve the mean but multiply variance by 100. Neither IID
assumptions nor independence can be inferred from matching four statistics.

The existing market-shock grid and synthetic portfolio event generator do not produce
independent draws of these loss laws. The sampler lives in test/probe infrastructure.
The callable research comparator streams central sums through order four (singleton merge)
and retains only summary checks. It tests the mean, variance with divisor N, skew and excess.
Inputs declare identity, RNG, partition, direction, unit, horizon and design. Declarations
are assumptions. Repeated paths can evade moment checks. Weighted, deterministic, dependent
and antithetic samples have no IID budget here.

### Predeclared sampling budget

Only the three parameter sets in the table below and the scaled credit example are
eligible for these IID budgets. Other supported laws have analytical results only.
Each model and size has 399 reference replicates. For each metric the symmetric radius is
the 398th smallest absolute error, using the mean in units of σ/√N and variance centered at
(N−1)σ²/N. Shape distances from the population include finite-sample bias and are calibrated
separately. Credit reuses the count law under exact positive scaling. Each future exchangeable
distance has marginal exceedance probability at most 2/400 by rank (ties accepted). The union
bound is 2% across four checks **per comparison**. It is marginal over reference samples.
A fixed fitted budget or repeated runs can have higher alarm rates. The deterministic
finite-law check instead uses absolute plus relative tolerance 1e−12 each.

Reference draws use polar normal and inverse discrete CDFs (Poisson split for compound).
Candidate draws use Box–Muller, geometric waiting times, or independently marked Poisson
arrivals. Floating point, discrete uniforms, CDF rounding and the negligible Poisson(1)
tail at 32 limit exact exchangeability. Each cell has 400 disjoint candidate holdouts.
If the 95% Wilson lower endpoint exceeds 2%, that cell is inconclusive. No seed reselection
or bound widening. The intervals are descriptive, without multiplicity adjustment.
Reproduce on .NET 10 Linux x64 with SplitMix64 upper 52 bits plus half a grid step.
Stream ID = 1,000,000 + 10,000 × family + 1,000 × size index + replicate. Families in
order are normal, binomial, compound and sizes are 10k, 100k, 1M, both zero-based.
Each ID starts 2²⁴ draws apart with a hard partition limit. Reference IDs use replicates
0–398, holdouts 400–799, smoke 900. Concurrent invocations have independent local state.

| Family | 10,000 alarms / 400 (95% interval) | 100,000 | 1,000,000 |
|---|---|---|---|
| Normal (5, 2 SD) | **14 (2.10–5.79%), inconclusive** | 7 (0.85–3.57%) | 9 (1.19–4.22%) |
| Binomial (100, 0.02) | 7 (0.85–3.57%) | 8 (1.02–3.90%) | 6 (0.69–3.23%) |
| Compound (2, marks 1/3 equally likely) | 8 (1.02–3.90%) | 5 (0.54–2.89%) | 6 (0.69–3.23%) |

Run from the repository root. Exit 0 indicates all four checks within bounds, 1 discrepancy,
2 no conclusion. Replace `--credit-comparison` with `--loss-calibration` to print the independent
radii and holdout counts or with `--loss-holdout` to repeat the held-out draws through
the streaming comparator. Calibration is an offline probe, outside the CI test path.

```sh
dotnet run -c Release --project benchmarks/Meridian.Benchmarks/Meridian.Benchmarks.csproj -- --credit-comparison
```

The 10,000-draw credit run (stream 1010900) returned the following rounded values.
The variance target includes the factor 9,999/10,000.

| Statistic | Target | Observed | Inclusive interval |
|---|---:|---:|---:|
| Mean USD | 120,000 | 119,412 | 117,696 to 122,304 |
| Variance USD² | 7,055,294,400 | 7,001,654,256 | 6,737,459,076 to 7,373,129,724 |
| Skewness | 0.685714 | 0.685079 | 0.606841 to 0.764587 |
| Excess kurtosis | 0.450204 | 0.588150 | 0.174320 to 0.726088 |

For the nine fixed streams, replace `--credit-comparison` with `--loss-sampling --json`.
The result is a JSON array. Seven runs were within bounds. Normal at 10,000 draws was
inconclusive because of calibration. The 100,000-draw normal stream 1001900 returned
a **discrepancy**. Its mean 4.98060984 missed the interval [4.98300403, 5.01699597].
Variance, skew and excess were within bounds. Independent replay of those uniforms with
a compensated sum reproduced the miss. The command exits 1, even though this is a
known synthetic draw from the stated generator. A single alarm can occur by chance.
The timing command without `--json` reports whether the measurements completed.

Agreement is limited to the tested metrics, law, sample size and stream. It does not validate
tail probabilities, dependence, pricing or solvency.

## Numerical and evidence boundaries

| Batch | Boundary | Regression check |
|---|---|---|
| A | With equal masses at zero and ±√(1.5 × 10¹⁵⁴), variance is 10¹⁵⁴ and the fourth central moment is 1.5 × 10³⁰⁸. The correction 3v² overflows by itself. For a centered law the Bell conversion can fuse that product with the signed fourth term in either direction. Unrepresentable results remain unavailable. | `CenteredFourthOrderSurvivesOverflowOfTheBellCorrection` |
| B | Both clients require a finite value and no unavailability reason on each side before showing a supplied change. A stale skewness change of 42 against a flat proposal displays “Zero variance”. The clients never derive a new change or rewrite the saved study. | `HoldingsLossStudyPresentationTests` and `portfolio-loss-study.test.tsx` |
| C | For varied draws the streaming comparison rejects a fourth central average that rounds to zero or a subnormal value. Such a stream can yield an impossible excess of −3 or lose precision before standardization. This is a numerical failure, outside the sampling budget. | `LostFourthAverageCannotReportShape` uses one initial outlier and 99,999 zeros at two scales. |
