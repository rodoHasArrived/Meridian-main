# Acceptance rehearsals

**Status:** active
**Owner:** Platform Security and Governance lane
**Reviewed:** 2026-11-30

An acceptance rehearsal runs a declarative scenario against an in-process host backed by PostgreSQL
and writes an evidence bundle. It supports the roadmap item `W9-REHEARSAL-012`. The design is in the
[acceptance rehearsal runner blueprint](../engineering/blueprints/acceptance-rehearsal-runner-blueprint.md).

A passing rehearsal is synthetic evidence for an owner's acceptance decision. It does not change any
roadmap status and is not production certification.

## Where things are

| What | Where |
|---|---|
| Runner, host, bundle writer and their tests | `tests/Meridian.Rehearsal.Tests/` |
| Scenarios | `tests/fixtures/acceptance-rehearsal/scenarios/*.json` |
| Hand-checked amounts and scenario limits | `tests/fixtures/acceptance-rehearsal/README.md` |
| Bundles from a local run | `artifacts/acceptance-rehearsal/<scenario id>/` (not committed) |

## Run it

The unit tests need no database:

```bash
dotnet test tests/Meridian.Rehearsal.Tests/Meridian.Rehearsal.Tests.csproj --filter "Category!=Integration"
```

The scenarios need PostgreSQL. Point them at any disposable database; each run creates its own
schemas and drops them afterwards:

```bash
MERIDIAN_LEDGER_CONNECTION_STRING="Host=127.0.0.1;Port=5432;Username=postgres;Password=<password>;Database=meridian" dotnet test tests/Meridian.Rehearsal.Tests/Meridian.Rehearsal.Tests.csproj --filter "Category=Integration"
```

Or let `buildctl.py` provision an isolated loopback database and run the suite exactly as
`integration-gate` declares it (see [local integration-gate rehearsal](local-integration-gate.md)):

```bash
python3 build/python/cli/buildctl.py integration-env up
python3 build/python/cli/buildctl.py integration-env run --suite rehearsal
```

Without that variable the scenarios start a PostgreSQL container when Docker is available, and are
skipped with a reason when it is not. Set `MERIDIAN_REHEARSAL_OUTPUT` to write bundles somewhere
else; a relative path is resolved against the repository root.

In CI the scenarios run in `Meridian CI / integration-gate` as the `rehearsal-integrations` suite,
and their bundles are uploaded with the integration evidence.

## Read a bundle

| File | Content |
|---|---|
| `summary.md` | Verdict, commit, and a table of roadmap item, criterion, checkpoint and outcome |
| `manifest.json` | Commit, verdict, every step and checkpoint, a SHA-256 for every file, references to evidence the product retained, and the ledger audit-integrity report |
| `scenario.json` | The scenario exactly as it ran |
| `steps/NNN-<step>.request.json`, `.response.json` | The raw exchange for each step |

The verdict is `passed` only when every step and checkpoint passed and the ledger audit chains
verified. The manifest is hash-bound, not signed. `RehearsalEvidenceBundleWriter.VerifyAsync`
re-hashes the files and reports any that changed.

## Write a scenario

A scenario is one JSON file whose name is its `id`. It declares actors with their permissions,
ordered steps and named checkpoints.

- **Step kinds:** `http` (a request to an `/api/` route as an actor), `advance-clock` (move the
  scenario clock forward to an instant), and `service` (a named host operation, only for work that
  has no route; see `ServiceStepHandler` for the closed list).
- **Captures:** `"capture": { "name": "$.path" }` keeps a value from a response. Use it later as
  `{{name}}` in routes, bodies, paths and expected values.
- **Expected refusals:** `"expectStatus": 409` makes a refusal the passing result.
- **Checkpoints:** each lists `covers` (roadmap item and 1-based exit-criterion indexes) and
  assertions using `equals`, `count`, `exists` or `absent`. Expected values are strings and compare
  exactly, so `"1.10"` does not equal `"1.1"`.
- **Paths:** `$`, `.name`, `[n]` and `[?name=='value']`, which selects the first array element whose
  property equals the value. The filter name may be dotted.

Rules the loader and tests enforce: every checkpoint is evaluated by exactly one step, every
`covers` entry names a real roadmap item and criterion, and a clock step never moves backwards.
Assert business dates, amounts, statuses and hashes. Do not assert timestamps: many are wall-clock.

Check expected amounts by hand and record the calculation beside the fixture.
