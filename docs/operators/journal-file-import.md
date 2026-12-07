---
title: Journal file import
status: active
owner: core-team
reviewed: 2026-12-07
---

# Journal file import

Use this to bring general-ledger journals into a Meridian ledger book from a file, without an API
connection. It works for:

- a general ledger that can only export delimited journal lines, and
- Meridian's own `general-ledger.v1.csv` export, so you can move journals from one Meridian book or
  installation to another.

Importing a file only creates journal drafts. Each draft goes through the same maker-checker
approval in the journal workbench as a draft you typed in. The import never approves or posts.

Open it from **Accounting → Journal entries → Import journals from a file**. The API is:

| Route | Permission | Effect |
| --- | --- | --- |
| `GET /api/ledger/journal-file-import/profiles/general-ledger-v1?sourceNamespace=` | ledger read | Returns the built-in profile for `general-ledger.v1.csv`, with an empty account map |
| `POST /api/ledger/journal-file-import/preview` | ledger management (as for draft validation; read-only report access never satisfies a POST) | Read-only preview. Changes nothing |
| `POST /api/ledger/journal-file-import/accept` | ledger mutation | Creates drafts for the journals marked **New**. Requires the preview fingerprint |

Both POST routes are rate-limited. They resolve the tenant, company and actor from the server
session, and check that the caller can act on the fund.

You name the fund, the ledger book, the legal entity and the accounting basis in the request.
Meridian never infers any of them from the file.

## Import profile (`journal-file-profile.v1`)

A profile describes one source system's file layout. It contains only column names, conventions you
state explicitly, and an account map. It never contains formulas, scripts or expressions.

| Field | Meaning |
| --- | --- |
| `profileId`, `revision` | Name and version of the profile. Change the revision whenever you edit the profile. |
| `sourceNamespace` | Identifies the source system, for example `acme-gl`. The same journal number from two different namespaces counts as two different journals. |
| `journalIdColumn` | The source system's journal number. Meridian uses it as the journal's identity whenever the file is imported again. |
| `accountingDateColumn`, `dateFormats` | Accounting date, read only in the formats you list (for example `yyyy-MM-dd`). |
| `accountColumn`, `accountMappings` | Maps each external account to a Meridian chart path. Matches are exact only; Meridian never matches by a similar name. |
| `amountConvention` | One of `DebitCreditColumns`, `SignedAmountDebitPositive` or `SignedAmountCreditPositive`. There is no default. |
| `debitColumn`/`creditColumn` or `amountColumn` | The amount columns used by the convention you chose. |
| `currencyColumn` or `fixedCurrency` | Set exactly one of these. A file never inherits a currency it doesn't state. |
| `delimiter`, `decimalStyle` | `,` `;` tab or `|`, and `PointDecimal` or `CommaDecimal`. A comma decimal cannot be used with a comma delimiter. |
| `schemaVersionColumn`, `requiredSchemaVersion` | Optional. A row that declares a different schema version is rejected; it is never read as if it were the expected one. |
| `journalMemoColumn`, `lineMemoColumn` | Optional memo text. |

Meridian rejects a profile that leaves any of the following unstated or ambiguous: the sign
convention, the currency, the date format, or an account mapped to two different chart paths.

Edit a profile and its fingerprint changes, which makes any earlier preview stale. If the file no
longer has a column the profile names, the preview marks the schema as incompatible and stages
nothing. Columns the profile doesn't use are listed as **not imported**.

## How a file is read

Some cells are rejected rather than guessed at:

| Cell content | Result |
| --- | --- |
| Thousands separators, currency symbols, parenthesised negatives, exponents, or formula text such as `=1+1` in an amount | `amount-format` |
| A blank amount, date or currency | Reported as missing. A blank amount is never read as zero. |
| A line with both a debit and a credit, or a negative amount in a debit or credit column | Rejected |
| A zero-amount line | Rejected |
| An amount with more than 28 digits | `amount-precision`. Meridian never rounds it. |
| Control characters, such as a tab or a line break, in a mapped cell | Rejected |
| Text after a closing quote, for example `"1"00` | The whole file is rejected. |

A journal is also rejected if its lines carry:

- different accounting dates,
- more than one currency (each currency must balance in its own journal), or
- total debits that don't equal total credits. Meridian shows the difference and never adds a line
  to make the journal balance.

A journal is also rejected if one of its rows has the wrong number of cells. Without that row the
journal would be missing a line.

If journal numbers in the file differ only by letter case, all of those journals are rejected, because
the ledger cannot tell them apart.

A row whose journal number can't be read cannot be tied to any journal. While such a row exists, the
whole file cannot be accepted.

