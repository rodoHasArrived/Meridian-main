# Credit Support

**Status:** active guidance
**Owner:** core-team
**Reviewed:** 2026-10-27

## Definition

Credit Support is the collateral two parties to a master agreement exchange against the exposure
of the bilateral contracts between them. Meridian records it as three durable concepts on the OTC
contract model:

- an **Exposure Snapshot**: the derived, append-only valuation of one netting set on one date, with
  the contracts valued, the netting basis, gross and net exposure, the collateral each side holds
  and the credit support movement each side's terms imply;
- a **Collateral Balance**: collateral the fund has posted to, or received from, the counterparty
  under a collateral agreement: one eligible-collateral line, its quantity and unit value, the
  valued amount, the haircut copied from the agreement and the date the valuation is good for;
- a **Margin Call**: one movement from a snapshot taken through its life (issued, agreed, disputed,
  settled, cancelled), whose amount is copied from the snapshot, never typed.

A snapshot is computed, then recorded: `OtcExposureRules.Compute` turns the netting set, the
valuations of its contracts and the balances under its collateral agreement into an
`OtcExposureSnapshotDto`, and the store appends it as the next version for that date with a
reproducible digest. Balances and calls are versioned in place. Every write appends to the
Security Master governance log on the `OtcCollateral` stream in the same transaction.

## Relationships

- Belongs to a Netting Set and, through it, a Master Agreement and an optional Collateral
  Agreement (credit support annex) on the OTC contract model; the thresholds, minimum transfer
  amount, independent amount, rounding and eligible collateral come from the agreement.
- Values each contract through `IOtcContractValuationSource`. The first source marks a contract
  from the golden-copy price of its [Security](security.md): a percent-of-par observation is the
  value per 100 of notional to the buyer, so the mark is `sign(direction) × notional × price / 100`.
  Other sources plug into the same seam; no asset-class name is compared anywhere. Every contract
  in one snapshot is valued at one knowledge time: the request's cutoff, else the instant the
  snapshot is stamped as computed. A cutoff earlier than that instant replays what was known then:
  the snapshot is evidence, and no call is issued from it.
- A Collateral Balance may name the Security posted; a Margin Call cites the snapshot it was
  issued from and the collateral agreement it is called under.
- Nothing here reaches the Ledger: a snapshot is a derived valuation record, not a ledger
  balance, and settlement does not move a balance. The operator records the resulting balance.
- Stays apart from the workstation collateral exposure read model, a producer-fed in-memory
  buffer keyed by counterparty spelling and, when the producer states one, currency. That read
  model reports a computed shortfall in money per counterparty and currency; it issues no Margin
  Call and has no due date.

## Business Rules

- **Sign and currency.** Every amount is in the collateral agreement currency; a contract in another
  currency is unvalued (`CurrencyMismatch`) because this increment does no FX. With no collateral
  agreement the exposure is computed in the notional currency of the first contract that enters it
  (a closed or not-yet-traded contract cannot set it). A mark is signed from the fund's side:
  positive means the counterparty owes the fund. A mark the valuation source returns for another
  date or another instrument is not folded in: the contract is unvalued (`MissingValuation`).
- **Which contracts enter.** Open contracts (not terminated, novated or matured) traded on or before
  the as-of date, including `Pending` ones. An open contract past its termination date is a blocker
  (`PastTermination`); nothing matures contracts automatically. A computation states its as-of date;
  the default date is refused, and so is a date after the current UTC date, since an append-only
  snapshot of a date still to come would stand as the netting set's latest valuation for good.
- **Netting.** ISDA 1992, ISDA 2002, GMRA and GMSLA masters net on close-out: each side's exposure
  is the signed sum of marks. `Other` masters do not net (fail closed): each side's exposure is the
  sum of the marks in its favour. The basis is recorded on the snapshot.
- **Credit support, each way.** With `X` the exposure of the party as Secured Party and the other
  party as Pledgor, `CreditSupportAmount = max(0, X + IA_pledgor − IA_securedParty −
  Threshold_pledgor)`. The agreement's single independent amount is read as the amount the fund
  posts. `Held` is the haircut-adjusted value (`value × (1 − haircut / 100)`) of the balances the
  Secured Party holds: balances received, for the fund; balances posted, for the counterparty. The
  haircut is the one the agreement's eligible-collateral line (matched by description regardless of
  case) carries at computation time, not the copy on the balance, and each held line reports the
  haircut applied. Fully returned (zero-quantity) balances are not held collateral.
