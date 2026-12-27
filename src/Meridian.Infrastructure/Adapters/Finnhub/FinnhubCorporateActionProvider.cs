using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Meridian.Infrastructure.Adapters.Finnhub;

/// <summary>
/// Fetches dividend and split history from Finnhub corporate-action endpoints.
/// </summary>
/// <remarks>
/// Finnhub exposes dividend and split evidence through separate <c>/stock/dividend</c>
/// and <c>/stock/split</c> endpoints. This adapter projects those payloads into the
/// shared <see cref="ICorporateActionProvider"/> contract while preserving
/// provider-supplied dividend dates, currency, and split factors.
/// </remarks>
[DataSource("finnhub-corp-actions", "Finnhub Corporate Actions", DataSourceType.Reference, DataSourceCategory.Free,
    Priority = 18,
    EnabledByDefault = false,
    Description = "Dividend and split extraction from Finnhub corporate-action endpoints.")]
[ImplementsAdr("ADR-001", "Corporate action data provider following ICorporateActionProvider contract")]
[ImplementsAdr("ADR-010", "Uses IHttpClientFactory; never instantiates HttpClient directly")]
[RequiresCredential("FINNHUB_API_KEY",
    EnvironmentVariables = new[] { "FINNHUB_API_KEY", "FINNHUB__APIKEY" },
    DisplayName = "API Key",
    Description = "Finnhub API key from https://finnhub.io/dashboard")]
public sealed partial class FinnhubCorporateActionProvider : ICorporateActionProvider
{
    private static readonly DateOnly DefaultStartDate = new(2000, 1, 1);

    private readonly TimeProvider _clock;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ICredentialContext? _credentials;
    private readonly ILogger<FinnhubCorporateActionProvider> _logger;

    public FinnhubCorporateActionProvider(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<FinnhubCorporateActionProvider> logger,
        ICredentialContext? credentials = null,
        TimeProvider? timeProvider = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _credentials = credentials;
        _clock = timeProvider ?? TimeProvider.System;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string ProviderId => "finnhub";

    public CorporateActionProviderReleaseStatusDto ReleaseStatus =>
        CorporateActionProviderReleaseStatusDto.ReviewOnly;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CorporateActionCommand>> FetchAsync(
        string ticker,
        Guid securityId,
        CancellationToken ct = default)
        => (await FetchWithOutcomeAsync(ticker, securityId, ct).ConfigureAwait(false)).Actions;

    /// <inheritdoc />
    public async Task<CorporateActionFetchResult> FetchWithOutcomeAsync(
        string ticker,
        Guid securityId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticker);
        if (securityId == Guid.Empty)
            throw new ArgumentException("A mastered security ID is required.", nameof(securityId));
        ct.ThrowIfCancellationRequested();

        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            _logger.LogDebug(
                "Finnhub API key not configured; corporate action fetch for {Ticker} skipped.",
                ticker);
            return CorporateActionFetchResult.Failed("credentials-missing");
        }

