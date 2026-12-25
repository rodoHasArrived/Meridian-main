# Exchange Workbooks (`.xlsx`)

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-24

The [holdings snapshot](holdings-snapshot-exchange.md), [account activity](account-activity-exchange.md)
and [open lot](open-lot-exchange.md) exchanges read and write Excel workbooks (`.xlsx`) as well as CSV. Use a workbook when the data lives
in a spreadsheet: there is no need to save it as CSV first, and identifiers such as `000123` or long
account numbers are not damaged by a CSV round trip through a spreadsheet tool.

A workbook goes through the same mapping profile, the same financial checks, the same identity and
correction rules and the same stage lifecycle as a CSV file. Only the way cells are read differs.

[Journal files](../operators/journal-file-import.md) and
[trial-balance files](../operators/external-gl-providers.md#reconcile-a-trial-balance-file-from-any-general-ledger)
use the same reader, import only. They differ in one way: a refused cell matters only in a column the
import reads, so a running-balance formula beside the amounts does not reject a row.

Source: `src/Meridian.FinancialOperations/FileExchange/` (`ExchangeWorkbookReader.cs`, `ExchangeTable.cs`) and
`src/Meridian.Application/Subscriptions/HoldingsMigration/` (`ExchangeTableReader.cs`, `ExchangeWorkbookWriter.cs`).

## Import

Post the workbook bytes to the existing stage route (`POST …/stages?profileId=…&fileName=…`). Meridian
recognises a workbook from its content, not its file name.

| Rule | Behaviour |
| --- | --- |
| Sheet | The first visible worksheet is read; chart sheets are skipped. The stage records which sheet was read and which were not (`WorkbookSource` warning). |
| Header | The first non-empty row is the header. Its cells must be plain text. Formatted but empty cells after the last named column are not columns. |
| Row numbers | Diagnostics use the worksheet's own row numbers. Empty rows are skipped. |
| Text cells | Read exactly, so leading zeros are kept. SpreadsheetML escapes (`_x000D_` for a carriage return, `_x005F_` protecting literal escape-looking text) are decoded to the cell's real value; the export protects literal escape-looking text the same way. |
| Number cells | Read from the stored literal, never through a rounded display. Columns mapped to version or revision accept exact whole numbers stored with fractional zeros (`1.0` reads as `1`). Other numeric cells keep their decimal representation. Under a `Comma` profile the decimal point is written as a comma before the profile reads it. |
| Inexact numbers | Excel stores a typed `8.2` as `8.1999999999999993`. Such a value is read as the number that was typed: the one of up to 15 digits with the same binary value. If there is none (for example `0.30000000000000004`, the binary result of `0.1 + 0.2`), the cell is refused with `InexactNumber`. Meridian does not round financial values. A literal that cannot be held as an exact decimal (for example `1E-29`, which would otherwise read as zero) is refused the same way. |
| Large numbers | A number at or above 10^15 is refused with `NumberBeyondSpreadsheetPrecision`: a spreadsheet keeps 15 significant digits, so an identifier or amount that large may already have lost digits. Store it as text. |
| Date cells | A cell with a date number format (built-in or custom, including month-name formats such as `mmm`, 1900 or 1904 date system) becomes a calendar date in the profile's date format. A time of day is refused with `DateTimeCell`; the non-existent 1900-02-29 is refused. An ISO date cell keeps its own calendar date and clock whatever its offset; the server's time zone never shifts it. A date typed as text is read as text under the profile's date format. |
| Formulas | Refused with `FormulaCell`, even when the cached result looks right. Every cell in an array formula's range is refused too, since only the first cell stores the formula. Paste values instead. The rejection export shows the formula, neutralized so it cannot run. |
| Errors | Error cells (`#N/A`, `#DIV/0!` …) are refused with `CellError`. |
| Booleans | Read as `TRUE` / `FALSE` text. |

A refused cell rejects only its row; the rest of the file is staged as usual and the row appears in the
rejection export.

### Untrusted content

| Threat | Control |
| --- | --- |
| Macros, external links | Never read or run. Their presence is noted on the stage. |
| Entity expansion, external entities | Document type definitions are prohibited; no external resource is resolved. |
| Decompression bombs | Decompressed bytes are counted as they are read, never taken from the archive's own size fields. The worksheet is streamed and limited to 512 MiB (well above the largest supported export); every other part is limited to 64 MiB, and all buffered parts together to 160 MiB. The compressed upload limit (16 MiB) and the 200,000-row limit still apply. |
| Oversized content | At most 512 archive parts, 1,024 columns, 2,000,000 shared strings, 32,767 characters per cell (enforced while the text is read) 10,000,000 cells across all data rows (sparse rows count at the header's width) and 64,000,000 characters of retained cell text. |
| Non-workbook archives | A ZIP without `xl/workbook.xml` is refused with `UnsupportedWorkbook`. |

## Export

| Contract | Route |
| --- | --- |
| Holdings stage | `GET /api/portfolio/holdings-migrations/stages/{stageId}/holdings.xlsx` |
| Holdings of an import run | `GET /api/portfolio/holdings-migrations/runs/{runId}/holdings.xlsx` |
| Activity stage | `GET /api/portfolio/activity-exchange/stages/{stageId}/activity.xlsx` |
| Activity register | `GET /api/portfolio/activity-exchange/registers/activity.xlsx?sourceSystem=…&accountId=…` |
| Open lot stage | `GET /api/portfolio/lot-exchange/stages/{stageId}/lots.xlsx` |

A workbook export carries **exactly the cells of the canonical CSV export** of the same stage, run or
register. The response carries the same `X-Meridian-Exchange-Schema`,
`X-Meridian-Exchange-Content-Hash` (the hash of that canonical content, so a CSV and a workbook export
can be compared) and `X-Meridian-Exchange-Omitted-Fields` headers, plus `X-Meridian-Exchange-Format: xlsx`.

| Sheet | Content |
| --- | --- |
| 1 (`holdings`, `activity` or `lots`) | The canonical columns. Quantities, prices and amounts are number cells whose stored literal is the canonical decimal (`1000.10` keeps its scale); a value a spreadsheet cannot hold exactly (more than 15 significant digits, or 10^15 and above) is written as text instead, so it reimports unchanged; dates are date cells (`yyyy-mm-dd`); identifiers are text cells. Text that a spreadsheet could read as a formula keeps the canonical export's neutralizing apostrophe. No cell is a formula. |
| 2 (`columns`) | What each column means. |
| 3 (`about`) | Schema and version, canonical content hash, row count and every omitted field. |

The same export always produces the same bytes. If a value holds a control character that XML cannot
carry (legal in CSV), the workbook export is refused with `409` rather than altering an identifier; use
the CSV export for that data.

## Spreadsheet round trip

1. Export a stage or register as a workbook.
2. Edit values in the first sheet. To correct an activity transaction, change its values **and raise its
   `source_revision`**; a change without a higher revision is a `Conflict`, never applied.
3. Stage the edited workbook through the canonical profile (`meridian-holdings-snapshot-v1` or
   `meridian-account-activity-v1`). Untouched rows come back `Unchanged`, corrected transactions come
   back `Revision`, and both are reviewed before anything is retained or accepted.

Retention and acceptance rules are unchanged: a workbook gives no extra authority, and nothing in this
path posts to a ledger.

## Not covered

Workbooks for the Security Master exchange; workbook export of journals and trial balances; choosing a sheet other than the
first visible one; legacy binary `.xls` and `.xlsb`; ODS; reading formula results.
