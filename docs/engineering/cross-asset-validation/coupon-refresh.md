# Coupon close and Waves 1–5 refresh

**Partial Level 2 evidence. Release blocked.** Initial main ecd781238d2b1fcf70e6d2157b935e560b1f0cc7. Publication base 39e1327dca1bd4ca14543db49efd0405b5e23a4a. GitHub comparison found four changed files outside the tested surface. Candidate 42c57a834ba7738224ccfa9f2c34842875e50de7 before this evidence commit.

## What a reviewer can verify

In Accounting → Book receipt queue, reopen a retained observation. Choose Unresolved due coupons under Receipt status. Inspect a row. The queue retains the four original amounts and shows signed expected less received and received less posted in that row's currency. A zero floor on Remaining no longer hides a signed excess in this view. Search narrows the visible rows. Existing all-status default remains for non-coupon users. The filter uses exact Coupon, due date through the observation date and ordinal obligation key within the selected run. Absent or incomplete provider coverage keeps even balanced due coupons visible. This is a queue exception filter. A reconciled row can still lack lot evidence.

The selected book and run identify the read. An obligation key identifies one row in that run. A receipt can supply multiple allocations. A posted allocation and the whole journal cash amount can differ. No amount or date establishes a lot join. No new commands, persistence, provider, grant or link routes. A rejected response needs an authoritative reload. Partial content, Content-Range, fixture data, duplicate keys and missing row amounts cannot support review. Check for upstream proxies returning partial datasets. This stricter validation also affects the existing capture response. A rejected response does not establish that capture failed. Reopen the list before retrying.

## Reproduction

From the dashboard with locked dependencies installed, run

```bash
MERIDIAN_COUPON_BENCH=1 npx --no-install vitest run src/screens/coupon-review src/screens/income-receipt-queue-panel.test.tsx src/lib/api/income-receipt-queue.api.test.ts --silent=false --reporter=verbose
```

From this directory run

```bash
python3 refresh_reference.py -v
python3 refresh_reference.py --inventory
```

The inventory joins by register and ID to the unchanged CSV files and coupon-requirements.json. Historical observations, tolerances and receipts stay in their source files. 245 inherited cases plus 14 new, 28 inherited workloads plus three new. No inherited pass carried forward. A9 and A10 have component evidence only. AC-P1 covers the filter only. Independent fraction checks cover X01–X06 examples, the two-scenario choice and corrections, and coupon examples. Buy two wins initially, one after exposure revision, keep under worst-case PV. No production bridge was exercised for X01–X24.

## Local evidence

The scratch environment lacked a full checkout, .NET and PostgreSQL. Source was fetched through GitHub at a fixed revision. Node 24.24, locked npm dependencies offline, isolated Vitest 5.1.2 config with jsdom and repository setup. Actual panel, table, API client and HTTP transport. Mocked fetch, ledger API, generic table transport, route constants and unavailable fixture dependencies. Temporary shims are excluded from the PR. Four new API cases failed against the old client. After the fix 12 API, 15 panel, four coupon and one performance test passed. Seven Python reference tests passed. Strict isolated TypeScript compilation covered the new helper and its tests. No application-wide build or server verification.

AC-P1 synthetic in-memory filter and sort, half due exceptions and half balanced, same due date, descending keys, Linux x86_64 Xeon Platinum 8370C. One first invocation per size in one worker then 20 warm runs. Arithmetic mean of middle pair and nearest-rank p95. Full ordered keys and first and last slices of 25 and 100 checked outside timing. No baseline equivalent for the new filter.

| Inputs | Outputs | First ms | Median ms | p95 ms | Worker process high-water KiB |
|---:|---:|---:|---:|---:|---:|
| 1,000 | 500 | 23.97 | 6.01 | 20.58 | 69,340 |
| 10,000 | 5,000 | 28.40 | 28.09 | 35.20 | 72,796 |

No independent cold process, rendering, database, service paging, allocations, GC, payload, concurrency or throughput signoff. First invocation includes warmup effects. No speedup claim.

## Outstanding gates

- Accounting and bank evidence owners must supply retained lot, historical grant, interval, policy, reviewed allocation, reversal and gross/net basis evidence. No lot-level totals, coverage interval reconstruction or closed-lot proof. Verify server access, cursors, exports, cancellation, restart and zero writes with real stores.
- Apply the existing E–T handoff register in README.md. Run production X01 first and all remaining cross-asset, correction and failure paths. Reference arithmetic cannot certify a production result.
- Run pinned SDK builds, xUnit/FluentAssertions, PostgreSQL, desktop, full dashboard and repository validation including generated artifacts and hooks. Measure AC-P1 end to end, AC-P2, AC-P3 and inherited workloads. Independent defect and human review outstanding. Keep draft.
