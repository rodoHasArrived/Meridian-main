---
title: Journal file import
status: active
owner: core-team
reviewed: 2026-12-28
---

# Journal file import

Use this to bring general-ledger journals into a Meridian ledger book from a file, without an API
connection. It works for:

- a general ledger that can export journal lines as CSV or as an Excel workbook (`.xlsx`), and
- Meridian's own `general-ledger.v1.csv` export, so you can move journals from one Meridian book or
  installation to another.

Importing a file only creates journal drafts. Each draft goes through the same maker-checker
approval in the journal workbench as a draft you typed in. The import never approves or posts.

Open it from **Accounting → Journal entries → Import journals from a file**.

## First import, and every one after it

1. Choose the journal file. Meridian reads its columns and first rows.
2. Select **New profile**. Name the profile and the ledger, state how the file writes debits and credits,
   and pick a column for each field. Where a heading matches a known name, select **Use** to take it.
3. Save, enter the legal entity and preview. The preview lists every account that has no Meridian account.
4. Select **Match accounts**, choose a Meridian account for each, and save the next revision.
5. Preview again, then create the drafts.

Next period, choose the file, check that the right profile is selected, and preview. Only new accounts need
attention.

To move a profile to another Meridian installation, select **Download profile** there and
**Load a profile file** here. Check the accounts, because the two charts can differ.

Before profiles were saved on the server, the page kept one per fund in the browser. If yours is still
there, the page offers to save it.

The desktop application does not have this page.

### Column suggestions

Meridian compares the file's headings with known names for each field, such as `Journal No.` or `Posting Date`.
It ignores case, spaces and punctuation, but a similar spelling is not a match.

- Nothing is filled in until you select **Use** for that field, and nothing is kept until you save the profile.
- If several headings match, the page names them and you choose.
- The sign convention, date format and separators are never suggested. Check each column against the first rows.

There are no ready-made profiles for particular accounting systems, because their layouts differ by report and
region. Some cannot be imported at all: a report that prints the journal number only on a journal's first line,
as grouped reports do, is rejected because its other lines cannot be tied to a journal.

## API

| Route | Permission | Effect |
| --- | --- | --- |
| `GET /api/ledger/journal-file-import/profiles/general-ledger-v1?sourceNamespace=` | ledger read | Returns the built-in profile for `general-ledger.v1.csv`, with an empty account map |
| `GET /api/ledger/journal-file-import/profiles?fundProfileId=` | ledger read | Lists the current revision of each saved profile |
| `GET /api/ledger/journal-file-import/profiles/{profileId}?fundProfileId=&revision=` | ledger read | Returns the current or the named revision |
| `PUT /api/ledger/journal-file-import/profiles/{profileId}` | ledger mutation | Saves the next revision. Requires the revision the change was based on |
| `POST /api/ledger/journal-file-import/inspect` | ledger mutation | Returns a file's columns, first five rows and column suggestions. Keeps nothing |
| `GET /api/ledger/journal-file-import/receipts?fundProfileId=&ledgerBookId=&limit=` | ledger read | Lists past imports, newest first |
| `POST /api/ledger/journal-file-import/preview` | ledger management (as for draft validation; read-only report access never satisfies a POST) | Read-only preview. Changes nothing |
| `POST /api/ledger/journal-file-import/accept` | ledger mutation | Creates drafts for the journals marked **New**. Requires the preview fingerprint |

The PUT and POST routes are rate-limited. All routes except `inspect` and the built-in profile resolve the tenant, company and actor from the server
session, and check that the caller can act on the fund.

You name the fund, the ledger book, the legal entity and the accounting basis in the request.
Meridian never infers any of them from the file.

## Import profile (`journal-file-profile.v1`)

A profile describes one source system's file layout. It contains only column names, conventions you
state explicitly, and an account map. It never contains formulas, scripts or expressions.

| Field | Meaning |
| --- | --- |
| `profileId`, `revision` | Name and version of the profile. The server numbers the revisions of a saved profile. |
| `sourceNamespace` | **Ledger name** on the page. Identifies the source system, for example `acme-gl`. The same journal number from two different namespaces counts as two different journals. |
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

