# Screenshot Artifacts

**Status:** supporting-generated
**Owner:** core-team
**Reviewed:** 2026-11-21

This folder stores maintained screenshot references used by documentation and
workflow evidence.

The historical capture manifest covers **211 PNGs**: 86 browser captures, 98 native WPF catalog
screens, and 27 native desktop manual frames. [Capture provenance](capture-manifest.json) records
the retained file hashes, source commits, browser paths, native page observations, actual capture
intervals, and Windows Actions artifact identities. The images use synthetic fixtures. The browser set includes three 1024px variants of existing routes.

The browser files were refreshed in [PR #4100](https://github.com/rodoHasArrived/Meridian-main/pull/4100)
from [Web Screenshot Capture run 48343063154](https://github.com/rodoHasArrived/Meridian-main/actions/runs/48343063154)
on 2026-12-09 (workflow source `2444bc6a1b95`). The PR updated a subset of PNGs. Use the run and
the PR diff for those files. The committed provenance manifest records the earlier browser
catalog and remains a historical evidence snapshot.

That earlier browser catalog was captured locally on 2026-11-21 from `50bef8a8f01e`. [Its original raw capture manifest](provenance/web-2026-11-21-manifest.json) records successful route observations and the capture interval; [a separate same-environment runtime observation](provenance/web-2026-11-21-runtime.json) records installed Playwright and Chromium versions. The current native catalog is byte-bound to its Windows Actions artifact and logged request/save intervals, but its raw observed-page/frame records were not retained. Manual frames retain their original raw workflow observations. These gaps are explicit in the provenance manifest; retained PNGs alone do not establish route/state acceptance.

Generated local screenshot runs should stay under ignored artifact locations
unless a reviewer explicitly chooses a new screenshot as durable documentation
evidence.

For scripted capture workflows, see
[docs/development/desktop-workflow-automation.md](../development/desktop-workflow-automation.md)
and `npm run screenshots` from `src/Meridian.Ui/dashboard`.

Captured screenshot sets are validated by
`scripts/dev/validate-screenshot-captures.py` before workflow upload or commit. The validator
checks expected files, capture freshness, manifest route/page identity, PNG dimensions, sampled
color diversity, and luminance entropy so blank, stale, low-entropy, or wrong-route captures do not
become durable documentation evidence.

Manifest coverage is part of the semantic-state evidence gate: every expected browser route or WPF
workflow step must appear in the capture manifest before the retained PNG can count as evidence for
design-system state review. Browser captures also record the actual Playwright URL path after
navigation and fail validation when it differs from the expected route path. A stray PNG with no
matching route/page manifest entry fails validation instead of being accepted as a fresh-looking but
unproven capture. Manifest capture paths must also resolve to the requested output PNG, so an older
or different run cannot satisfy the evidence gate by reusing the expected filename.

Native readiness also requires the selected visible frame's content-derived page tag to match
the canonical shell tag. A compatibility fallback created after a page-construction failure does
not satisfy that check. Native capture times in the provenance manifest are the original
workflow-step intervals; an exact screenshot instant is not separately recorded.

Native evidence covers registered page identity and the captured viewport. Original frames retain
current offline, unselected, loading, and unavailable states. The default Windows viewport clips
some lower content and includes bottom capture bands; the provenance manifest records the
reviewed limitations.

The maintained browser catalog in `scripts/dev/web-screenshot-routes.json` is expected to cover the
active workstation page surface: every non-legacy path in `WORKSTATION_ROUTE_CATALOG`, the
workstation root route, and every explicit non-redirect `<Route>` in the dashboard app shell. The
web capture script checks that coverage before launching Playwright. Update the route definition and
fixture-backed wait evidence together when adding a new browser page.

## Browser screenshot workflow

Run **Web Screenshot Capture** from GitHub Actions to refresh the full browser catalog.
Dispatch captures the default branch; pull requests that change the dashboard or capture harness
render the proposed head commit without publishing. Set `create_pr` to `false` for an artifact-only
manual run. Its default is `true`, which opens a refresh PR on a per-run
`automation/web-screenshot-capture-<run>-<attempt>` branch only after capture and image validation
both pass, then closes older open refresh PRs. Repository rules forbid force-pushes, so a run never
reuses an existing branch. A failure to open the refresh PR fails the job.

Both web and desktop refreshes publish only from the default branch. They run
`python build/python/cli/buildctl.py regen --fix` before proposing the validated catalog and
reviewed generated changes together. Configure the repository secret `SCREENSHOT_PR_TOKEN` with
a token scoped to this repository that can trigger PR workflows, such as a fine-grained personal
access token with **Contents** and **Pull requests** read/write permissions. Publication fails
without that secret because the default Actions token cannot trigger the required CI runs.
Artifact-only captures and PR validation do not need this secret. Dispatching from any branch
other than the default branch produces artifacts only.

Each job retains one 14-day archive containing `captures/*.png`, `manifest.json`, and `summary.md`.
The Actions job summary reports capture, validation, and refresh-PR outcomes, the checked-out commit,
per-route attempts, and failures. Artifact names include the run attempt so reruns are distinguishable.
Captures go into ignored `artifacts/web-screenshots/captures`; setup failures cannot upload the
committed catalog as newly rendered evidence. Only a fully validated run copies images into the
requested catalog directory under `docs/screenshots/web` for the refresh PR.

The current browser plan has **125 captures**. It includes 27 additional views across all seven
workspaces. Use `node scripts/dev/capture-web-screenshots.mjs --list` for the full catalog or
`--captures W01A1,W03G5,W05D1` for the order ticket, close checklist and strategy transition map.

| Workspace | Additional views |
| --- | --- |
| Trading | Order ticket, execution journey and evidence matching |
| Portfolio | Position source comparison, ownership table, corporate actions, trading parameters and cash-flow scenarios |
| Accounting | Account oversight, tolerance calibration, statement imports, close blockers, checklist and approvals |
| Reporting | Period production and the retained run’s preview, validation, evidence, approval and output tabs |
| Strategy | Transition map and payoff analysis, authoring tools and engine coverage |
| Data | SQL query library and task directory |
| Settings | Saved layouts and heartbeat details |

Prefer a direct link when the UI stores the selected state in the URL. For a collapsed panel, give
the default and expanded captures distinct `variant` values. Set `openPanel` to the visible label
of a unique closed summary or collapsed button. The first `waitForSelectors` entry must identify
the expanded state and anchors the screenshot inside the scrolling workspace. Include text visible
only in the expanded content. Scenario previews use the default state unless explicitly selected.

Both jobs capture with two workers sharing one Chromium process and dev server. Each attempt still
uses a fresh browser context and fixture resolver. Manifest checkpoints are serialized and retain
completed routes in catalog order, with failed and unattempted counts. Local runs default to one worker; pass
`--workers 2` to match CI, or benchmark up to eight workers against the available CPU and memory.
Readiness requires the configured content and selectors, absent transitional text, completed API
requests, loaded fonts and images, and a stable rendered layout rather than waiting for all network
activity to become idle. Populated captures must name loaded fixture content: the ledger and trial
balance contracts wait for posted journal rows and account detail, since headings can render before
chained data requests begin. Data captures also wait for secondary remediation, quality-watch and
maintenance reads to settle. Unsupported reads in the current fixtures retain their explicit
unavailable state rather than being captured as an in-progress load.

Dependency installation remains lockfile-pinned with optional native packages and vulnerability
auditing. npm prefers cached downloads and emits install timing data. The browser cache uses the
runner OS, architecture and installed Playwright version; the headless shell is saved immediately
after a successful browser install so a later capture failure does not discard the cache. System
libraries are installed separately, and the browser install is checked even when the cache hits.

The capture script also reads each route's rendered main content and fails the route when it shows
any of these (`findCaptureContentIssues`):

| Rule | Fails on |
| --- | --- |
| `opaque-identifier` | a GUID-shaped identifier |
| `singular-count-plural-noun` | a count of one before a phrase-ending plural noun ("1 rows") |
| `api-path` | a request path such as `/api/ledger/...` |
| `article-before-vowel` | "a" before a vowel sound ("a Operator session"); "a user" and "a one-time" pass |
| `internal-term` | "lane", "payload", "mutation" or "caller-visible" |
| `slug-identifier` | a slug-shaped record identifier (`run-dev-1`, `default-fund`, `entity-fund-alpha`); ordinary compounds such as "as-of" and "read-only" pass |
| `latency-not-duration` | a `Latency` label followed by a clock time or "Never" |
| `unavailable-placeholder` | "Basis unavailable" or "Saved views unavailable" |
| `disabled-primary-without-reason` | a visible disabled primary button with no `title` or description saying why |
| `status-contradiction` | a status bar that says "up to date" while the page's posture strip says its freshness needs review or is blocked |

After all routes are captured, the script also compares totals on each page (`checkHoldingsTotals`):
where a holdings table shows every loaded row, the sum of its row exposures must equal both the
table's own total line and the page's "Total exposure" headline figure. A disagreement fails the
run and is recorded under `holdingsTotals` in the manifest. A table narrowed by a filter is skipped.

The first seven read the rendered text; the last two read the DOM. Collapsed technical details,
`title` attributes and form-field values are not rendered text, so identifiers and request paths
kept there pass. A route that cannot comply yet lists the rule with a `reason` under
`allowedContentIssues` in `scripts/dev/web-screenshot-routes.json`; an entry without a reason
excuses nothing, and the manifest records each excused excerpt. Pass `--text-dir <dir>` to write
each route's rendered main text as `<capture>.txt` when reviewing copy across the catalog.

Give each capture a unique filename stem without path separators. The harness rejects
case-insensitive collisions before launching the browser. HTTP error pages trigger an immediate
retry within the configured attempt limit. Browser errors during the screenshot also reject the frame.

The capture script checkpoints its manifest after each completed route. Failed attempts remove
rejected PNGs, and cleanup failures retain diagnostics and the original render error. An interrupted
run may therefore retain a `running` manifest with completed routes and unattempted counts; it does
not represent a validated catalog. Supplying `--manifest` to the validator requires that file to exist
and, for browser captures, report `status: passed`.

For a local full-catalog run using the same artifact layout:

```bash
npm ci --prefix src/Meridian.Ui/dashboard --include=optional --prefer-offline --no-fund --timing
npx --prefix src/Meridian.Ui/dashboard playwright install chromium --only-shell
node scripts/dev/capture-web-screenshots.mjs --output-dir artifacts/web-screenshots/captures --workers 2
python scripts/dev/validate-screenshot-captures.py --surface web --output-dir artifacts/web-screenshots/captures --manifest artifacts/web-screenshots/manifest.json --require-fresh
python scripts/dev/summarize-web-screenshots.py
```

Use `--capture W01` (or a capture name) for focused local capture. Full-catalog validation still
expects every configured image; a selected-route run is diagnostic evidence only. Local summaries
show workflow-step outcomes as “not reported” unless their outcome environment variables are set.

## Semantic-state review

Ready/review/blocked/current/muted mapping is reviewed across browser badges, Evidence Workbench
view models, WPF badge tone resources, and screenshot quality gates. Ready uses success, review
uses warning, and blocked uses danger. Current and muted evidence keep their informational
meaning rather than implying approval. The shared browser tone mappings and WPF theme resources
remain the implementation references; retained screenshots must show the corresponding operator
state as well as pass the capture validator above.

`src/Meridian.Ui/dashboard/src/design-system-contract.test.ts` checks this cross-surface contract.
This guard preserves evidence and operator-state consistency; it does not establish broader
Evidence Vault product acceptance.

## Desktop WPF screenshot index

The maintained desktop WPF coverage index lives at
[`docs/screenshots/desktop/README.md`](desktop/README.md). It maps retained registered WPF page
tags to committed screenshot paths, fixture/data mode, refresh dates, and TBI coverage gaps.
The generated WPF development tracker consumes that index at
`docs/status/wpf-screen-development-tracker.md`, a gitignored local output of
`npm run generate-wpf-screen-tracker`.