        var normalizedSymbol = SymbolNormalization.Normalize(ticker);
        using var client = _httpClientFactory.CreateClient(HttpClientNames.FinnhubHistorical);
        client.BaseAddress ??= new Uri(FinnhubEndpoints.BaseUrl + "/");
        if (!client.DefaultRequestHeaders.Accept.Any(header =>
                string.Equals(header.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)))
        {
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        client.DefaultRequestHeaders.Remove(FinnhubHeaders.ApiKeyHeader);
        client.DefaultRequestHeaders.Add(FinnhubHeaders.ApiKeyHeader, apiKey);

        var end = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var window = new RequestWindow(normalizedSymbol, securityId, end);
        var dividends = await FetchFamilyAsync(client, window, Family.Dividend, apiKey, ct).ConfigureAwait(false);
        var splits = await FetchFamilyAsync(client, window, Family.Split, apiKey, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var result = CorporateActionFetchResult.Combine(dividends, splits);
        return result with
        {
            Actions = result.Actions.OrderBy(command => command.ExDate)
                .ThenBy(command => command.ActionType, StringComparer.Ordinal).ToArray(),
            Coverage = new CorporateActionFetchCoverage(
                "stock/dividend,stock/split", "date", DefaultStartDate, end, "unspecified", "review-only",
                [Coverage("dividends", dividends), Coverage("splits", splits)])
        };
    }

    private enum Family { Dividend, Split }

    private sealed record RequestWindow(string Symbol, Guid SecurityId, DateOnly End);

    private static CorporateActionTypeCoverage Coverage(string scope, CorporateActionFetchResult result) =>
        new(scope, result.Status switch
        {
            CorporateActionFetchStatus.Complete => CorporateActionTypeCoverageStatus.Complete,
            CorporateActionFetchStatus.Partial => CorporateActionTypeCoverageStatus.Incomplete,
            _ => CorporateActionTypeCoverageStatus.Unavailable
        }, result.Actions.Count, Reason: result.Failures.FirstOrDefault()?.Code);

    private async Task<CorporateActionFetchResult> FetchFamilyAsync(
        HttpClient client, RequestWindow window, Family family, string apiKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scope = family == Family.Dividend ? "dividends" : "splits";
        var endpoint = family == Family.Dividend ? FinnhubEndpoints.StockDividends : FinnhubEndpoints.StockSplits;
        var url = FormattableString.Invariant(
            $"{endpoint.TrimStart('/')}?symbol={Uri.EscapeDataString(window.Symbol)}&from={DefaultStartDate:yyyy-MM-dd}&to={window.End:yyyy-MM-dd}");
        try
        {
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK || CorporateActionFetchResult.IsPartialResponse(response))
                return CorporateActionFetchResult.FromHttpFailure(response, scope);

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream,
                new JsonDocumentOptions { AllowDuplicateProperties = false }, ct).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return CorporateActionFetchResult.Failed("invalid-payload", scope: scope);

            var observedAt = _clock.GetUtcNow();
            var candidates = new List<CorporateActionCommand>();
            var failures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in document.RootElement.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (ContainsCredential(row, apiKey))
                    {
                        failures.Add("unsafe-record");
                        continue;
                    }
                    var command = MapRecord(row, window, family, observedAt, out var reason);
                    if (command is null)
                        failures.Add(reason);
                    else
                        candidates.Add(command);
                }
                catch (JsonException)
                {
                    failures.Add("invalid-record");
                }
            }

            // Finnhub supplies no event ID. Never select a winner by response order, even for
            // a regular and a special dividend that might legitimately share one ex-date.
            var actions = new List<CorporateActionCommand>();
            var conflicts = new List<CorporateActionRetainedSourceEvidenceDto>();
            foreach (var group in candidates.GroupBy(action => action.ExDate).OrderBy(group => group.Key))
            {
                ct.ThrowIfCancellationRequested();
                var versions = group.DistinctBy(action => action.EvidenceHash)
                    .OrderBy(action => action.EvidenceHash, StringComparer.Ordinal).ToArray();
                if (versions.Length == 1)
                    actions.Add(versions[0]);
                else
                {
                    failures.Add("conflicting-records");
                    conflicts.AddRange(versions.Select(action => action.SourceEvidence!));
                }
            }

            return failures.Count == 0
                ? CorporateActionFetchResult.Complete(actions)
                : new CorporateActionFetchResult(actions, CorporateActionFetchStatus.Partial,
                    failures.Order(StringComparer.Ordinal).Select(code => new CorporateActionFetchFailure(code, Scope: scope)).ToArray())
                {
                    ConflictingEvidence = conflicts
                };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Failed to fetch Finnhub {Scope} for {Symbol}.", scope, window.Symbol);
            return CorporateActionFetchResult.FromException(ex, scope);
        }
    }

    private static bool ContainsCredential(JsonElement value, string apiKey) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(field =>
            field.Name.Contains(apiKey, StringComparison.Ordinal)
            || field.Name.ToLowerInvariant() is "token" or "apikey" or "api_key" or "authorization" or "x-finnhub-token"
            || ContainsCredential(field.Value, apiKey)),
        JsonValueKind.Array => value.EnumerateArray().Any(item => ContainsCredential(item, apiKey)),
        JsonValueKind.String => value.GetString()!.Contains(apiKey, StringComparison.Ordinal),
        _ => false
    };

    private CorporateActionCommand? MapRecord(JsonElement row, RequestWindow window, Family family,
        DateTimeOffset observedAt, out string reason)
    {
        reason = "invalid-record";
        if (row.ValueKind != JsonValueKind.Object)
            return null;

        // Reject ambiguous names even when two keys differ only by case.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (row.EnumerateObject().Any(field => !names.Add(field.Name)) || names.Contains("error"))
            return null;
        var terms = CorporateActionRetainedSourceEvidenceDto.ReadFinnhubTerms(row, family == Family.Dividend);
        var record = row.Deserialize(FinnhubCorporateActionJsonContext.Default.FinnhubAction);
        if (record is null || !TryParseDate(record.Date, out var exDate))
            return null;
        if (!string.Equals(terms.NativeSymbol, window.Symbol, StringComparison.Ordinal))
        {
            reason = "symbol-mismatch";
            return null;
        }
        if (exDate < DefaultStartDate || exDate > window.End)
        {
            reason = "outside-window";
            return null;
        }

        CorporateActionCommand command;
        if (family == Family.Dividend)
        {
            var currency = NormalizeCurrency(record.Currency);
            if (terms.OriginalAmount is not > 0m || terms.AdjustedAmount is < 0m
                || currency is not null && (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper)))
                return null;
            var recordDate = OptionalDate(record.RecordDate);
            var pay = OptionalDate(record.PayDate);
            var payment = OptionalDate(record.PaymentDate);
            var payable = pay ?? payment;
            // Large special dividends can go ex on the business day after payment.
            if ((pay.HasValue && payment.HasValue && pay != payment)
                || payable < recordDate || terms.DeclarationDate > window.End)
                return null;

            command = new CorporateActionCommand(window.SecurityId, "Dividend", exDate,
                recordDate, payable, terms.OriginalAmount, currency, null, null,
                BuildDividendDescription(record), ProviderId)
            {
                PreserveUnknownCurrency = true
            };
        }
        else
        {
            if (record.FromFactor is not > 0m || record.ToFactor is not > 0m || record.FromFactor == record.ToFactor)
                return null;
            var action = record.ToFactor < record.FromFactor ? "ReverseStockSplit" : "StockSplit";
            var description = FormattableString.Invariant($"Finnhub split factor {record.FromFactor:G29}:{record.ToFactor:G29}.");
            command = new CorporateActionCommand(window.SecurityId, action, exDate, null, null, null, null,
                record.FromFactor, record.ToFactor, description, ProviderId);
        }

        var raw = row.GetRawText();
        var type = family == Family.Dividend ? "dividend" : "split";
        // The orchestrator derives a review-only event key from this stable reference and a
        // separate version from the content hash. Do not manufacture a native provider ID.
        return command with
        {
            ObservedAtUtc = observedAt,
            EvidenceHash = CorporateActionSourceProposalReplayComparer.ComputeSourceContentHash(row),
            EvidenceReference = FormattableString.Invariant(
                $"non-authoritative-synthetic://finnhub/{window.SecurityId:D}/{Uri.EscapeDataString(window.Symbol)}/{type}/{exDate:yyyy-MM-dd}"),
            SourceEvidence = new CorporateActionRetainedSourceEvidenceDto(
                type, CorporateActionRetainedSourceEvidenceDto.FinnhubStockActionsV1, raw, Sha256Digest.ComputeUtf8(raw)),
            ReleaseStatus = ReleaseStatus
        };
    }

    private static DateOnly? OptionalDate(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : TryParseDate(value, out var date)
            ? date : throw new JsonException("Invalid Finnhub action date.");

    private string? ResolveApiKey()
    {
        if (_credentials is not null)
            return _credentials.Get("FINNHUB_API_KEY");

        return FirstNonEmpty(
            _configuration["FINNHUB_API_KEY"],
            _configuration["FINNHUB__APIKEY"],
            _configuration["Backfill:Providers:Finnhub:ApiKey"],
            _configuration["Backfill:Providers:finnhub:ApiKey"],
            Environment.GetEnvironmentVariable("FINNHUB_API_KEY"),
            Environment.GetEnvironmentVariable("FINNHUB__APIKEY"));
    }

    private static string BuildDividendDescription(FinnhubAction dividend)
    {
        var frequency = dividend.Frequency.ValueKind switch
        {
            JsonValueKind.String => dividend.Frequency.GetString()?.Trim(),
            JsonValueKind.Number when dividend.Frequency.TryGetInt32(out var count) => count.ToString(CultureInfo.InvariantCulture),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => throw new JsonException("Invalid dividend frequency.")
        };

        return string.IsNullOrEmpty(frequency)
            ? "Finnhub dividend amount."
            : $"Finnhub dividend amount; frequency {frequency}.";
    }

    private static bool TryParseDate(string? value, out DateOnly date)
    {
        date = default;
        return !string.IsNullOrWhiteSpace(value) &&
            DateOnly.TryParseExact(
                value.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out date);
    }

    private static string? NormalizeCurrency(string? currency)
        => string.IsNullOrWhiteSpace(currency) ? null : currency.Trim().ToUpperInvariant();

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private sealed class FinnhubAction
    {
        [JsonPropertyName("date")]
        public string? Date { get; init; }

        [JsonPropertyName("currency")]
        public string? Currency { get; init; }

        [JsonPropertyName("freq")]
        public JsonElement Frequency { get; init; }

        [JsonPropertyName("payDate")]
        public string? PayDate { get; init; }

        [JsonPropertyName("paymentDate")]
        public string? PaymentDate { get; init; }

        [JsonPropertyName("recordDate")]
        public string? RecordDate { get; init; }

        [JsonPropertyName("fromFactor")]
        public decimal? FromFactor { get; init; }

        [JsonPropertyName("toFactor")]
        public decimal? ToFactor { get; init; }
    }

    [JsonSourceGenerationOptions(
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(FinnhubAction))]
    private sealed partial class FinnhubCorporateActionJsonContext : JsonSerializerContext;
}
