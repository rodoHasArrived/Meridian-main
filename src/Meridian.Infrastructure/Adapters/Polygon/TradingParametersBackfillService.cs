using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Microsoft.Extensions.Logging;
using Outcome = Meridian.Infrastructure.Adapters.Polygon.TradingParametersBackfillOutcome;
using Result = Meridian.Infrastructure.Adapters.Polygon.TradingParametersBackfillResult;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// The stock ticker overview supplies shares per round lot. It does not establish price ticks,
/// minimum quantities or executable increments. Fill gaps only, leaving disagreements for review.
/// </summary>
[ImplementsAdr("ADR-001", "Provider abstraction for trading parameter data")]
[ImplementsAdr("ADR-004", "Async method with CancellationToken support")]
public sealed class TradingParametersBackfillService : ITradingParametersBackfillService, IDisposable
{
    private const int PageSize = 1000;
    private readonly IHttpClientFactory _clients;
    private readonly ISecurityMasterAmender _amender;
    private readonly ISecurityMasterQueryService _query;
    private readonly ISecurityResolver _resolver;
    private readonly ILogger<TradingParametersBackfillService> _logger;
    private readonly string? _apiKey;
    private readonly RateLimiter _limiter = new(5, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(200));

    public TradingParametersBackfillService(
        IHttpClientFactory clients, ISecurityMasterAmender amender, ISecurityMasterQueryService query,
        ISecurityResolver resolver, ILogger<TradingParametersBackfillService> logger)
        : this(clients, amender, query, resolver, logger,
            Environment.GetEnvironmentVariable("POLYGON_API_KEY") ?? Environment.GetEnvironmentVariable("POLYGON__APIKEY"))
    {
    }

    internal TradingParametersBackfillService(
        IHttpClientFactory clients, ISecurityMasterAmender amender, ISecurityMasterQueryService query,
        ISecurityResolver resolver, ILogger<TradingParametersBackfillService> logger, string? apiKey)
    {
        _clients = clients;
        _amender = amender;
        _query = query;
        _resolver = resolver;
        _logger = logger;
        _apiKey = apiKey;
    }

    public async Task<TradingParametersBackfillReport> BackfillAllAsync(string initiatedBy, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(initiatedBy);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(_apiKey))
            return new([], "Polygon credentials are unavailable.");

        // Collect the candidate IDs before throttled provider calls. Refuse a shifting/repeated
        // page rather than silently double-processing a row or looping indefinitely.
        var candidates = new Dictionary<Guid, string>();
        while (true)
        {
            IReadOnlyList<SecuritySummaryDto> page;
            try
            {
                page = await _query.SearchAsync(new SecuritySearchRequest("", PageSize, candidates.Count, ActiveOnly: true), ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Unable to enumerate active securities for Polygon backfill");
                return new([], "Security search failed. No amendments attempted.");
            }
            ct.ThrowIfCancellationRequested();
            foreach (var row in page)
            {
                if (!candidates.TryAdd(row.SecurityId, row.AssetClass))
                    return new([], "Active security pages overlap. Refresh before retrying.");
            }
            if (page.Count < PageSize)
                break;
        }

        var results = new List<Result>(candidates.Count);
        foreach (var (id, assetClass) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var result = IsCandidate(assetClass)
                ? await ProcessAsync(id, null, initiatedBy, ct).ConfigureAwait(false)
                : new Result(id, null, Outcome.Unsupported);
            results.Add(result);
            if (result.Outcome is not (Outcome.Applied or Outcome.Unchanged or Outcome.Unsupported))
                _logger.LogWarning("Polygon backfill for {SecurityId} requires review: {Outcome}", id, result.Outcome);
        }
        return new(results);
    }

    public Task<Result> BackfillTickerAsync(string ticker, Guid securityId, string initiatedBy, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        ArgumentException.ThrowIfNullOrWhiteSpace(initiatedBy);
        return ProcessAsync(securityId, ticker.Trim(), initiatedBy, ct);
    }

    private static bool IsCandidate(string assetClass) =>
        assetClass is SecurityAssetClassNames.Equity or "ETF" or SecurityAssetClassNames.InvestmentFund;

    private async Task<Result> ProcessAsync(Guid id, string? requested, string actor, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(_apiKey))
            return new(id, requested, Outcome.Unavailable);

