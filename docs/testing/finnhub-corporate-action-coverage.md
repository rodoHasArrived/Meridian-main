# Finnhub corporate-action evidence

**Status:** active
**Owner:** Data Confidence and Validation
**Reviewed:** 2026-12-14

The [Finnhub adapter](../../src/Meridian.Infrastructure/Adapters/Finnhub/FinnhubCorporateActionProvider.cs)
collects [dividends](https://finnhub.io/docs/api/stock-dividends) and
[splits](https://finnhub.io/docs/api/stock-splits) for Security Master review.
The adapter remains `ReviewOnly`. It cannot authorize a distribution, adjust a position,
or post a journal. The tests use synthetic data and establish no live entitlement.

## Interpreting a fetch

Both endpoints receive the same normalized symbol and inclusive date range from
2000-01-01 through the UTC date captured at the start of the fetch. The range applies
to the action date. A later payment date can be valid. Each returned symbol must match
after trimming and case normalization. Punctuation and preferred-series suffixes remain
significant. Matching a ticker cannot independently establish ownership throughout its
history, especially after ticker reuse.

Use `FetchWithOutcomeAsync` to check coverage for both families. A successful empty array
counts as a complete response for that family. A wrong symbol, invalid terms, ambiguous
row, out-of-window date or failed endpoint prevents the sweep from reaching the durable
proposal inbox. `Actions` and the compatibility method `FetchAsync` can still return valid
companion rows for investigation. `Observations` is empty on incomplete results. Caller
cancellation stops the sweep.

## Reading a proposal

- `Amount` holds the original dividend. The read-only `SourceEvidence.ReportedTerms`
  projection supplies the normalized native symbol, declaration date, original amount
  and adjusted amount from the retained JSON. Missing currency stays unknown. A
  declaration date alone cannot establish the instant a market participant learned
  of a distribution. `ObservedAtUtc` records retrieval time.
- The raw SHA-256 digest covers the retained JSON object. A separate canonical hash
  ignores formatting, property order and equivalent numeric spelling while preserving
  changes to unknown fields. Credential-bearing records are rejected. Authentication
  uses the Finnhub header, outside the evidence reference and query string.
- No native event ID is assumed. The synthetic reference uses the Security Master ID,
  ticker, action family and date. The inbox derives its review identity from that reference
  and a separate version from the canonical hash. A later version merits investigation.
  It does not supersede a proposal automatically. A changed date or ticker needs manual
  linkage. The query cannot establish complete revision or cancellation history.
- Identical rows collapse within a family and date. Distinct same-day records can
  represent corrections or multiple real distributions. The adapter withholds the
  entire group, returns each distinct version in `ConflictingEvidence` on the in-memory
  fetch result and flags partial coverage. No ordering rule selects a winner. Review
  both versions against issuer evidence before attributing income.

## Synthetic regression checks

Run from the repository root with the .NET 10 SDK.

```sh
dotnet test tests/Meridian.Tests --filter 'FullyQualifiedName~FinnhubCorporateActionProviderTests|FullyQualifiedName~CorporateActionFetchOutcomeTests|FullyQualifiedName~CorporateActionIngestOrchestratorTests|FullyQualifiedName~CorporateActionRetainedEvidenceTests|FullyQualifiedName~CorporateActionFetchResultTests'
```

The ingestion tests use a simulated store to verify review-only status, absence of
accounting acceptance and the distinction between a source revision and a change to
the economic terms.
