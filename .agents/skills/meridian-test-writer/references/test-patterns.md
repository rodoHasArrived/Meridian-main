# Meridian Test Patterns

Choose the narrowest boundary that proves the requested behavior, then read current source,
project references, and neighboring tests. Examples below are synthetic test designs, not claims
that the listed financial workflows are implemented or verified.

## Contents

- Test project map and boundary selection
- Independent financial examples
- Provider admission scenarios and wire evidence
- Async and persistence proof
- Validation receipt

## Test Project Map

| Component | Starting project/location | Verify before adding tests |
| --- | --- | --- |
| Provider parsing and HTTP acquisition | `tests/Meridian.Tests/Infrastructure/Providers/` | Actual DTO/parser and request-capturing handler |
| Contracts and economics value types | `tests/Meridian.Contracts.UnitTests/` | Owning assembly and existing unit coverage |
| Execution/risk | `tests/Meridian.Tests/Execution/` (the files are linked into `tests/Meridian.Execution.Tests/` by `ExecutionTestSources.props`; add a file to that project directly only for the few tests that need its own references) | Order/fill/portfolio boundaries and side effects |
| Backtesting | `tests/Meridian.Backtesting.Tests/` | Deterministic input/replay/metrics seams |
| Direct lending | `tests/Meridian.DirectLending.Tests/` | Principal, interest, posting, and lifecycle ownership |
| Storage | `tests/Meridian.Tests/Storage/` (linked into `tests/Meridian.Storage.Tests/` by `StorageCoreTestSources.props`; that project holds no `.cs` files of its own) | Real backing-store tests versus fakes |
| General application/endpoint scenarios | `tests/Meridian.Tests/` | Existing owning subdirectory and project references |
| Shared UI services | `tests/Meridian.Ui.Tests/` | Real API/read-model mapping and tenant scope |
| WPF | `tests/Meridian.Wpf.Tests/` | Windows runtime versus cross-compilation coverage |
| Browser dashboard | `src/Meridian.Ui/dashboard/` | Existing Vitest, Testing Library, and package commands |
| F# boundaries | Existing F# test projects and consumer tests | Locate the current `.fsproj`; avoid reimplementing F# logic in C# |

Use a unit test for a pure calculation or mapping boundary. Use an integration test when the bug
requires HTTP admission, transactionality, reconstruction, routing, or another boundary. A multi-layer
scenario should exercise its real relevant layers and an operator/financial outcome; layer count by
itself is not a quality metric.

For trade/quote sequences, reuse
`tests/Meridian.Tests/TestHelpers/MarketScenarioBuilder.cs`. Read its current signatures and
validation; do not copy a second helper implementation from documentation. For a bond, loan,
currency, or accounting fixture, explicit small values usually provide a clearer independent oracle.

## Independent Financial Examples

For each case, first establish that the targeted API supports the stated conventions. If it does
not, test its documented unsupported outcome instead of inventing a new production behavior.

| Scenario | Declared synthetic inputs | Independently expected result |
| --- | --- | --- |
| One-period zero-coupon price | Redemption 100; one year; annual effective yield 5%; no fees | `100 / 1.05 = 95.238095...`; justify decimal tolerance |
| Interest receipt already accrued | Receipt 1,200; accrued interest receivable 200; principal 1,000; one currency | Dr cash 1,200 / Cr accrued interest receivable 200 / Cr principal 1,000; no new interest income |
| Fee deducted from principal advance | Stated advance and fee recognition policy | State gross/net cash, principal, fee and account treatment first; do not guess the policy from the SUT |
| Currency totals without FX evidence | USD cash 100; EUR cash 50; no conversion rate | Preserve USD 100 and EUR 50 subtotals; no single-currency total of 150 |
| Missing valuation | Two positions; only one has a current admissible price | Incomplete coverage remains visible; absent price is not observed zero |
| Idempotent replay | Same retained event delivered twice with the same identity | One economic effect; stable journal/event lineage; no double income or cash |
| Historical revision | Revision A effective before boundary; B effective at boundary | Query immediately before boundary returns A; at/after boundary returns B under declared inclusion rules |
| Period-lock rejection | Posting date in a locked period, otherwise valid journal | Documented rejection; zero new posted entries and no partial balance updates |

