# Phase 0 workstation validation

Use Node and npm at the versions pinned by the dashboard. From the repository root, install
the dashboard dependencies, build the workstation and run the four Playwright suites.

```sh
npm --prefix src/Meridian.Ui/dashboard ci
npm --prefix src/Meridian.Ui/dashboard run build
npm --prefix src/Meridian.Ui/dashboard exec -- playwright install chromium
node scripts/dev/phase0/run.mjs --viewport 1366x768 --zoom 100
```

The runner uses the built files in `src/Meridian.Ui/wwwroot/workstation`. Use `--bundle` for
a separate Vite output directory. Each suite has a fresh temporary browser profile.
Playwright intercepts browser traffic before navigation. Only local bundle files, declared
scenario reads and explicit simulated commands can succeed. Unknown calls fail the suite.
No workstation host, account credentials or provider connection are needed.

| Select with `--suite` | Scenarios and required evidence |
| --- | --- |
| financial | 01 exact exposure, 02 incomplete marks and stable totals under filtering, 03 separate currencies, 04 retained Strategy history without generated analytics |
| scope | 05 delayed account switch, 06 retained Orders context, 07 failed quality read and retry, 16 correlated Control Tower evidence |
| trading | 08 Stop Limit wire request, 09 position reversal invalidates review, 10 keyboard access to every surviving order |
| operations | 11 unavailable advisory evidence, 12 changed report period, 13 provider diagnostics, 14 pending remediation, 15 remaining gap after completion |

## Browser matrix

The [Windows browser workflow](../../../.github/workflows/phase0-browser.yml) runs on
pull requests changing the Phase 0 browser scripts or workflow and supports manual runs.
Each browser publishes its own evidence for 14 days, including failed runs. Review each
browser's reports against the tested commit before release.

On Windows run each installed browser with a separate output directory. For PowerShell use

```powershell
foreach ($channel in 'chrome', 'msedge') {
  foreach ($viewport in '1920x1080', '1366x768', '1280x720') {
    foreach ($zoom in 100, 125, 150, 200) {
      node scripts/dev/phase0/run.mjs --channel $channel --viewport $viewport --zoom $zoom --output "artifacts/phase0-browser/$channel"
      if ($LASTEXITCODE -ne 0) { throw "Failed $channel $viewport $zoom" }
    }
  }
}
```

Without a channel the runner uses Chromium, optionally at `PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH`.
It checks viewport dimensions and pixel ratio after applying native page zoom. Chromium
results on Linux cover only that platform. Keep Windows results separate.

Each viewport and suite produces a `report.json` with the index SHA-256, browser version,
measured viewport, synthetic requests, checks and failures. Review the PNG and accessibility
tree for each state alongside the scoped axe reports. Verify keyboard focus, spoken status
changes, visible negative signs, currency codes, partial coverage and recovery instructions.
Investigate incomplete axe checks manually. Use a fresh output directory per build.
Browser checks complement the dashboard suite and .NET tests. Run both maintained CI lanes
and obtain execution owner review before live activation.
