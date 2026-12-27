# Meridian 4.4.0 — Change & QA report

Date: 2026-12-22 · Release: **4.4.0 · stable** · Identity: `release.json`

## What shipped

[`RELEASE_NOTES_4.4.0.md`](RELEASE_NOTES_4.4.0.md) is the narrative. In one line: the package is now the checked source for both native consumers (workstation stylesheet and WPF desktop palette), the semantic-safety rule is applied to the accounting surfaces, and the public API review findings are closed. No token was removed and no component API was broken, so this is a minor release.

## QA — run on this tree (2026-12-22)

Every result below was produced on the 4.4.0 tree in one session, against `_ds_bundle.js` with SHA-256 beginning `b396f0e85e51092f`. Chromium is headless 158 with no assistive technology.

| Check | Command | Result |
|---|---|---|
| Release validator (governance, inventory, families, identity, catalog, scaffold, compile plan) | `python3 scripts/validate_release.py` | 0 failures |
| Generated bundle and manifest match sources | `npm run build:check` | current |
| Export payload and metadata | `npm run release:check` | passed |
| Retained Python suite | `python3 -m unittest discover -s tests -p 'test_*.py'` | all passed |
| Token parity (contract, workstation, WPF desktop) | `python3 scripts/check_token_parity.py` | PASS, 0 findings |
| Unit suite | `tests/unit.html` via `npm run test:library` | 49 / 49 |
| Semantic-safety suite | `tests/semantic-safety.html` | 46 / 46 |
| Books-loop suite | `tests/books-loop.html` | 61 / 61 |
| Action-contract suite | `tests/action-contract.html` | 29 / 29 |
| Conformance gate | `tests/conformance.html` | PASS, 0 to fix |
| Full library (135 cards, 49 template entries, 351 exports) | `npm run test:library` | 3,817 cases passed, 0 failed, 1 blocked (the open accessibility row below) |
| Keyboard / ARIA / responsive matrix | `tests/a11y-run.html` → [`tests/A11Y_RUN_4.4.0.md`](../tests/A11Y_RUN_4.4.0.md) | 40 PASS · 1 OPEN · 0 FAIL |
| Specimen matrix | `npm run test:specimens` | 135 / 135 cards |
| Reference states and accessibility scan (11 conditions, 2 themes, 4 viewports, 200% zoom) | `npm run test:browser` | PASS, 0 runtime errors, 0 remote requests |
| Local-patch and component regressions | `npm run test:patches` | 39 groups passed |
| Agency regressions | `npm run test:agency` | 3 groups passed |
| Component regressions | `npm run test:components` | 6 groups passed |
| Public contract types (351 exports) | `npm run test:types` | 0 errors |
| Source contracts | `npm run test:source` | 51 suites passed |
| Gallery | `npm run test:gallery`, `npm run test:gallery:browser` | passed |

## Found and fixed by this run

- **Specimen mount check.** The first specimen run reported 134 / 135: `guidelines/dark-mode-validation.card.html` "rendered (almost) nothing". The card is correct. It draws each theme in its own same-origin frame, and the `mounted` assertion in `tests/conformance-rules.js` counted only the outer document's text. The assertion now also counts visible text inside a card's own frames, with regression cases for a framed specimen and for an empty frame in `tests/conformance-card-regression.mjs`. Re-run: 135 / 135.

No component defect was found.

## Same as 4.3.0

- The accessibility matrix has the same single open row as 4.3.0 (WorkspaceLayout *Modified* status), with the same observation.
- 28 exports remain at release-candidate maturity (`api/families.json`). They are public and supported; their shape may move in a minor.

## Deferred (declared, not claimed)

1. **Assistive-technology run** — NVDA + Firefox and VoiceOver + Safari journeys in `tests/BROWSER_TEST_PLAN.md`.
2. **Firefox / WebKit** rendering of the responsive matrix.

## Not covered by this report

- The Meridian browser workstation and the WPF desktop application. Their own test suites and CI gates cover them; this report covers the package.
- `api/project-compatibility.json` and `api/dashboard-validation.json` are reviewed evidence snapshots from an earlier review run. They were not regenerated for this release and are out of date against the current workstation source.
- The 13 WPF colours recorded as divergences in `tokens/wpf-token-map.json` are listed, not reconciled.
