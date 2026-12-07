using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Http;
using Meridian.Infrastructure.Utilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Meridian.Infrastructure.Adapters.Tiingo;

/// <summary>
/// Fetches dividend and split history from Tiingo adjusted end-of-day prices.
/// </summary>
/// <remarks>
/// Tiingo exposes corporate-action evidence as <c>divCash</c> and <c>splitFactor</c>
/// fields on the adjusted EOD price endpoint rather than through a separate
/// announcement feed. This adapter projects those fields into the shared
/// <see cref="ICorporateActionProvider"/> contract. Missing, invalid and conflicting fields make
/// the result partial, so it is never eligible for authoritative ingestion.
/// </remarks>
[DataSource("tiingo-corp-actions", "Tiingo Corporate Actions", DataSourceType.Reference, DataSourceCategory.Free,
    Priority = 15,
    EnabledByDefault = false,
    Description = "Dividend and split extraction from Tiingo adjusted EOD prices.")]
[ImplementsAdr("ADR-001", "Corporate action data provider following ICorporateActionProvider contract")]
[ImplementsAdr("ADR-010", "Uses IHttpClientFactory; never instantiates HttpClient directly")]
[RequiresCredential("TIINGO_API_TOKEN",
    EnvironmentVariables = new[] { "TIINGO_API_TOKEN", "TIINGO__TOKEN", "TIINGO_TOKEN", "TIINGO_API_KEY" },
    DisplayName = "API Token",
    Description = "Tiingo API token from https://www.tiingo.com/account/api/token")]
public sealed partial class TiingoCorporateActionProvider : ICorporateActionProvider
{
    private const string DividendScope = "dividends";
    private const string SplitScope = "splits";
    private static readonly DateOnly DefaultStartDate = new(2000, 1, 1);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ICredentialContext? _credentials;
    private readonly ILogger<TiingoCorporateActionProvider> _logger;

