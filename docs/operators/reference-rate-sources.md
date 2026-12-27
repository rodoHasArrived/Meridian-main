# Reference Rate Sources

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24

Meridian has two public reference-rate publishers built in. Neither needs an account or a
credential, and neither is a market-data adapter: they publish official fixings, not tradable
prices. You can connect other publishers, such as another central bank, through configuration; see
[Adding an exchange-rate publisher](#adding-an-exchange-rate-publisher) and
[Adding an interest-rate publisher](#adding-an-interest-rate-publisher).

| Source | Name in requests | What it publishes | Units and convention | Used by |
|---|---|---|---|---|
| Federal Reserve Bank of New York, markets data API | `nyfed` | SOFR, BGCR, TGCR, EFFR, OBFR and the 30, 90 and 180-day SOFR averages | Percent per year, dated by the day the rate applies to. Published the next business day. | Loan index fixings (Portfolio → Loan book), Security Master rate observations and observed bond fixings |
| European Central Bank, Data Portal (`EXR` daily spot series) | `ecb` | Euro reference exchange rates for about 30 currencies | Units of the currency per one euro, set once per TARGET business day around 14:15 CET | FX rate sets (Accounting → entity FX), `GET /api/reference-rates/fx/*` |

FRED remains available for the same US rates when a FRED key is configured (`fred`); it
republishes the New York Fed's figures with vintages.

## When Meridian contacts them

Only when an operator asks: comparing loan fixings, recording fixings, filling an FX quote, or
calling one of the reference-rate routes. There is no background job. A host with no outbound
internet access shows the request as failed; nothing else is affected.

## Rules that hold

- **A day without a fixing has no rate.** Weekends and publisher holidays are absent. Nothing is
  carried forward into them. The FX lookup names the last earlier fixing date instead, and the
  operator must ask for that date to use it.
- **Values are kept as published.** The New York Fed's percent and the ECB's per-euro figure are
  stored with their original text. A rate between two non-euro currencies is the ratio of two ECB
  fixings of the same date, rounded to 10 decimal places; a rate into euros is the reciprocal,
  also rounded to 10 places. The evidence text says which.
- **A response that cannot be trusted is rejected whole.** A row of the wrong series, a duplicated
  date, a value that is not a number, or an ECB rate not quoted against the euro rejects the
  whole response. An ECB row whose status is anything other than a normal value is excluded and
  counted, never used.
- **Nothing is recorded without the operator.** An FX quote filled from the ECB still has to be
  approved in its rate set. Loan fixings are recorded only for the dates ticked.

## Loan index fixings

Portfolio → Loan book → **Index fixings against the publisher**. Choose the loan index (for
example `SOFR`), the publisher and, if the publisher names the series differently, the series.
Each date in the window shows what the publisher states and what is recorded:

| Status | Meaning | Offered for recording |
|---|---|---|
| Published, not yet recorded | Published, nothing recorded | Yes, ticked by default |
| Agrees | Recorded value equals the published value | No |
| Differs | Recorded value differs; the difference is shown in basis points | Only if you tick **Replace** for that date; a new revision is written and the old one kept |
| Recorded, not published | Recorded for a day the publisher did not fix | No |
| Publisher ambiguous | The publisher returned two different values for the date | No |

When recording, the server reads the publisher again and writes what it says, through the same
command as a hand-entered fixing. The fixing's source reference names the publisher, series,
date, published text and retrieval time, and the operator is recorded as its author.

Recording a fixing does not change a reset that was already applied. A scheduled reset reads the
fixing for its observation date when it runs.

Only observed rate fixings in a rate unit can be recorded. A constant-maturity Treasury yield or
an index level from FRED is refused.

## FX rate sets

Accounting → entity FX → **Approve a new FX rate set**. Enter the source currency, the
destination currency and the quote date, then **Fill quote N from the ECB reference rate**. When
more than one exchange-rate publisher is connected, choose one under **Reference rate publisher**
first; its own description and terms appear below the choice. The
exact rate and an evidence line (fixings used, derivation, rounding, retrieval time and response
digest) are written into the quote. Choose the method (closing, transaction date and so on)
yourself; the publisher's fixing does not decide it. The set is retained only when you approve it.

## Adding an exchange-rate publisher

No code change is needed when the publisher offers a JSON API:

1. Write a definition with an `fxFixings` section, starting from
   `config/connectors/example-rest-fx-fixings.json`. State which way round the publisher quotes
   (`quotation`) from its documentation.
2. Check it against responses copied from the publisher with the offline preview.
3. Confirm the publisher's terms allow accounting use. Then add an instance under
   `Backfill.DeclarativeConnectors` with `"PermittedUses": ["valuation"]`.
4. Supply its secret if it needs one, and restart.

The publisher then appears in the rate-set editor and in `GET /api/reference-rates/sources`. See
[Exchange-rate fixings through configuration](../development/declarative-connectors.md#5c-exchange-rate-fixings-through-configuration)
for every field and rule. Once two publishers are connected, API callers must name one with `source`.

## Adding an interest-rate publisher

No code change is needed when the publisher offers a JSON API with one row per date:

1. Write a definition with a `rateFixings` section, starting from
   `config/connectors/example-rest-rate-fixings.json`. From the publisher's documentation, state
   each series' unit (`percent`, `fraction` or `basisPoints`) and currency, and whether the source
   is the rate's own publisher (`authority: administrator`) or passes on someone else's rate
   (`authority: distributor`).
2. Check it against responses copied from the publisher with the offline preview.
3. Confirm the publisher's terms allow accounting use. Then add an instance under
   `Backfill.DeclarativeConnectors` with `"PermittedUses": ["valuation"]`.
4. Supply its secret if it needs one, and restart.

The publisher then appears in `GET /api/reference-rates/sources` and can be named as the provider
in the loan index review, in observed bond fixings and in Security Master rate observations. A
source declared as a distributor can be compared with recorded fixings but its fixings cannot be
recorded: the request is refused and nothing is written. See
[Interest-rate fixings through configuration](../development/declarative-connectors.md#5d-interest-rate-fixings-through-configuration)
for every field and rule.

## Permissions

| Action | Permission |
|---|---|
| List sources, read FX fixings or a resolved rate | Any of view or manage Security Master, Direct Lending or ledger reports, or AdminMaintenance |
| Compare loan fixings with a publisher | ViewDirectLending or ManageDirectLending |
| Record published loan fixings | ManageDirectLending, in a fund-scoped write tenant |

## Limits

- No ECB fixing, ECB rate or New York Fed rate is retained by Meridian except as an FX quote you
  approve or a loan fixing you record. The raw response is not archived; its SHA-256 digest is
  part of the FX evidence text.
- Term SOFR and other licensed term rates are not published by either source.
- The ECB publishes no fixing for some currencies; those report "not published".
- The built-in sources have no retry beyond the shared HTTP policy and no rate limiting of their own.
  A configured publisher follows the request budget in its definition.
- Whether a configured source is a rate's publisher of record is the statement of whoever wrote its
  definition. Meridian keeps the definition with each fixing and cannot verify the statement.
- Meridian does not compare publishers with each other. Two publishers can fix different rates for
  the same date; choose the one your accounting policy names.
