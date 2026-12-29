---
doc_type: source-readme
doc_schema: meridian.source-readme
doc_schema_version: "1.0.0"
module_id: SRC-CONNECTIVITY-FIX
path: src/Meridian.Connectivity.Fix
status: active
owner_lane: Execution and Fund Accounts
last_reviewed: 2026-12-08
---

# src/Meridian.Connectivity.Fix

Read-only **FIX 4.4 drop-copy** connectivity for Meridian, built on
[QuickFIX/n](https://github.com/connamara/quickfixn) 1.14.1 (see `THIRD-PARTY-NOTICES.md`).

A broker or prime broker sends a copy of every execution on an account over a FIX session. This
project connects to that session as an initiator, records what it receives, and exposes the
executions through Meridian's existing brokerage activity seam (`IBrokerageAccountCatalog`,
`IBrokerageActivitySync`). Reconciliation, activity import and position checks can then use FIX
executions as broker evidence without a new integration path.

Drop copy sets `CashTransactionsSupported` to false. A complete execution stream cannot
establish cash activity or a zero cash flow for performance measurement.

## Purpose

Receive a broker's FIX 4.4 drop copy for one account, without ever sending orders, and make the
executions available to reconciliation and activity import as observed broker evidence.

## Layer responsibility

Execution-side connectivity adapter. It references only `Meridian.Execution.Sdk` and implements
`IBrokerageAccountCatalog` and `IBrokerageActivitySync`. It must not reference storage, ledger, OMS
or UI projects, and must not implement `IBrokerageGateway` or `IBrokeragePortfolioSync`.

## Key folders and files

- `FixExecutionReportAdmission.cs`: admission rules (what is refused, and why).
- `FixDropCopyBook.cs`: ExecID idempotency, busts and corrections, the fill and order projection.
- `FixDropCopyJournal.cs` and `FixDropCopyEngine.cs`: the durable journal, replay on start, and intake.
- `FixDropCopyApplication.cs`: QuickFIX/n callbacks, including the `ToApp` read-only guard.
- `FixDropCopySession.cs`: initiator lifecycle and settings. `FixDropCopyActivitySource.cs`: the seam implementation.
- `FixDropCopyServiceCollectionExtensions.cs`: opt-in registration and the hosted service.
- `THIRD-PARTY-NOTICES.md`: QuickFIX/n provenance, licence obligations and the upgrade procedure.

## Important workflows

## What is reused and what is Meridian's

| Concern | Owner |
| --- | --- |
| TCP session, logon, heartbeats, sequence numbers, gap detection and resend, message parsing and data-dictionary validation | QuickFIX/n (unmodified packages) |
| Refusing all outbound application messages | `FixDropCopyApplication.ToApp` → `QuickFix.DoNotSend` |
| Admission rules (account, currency, side, timestamps, commission basis, FIX 4.2 exec types) | `FixExecutionReportAdmission` |
| Idempotency by ExecID, trade bust (150=H) and correction (150=G) | `FixDropCopyBook` |
| Restart durability | `FixDropCopyJournal` (fsync per message, replayed on start) |
| Projection into `BrokerageActivitySnapshotDto` | `FixDropCopyActivitySource` |

## Financial authority

The book is **observed broker evidence**. It never posts to the ledger, changes positions or
creates orders. Meridian's ledger and Security Master stay authoritative; downstream
reconciliation compares against them.

Admission refuses rather than guesses:

- a report without Account (1), or for another account, is quarantined;
- a fill without Currency (15), or in a currency other than `AccountCurrency`, is quarantined
  (no FX conversion is performed);
- Side must be buy, sell or sell short; cross and other sides are quarantined;
- LastQty (32) and LastPx (31) must be positive decimals (kept exactly, no rounding);
- TransactTime (60) more than `MaximumFutureClockSkew` in the future is quarantined;
- only an absolute commission (CommType 13=3) is reported as an amount; other bases and an absent
  commission are reported as unknown (`null`), never zero;
- FIX 4.2 fill exec types (`150=1/2`) are rejected rather than translated;
- a repeated ExecID with identical economics is a duplicate; with different economics it is a
  conflict and the first version stands;
- a correction or bust must name an effective execution of the same order, symbol and side.

Every received application message, admitted or not, is journaled verbatim. Quarantine reasons
are in the status endpoint.

## Configuration

Section `Connectivity:FixDropCopy` (see `FixDropCopyOptions`):

```json
"Connectivity": {
  "FixDropCopy": {
    "Enabled": true,
    "SenderCompId": "MERIDIAN",
    "TargetCompId": "PRIMEBROKER",
    "Host": "dropcopy.example.invalid",
    "Port": 9878,
    "AccountId": "ACCT-123",
    "AccountCurrency": "USD",
    "StateDirectory": "data/fix-drop-copy"
  }
}
```

Supply `Password` (554) through an environment variable such as
`Connectivity__FixDropCopy__Password`; it is never logged or returned by the status API.
TLS is not configured by this project yet; use a stunnel/VPN or wait for the follow-up batch.

When `Enabled` is false nothing is registered. When it is true but invalid, only the session is
registered and `GET /api/connectivity/fix-drop-copy/status` (loopback only) lists every problem.
A counterparty that is unreachable does not affect host start-up.


## Diagrams

See `DIA-PAPER-SESSION-REPLAY` in `docs/source/data/diagram-index.yml`.

## Roadmap traceability

<!-- source-roadmap-traceability:begin module=SRC-CONNECTIVITY-FIX -->
| Roadmap item | Title |
| --- | --- |
| `W7-LIVE-001` | Live-readiness governance |
<!-- source-roadmap-traceability:end -->

## TODO checklist

<!-- source-todos:begin module=SRC-CONNECTIVITY-FIX -->
- No registry-backed TODOs are open for this module.
<!-- source-todos:end -->

## Validation

```bash
dotnet test tests/Meridian.Connectivity.Fix.Tests/Meridian.Connectivity.Fix.Tests.csproj
```

## Change rules

- Never send application messages: keep `ToApp` throwing `DoNotSend`, and keep the loopback test
  that proves it.
- New admission rules refuse rather than guess. Absence is `null`, never zero, and there is no FX
  conversion.
- Journal before applying. Never relax the fail-closed handling of a corrupt journal.
- Upgrade QuickFIX/n only through the procedure in `THIRD-PARTY-NOTICES.md`.

## Related docs

- [Assessment and batch record](../../docs/engineering/open-source-financial-technology-assessment-2026-12-08-fix-drop-copy.md)
- [Dependencies](../../docs/DEPENDENCIES.md)
- [Execution SDK](../Meridian.Execution.Sdk/README.md)
