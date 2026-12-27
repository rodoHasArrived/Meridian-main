# Statement ingestion and recovery

**Owner** Accounting and Ledger · **Reviewed** 2026-12-26

## Choose one connector

An explicit connector ID selects exactly that parser. An unknown ID or invalid
input ends the attempt. Automatic detection first enforces the byte limit and
ignores fetch-only entries. The registry ranks structural evidence above an
extension match and uses mapped CSV as the last fallback. It requires a unique
winner. A tie lists the strongest IDs in a stable order and requires a new,
explicit choice. Display order still follows registration with CSV last, so the
workstation keeps its initial provider.

| Format | Selection evidence | Parser responsibility |
| --- | --- | --- |
| OFX | OFX envelope or file extension | Flatten supported records and preserve transaction identity. |
| IB Flex | Flex envelope | Read the broker's sections. |
| Alpaca | Provider snapshot | Validate provider and account identity, including explicit imports. |
| CAMT.053 | Bank XML envelope | Select and validate the bank statement and controls. |
| BAI2 | Bank file header | Read the record hierarchy and control totals. |
| CSV | Delimited fallback | Decode valid UTF-8, preserve physical columns and apply the chosen profile. |

Selection grants no permission to import. A new connector implements
`IStatementConnector`, supplies a stable ID and registers once in the existing
collection. The default `Match` treats a positive `CanHandle` as an extension
match. Override it only with bounded evidence. Probe without I/O or side effects.
Test both misleading names and collisions. Duplicate IDs that differ only in
case fail construction. Do not add parser-specific branches to the registry.

## Pin a mapping and its evidence

The singleton registry built by `ReconciliationServiceRegistration` represents
the catalog at construction. CSV and OFX resolve their selected profile through
the live catalog at the start of each parse. A mapping change applies to the next
parse. Both use `MappedStatementRows` for the byte gate, format check, canonical
field mapping, unknown-code diagnostics, retained-row limits, normalized columns
and execution fingerprint. A preview and commit are separate parses.
`StatementImportService` still owns the final limits, account checks, review,
retention and submission to the existing reconciliation workflow.

The source digest covers original bytes. The canonical digest covers the
rendered movements. Two formats can produce the same movement without sharing a
source digest or profile revision. The first published evidence sidecar retains
the original mapping fingerprint when supplied. Existing records without that
optional field remain readable. The sidecar identifies the connector mapping.
The canonical import binds that upstream fingerprint to the existing parser
revision and canonical profile. Verify the combined proof on replay. A duplicate does not refresh its timestamp or
substitute today's profile. If a process stops between sidecar publication and
run creation, retry with the same account, source and mapping. A disagreement
requires investigation. Do not delete the sidecar to force a retry.

## Verification and rollback

Run the selection and mapped-row cases in `StatementImportServiceTests` and the
connector and ingress suites. The six synthetic formats run across all 720
orders. Check that unknown or ambiguous files, invalid bytes, cancellation and
oversize input leave no committed run. Replay a duplicate and compare retained
bytes. Exercise the separate bank publication and reconciliation paths before
deploying. No provider credentials are needed.

To roll back, pause imports and drain in-flight requests. Preserve source,
canonical, sidecar and workflow records together. Restore the previous connector
set and registration order as one unit. Use explicit IDs for ambiguous files on
older hosts. Avoid re-importing existing evidence on a version that can rewrite
its provenance.
