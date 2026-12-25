---
title: Bond position valuation and accounting explanation
status: active
owner: core-team
reviewed: 2026-12-10
audience: operators
---

# Bond position valuation and accounting explanation

The existing asset financial summary and WPF Security Passport can explain a positive, same-currency
fixed-rate bullet bond using a retained policy-selected clean quotation, the shared contractual
schedule/accrual kernels, and actual posted accounting evidence. The result is an unposted
market-over-book comparison. It does not create or approve a journal, establish tax P/L, translate
currencies, or certify a portfolio NAV.

## Use the workflow

1. Open the security's asset detail and **Financial summary** in the browser, or its **Security
   Passport** bond tools in WPF. Select the retained book position and economic state.
2. Enter an explicit **Valuation settlement date**. Acquisition settlement is a different fact and
   is never substituted. The retained economic state must identify the valuation date exactly.
3. Calculate. Review the security, position, account, book, policy, economic-state version, valuation
   and settlement dates, native currency, pricing receipt, terms and accounting evidence.
4. Check completeness and any action shown for an unavailable measure. An independently complete
   recorded accrued balance remains observable when compatibility cannot be established. If the
   original account roles or balance population are incomplete, the aggregate is unavailable even
   when individual journal contributions remain visible. Comparable carrying and the difference
   remain unavailable in either case.
5. Save the reviewed explanation. Saving pins the preview's receipt and calculation identity and
   rechecks its inputs. If an input changed, recalculate and review the new result.
6. Use retained history to reopen the original explanation. Reopening verifies the retained bytes and
   server intake receipt and does not choose today's price or require today's economic-state version.

Each position retains its native currency. USD and EUR results remain separate; there is no nominal
sum of their values and no implied FX rate. Current authenticated ownership and scoped permission are
checked before position, pricing or retained-evidence reads.

## Independent synthetic acceptance calculation

The synthetic USD bond has USD 1,000,000 original face, a 6% annual coupon, semiannual January 1/July 1
payments, unadjusted accrual and payment dates, and declared **30E/360**. Settlement is April 1, 2026,
between January 1 and July 1. There is no ex-coupon feature, factor adjustment, call or put.

The 30E/360 elapsed fraction is `(360×0 + 30×3 + 0) / 360 = 90/360 = 0.25`.
The current full coupon is `1,000,000 × 0.06 × 0.5 = 30,000`; settlement accrual is
`1,000,000 × 0.06 × 0.25 = 15,000`.

| Measure | Independent calculation | USD |
| --- | --- | ---: |
| Clean market value | 1,000,000 × 98 / 100 | 980,000 |
| Settlement accrued interest | 1,000,000 × 6% × 90/360 | 15,000 |
| Dirty market value | 980,000 + 15,000 | 995,000 |
| Principal carrying amount | Actual scoped posted principal | 970,000 |
| Recorded accrued carrying amount | Actual compatible posted coupon balance | 15,000 |
| Comparable carrying value | 970,000 + 15,000 | 985,000 |
| Explained market-over-book difference | 995,000 − 985,000 | 10,000 |

`995,000 − 970,000 = 25,000` mixes dirty market value with principal-only book value. The workflow
never reports that number as a comparable difference. The test acquisition is January 1, 2026 with
explicit zero purchased accrued interest; the posted coupon source runs through April 1.

C# decimal arithmetic is used throughout. The shared accrued kernel retains its existing per-100
precision. Clean and accrued cash amounts are rounded separately through
`BondSettlementConsideration.Round` to the currency's minor units, midpoint away from zero; dirty
value is their sum. Original posted carrying amounts and the adopted coupon accounting precision
are preserved. The comparison does not force accounting accrual to equal market accrual. Monetary
operands and results cross JSON boundaries as exact decimal strings.

## Supported inputs and explicit refusals

Market valuation requires one positive holder-asset position; an exact retained Security Master
version effective at valuation and settlement; positive unfactored original face; a declared fixed
coupon, rate unit, cash basis and day count; unadjusted accrual/payment dates; and no payment lag,
ex-coupon, principal schedule, call, put or structured workflow terms. Settlement must precede
maturity. Unsupported terms produce an actionable unavailable result rather than a simplified
contract.

The price must be an immutable golden-copy policy receipt in the exact security/account/date scope,
within the retained hierarchy's freshness allowance, explicitly **Clean / Per100Face / PercentOfPar**,
and have the selected settlement date and stated quote status/basis. If the price states a quote
currency, it must be the bond's currency; otherwise it is refused with `PriceCurrencyMismatch`. A
measured zero quote is supported. Missing, stale, dirty, yield-based, currency-per-unit and mismatched settlement inputs
remain distinguishable refusals. Source, observation timestamp, selection receipt, hierarchy snapshot
and content digest identify the observed revision; no provider revision number is invented.