        string? ticker = requested;
        var failure = Outcome.Unavailable;
        try
        {
            var detail = await _query.GetByIdAsync(id, ct).ConfigureAwait(false);
            if (detail is null || detail.SecurityId != id || detail.Status != SecurityStatusDto.Active)
                return new(id, ticker, Outcome.Unmatched);
            if (!IsCandidate(detail.AssetClass) || (detail.AssetClass == SecurityAssetClassNames.InvestmentFund
                && !Same(Text(detail.AssetSpecificTerms, "fundType"), "ETF")))
                return new(id, ticker, Outcome.Unsupported);

            var now = DateTimeOffset.UtcNow;
            if (detail.EffectiveFrom > now || detail.EffectiveTo <= now)
                return new(id, ticker, Outcome.Unmatched);
            var active = detail.Identifiers.Where(i => i.ValidFrom <= now && (i.ValidTo is null || now < i.ValidTo)).ToArray();
            var tickers = active.Where(i => i.Kind == SecurityIdentifierKind.Ticker
                && string.Equals(i.Provider, "polygon", StringComparison.OrdinalIgnoreCase))
                .Select(i => i.Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (tickers.Length > 1)
                return new(id, ticker, Outcome.Ambiguous);
            if (tickers.Length == 0 || string.IsNullOrWhiteSpace(tickers[0]) || tickers[0] is "." or ".."
                || requested is not null && !Same(requested, tickers[0]))
                return new(id, ticker, Outcome.Unmatched);

            ticker = tickers[0];
            var resolution = await _resolver.ResolveCanonicalAsync(
                new ResolveSecurityRequest(SecurityIdentifierKind.Ticker, ticker, null, now, ActiveOnly: true), ct).ConfigureAwait(false);
            if (resolution.Status != SecurityResolutionStatus.Resolved || resolution.SecurityId != id)
                return new(id, ticker, resolution.Status == SecurityResolutionStatus.Ambiguous ? Outcome.Ambiguous : Outcome.Unmatched);

            await _limiter.WaitForSlotAsync(ct).ConfigureAwait(false);
            using var client = _clients.CreateClient(Meridian.Infrastructure.Http.HttpClientNames.Polygon);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.polygon.io/v3/reference/tickers/{Uri.EscapeDataString(ticker)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new(id, ticker, Outcome.Unavailable);

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            failure = Outcome.InvalidData;
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !Same(Text(root, "status"), "OK")
                || !root.TryGetProperty("results", out var item) || item.ValueKind != JsonValueKind.Object)
                return new(id, ticker, Outcome.InvalidData);

            var common = detail.CommonTerms;
            if (string.IsNullOrWhiteSpace(Text(common, "displayName")) || !Same(Text(common, "currency"), detail.Currency))
                return new(id, ticker, Outcome.InvalidData);
            var mic = SecurityListingIdentity.ResolvePrimaryListingMic(common);
            if (!Same(Text(item, "ticker"), ticker) || !Same(Text(item, "market"), "stocks")
                || !item.TryGetProperty("active", out var enabled) || enabled.ValueKind != JsonValueKind.True
                || !Same(Text(item, "currency_name"), detail.Currency)
                || mic is not null && !Same(Text(item, "primary_exchange"), mic)
                || SecurityListingIdentity.Evaluate(common, detail.Identifiers, now).Count > 0
                || active.Any(i => i.Kind == SecurityIdentifierKind.Figi && Same(i.Provider, "polygon")
                    && !Same(i.Value, Text(item, "composite_figi"))))
                return new(id, ticker, Outcome.Conflict);

            if (!item.TryGetProperty("round_lot", out var value) || value.ValueKind == JsonValueKind.Null)
                return new(id, ticker, Outcome.Unsupported);
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var size) || size <= 0)
                return new(id, ticker, Outcome.InvalidData);

            if (common.TryGetProperty("roundLotSize", out var existing) && existing.ValueKind != JsonValueKind.Null)
                return new(id, ticker, Matches(common, size) ? Outcome.Unchanged : Outcome.Conflict, detail.Version, size);

            var updated = JsonNode.Parse(common.GetRawText())!.AsObject();
            updated["roundLotSize"] = size;
            var amendment = new AmendSecurityTermsRequest(id, detail.Version, JsonSerializer.SerializeToElement(updated),
                null, [], [], DateTimeOffset.UtcNow, "PolygonBackfill", actor, $"polygon:{ticker}", "Fill missing quote round lot from Polygon ticker overview");
            ct.ThrowIfCancellationRequested();
            failure = Outcome.Unverified;
            SecurityDetailDto committed;
            try
            {
                committed = await _amender.AmendTermsAsync(amendment, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is ArgumentException or InvalidOperationException) && !ct.IsCancellationRequested)
            {
                return new(id, ticker, Outcome.Refused);
            }
            var readback = await _query.GetByIdAsync(id, ct).ConfigureAwait(false);
            if (committed.SecurityId != id || committed.Version != detail.Version + 1
                || readback?.SecurityId != id || readback.Version != committed.Version || !Matches(readback.CommonTerms, size)
                || !JsonElement.DeepEquals(committed.CommonTerms, readback.CommonTerms))
                return new(id, ticker, Outcome.Unverified);

            return new(id, ticker, Outcome.Applied, readback.Version, size);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Polygon backfill for {SecurityId} stopped with {ExceptionType} ({Outcome})", id, ex.GetType().Name, failure);
            return new(id, ticker, failure);
        }
    }

    private static bool Matches(JsonElement common, int size) =>
        common.TryGetProperty("roundLotSize", out var lot) && lot.ValueKind == JsonValueKind.Number
        && lot.TryGetInt32(out var current) && current == size;

    private static bool Same(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    public void Dispose() => _limiter.Dispose();
}
