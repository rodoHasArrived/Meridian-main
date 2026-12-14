# Desktop Workflow Automation

This guide covers the scripted desktop workflows that launch `Meridian.Desktop`, walk repeatable WPF workflow flows, capture screenshots, and generate manual-ready markdown. WPF is an active co-equal operator UI lane; its current focus is web-UI parity (`W8-WPF-PARITY-001`).

## What the Automation Covers

- `scripts/dev/run-desktop-workflow.ps1` launches the WPF shell, drives a named workflow, captures screenshots, and writes a JSON manifest.
- `scripts/dev/summarize-desktop-workflow-bundle.ps1` reads bundle diagnostics and emits `bundle-summary.md` with failure-first triage hints.
- `scripts/dev/generate-desktop-user-manual.ps1` runs one or more manual workflows and produces a markdown user manual plus screenshot assets.
- `scripts/dev/capture-desktop-screenshots.ps1` now routes through the shared workflow runner so the screenshot catalog and debugging workflows use the same automation path. The wrapper writes screenshots to the requested catalog directory and uses a fresh `artifacts/desktop-workflows/capture-<timestamp>-<pid>/` artifact root by default, which prevents stale checkpoint hashes from blocking captures after desktop program or profile updates.
- `scripts/dev/validate-screenshot-captures.py` validates captured PNGs against the web route or
  desktop workflow definitions, checks capture freshness, rejects wrong-route or wrong-page-tag
  manifest entries, and fails blank or low-entropy screenshots before they can be uploaded or
  committed.
- `scripts/dev/desktop-workflows.json` is the catalog of named workflows and per-step notes.
- `scripts/dev/desktop_screen_blueprint_checklist.py` validates the machine-readable desktop screen blueprint checklist and verifies any workflow steps linked through `blueprintChecklistIds`.

The workflows default to fixture mode so they stay deterministic and do not require a live backend to reproduce UI states. In the desktop shell this is presented as neutral demo data, not as an operational warning.

Fixture startup temporarily seeds `%LOCALAPPDATA%/Meridian/appsettings.json` from
`scripts/dev/desktop-workflow-fixture-config.json`: the supported `Synthetic` provider, empty symbol
lists, and disabled backfill keep captures offline. Each run uses its own fixture data directory.
Existing desktop configuration and its last-known-good copy are backed up outside uploaded
bundles and restored when the runner closes the app, alongside the operating-context state.
Successful restoration removes the private configuration backups. Fixture workflows require a
newly owned process and reject `-KeepAppOpen`, `-ReuseExistingApp`, or an already running desktop
before changing files. To retain or reuse an app, select a profile that permits `-NoFixture`.
The ordinary desktop first-run defaults and configuration validation are unchanged.

## Quick Commands

```powershell
# Validate the desktop screen blueprint checklist
python ./scripts/dev/desktop_screen_blueprint_checklist.py --summary

# Walk the default debugging flow
pwsh -File scripts/dev/run-desktop-workflow.ps1 -Workflow debug-startup

# Generate the user manual into artifacts/
pwsh -File scripts/dev/generate-desktop-user-manual.ps1

# Refresh the committed screenshot catalog
pwsh -File scripts/dev/capture-desktop-screenshots.ps1

# Validate captured desktop screenshots before retaining them
python ./scripts/dev/validate-screenshot-captures.py --surface desktop --output-dir docs/screenshots/desktop --require-fresh

# Validate captured web screenshots before retaining them
python ./scripts/dev/validate-screenshot-captures.py --surface web --output-dir docs/screenshots/web --require-fresh
```

## Supported command surface (authoritative)

Desktop workflow automation is **PowerShell-script first**.

- Supported: `pwsh -File scripts/dev/*.ps1` (or `pwsh ./scripts/dev/*.ps1`)
- Not supported as canonical workflow entry points: `make desktop-workflow`, `make desktop-manual`, `make desktop-screenshots`

For migration context and replacement mappings, see:

- [Desktop command-surface migration note](./desktop-command-surface-migration.md)

## Available Workflows