    public TiingoCorporateActionProvider(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<TiingoCorporateActionProvider> logger,
        ICredentialContext? credentials = null)
    {
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _credentials = credentials;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string ProviderId => "tiingo";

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
        ct.ThrowIfCancellationRequested();

        var apiToken = ResolveApiToken();
        if (string.IsNullOrWhiteSpace(apiToken))
        {
            _logger.LogDebug(
                "Tiingo API token not configured; corporate action fetch for {Ticker} skipped.", ticker);
            return CorporateActionFetchResult.Failed("credentials-missing");
        }

        var normalizedSymbol = SymbolNormalization.NormalizeForTiingo(ticker);
        var startDate = DefaultStartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var endDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var url =
            $"/tiingo/daily/{Uri.EscapeDataString(normalizedSymbol)}/prices?startDate={startDate}&endDate={endDate}&token={Uri.EscapeDataString(apiToken)}";

        using var client = _httpClientFactory.CreateClient(HttpClientNames.TiingoHistorical);
        client.BaseAddress ??= new Uri("https://api.tiingo.com/");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Token", apiToken);

        try
        {
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || CorporateActionFetchResult.IsPartialResponse(response))
            {
                _logger.LogDebug(
                    "Tiingo corporate actions returned {StatusCode} for {Ticker}; skipping.",
                    (int)response.StatusCode,
                    ticker);
                return CorporateActionFetchResult.FromHttpFailure(response);
            }

            await using var jsonStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var prices = await JsonSerializer.DeserializeAsync(
                    jsonStream,
                    TiingoCorporateActionJsonContext.Default.TiingoCorporateActionPriceArray,
                    ct)
                .ConfigureAwait(false);
            if (prices is null)
                return CorporateActionFetchResult.Failed("invalid-payload");

            var (commands, failures) = Project(prices, securityId);

            _logger.LogDebug(
                "Fetched {Count} corporate action(s) for {Ticker} from Tiingo.",
                commands.Count,
                ticker);

            return failures.Count > 0
                ? new CorporateActionFetchResult(commands, CorporateActionFetchStatus.Partial, failures)
                : CorporateActionFetchResult.Complete(commands);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Failed to fetch Tiingo corporate actions for {Ticker}.", ticker);
            return CorporateActionFetchResult.FromException(ex);
        }
    }

    /// <summary>
    /// Projects Tiingo's declared <c>divCash</c> and <c>splitFactor</c> per session. Each family
    /// is judged on its own: a missing, invalid or conflicting split never withholds a valid
    /// dividend on the same session, and vice versa. Neutral values (0 cash, factor 1) declare
    /// no event. The adjusted-to-raw price ratio is not consulted.
    /// </summary>
    private (List<CorporateActionCommand> Commands, List<CorporateActionFetchFailure> Failures) Project(
        TiingoCorporateActionPrice?[] prices,
        Guid securityId)
    {
        var failures = new List<CorporateActionFetchFailure>();
        var dividends = new Dictionary<DateOnly, CorporateActionObservation>();
        var splits = new Dictionary<DateOnly, CorporateActionObservation>();
        var conflictedDividends = new HashSet<DateOnly>();
        var conflictedSplits = new HashSet<DateOnly>();

        foreach (var price in prices)
        {
            if (price is null || !TiingoSessionDate.TryParse(price.Date, out var sessionDate))
            {
                AddFailure(failures, ProviderCorporateActionObservation.InvalidRecordCode, null);
                continue;
            }

            Observe(ProviderCorporateActionObservation.ClassifyCashDividend(price.DivCash),
                sessionDate, dividends, conflictedDividends, failures, DividendScope);
            Observe(ProviderCorporateActionObservation.ClassifySplitFactor(price.SplitFactor),
                sessionDate, splits, conflictedSplits, failures, SplitScope);
        }

        var commands = new List<CorporateActionCommand>();
        foreach (var (sessionDate, dividend) in dividends)
        {
            if (!dividend.IsDeclared || conflictedDividends.Contains(sessionDate))
                continue;

            commands.Add(new CorporateActionCommand(
                SecurityId: securityId,
                ActionType: "Dividend",
                ExDate: sessionDate,
                RecordDate: null,
                PayableDate: null,
                Amount: dividend.Value,
                Currency: null,
                SplitFromFactor: null,
                SplitToFactor: null,
                Description: "Tiingo adjusted EOD dividend cash amount.",
                SourceProvider: ProviderId));
        }

        foreach (var (sessionDate, split) in splits)
        {
            if (!split.IsDeclared || conflictedSplits.Contains(sessionDate))
                continue;

            var factor = split.Value!.Value;
            commands.Add(new CorporateActionCommand(
                SecurityId: securityId,
                ActionType: factor < 1m ? "ReverseStockSplit" : "StockSplit",
                ExDate: sessionDate,
                RecordDate: null,
                PayableDate: null,
                Amount: null,
                Currency: null,
                SplitFromFactor: 1m,
                SplitToFactor: factor,
                Description: $"Tiingo adjusted EOD split factor {factor.ToString(CultureInfo.InvariantCulture)}.",
                SourceProvider: ProviderId));
        }

        commands.Sort(static (left, right) =>
        {
            var byDate = left.ExDate.CompareTo(right.ExDate);
            return byDate != 0 ? byDate : string.CompareOrdinal(left.ActionType, right.ActionType);
        });
        return (commands, failures);
    }

    private static void Observe(
        CorporateActionObservation observation,
        DateOnly sessionDate,
        Dictionary<DateOnly, CorporateActionObservation> observed,
        HashSet<DateOnly> conflicted,
        List<CorporateActionFetchFailure> failures,
        string scope)
    {
        switch (observation.State)
        {
            case CorporateActionObservationState.Missing:
                AddFailure(failures, ProviderCorporateActionObservation.MissingFieldCode, scope);
                return;
            case CorporateActionObservationState.Invalid:
                AddFailure(failures, ProviderCorporateActionObservation.InvalidRecordCode, scope);
                return;
        }

        if (observed.TryGetValue(sessionDate, out var existing))
        {
            if (existing != observation && conflicted.Add(sessionDate))
                AddFailure(failures, ProviderCorporateActionObservation.ConflictingObservationCode, scope);
            return;
        }

        observed[sessionDate] = observation;
    }

    private static void AddFailure(List<CorporateActionFetchFailure> failures, string code, string? scope)
    {
        if (!failures.Any(failure => failure.Code == code && failure.Scope == scope))
            failures.Add(new CorporateActionFetchFailure(code, Scope: scope));
    }

    private string? ResolveApiToken()
    {
        if (_credentials is not null)
            return _credentials.Get("TIINGO_API_TOKEN");

        return FirstNonEmpty(
            _configuration["TIINGO_API_TOKEN"],
            _configuration["TIINGO__TOKEN"],
            _configuration["Backfill:Providers:Tiingo:ApiToken"],
            _configuration["Backfill:Providers:tiingo:ApiToken"],
            Environment.GetEnvironmentVariable("TIINGO_API_TOKEN"),
            Environment.GetEnvironmentVariable("TIINGO__TOKEN"),
            Environment.GetEnvironmentVariable("TIINGO_TOKEN"),
            Environment.GetEnvironmentVariable("MDC_TIINGO_TOKEN"),
            Environment.GetEnvironmentVariable("TIINGO_API_KEY"));
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private sealed class TiingoCorporateActionPrice
    {
        [JsonPropertyName("date")]
        public string? Date { get; init; }

        [JsonPropertyName("divCash")]
        public decimal? DivCash { get; init; }

        [JsonPropertyName("splitFactor")]
        public decimal? SplitFactor { get; init; }
    }

    [JsonSourceGenerationOptions(
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(TiingoCorporateActionPrice[]))]
    private sealed partial class TiingoCorporateActionJsonContext : JsonSerializerContext;
}