Keep expected values independent of production helpers. Verify both amount and economic attribution:
account, currency, date, identity, revision, basis, source timestamp, and completeness as applicable.
Use separate fixtures for a genuine numeric zero and an unavailable value. For floating-point
algorithms, state absolute/relative tolerance and scale; for money, retain decimal units/rounding.

## Provider Admission Scenarios

Use current fixtures in `tests/Meridian.Tests/Infrastructure/Providers/Fixtures/` where available.
Read the actual adapter DTOs and official docs for the selected endpoint/feed/version; a saved
fixture proves only its recorded shape and declared provenance. These pages are discovery starting
points, not permanently verified wire contracts:

| Provider | Official documentation starting point |
| --- | --- |
| Alpaca | https://docs.alpaca.markets/reference/stockbars |
| Polygon | https://polygon.io/docs |
| Finnhub | https://finnhub.io/docs/api/stock-candles |
| Alpha Vantage | https://www.alphavantage.co/documentation/ |
| Tiingo | https://www.tiingo.com/documentation/end-of-day |
| Twelve Data | https://twelvedata.com/docs |
| Nasdaq Data Link | https://docs.data.nasdaq.com/docs/time-series |
| FRED | https://fred.stlouisfed.org/docs/api/fred/series_observations.html |

Construct synthetic payloads with authentic envelope, identity, numeric/string/null types,
timestamp units, nesting, and continuation markers. For malformed inputs, change one property of
a valid fixture so the rejection has an unambiguous cause. Test through the real parser, not a mock
that returns an already normalized bar.

| Case | Assertion |
| --- | --- |
| Page one succeeds, page two fails | Explicit incomplete/unavailable outcome; no complete success |
| Missing collection versus explicit empty collection | Malformed and exhausted-empty remain distinct under the vendor contract |
| Repeated cursor or page cap | Bounded acquisition, safe diagnostics, no infinite request loop |
| Untrusted continuation URL | No outbound credential-bearing request to the rejected destination |
| Wrong symbol, expiration, native option identity, or multiplier | Mismatch rejected or supported original terms preserved; no silent substitution |
| Missing quote versus observed zero | Separate availability and value semantics through the consumer |
| Source time differs from receipt time | Correct source time retained; delay/freshness not rewritten by receipt |
| Raw and adjusted price sets differ | Explicit requested basis; no cross-basis OHLC mixing |
| Caller cancellation between pages | Cancellation propagates and request count stops |
| Provider timeout | Distinct from caller cancellation and successful empty acquisition |

Use `NSubstitute` for interfaces and a stub `HttpMessageHandler` for HTTP. Verify the helper's
actual location/signature; provider tests also own local handlers. For example, inspect the handlers
in `AlpacaHistoricalDataProviderTests.cs` and `PolygonOptionsChainProviderTests.cs` in the provider
test directory. Assert captured requests and safe diagnostic content as well as returned values.

## Async And Persistence Proof

Use fixed clocks, deterministic completion signals, isolated temporary directories, and explicit
cleanup. A cancellation timeout works only when the operation observes the token; use a bounded
wait and ensure the test releases controlled background work in `finally`.

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
await using var sut = CreateSut();
await sut.FlushAsync(cts.Token).WaitAsync(cts.Token);
```

This is a conceptual async pattern; use the actual component's supported operations. Synchronous
calculation tests may return `void`. Use `async Task` for async tests, never `async void`.

For PostgreSQL-backed changes, use the existing gated test attributes and isolated integration
runner. Verify restart/replay and transaction rollback through the real store when those are the
claimed behaviors. A mock store or skipped database test cannot establish persistence correctness.
For rejected financial operations, assert no partial mutation; for accepted replay, assert stable
counts, journal balance and identity, not merely "no exception".

## Validation Receipt

Report revision/configuration, exact command/filter, built versus reused output, executed pass/fail
counts, skipped counts and reasons, and blocked or not-run scopes. Distinguish Linux source checks,
Windows WPF runtime tests, in-memory tests, PostgreSQL tests, synthetic fixtures, and authorized live
provider runs. Do not promote one category into proof of another.