Files are limited to 10 MiB, 100,000 data rows, 2,000 journals, 256 columns and 4,000 characters per
cell. A file
that isn't UTF-8, contains binary data, or has an unclosed quote is rejected as a whole.

## Preview

The preview gives each journal one of four results:

| Result | Meaning |
| --- | --- |
| **New** | No draft in this fund and book has this source identity yet. Meridian has already checked the draft against the workbench's own rules (chart accounts, period, scope). |
| **Already imported** (`Duplicate`) | A draft created from identical source content already exists, and its own date, currency, accounts and amounts still match the source under the current mapping. Nothing new is created. |
| **Source revised** (`Correction`) | Either the same journal number arrived with different content, or the existing draft no longer matches its source because it was edited after import or the mapping changed. The existing draft and its original source evidence are left exactly as they were. Make any change yourself in the workbench by reversing and rebooking. |
| **Rejected** (`Invalid`) | The journal failed file, mapping or workbench validation, or its earlier draft was rejected in review. A journal whose draft was rejected is not created again; decide what to do with it in the workbench. |

A reversal or rebook of an imported journal gets its own posting key,
`journal-import-correction:{original}:{correction}`. That way it never collides in the ledger with
the posted original, and it doesn't count as a second draft for the same source journal.

The source identity is `journal-import:{sourceNamespace}:{journalId}`.

Duplicates and revisions are detected from the journal's source identity together with a hash of its
content. The hash covers:

- the accounting date, the currency and the memo, and
- each line's external account, side, amount and memo.

The hash ignores row order, trailing zeros, the file's sign convention and the Meridian account map.
Meridian never treats journals as duplicates just because their amounts or dates match.

The preview shows totals separately for each currency, split by result. Journals without a single
currency are left out of those totals and counted separately. Two imports can contain the
same number of journals and still differ in money; the totals show that difference.

**Download rejected rows** gives you only the rejected source rows, using the profile's delimiter, with
`meridian_issue_codes` and `meridian_issue_messages` columns added. Text that would run as a
spreadsheet formula is neutralised with a leading apostrophe. Remove that apostrophe from journal
numbers and accounts when you correct a row; otherwise the corrected row becomes a different source
identity. Fix those rows and import them again. Journals that were already
accepted come back as **Already imported**, so you don't re-run them.

## Accept

To accept, you must send the fingerprint of the preview you reviewed. Before acting, Meridian builds
the preview again from the request. Acceptance is refused, and you have to preview again, if any of
these changed since your review:

- the file,
- the profile or its revision,
- the book, accounting basis or scope, or
- the version or status of a draft that one of the file's journals matches.

Each new journal becomes one ordinary workbench draft, carrying the legal entity you selected:

| Draft field | Value |
| --- | --- |
| Status | `Draft` |
| Draft identity | Derived deterministically from the scope and the source identity |
| `treasuryContext.idempotencyKey` | The source identity. Saving the draft again in the workbench keeps this key. |
| Evidence link | `journal-import://{namespace}/{journalId}?content-sha256=…&file-sha256=…&profile=…&revision=…&profile-sha256=…` |

Drafts are created one at a time. If acceptance is interrupted:

1. Preview the same file again. Journals that were already created now show as **Already imported**.
2. Accept the rest.

No journal is created twice.

The receipt lists the drafts created, the journals already imported, the revisions that were not
applied, the rejected journals and the journals you did not select.

## Re-importing a Meridian `general-ledger.v1` export

Use the built-in profile `meridian.general-ledger.v1` and fill in its account map. The export names
accounts rather than chart paths, so the map is required.

The import carries only these columns:

- `JournalEntryId`, which becomes the source journal identity
- `EffectiveDate`
- `AccountName`
- `FunctionalCurrency`
- `Debit` and `Credit`
- `Description`

Every other column is reported as not imported, including transaction currency and FX rate,
dimensions, the posting idempotency key, evidence references and policy metadata.

There are three more limits:

- A journal posted without an effective date is rejected. Meridian does not take a date from the
  posting timestamp instead.
- Exported descriptions that began with formula characters were saved with a leading apostrophe.
  They come back with that apostrophe.
- `general-ledger.v1` is a neutral layout. Meridian does not claim any accounting vendor can import
  it.

## What this import does not cover

It does not import trial balances, opening positions, lots or cost basis. Opening-balance comparison
stays with accounting onboarding.

It does not choose a book from the file, and it never applies a revised source journal to an
existing draft.

Synthetic tests check that the import behaves correctly. They don't show that it is compatible with
any particular vendor's export.
