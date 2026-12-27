# Principal, pricing and statement decision evidence

**Owners** Security Master, Accounting and Ledger · **Reviewed** 2026-12-27

## E3 · Trace principal from terms to both consumers

A quantity-based bond quote expressed as a percentage of par and the cash-flow
engine comparison report both call the opening-principal calculation. Start with
the same security version, economic date and complete observations. Compare the
version and input digest before reconciling amounts.

1. Validate currency, face, lifetime and factor inputs. Use the effective date
   if the issue date is absent. The valuation date can equal maturity. A malformed
   factor, contradictory evidence on one date, missing economic term or date
   outside the lifetime blocks the opening-principal result.
2. Quoted-price v2 and the report read effective factor observations as known at
   the selection cutoff. Each dated observation replaces the contractual entry
   on its date. A foreign security, late recording or multiple observations from
   the effective reader for one date block the calculation. With no observations,
   the existing contractual terms remain in force. Historical v1 quotes retain
   their original meaning.
   `SecurityPrincipalBalance.Calculate` uses the latest dated schedule entry
   or dated scalar on or before the date for this evidence. A schedule and
   scalar on the same day must agree. The combined timeline cannot increase
   across dates. Without dated evidence use an undated current scalar or
   original face. A future factor never reduces today's balance. Historical
   cash-flow receipts and lot relief retain their existing precedence.
   Some declared schedules still prefer an older schedule point to a more
   recent dated scalar. In that case the comparison refuses to report a tie
   or publish opening principal for that schedule. Preserve its original
   receipt and reconcile the observations before using the forecast.
3. Deduct principal paid after the selected factor date and strictly before
   the economic date. Use contractual dates before calendar adjustment. An
   undated current factor already reflects payments. For face 100, a dated
   factor of 0.8 and a later completed payment of 10, outstanding face is 70.
4. Keep three numbers. The price uses the exact outstanding fraction. The
   existing schedule rounds factored face and then the remaining balance to four
   decimals, with midpoints away from zero. The report rounds display money
   using currency minor units. Never feed the displayed value into a quote.
5. `BondPrincipalEvidence` identifies the retained security, observation inputs,
   calculation version, UTC date, currency precision and contractual calendar.
   The quote records an additional valuation input. The comparison report carries
   `BondOpeningPrincipal`. The digest covers the resolved operands and excludes
   descriptive aliases. The comparison pins one knowledge cutoff before reading
   either projection and writes no new calculation receipt.
6. `SecurityMasterValidTimeQuery.GoverningPeriod` selects the same historical
   terms for valuation and comparison. A March amendment already recorded in
   February cannot change the February opening balance. If more than one
   terms period governs the retained timeline, the opening can still be valid.
   The comparison blocks the full forecast until both engines can account for
   those period boundaries. Missing historical readers also block comparison.

The existing projection convention for normalized face remains local to
callers that explicitly support it. The quantity-based quote and comparison
require verified face. The F# pricing engine, contractual schedule adjustments,
posted amounts and existing calculation receipts keep their own authority.

## E4 · Replay scoped policies

| Decision | Retained inputs | Version 1 behavior |
| --- | --- | --- |
| `StaleMarkPolicy` | Security, account, source, hierarchy date and snapshot, price time, evaluation time and maximum age | Use elapsed whole days. Equality with the limit is fresh. Reject future or out-of-scope evidence, an absent or duplicate source and negative limits. Existing selection rules own fallback. |
| `StatementVariancePolicy` | Import, account, period end, any accounting scope, profile ID and revision, limit, currency, accepted count, comparable amount and count outside the currency | Compare accepted variance to the recorded cap. At the cap the amount is within the limit. Other currencies require review when a cap applies. No configured limit is a distinct outcome. |

`ExecutedStatementTolerancePolicy.Aggregate` carries the optional
`StatementVarianceDecision`. Its `StatementVarianceScope` follows the canonical
import. Its `StatementVarianceInputs` include both comparable and non-comparable
counts, so a reader can distinguish a zero variance from missing currency
coverage. A standalone import can omit an accounting link. A supplied link
requires a fund profile, book, accounting period and accounting date together.
`RetainedStatementMatchEvidence` continues to explain individual allocations.

For a new price receipt, `MatchesReceipt` evaluates the recorded hierarchy at
the recorded instant. For a statement, start from the independently verified
canonical import, derive the expected scope, verify the retained artifact and
replay the rule with its original inputs. Reject a mismatched book even when the
artifact has an internally consistent digest. Neither operation reads the current
configuration to explain a historical decision.

Both evaluations are pure. To run a scenario, give the evaluator a separate
hierarchy or profile. There is no save, approval, source selection or journal
operation in the evaluators. The existing workflow still verifies activation,
matching, accounting scope, release and ledger balance. An unsupported version
or altered decision cannot grant approval.

## Compatibility, verification and rollback

The receipt fields are additive. Legacy readers of preserved records can still
use the earlier evidence. Missing policy detail never proves a new decision.
Retained statement upgrades keep their existing version-specific hashing rules.
Verify existing pricing receipts, the statement upgrade fixtures and recovery
after a restart alongside the new decisions. Run the quoted-price principal,
shadow comparison, pricing history, tolerance absorption and workflow suites,
including PostgreSQL history and scope checks.

For rollback, stop new receipt writes, preserve retained inputs and use compatible
readers for new evidence. Restore pricing and report consumers together. Keep the
versioned evaluator available for any receipt that carries its decision. Do not
regenerate old receipts from current policy or change an approval to make replay
succeed.