The daily fair-value mark does not value bonds. It multiplies quantity by price, which would make a
percent-of-par quote 100 times too large, so a scheduled run that holds a bond is blocked with that
reason. Use this bond position valuation instead, and exclude the bond on the daily valuation schedule so
that the other holdings are marked. In the schedule's `exclusions`, give the security, a rationale and an
evidence reference such as the retained valuation; the server records who added it. Each run then names the
bond as valued elsewhere, and the close keeps the daily-valuation step under review until its value is
[confirmed for that run](../start/common-workflows.md#confirm-a-holding-valued-elsewhere).

The first compatible carrying adapter is narrower than market valuation. It requires:

- The same accounting and settlement cutoff, native/functional currency, authoritative book and policy.
- Complete original posted principal and accrued lines with canonical security/account/position/fund
  attribution. Relevant unattributed lines prevent a complete balance; a missing balance is not zero.
- Canonical unchanged long face lots acquired during the active accrual period, explicit zero
  purchased accrued interest, and retained atomic acquisition evidence. The lots must cover the
  entire position face.
- An exact native posted coupon receipt and verified prepared-income artifact for every accrued
  contribution. The latest source must match the settlement cutoff, terms, active accrual interval,
  account and policy, and its adopted target must reconcile to the actual posted balance.
- No prior/deferred unpaid coupons, cash clearing, detached coupon, terminal entitlement, factor,
  partial disposal, unsupported correction or corporate-action continuation.

An observed net zero from actual offsetting lines remains zero. It does not, by itself, establish a
compatible current-period basis. Market values remain available when the carrying proof is partial,
while comparable carrying and market-over-book difference remain null.

The exact security and version must agree. Terms use the existing continuation comparison: JSON
formatting and object-property order may change across PostgreSQL and file serialization, while
field values, schema declarations, nested contents and array order remain significant. Only the
repository's existing redundant-format declaration rule is applied. Original raw digests and
retained evidence identities are preserved, and the native income model independently validates
its security evidence and accounting targets. An unreadable or corrupt native receipt leaves the
comparison unavailable with a restoration action; it does not substitute a calculated balance.

## Retention, recovery and scope

`AssetPositionMarketValuationService` reuses the existing schedule and contractual-economics kernels,
pricing service, canonical lot reads and posted journal/receipt stores. The shared browser/WPF DTO
contains exact operands, inputs, original journal-line identities/hashes, calculation model versions,
completeness and reasons. No alternate position, price or journal store is introduced.

The existing `IEvidenceArtifactStore` retains and reopens this model through its typed position-valuation
operations. `FileEvidenceArtifactStore` owns the same durable intake lifecycle and verified document
reader used by the Evidence Vault; the Application-owned valuation identity validates the calculation.
A cross-process lease and durable intent record the exact UTC capture time and planned vault identity
before publication. Retries reopen only that target after a lost response. Unreadable published
evidence and unowned orphan files require repair; existing quota recovery can reclaim its own
unpublished attempt. A completed internal receipt is required for reopening. Generic uploaded source
labels cannot impersonate this server calculation. Integrity,
ambiguous identity and scope failures are explicit. Documents above the one-MiB explanation bound
are refused without truncating inputs.

Retained price corrections create a new receipt/calculation. An original retained explanation keeps
its original quote, results and source snapshots after a service/store restart. Copy the existing
Evidence Vault and prepared-income evidence directories as part of the normal data-root backup;
restore corrupted evidence rather than regenerating it from current inputs.

Economic and recorded timestamps describe retained-input eligibility. They do not certify historical
PostgreSQL transaction visibility. The save boundary detects changed operands; it is not a new
cross-store accounting close snapshot. The existing `KnownAt` limitation remains explicit.

## API and implementation ownership

The existing asset route is extended; all routes require authenticated tenant/company and scoped
book access:

| Operation | Route under `/api/workstation/assets/{securityId}` |
| --- | --- |
| Calculate preview | `GET /market-valuation` with exact position/book/account/state/version/date and explicit `settlementDate`; optional retained `selectionReceiptId` |
| Save reviewed preview | `POST /market-valuation/retained` with the pinned valuation request and `expectedCalculationId` |
| List retained explanations | `GET /market-valuation/retained` with exact position/book/account |
| Reopen original | `GET /market-valuation/retained/{calculationId}` with the same scope |

A changed preview returns HTTP 409. A missing retained calculation returns 404 in its authorized
scope. Incompatible financial inputs are explained in the shared result, with unavailable amounts.

Focused regression ownership: `AssetPositionBondValuationTests`,
`AssetPositionBondValuationPostgresTests`, `AssetPositionValuationRetentionTests`, the asset valuation
HTTP tests, browser asset valuation tests and `e2e-bond-position-valuation.mjs`, and WPF
`BondPositionValuationViewModelTests`, `WorkstationAssetValuationApiClientTests`, and
`BondPositionValuationViewTests`. PostgreSQL fixtures seed deterministic historical journals, lots,
acquisition and coupon receipts, retaining the normal balance, seal and immutability constraints.
They exercise real reads and fresh service/store instances, not new posting-command approval or
recovery from a PostgreSQL process crash.
Native WPF tests require Windows; a Linux stub build is not desktop proof.

## Next bounded batch

Extend compatible carrying evidence to acquisitions before the active coupon period and separately
booked purchased accrued interest. Prove all earlier positive coupon obligations cleared using the
existing per-obligation cash allocations, keep deferred/overdue coupons separate, and bind the
purchased invoice through its acquisition receipt. General FX translation, broad all-asset valuation,
automatic posting and new accounting policy remain separate work.