- **Minimum transfer, then rounding.** A delivery (`CreditSupportAmount − Held`) or return
  (`Held − CreditSupportAmount`) is tested against the minimum transfer amount unrounded; a delivery
  then rounds up and a return rounds down to the rounding amount, and a return that rounds to zero
  is no movement. The Pledgor delivers; the Secured Party returns. A snapshot carries up to two
  movements, one per side.
- **Fail closed.** Any unvalued contract, a missing, not-yet-effective or terminated collateral
  agreement or an open contract past termination leaves the snapshot `Incomplete`: exposures are
  reported for what was valued, no movement is computed and every reason is listed. So does a
  collateral agreement that another netting set also references (`SharedCollateralAgreement`):
  credit support is not allocated across netting sets in this increment, so the agreement's
  balances are not credited to each in full. So does a positive balance under the agreement valued
  after the as-of date (`CollateralValuationAfterAsOf`): balances are current-state records, so what
  was held on an earlier date is not known, and a back-dated computation is not callable once a
  balance has been revalued. So does a positive balance whose description is no longer one of the
  agreement's eligible lines (`IneligibleCollateral`); it is not counted as held. So does a positive
  balance held in a currency other than the computation currency, for example after the agreement's
  currency was amended (`CollateralCurrencyMismatch`); it is never credited without FX. With no collateral
  agreement the snapshot reports exposures only: both credit support sides are null rather than
  filled from zero thresholds. A snapshot is never more real than its least-real input; its
  provenance is reported, and a call is issued only from a `Complete`, real snapshot.
- **Balances.** A balance is posted as one of the agreement's eligible-collateral lines, matched by
  description regardless of case; the haircut is copied from that line and the valued amount is
  quantity × unit value, never supplied. Cash is valued at one unit per unit and names no
  security. A quantity is positive when recorded and may be zero when amended (fully returned).
  The currency must equal the agreement's, and the date the valuation is good for is required.
- **Calls.** A call copies the amount and currency of the snapshot's movement for its kind and
  mover, is issued on or after the snapshot date, falls due on or after it is issued, and is
  refused while the netting set has another open call of the same kind for the same mover (a
  party's delivery and its return are distinct obligations and may both be open), or when that
  snapshot's movement was already called and the call was not cancelled (a settled movement is
  called again only from a recomputed snapshot). A call is issued only from the netting set's
  latest valuation of a date that has come: it is refused when the snapshot has been superseded by
  a later version for its date, when the netting set has a snapshot (of any status) for a later
  date no later than the current UTC date, or when the snapshot itself is dated after the current
  UTC date. A future-dated snapshot stored before computations refused such dates therefore
  neither blocks calls from the real latest valuation nor can be called. A call is also refused
  when an input of the snapshot has changed since: the netting set's master agreement or
  collateral agreement is no longer the one, at the version, the snapshot used; the collateral
  agreement is now shared with another netting set; the netting set was amended; a contract was
  added to it, moved out of it or amended (closed and not-yet-traded contracts count); a
  collateral balance under the agreement was recorded or amended (fully returned balances count);
  or a price observation or pricing hierarchy version for a valued contract's security, bearing
  on the as-of date (a price observed by its end, a hierarchy in effect by then, for any account),
  was recorded after the snapshot's knowledge time. A replayed snapshot (knowledge time earlier
  than its computation) is refused outright. The refusal names what changed; recompute the
  snapshot and issue from the new one. Writes to the netting set's contracts and the agreement's
  balances wait while a call is being issued, so none can slip in between the check and the call.
  Price and hierarchy writers do not wait: the check sees what they have committed when it runs.
  One gap remains: a record's recorded time is its writer's transaction start, read against the
  application's clock, so a price or hierarchy write that began before the knowledge time but
  committed only after the computation read its market data (or one hidden by clock skew between
  the application and the database) is neither valued nor detected. Issued → Agreed | Disputed | Cancelled;
  Disputed → Agreed | Cancelled; Agreed → Settled | Cancelled; Settled and Cancelled are terminal.
  Agreement defaults to the called amount, settlement to the agreed amount; a dispute or a
  cancellation states its reason; a settlement states its date.
