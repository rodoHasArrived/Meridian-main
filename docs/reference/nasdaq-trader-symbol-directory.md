# Nasdaq Trader Symbol Directory

Meridian reads the two public Nasdaq Trader symbol-directory files to discover exchange-listed
securities, preferred shares in particular, for the Security Master. They are reference data.
They identify listings and their source symbols. They do not carry quotes or trades: those still
come from an equity market-data provider.

| File | Covers |
| --- | --- |
| `nasdaqlisted.txt` | Nasdaq-listed securities. |
| `otherlisted.txt` | NYSE, NYSE American, NYSE Arca, Cboe, IEX and other listings, with ACT, CQS and Nasdaq Integrated symbols. |

Field definitions: [Nasdaq Trader symbol directory definitions](https://www.nasdaqtrader.com/trader.aspx?id=symboldirdefs).
Meridian downloads both files over HTTPS from `https://www.nasdaqtrader.com/dynamic/SymDir/`. No
credentials or FTP client are needed.

## CLI

> **Does not run from the host command line today.** The CLI command graph does not compose the
> Security Master services, so these commands stop with `ConfigurationInvalid`, and `--dry-run` is
> refused. See [Security Master from the command line](cli-reference.md#security-master-from-the-command-line).

```bash
dotnet run --project src/Meridian/Meridian.csproj -- --security-master-ingest --provider nasdaq-trader --dry-run
dotnet run --project src/Meridian/Meridian.csproj -- --security-master-ingest --provider nasdaq-trader --scope preferred
dotnet run --project src/Meridian/Meridian.csproj -- --security-master-ingest --provider nasdaq-trader --scope equity
```

| Option | Effect |
| --- | --- |
| `--scope preferred` (default) | Creates preferred stock, preferred depositary shares and trust preferreds only. |
| `--scope equity` | Also creates common stock and depositary receipts (ADRs). |
| `--dry-run` | Downloads and classifies both files, prints counts and the first rows, and writes nothing. |

Funds, ETFs, ETNs, listed notes, warrants, rights, units, test issues and names the classifier
cannot place are never created. A security that is already mastered is counted as skipped. A
directory file without its `File Creation Time` trailer is refused as possibly truncated.

Under the Institutional governance profile nothing is created. Each new listing becomes a creation draft
that a second person approves, or is refused when the host cannot stage drafts. The run needs a validated
CLI authority, recorded as the proposer. See
[New securities and the governance profile](cli-reference.md#new-securities-and-the-governance-profile).

## What a created security holds

- Asset class `Equity`. Every term written is one the Equity contract declares.
- `EffectiveFrom` is the directory's `File Creation Time`, converted from US Eastern time to UTC.
- A primary `Ticker`. For an NYSE-family preferred series this is Meridian's canonical
  `ROOT-P{Series}` form, for example `ABR-PD`. Nasdaq-listed preferreds keep their five-letter
  symbol, for example `AGNCP`.
- `ProviderSymbol` aliases for each source form, with provider `nasdaq-integrated`, `finra-act` or `cqs`.
- A classification:

| Detected kind | `classification` | `otherClassification` |
| --- | --- | --- |
| Preferred stock (explicit wording) | `Other` | `PreferredStock` |
| Preferred stock (`Pfd`/`Pref` abbreviation only) | `Other` | `PreferredUnconfirmed` |
| Depositary shares over preferred stock | `Other` | `PreferredDepositaryShare` |
| Trust preferred / capital-trust securities | `Other` | `TrustPreferred` |
| Common stock, ordinary shares, common units | `Common` | — |
| Depositary receipt (ADR) | — | — |

The Equity contract only accepts `classification: Preferred` together with `preferredTerms`:
dividend type and liquidation-preference seniority. A directory name cannot supply those, so the
ingest records the detected kind as an `Other` label. Promote a security to `Preferred` with the
preferred-terms amend (`PATCH` on the Security Master preferred-equity terms route) once the
prospectus terms are known.

## Classification rules

`ListedSecurityNameClassifier` is name-based, so treat its result as a proposal for review. The
rule order guards against the common false positives found in the live files:

- The directory ETF flag, and names saying "ETN", "Closed End Fund" or "Business Development
  Company", are funds or notes even when the name mentions preferred.
- "Trust Preferred Securities", "Capital Trust" and "TruPS" mean trust preferred. A REIT called
  "... Realty Trust" with a preferred series does not.
- "Depositary Shares" (also spelled "Depository" in the files) count as preferred only when the
  name mentions preferred stock. Otherwise they are ADRs.
- "Preferred Securities" counts only when the issuer is not a fund.

## Preferred-series symbol conventions

`PreferredSeriesSymbol` (`src/Meridian.Infrastructure/Utilities/PreferredSeriesSymbol.cs`)
converts one series between conventions:

| Convention | Example |
| --- | --- |
| Meridian canonical (also Yahoo Finance) | `BAC-PM` |
| Nasdaq Integrated | `BAC-M` |
| CQS (also Polygon) | `BACpM` |
| FINRA ACT | `BAC$M` |
| Interactive Brokers local symbol | `BAC PRM` |

`TryParseUnambiguous` never infers the bare Nasdaq dash form, because `BRK-B` is a class share in
Tiingo's convention. Parse that form only with an explicit `NasdaqIntegrated` convention.

## Metrics

| Metric | Meaning |
| --- | --- |
| `mdc_reference_import_rows_total{source="nasdaq-trader",outcome}` | Rows imported, staged (creation drafts awaiting approval), skipped (already mastered, or already staged) or failed. |
| `mdc_reference_import_last_success_timestamp_seconds{source="nasdaq-trader"}` | Unix time of the last run with no failed rows. Alert on its age. |

## Freshness for illiquid listings

Set `LiquidityProfile` on a preferred's `SymbolConfig` (usually `Low` or `Minimal`). The
subscription orchestrator passes it to `DataFreshnessSlaMonitor`, which then allows that
profile's quiet period (600 s for `Low`, 3,600 s for `Minimal`) before reporting the symbol stale,
and only during the exchange's regular session. See [data uniformity](data-uniformity.md).

## Not covered

- Quotes and trades for preferred shares need an equity feed (SIP, direct feed or vendor).
- FINRA TRACE reports fixed income. It covers only TRACE-eligible hybrids, such as some trust
  preferreds and $1,000-par preferreds, not typical $25-par listed preferred stock. Meridian has
  no TRACE integration.
- Unchanged-quote suppression with a heartbeat, a once-per-episode stale-quote event, and a
  persisted `SpreadBps` on BBO quotes are not implemented. Every quote is still stored.
