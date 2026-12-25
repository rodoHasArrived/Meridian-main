# EDGAR Reference Data

Meridian treats SEC EDGAR as a reference-data source for filers and issuer facts. EDGAR filer data is stored for every processed CIK, while Security Master writes are limited to ticker-backed instruments.

Official SEC references:

- [SEC EDGAR APIs](https://www.sec.gov/search-filings/edgar-application-programming-interfaces)
- [Accessing EDGAR Data](https://www.sec.gov/search-filings/edgar-search-assistance/accessing-edgar-data)

## CLI

> **Does not run from the host command line today.** The CLI command graph does not compose the
> Security Master services, so these commands stop with `ConfigurationInvalid`, and `--dry-run` is
> refused. See [Security Master from the command line](cli-reference.md#security-master-from-the-command-line).

```bash
dotnet run --project src/Meridian/Meridian.csproj -- --security-master-ingest --provider edgar --scope all-filers
dotnet run --project src/Meridian/Meridian.csproj -- --security-master-ingest --provider edgar --scope all-filers --include-xbrl
dotnet run --project src/Meridian/Meridian.csproj -- --security-master-ingest --provider edgar --cik 0000789019 --include-xbrl --include-filing-documents
dotnet run --project src/Meridian/Meridian.csproj -- --security-master-ingest --provider edgar --max-filers 100 --dry-run
```

`--include-xbrl` is explicit because the SEC companyfacts bulk ZIP is large. `--include-filing-documents` is also explicit because it follows filing archive links and parses prospectus supplements, exhibits, N-PORT XML, and 13F information tables. Normal tests and fixtures must stay offline and use stub payloads.

## API

| Method | Route | Purpose |
| --- | --- | --- |
| `POST` | `/api/security-master/ingest/edgar` | Runs EDGAR ingest with `EdgarIngestRequest` |
| `GET` | `/api/reference-data/edgar/filers/{cik}` | Reads the local filer partition |
| `GET` | `/api/reference-data/edgar/facts/{cik}` | Reads the local XBRL facts partition |
| `GET` | `/api/reference-data/edgar/security-data/{cik}` | Reads parsed debt offering and fund holding security data |

### Who ran it, and who may create

- A run that writes must name the person or workload that started it. The API takes it from the signed-in
  session and answers `401` without one; a request body cannot supply it. The CLI needs a validated
  authority. A dry run needs none.
- That name is the author (`updatedBy`) of every security, amendment and issuer link the run writes.
  The source system stays `edgar`.
- Under the Standard governance profile, new securities are created directly, as before.
- Under the Institutional profile, no security is created by the ingest. Each new one is staged as a
  governed creation draft, the same draft `POST /api/security-master/import/plan?stageDrafts=true`
  stages, and exists only after an independent reviewer approves it and it is published. Identifier
  enrichment of existing securities continues. Issuers of drafted securities are linked by the first
  run after publication. Polygon, Nasdaq Trader and file imports follow the same rule; see
  [New securities and the governance profile](cli-reference.md#new-securities-and-the-governance-profile).

| Result field | Meaning |
| --- | --- |
| `creationDraftsStaged` | New drafts from this run. In a dry run, the drafts it would stage. |
| `creationDraftsPending` | New securities skipped because an earlier draft is still open. |
| `creationDraftsRejected` | New securities skipped because a reviewer rejected, or an operator discarded, a draft with the same content. The security is staged again once EDGAR reports something different. |
| `creationsRefused` | New securities refused because the caller cannot stage drafts. `errors` then has one `GovernedCreationRequired` entry. |

## Local Storage

Files are written under `StorageOptions.RootPath/reference-data/edgar`:

- `filers/{cik}.json`
- `facts/{cik}.json`
- `security-data/{cik}.json`
- `ticker-associations.json`
- `manifest.json`

Writes use `AtomicFileWriter`. Bulk ZIP acquisition spools a bounded seekable temporary archive (8 GiB maximum), then reads individual entries (32 Mi characters maximum per JSON document). Historical submission acquisition checks up to 128 referenced sidecars and 250,000 filing rows per issuer; exceeding a bound is an explicit failure, not a complete result. Filing-document ingest uses the existing rate limiter. The current SEC total fair-access ceiling is 10 requests per second; the EDGAR reference provider remains configured at 8 requests per second. Coordination across machines and other EDGAR clients is an operator responsibility.

## Captured Data

Submissions API records include filer identity, entity type, SIC, category, fiscal year end, incorporation state, former names, website/investor website, phone, business/mailing addresses, insider transaction flags, ticker/exchange arrays, and recent filing metadata such as file number, film number, item string, size, XBRL flags, primary document, and primary document description.

Companyfacts/XBRL records are retained in full under `facts/{cik}.json`. `IssuerFactSnapshot` selects common lookup facts, including trading symbol, Section 12(b) security title, exchange name, SEC file number, assets, liabilities, equity, revenue, net income, diluted EPS, operating cash flow, shares outstanding, common shares issued, weighted-average basic/diluted shares, and public float.

Filing-document security data is retained under `security-data/{cik}.json` when `--include-filing-documents` is used:

- Debt offering terms from registration statements, prospectus supplements, free-writing prospectuses, 8-K debt exhibits, and archive attachments. Captured fields include CUSIP, ISIN, security title, currency, principal amount, issue size, coupon rate/type, day count, payment frequency, issue date, maturity date, first interest date, seniority, ranking, callability, first call date, offering price, denominations, trustee, underwriters, redemption text, extraction confidence, and extraction notes.
- Fund and holdings data from N-PORT XML and 13F information tables. Captured fields include holding name, title, issuer, CUSIP, ISIN, ticker, LEI, asset/issuer category, country, currency, balance, units, USD value, percent of net assets, coupon, maturity, restriction flag, and fair-value level.

## Security Master Mapping

CIK is stored as `SecurityIdentifierKind.Cik` with provider `edgar`. Legacy `ProviderSymbol` identifiers with provider `edgar-cik` are still resolved before creating a new record.

Mapping rules:

- Never map EIN to CUSIP.
- CIK identifies a filer or issuer; it is not enough by itself to define a tradable security.
- Mutual-fund series and class IDs remain EDGAR provider identifiers.
- EDGAR XBRL facts stay in the facts store and feed `IssuerFactSnapshot`.
- Debt offering terms and fund holdings stay in the EDGAR security-data store until a downstream process can validate instrument identity and tradability.
- Security Master writes only occur for associations with a ticker.


## Batch O — historical research (implementation candidate)

- A CIK is one to ten ASCII digits, nonzero, normalized to ten digits. Requested issuer, payload issuer and bulk entry identity must agree; accession identity is separately validated because its submitting-agent prefix need not equal the issuer CIK.
- Only complete HTTP 200 responses are accepted on required acquisition paths. HTTP errors and partial responses fail rather than returning an empty population. Malformed or misaligned filing arrays and missing indexed historical files fail. Explicit empty companyfacts is distinct from unavailable data.
- Filing date, optional offset-bearing acceptance timestamp, form/amendment flag, reporting period, accession, taxonomy, unit and decoded UTF-8 payload SHA-256 are retained. Acceptance is not proof of public dissemination. The exact original/amended accession relationship is not inferred from a form suffix alone.
- `EdgarFundamentalSelection` requires exact taxonomy, concept, unit, period start/end, matching issuer and filing evidence. The date-only cutoff excludes filings dated on or after the research day. A conflicting latest filing-date value remains unavailable; a missing numeric value is not zero. This is conservative reconstructed knowledge, not a certified historical SEC API snapshot or intraday information-availability record.
- `facts/{cik}.json` is still a mutable latest lookup. Verified nonempty issuer datasets are retained separately under the **existing** EDGAR reference store at `research/{cik}/{datasetId}.json`. The digest covers normalized immutable filing/fact content, not first-retention time. Create-only publication verifies the winning record; a new revision cannot replace an existing frozen identity. The latest facts record advertises the retained dataset ID.
- `GET /api/reference-data/edgar/filers/{cik}?datasetId={id}` and `GET /api/reference-data/edgar/facts/{cik}?datasetId={id}` read the exact retained revision. No mutable convenience snapshot is returned for the historical facts query. Existing permissions are unchanged.
- Existing mastered contractual common terms are preserved during EDGAR identifier enrichment. Research inputs do not grant Security Master approval or trading authority.

### Outstanding admission and validation

This is a **Level 2 implementation candidate**, not a completed or verified historical-data certification. Full failure/empty acquisition receipts (including retained original response bodies), strict partial ticker population validation, provider-revision and scope binding, explicit historical coverage discovery, authenticated public dissemination time, durable publication recovery and independent review remain to be completed or demonstrated. Governed strategy-discovery integration must use the existing frozen-population model from #4058/#4083 and reconcile #4106 after those branches land; native browser/WPF authoring and replay integration are not yet implemented. A synthetic storage/selection fixture demonstrates the intended earlier-date/restatement invariant when executed. Full canonical registry regeneration and .NET/Windows regression runs remain outstanding. No live execution support is introduced.