| Workflow | Purpose | Output |
| --- | --- | --- |
| `debug-startup` | Fast startup and diagnostics sweep for debugging | `artifacts/desktop-workflows/<timestamp>-debug-startup/` |
| `screenshot-catalog` | Refresh the existing WPF screenshot set used by docs | `docs/screenshots/desktop/` when run through `capture-desktop-screenshots.ps1`; run logs/checkpoints land under a fresh `artifacts/desktop-workflows/capture-.../` root |
| `manual-overview` | Shell and workspace overview for operators | Included in the generated user manual |
| `manual-data` | Providers, symbols, storage, and backfill workflow | Included in the generated user manual |
| `manual-strategy-and-trading` | Strategy, backtesting, Quant Script, and trading flow | Included in the generated user manual |
| `manual-accounting` | Accounting, ledger, notifications, and reference data flow | Included in the generated user manual |

The `Desktop Screenshot Capture` GitHub workflow runs the `screenshot-catalog` workflow for catalog
captures. The Windows job validates the images in `artifacts/desktop-screenshot-capture/captures/`
and uploads the archive. A Linux job checks out the captured commit, validates the archived
catalog again, replaces the PNGs under `docs/screenshots/desktop/` and opens a refresh pull request
(dispatch input `create_pr`, default on; it also runs every Monday). The web workflow follows the same
pattern. Both regenerate reviewed files before publication and require the
[`SCREENSHOT_PR_TOKEN` secret](../screenshots/README.md#browser-screenshot-workflow) to trigger PR checks.
For artifacts alone, dispatch with `create_pr: false`. Each hosted run also
prepares a `desktop-screenshots-complete-<run-number>` artifact under
`artifacts/desktop-screenshot-capture/all-screenshots/` that mirrors every captured PNG from both
the validated catalog captures and the timestamped `artifacts/desktop-workflows/` run bundles, plus a
`screenshot-artifact-manifest.json` index of those files. The web capture set is planned from
`scripts/dev/web-screenshot-routes.json`, so screenshot additions should be made in the definition
files rather than by editing the workflow matrix directly. The web capture script and workflow tests
compare that route definition with the dashboard workstation route catalog and explicit app-shell
routes, excluding only compatibility redirects, so new browser pages should add fixture-backed
capture entries before the workflow is considered complete. Strategy Designer is part of that web
evidence lane through `/workstation/strategy/designer`; keep its screenshot route paired with
`scripts/dev/web-screenshot-fixtures.json` and the dashboard no-host fixtures for the designer
template, field-catalog, and draft GET endpoints.

The `screenshot-catalog` profile also writes its run bundles under `artifacts/desktop-workflows/`
when invoked directly or through `Desktop Workflow Runner`, so the generic runner's artifact
includes manifests, logs, and original captures. Catalog publication remains
`docs/screenshots/desktop/`; the dedicated capture wrapper still explicitly chooses its screenshot
directory and fresh artifact root.

## Runner Behavior

`run-desktop-workflow.ps1` uses two navigation mechanisms:

1. It starts the primary `Meridian.Desktop` process in fixture mode.
2. It drives page transitions by launching short-lived secondary processes with `--page=<PageTag>`, which the single-instance shell forwards to the already-running window.

That keeps navigation aligned with Meridian's own startup and deep-link handling instead of relying on brittle screen coordinates.

Restore and build now share the same configuration, WPF build flags, and isolation key before the runner uses `build --no-restore`. The restore step lets each project restore its declared target framework so shared `net10.0` and Windows-targeted libraries get matching assets, while the build step pins the desktop shell to `net10.0-windows10.0.19041.0`. When `-SkipBuild` is supplied, the runner uses the standard project output path so CI jobs can download prebuilt WPF binaries into `src/Meridian.Wpf/bin/...` and launch them without creating a new isolated output key.

Before any screenshot is saved, the runner now:

1. brings Meridian back to the foreground,
2. enters the operating-context selector when fixture startup lands on that first-run surface and fails immediately if that selection cannot be confirmed,
3. re-queries the live shell window,
4. checks `ShellAutomationState` / `PageTitleText` markers, whose automation names expose the current page tag and page title,
5. requests an in-process WPF render with `--screenshot=<path>` and validates the resulting PNG,
6. falls back to native window capture only when the in-process render is unavailable,
7. fails the step if the requested page was not actually confirmed or the saved screenshot is blank.

The runner resolves the Meridian window from the owned `Meridian.Desktop` process handle first and
only falls back to narrow title-based UI Automation lookup. Avoid broad root-window scans in this
script; they can time out on headless CI runners while heavy pages are loading. Descendant lookups
for shell readiness markers are timeout-tolerant and return "not ready yet" so the existing polling
loop can continue through transient WPF navigation delays. Workflow definitions should use the
canonical shell tags currently emitted by WPF automation: `StrategyShell`, `DataShell`, and
`AccountingShell`. The runner still accepts compatibility workspace tags such as `ResearchShell`,
`DataOperationsShell`, and `GovernanceShell` for older local workflow files.

Each run writes:

- `manifest.json` with operating-context confirmation, step timing, capture paths, and step notes
- `logs/stdout.log` and `logs/stderr.log` for startup diagnostics
- per-step screenshots

The GitHub desktop and web screenshot capture workflows run
`validate-screenshot-captures.py` after capture. A retained screenshot set must now satisfy all of
these checks:

- every configured capture exists and no unexpected PNG appears in the output root
- web manifest routes match `scripts/dev/web-screenshot-routes.json`, including the actual
  Playwright browser path recorded after navigation
- desktop manifest page tags match `scripts/dev/desktop-workflows.json`
- capture files are fresh for the current run when `--require-fresh` is used
- PNG dimensions, byte size, sampled color count, and luminance entropy clear the blank and
  low-entropy thresholds

In addition, every run now produces a fixed debug bundle under:

`artifacts/desktop-workflows/<run-id>/bundle/`

Bundle contents:

- `workflow-log.txt`: full PowerShell transcript from the workflow runner (high-level runner events and exceptions).
- `stage-status.json`: ordered stage lifecycle entries (`running`, `ok`, `failed`, `skipped`) including timestamps and messages.
- `environment.json`: host/runtime snapshot (host name, user, OS, PowerShell version, fixture/reuse/build flags, run paths).
- `last-successful-step.json`: most recent successful workflow step details, or a sentinel message when no step succeeded.
- `screenshots/`: normalized copy of captured step frames plus `*-failed-attempt.png` frames when a step throws.
- `bundle-summary.md`: generated summary with top failure cause, first failing stage, and a suggested rerun command.

The bundle is generated for successful runs and for failures that occur after the workflow runner enters its main execution path, so contributors can usually use one troubleshooting schema across local debugging and CI automation. Very early startup failures, such as preflight blocks or assembly-load errors, may not include the full bundle contents.

Before each workflow run, `SharedBuild.ps1` applies retention to timestamped run directories
(`yyyyMMdd-HHmmss-*`) under the configured screenshot output root. The default policy prunes runs
older than 14 days or beyond the latest 10 runs so same-day screenshot/debug loops cannot grow
without bound. Non-run folders such as `checkpoints/` are not retention candidates. Tune the policy
with `screenshots.retention.maxAgeDays` and `screenshots.retention.retainLatest` in
`scripts/dev/workflow-profiles/*.json`; set both values to `0` to disable workflow artifact
retention for a one-off run.

## Manual Generation

The manual generator runs every workflow marked `includeInManual: true` in `scripts/dev/desktop-workflows.json`, then writes:

- `artifacts/desktop-manuals/desktop-user-manual.md`
- `artifacts/desktop-manuals/screenshots/<workflow>/`

You can override those destinations when you want to publish the output into a docs folder:

```powershell
pwsh -File scripts/dev/generate-desktop-user-manual.ps1 `
  -OutputPath docs/generated/desktop-user-manual.md `
  -ScreenshotRoot docs/screenshots/desktop/manuals
```

## Live-Service Debugging

Fixture mode is the default because it is safer for screenshots and manual generation. When you need a live local host for debugging, launch it with the existing desktop runner first:

```powershell
pwsh -File scripts/dev/run-desktop.ps1
```

Then use `run-desktop-workflow.ps1 -NoFixture -ReuseExistingApp` if you want to drive the already-open shell without rebuilding or relaunching it.

For a specialized operator-facing smoke pass that validates Robinhood setup and the options workflow end to end, use `scripts/dev/robinhood-options-smoke.ps1`.

- The harness builds `src/Meridian.Wpf/Meridian.Wpf.csproj` by default unless `-SkipBuild` is supplied.
- It uses the bundled seed at `scripts/dev/fixtures/robinhood-options-smoke.seed.json` instead of relying on whatever happens to be in `%LocalAppData%\Meridian`.
- It starts the primary desktop shell without `--page` arguments, waits for the operating context to restore, and only then uses forwarded `--page=<PageTag>` launches as a retry path.
- Run artifacts now land under `artifacts/desktop-workflows/robinhood-options-smoke/`, including seeded session JSON, post-run workspace snapshots, screenshots, and UI automation dumps for failures.

## Adding a New Workflow

Add a new entry to `scripts/dev/desktop-workflows.json`:

```json
{
  "name": "manual-example",
  "title": "Example Workflow",
  "description": "What the workflow proves or teaches.",
  "purpose": "manual",
  "includeInManual": true,
  "steps": [
    {
      "title": "Strategy Workspace",
      "pageTag": "StrategyShell",
      "captureName": "01-strategy-workspace",
      "notes": "Explain why this workspace matters."
    }
  ]
}
```

Once a new manual workflow is marked `includeInManual: true`, the screenshot refresh workflow picks
it up dynamically. Use `purpose: "manual"` for operator manual flows and leave debug-only workflows
without `includeInManual` so they do not expand scheduled screenshot capture time.

Supported step fields:

- `title`: human-readable step name used in logs and manuals
- `pageTag`: WPF navigation tag forwarded as `--page=<PageTag>`; normal top-level workflow landings should use canonical shell tags such as `StrategyShell`, `TradingShell`, `DataShell`, or `AccountingShell`; compatibility aliases remain accepted for existing workflows
- `blueprintChecklistIds`: optional stable IDs from `docs/engineering/plans/desktop-workstation-screen-blueprint.checklist.json`; use this when a capture step proves a desktop workstation blueprint screen or support lane
- `launchArgs`: optional raw argument array for non-page actions
- `keys`: optional `System.Windows.Forms.SendKeys` sequence after navigation
- `capture`: set to `false` when a step should act without saving a screenshot
- `captureName`: base file name for the screenshot
- `waitMs`: settle delay after the step runs
- `notes`: debugging context and manual copy for the step

## Notes

- The runner will refuse to hijack an already-running `Meridian.Desktop` session unless `-ReuseExistingApp` is supplied.
- The scripts assume Windows and the full WPF build target.
- Manual screenshots are copied out of the per-run artifacts so each generated manual is self-contained.

## Screenshot diff classes and approval flow

`refresh-screenshots.yml` now classifies changed screenshots into:

- `blocking-regression` (major layout/structure loss, missing route/component evidence, missing current image, deleted baseline image, or threshold breach),
- `review-needed` (moderate visual delta that needs a human decision),
- `non-blocking-noise` (small anti-aliasing/theme variance, or a brand-new screenshot file with
  no prior baseline).

Thresholds, pixel tolerance, and per-image mask rectangles are versioned in:

- `scripts/dev/screenshot-diff-config.json`

The workflow publishes a `screenshot-diff-report` artifact with per-image category labels plus baseline/current/diff thumbnails.

Default CI behavior gates only on `blocking-regression`. `review-needed` does not fail the job by default, but auto-commit is withheld unless an explicit workflow-dispatch approval is supplied:

- `approve_review_needed=true`
- `review_approval_note=<required audit rationale>`

Approval actor/reason are recorded in the generated diff summary so baseline updates remain intentional and auditable.
