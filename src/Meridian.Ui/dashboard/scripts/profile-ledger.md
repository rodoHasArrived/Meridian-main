# Ledger Explorer profiling

Run from the dashboard after installing the locked dependencies and generating contracts.
The default browser is local Chrome. Set CHROME_CHANNEL to another installed Playwright Chromium channel if needed.

```sh
node scripts/profile-ledger.mjs 4 ledger-profile.json
```

Use a multiple of four rounds for balanced order. Each round rotates baseline, memo, lazy and both through fresh browser contexts at each size. Baseline bypasses the new sort, flatten and count memos and computes the number format eagerly. Memo keeps only the memos. Lazy keeps only the XLSX callback. Both exercises the combined implementation. The comparison targets the algorithm in f7382798d4bc4138be2661fee0578d764c53c4e6. Check the source anchors after editing the tab.

The script uses an in-memory production React profiling build. It extracts the actual tab calculations, cell renderers and TableWorkbench JSX and supplies settled data and query parameters. Saved views are empty. The fixture omits the app shell, dashboard styles, router transitions, network and other panels. No profiler or benchmark mode ships in the app.

Each group has a journal header and two postings. Cash matches every group and needle matches one in a hundred. The 100-row initial DOM cap stays active. Review the samples grouped by n, variant, round, query and action. Compare medians per round before combining rounds. Search is labeled by the destination. Unsorted and unrelated are repeated parent renders without and with an active debit sort. Sort alternates debit direction. Period replaces the current journal data.

- All durations are milliseconds. Commit measures the synchronous root update through flushSync. It excludes paint, fixture creation, assertions and settling between updates.
- Ledger and table are nested React Profiler actualDuration values. Do not add them together. Flatten, count, footer and precision time individual calls. An absent field means the call was skipped. A measured zero is below timer resolution.
- ShownExport measures synchronous XLSX model preparation up to the writer. CSV validation and file I/O are outside this timer. Heap values before and after are JS bytes after forced GC at the same broad query, with both source periods resident.
- The run fails on incorrect exact totals, posting order, CSV amounts or population, spreadsheet precision, stale scope values or missing profiler events. The final precision check excludes the outlier then restores it below the visible rows in period B.

Compare like-for-like runs on the same machine. Review XLSX cost and retained heap alongside unrelated renders. Selective searches, sorting and period changes invalidate different work and need separate interpretation. This is an opt-in investigation, with no wall-clock threshold in CI.