- **Evidence.** Every snapshot names its rule version (`otc-exposure-rules-v1`), each contract's
  valuation method and inputs (the golden-copy selection receipt for the observed-price mark), the
  version of every record it was computed from (the netting set, each contract in it, each balance
  under the agreement and the netting sets that reference the agreement), the securities valued
  and the knowledge time of their market data, and a SHA-256 digest of its payload, which covers
  all of these; the governance log names the actor on every write.

## Examples

Fixture: an ISDA 2002 master; a USD CSA with thresholds 0 (fund) and 250,000 (counterparty),
minimum transfer 100,000, independent amount 1,000,000 and rounding 10,000; a 10,000,000 bought
swap and a 4,000,000 sold one; the fund has posted 400,000 cash (no haircut) and 2,000 Treasuries
at 100.125 with a 2% haircut (200,250 → 196,245), so the counterparty holds 596,245.

- Both contracts at 1.25% of notional: marks +125,000 and −50,000, net exposure 75,000. The fund
  as Secured Party needs `max(0, 75,000 − 1,000,000 − 250,000) = 0`. The counterparty as Secured
  Party needs `max(0, −75,000 + 1,000,000) = 925,000`; it holds 596,245, so the raw delivery is
  328,755, above the minimum transfer, rounding up to **the fund delivers 330,000**.
- Same marks, 1,600,000 cash posted: the counterparty holds 1,796,245 against 925,000, a raw return
  of 871,245 rounding down to **the counterparty returns 870,000**.
- Same marks, 750,000 cash posted: the raw return of 21,245 is below the minimum transfer; **no
  movement**.
- Same marks under an `Other` master: gross exposures 125,000 and 50,000; the counterparty needs
  1,050,000 and **the fund delivers 460,000**.
- Both contracts at 25%: net exposure 1,500,000. The fund needs 250,000 and holds nothing, so
  **the counterparty delivers 250,000**; the counterparty needs 0 and holds 596,245, so **the
  counterparty returns 590,000**. Two movements, one per side.
- The sold contract has no price: the snapshot is `Incomplete`, reports 125,000 of exposure, lists
  the `MissingInput` blocker and computes no movement.

## Future Expansion Notes

- Initial margin models (SIMM, schedule IM), segregated IM, regulatory IM flags and a directed or
  per-contract independent amount.
- FX between contract, collateral and agreement currencies; forward points and NDF fixings.
- Valuation beyond an observed percent-of-par price (discounting, curves, credit curves, vols)
  through further `IOtcContractValuationSource` implementations and a per-class valuation
  descriptor fact.
- Dispute amounts and tolerances, interest on late or cash collateral, substitution,
  rehypothecation, concentration limits, pricing of security collateral and staleness of
  collateral valuations.
- Collateral balance history, so a back-dated computation can see what was held on its date, and
  allocation of one collateral agreement's balances across the netting sets that share it.
- Automatic maturing of contracts past termination, a netting-opinion flag on the master,
  maker-checker on calls, a dedicated collateral permission, a browser or WPF screen and the
  retirement of the workstation collateral read model.

## Implementation and regression references

- [Exposure seam, snapshot and rules](../../src/Meridian.Contracts/SecurityMaster/OtcExposure.cs)
- [Balances, calls, store interface and rules](../../src/Meridian.Contracts/SecurityMaster/OtcCollateral.cs)
- [Observed-price valuation source](../../src/Meridian.Application/SecurityMaster/Otc/PricingStoreOtcContractValuationSource.cs)
  and [exposure service](../../src/Meridian.Application/SecurityMaster/Otc/OtcExposureService.cs)
- [PostgreSQL store](../../src/Meridian.Storage/SecurityMaster/PostgresOtcCollateralStore.cs) over
  migrations `054_otc_exposure_and_collateral.sql` and
  `055_security_governance_events_otc_collateral_stream.sql`
- [Endpoints](../../src/Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.OtcCollateral.cs)
- Regression scope: `OtcExposureRulesTests`, `OtcExposureServiceTests`, `OtcCollateralRulesTests`,
  `OtcCollateralMigrationTests`, `PricingStoreOtcContractValuationSourceTests`,
  `OtcCollateralPostgresTests` (PostgreSQL) and `SecurityMasterOtcCollateralEndpointsTests`.

These references identify the implementation and its regression scope. The pull request carries
actual validation results.