### Saved profiles

Saved profiles belong to one tenant, company and fund.

- Every change is a new revision, and earlier revisions stay readable. A draft's evidence names the profile
  revision it was read with.
- If someone else saved a revision after you opened the profile, your change is refused. Open the current
  revision and make it there.
- The ledger name cannot change. Journals are recognised by ledger name and journal number, so a new name
  would make every imported journal look new.
- Ids that start with `meridian.` are reserved.
- A request can still carry a profile that is not saved. The preview then says `profileRetained: false`. A
  request whose profile claims a saved revision but differs from it is refused with `409`.
- A profile whose stored history fails its integrity check is not offered, and the page says so.

Edit a profile and its fingerprint changes, which makes any earlier preview stale. If the file no
longer has a column the profile names, the preview marks the schema as incompatible and stages
nothing. Columns the profile doesn't use are listed as **not imported**.

## How a file is read

A file is recognised as an Excel workbook from its content, not its name. The first visible worksheet is
read, under the limits and untrusted-content rules in
[Exchange workbooks](../reference/exchange-workbooks.md). Dates and numbers stored as typed cells are read
exactly. The same journal has the same identity and content in either format, so it is recognised when a
ledger switches from CSV to Excel. A journal number or account stored as a number but shown differently,
such as 123 shown as `000123` or `1-3` turned into a date, is refused (`workbook-reformatted-identifier`); store it as text.

In a workbook, a formula, an error or a number that is not an exact decimal rejects its journal when the
profile reads that column (`workbook-formula-cell`, `workbook-cell-error`, `workbook-inexact-number`). The
stored result of a formula is never used. In other columns, such as a running balance, it is ignored.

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

If a **New** journal is identical to one already imported under another ledger name, the preview warns you
and names that ledger (`possibleDuplicates`). Identical means the same journal number, date, currency,
accounts, amounts and memos. It stays **New**, because two ledgers can use the same numbers; decide
before you accept.

The preview shows totals separately for each currency, split by result. Journals without a single
currency are left out of those totals and counted separately. Two imports can contain the
same number of journals and still differ in money; the totals show that difference.

**Download rejected rows** gives you only the rejected source rows, using the profile's delimiter, with
`meridian_issue_codes` and `meridian_issue_messages` columns added. Text that would run as a
spreadsheet formula is neutralised with a leading apostrophe. Remove that apostrophe from journal
numbers and accounts when you correct a row; otherwise the corrected row becomes a different source
identity. Fix those rows and import them again. Journals that were already
accepted come back as **Already imported**, so you don't re-run them.

If a row has no readable journal number, any journal could be missing that row. The download then holds the
whole file. Correct it and import the whole file again; importing only the corrected rows would create part
of a journal.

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

## Receipts

Every acceptance leaves a receipt, listed under **Past imports**. It records the file name and hash, who
accepted it, the full profile that was used, the totals by currency, the drafts created, the journals
already imported, the revisions that were not applied, the rejected journals and the journals you did not
select.

The receipt is written before the first draft. If it cannot be written, nothing is imported.

| State | Meaning |
| --- | --- |
| **Completed** | Every planned draft was created. |
| **Stopped early** (`Interrupted`) | Creation stopped at an error. The receipt lists the drafts that exist. Import the file again to create the rest. |
| **No outcome recorded** (`Started`) | The import is still running, or the process stopped. Import the file again; drafts that exist are recognised. |

A receipt shows what was imported as drafts, not what was approved or posted. Drafts created from
[account activity](../reference/account-activity-exchange.md) leave a receipt here too. Imports made before
receipts were kept have none.

Profiles and receipts are files under `accounting/journal-file-import` in the workstation data directory.
Include that directory in backups.

## Re-importing a Meridian `general-ledger.v1` export

Select **New from Meridian's ledger export**, which starts from the built-in profile
`meridian.general-ledger.v1`, and fill in its accounts. Give each source installation its own ledger name. The export names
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
