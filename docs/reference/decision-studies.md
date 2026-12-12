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
