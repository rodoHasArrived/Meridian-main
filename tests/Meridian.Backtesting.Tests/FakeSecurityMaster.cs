using System.Text.Json;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Backtesting.Tests;

/// <summary>
/// An in-memory Security Master for strategy tests: seed securities by ticker with terms,
/// trading parameters and corporate actions, then hand it to anything that reads the query
/// service. Lookups ignore the as-of date, except for tickers reassigned with
/// <see cref="Reassign"/> and securities loaded late with <see cref="RecordedOn"/>.
/// </summary>
internal sealed class FakeSecurityMaster : ISecurityMasterQueryService, ISecurityMasterRuntimeStatus, ISecurityAppliedTermsReader
{
    private readonly Dictionary<string, Guid> _tickers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, SecurityDetailDto> _details = [];
    private readonly Dictionary<Guid, PreferredEquityTermsDto> _preferred = [];
    private readonly Dictionary<Guid, ConvertibleEquityTermsDto> _convertible = [];
    private readonly Dictionary<Guid, TradingParametersDto> _trading = [];
    private readonly Dictionary<Guid, SecurityEconomicDefinitionRecord> _economic = [];
    private readonly Dictionary<Guid, List<CorporateActionDto>> _actions = [];
    private readonly Dictionary<string, List<(DateOnly From, Guid Id)>> _reassignments = new(StringComparer.OrdinalIgnoreCase);

    public bool IsAvailable { get; set; } = true;

    public string AvailabilityDescription => IsAvailable ? "available" : "not configured";

    /// <summary>Adds a security and returns its identifier.</summary>
    public Guid Add(
        string ticker,
        string assetClass = "Equity",
        string classification = "Common",
        string currency = "USD",
        SecurityStatusDto status = SecurityStatusDto.Active,
        string? issuer = null,
        string? cusip = null,
        string? listing = null)
    {
        var id = Guid.NewGuid();
        _tickers[ticker] = id;
        var identifiers = new List<SecurityIdentifierDto>
        {
            new(SecurityIdentifierKind.Ticker, ticker, true, DateTimeOffset.MinValue)
        };
        if (cusip is not null)
            identifiers.Add(new SecurityIdentifierDto(SecurityIdentifierKind.Cusip, cusip, false, DateTimeOffset.MinValue));

        if (listing is not null)
            identifiers.Add(new SecurityIdentifierDto(SecurityIdentifierKind.ListingId, listing, false, DateTimeOffset.MinValue));

        _details[id] = new SecurityDetailDto(
            id, assetClass, status, $"{ticker} security", currency,
            JsonSerializer.SerializeToElement(new { issuerName = issuer, exchange = "NYSE", countryOfRisk = "US" }),
            JsonSerializer.SerializeToElement(new { classification }),
            identifiers, [], 1, DateTimeOffset.MinValue, null);
        return id;
    }

    /// <summary>
    /// Adds a second security that takes over <paramref name="ticker"/> from <paramref name="from"/>;
    /// lookups as of an earlier date still find the security that carried it before.
    /// </summary>
    public Guid Reassign(string ticker, DateOnly from, string assetClass = "Equity", string currency = "USD", string? issuer = null)
    {
        var previous = _tickers[ticker];
        var id = Add(ticker, assetClass, currency: currency, issuer: issuer);
        _tickers[ticker] = previous;
        if (!_reassignments.TryGetValue(ticker, out var list))
            _reassignments[ticker] = list = [];
        list.Add((from, id));
        return id;
    }

    private readonly Dictionary<Guid, (DateTimeOffset At, SecurityAppliedTerms[] Periods)> _recorded = [];

    /// <summary>True answers ownership over a window, as the PostgreSQL store does; false supports point lookups only.</summary>
    public bool ReportsOwners { get; set; }

    /// <summary>
    /// Says the security was loaded on <paramref name="recorded"/>: earlier as-of lookups find nothing,
    /// and <paramref name="periods"/> are the terms that applied, oldest first.
    /// </summary>
    public FakeSecurityMaster RecordedOn(
        Guid id, DateOnly recorded, params (DateOnly From, string AssetClass, object Terms, decimal? TickSize)[] periods)
    {
        ReportsOwners = true;
        var at = new DateTimeOffset(recorded, TimeOnly.MinValue, TimeSpan.Zero);
        _recorded[id] = (at, [.. periods.Select((period, index) =>
        {
            var from = new DateTimeOffset(period.From, TimeOnly.MinValue, TimeSpan.Zero);
            return new SecurityAppliedTerms(
                _details[id] with
                {
                    AssetClass = period.AssetClass,
                    AssetSpecificTerms = JsonSerializer.SerializeToElement(period.Terms),
                    Version = index + 1
                },
                new TradingParametersDto(id, null, period.TickSize, null, null, null, null, from), from, at);
        })]);
        return this;
    }

    public Task<IReadOnlyList<SecurityAppliedTerms>> GetAppliedTermsAsync(
        Guid securityId, AppliedOn through, KnownOn knownOn, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SecurityAppliedTerms>>(_recorded.TryGetValue(securityId, out var recorded) && recorded.At <= knownOn.Instant
            ? [.. recorded.Periods.Where(period => period.AppliesFrom <= through.Instant)] : []);

    public Task<IReadOnlyList<SecurityIdentityClaim>?> FindTickerOwnersAsync(
        string ticker, DateTimeOffset from, DateTimeOffset through, CancellationToken ct = default)
    {
        if (!ReportsOwners)
            return Task.FromResult<IReadOnlyList<SecurityIdentityClaim>?>(null);
        if (!_tickers.TryGetValue(ticker, out var first))
            return Task.FromResult<IReadOnlyList<SecurityIdentityClaim>?>([]);
        var starts = _reassignments.GetValueOrDefault(ticker, []).OrderBy(static entry => entry.From)
            .Select(static entry => (At: new DateTimeOffset(entry.From, TimeOnly.MinValue, TimeSpan.Zero), entry.Id)).Prepend((DateTimeOffset.MinValue, first)).ToArray();
        return Task.FromResult<IReadOnlyList<SecurityIdentityClaim>?>([.. starts
            .Where((entry, index) => entry.Item1 <= through && (index == starts.Length - 1 || starts[index + 1].Item1 > from))
            .Select(entry => new SecurityIdentityClaim(entry.Item2, true))]);
    }

    /// <summary>Resolves an additional ticker to an existing security.</summary>
    public void AddTickerAlias(string ticker, string alias) => _tickers.Add(alias, _tickers[ticker]);

    /// <summary>Records preferred terms for a security.</summary>
    public FakeSecurityMaster WithPreferredTerms(
        Guid id, decimal dividendRate, DateOnly? callable = null, decimal? redemptionPrice = 25m, bool cumulative = true, long version = 1)
    {
        _preferred[id] = new PreferredEquityTermsDto(
            id, "Preferred", dividendRate, cumulative ? "Cumulative" : "Fixed", cumulative, redemptionPrice, null, callable,
            false, null, "Senior", 1m, version);
        return this;
    }

    public FakeSecurityMaster WithConvertibleTerms(Guid id, decimal ratio, decimal price, long version)
    {
        _convertible[id] = new(id, "Convertible", null, ratio, price, null, null, version);
        return this;
    }

    /// <summary>Records tick and lot size for a security.</summary>
    public FakeSecurityMaster WithTrading(Guid id, decimal tickSize, decimal lotSize = 1m)
    {
        _trading[id] = new TradingParametersDto(id, lotSize, tickSize, null, null, null, null, DateTimeOffset.UnixEpoch);
        return this;
    }

    /// <summary>Records a dividend schedule and credit rating for a security.</summary>
    public FakeSecurityMaster WithEconomicTerms(Guid id, decimal annualDividend, string frequency, string rating, bool investmentGrade)
    {
        var detail = _details[id];
        _economic[id] = new SecurityEconomicDefinitionRecord(
            id, detail.AssetClass, null, "Preferred", "PreferredEquity", null, "US", detail.Status, detail.DisplayName, detail.Currency,
            default, detail.CommonTerms,
            JsonSerializer.SerializeToElement(new
            {
                dividendSchedule = new { annualDividendRate = annualDividend, dividendFrequency = frequency },
                creditRating = new { compositeRating = rating, isInvestmentGrade = investmentGrade }
            }),
            default, 1, DateTimeOffset.MinValue, null, detail.Identifiers, null, null);
        return this;
    }

    /// <summary>Records a corporate action for a security.</summary>
    public FakeSecurityMaster WithAction(
        Guid id, string type, DateOnly exDate, decimal? cashPerShare = null, decimal? splitRatio = null,
        string? state = CorporateActionLifecycleStates.Confirmed, string currency = "USD")
    {
        if (!_actions.TryGetValue(id, out var list))
            _actions[id] = list = [];
        list.Add(new CorporateActionDto(
            Guid.NewGuid(), id, type, exDate, exDate, cashPerShare, currency, splitRatio, null, null, null, null, null, null,
            LifecycleState: state));
        return this;
    }

    public Task<SecurityDetailDto?> GetByIdentifierAsync(
        SecurityIdentifierKind kind, string value, string? provider, CancellationToken ct = default, DateTimeOffset? asOfUtc = null) =>
        Task.FromResult(IsAvailable && kind == SecurityIdentifierKind.Ticker && Resolve(value, asOfUtc) is { } id
            && !(_recorded.TryGetValue(id, out var recorded) && asOfUtc < recorded.At) ? _details[id] : null);

    private Guid? Resolve(string ticker, DateTimeOffset? asOfUtc)
    {
        if (!_tickers.TryGetValue(ticker, out var id))
            return null;
        if (asOfUtc is { } asOf && _reassignments.TryGetValue(ticker, out var list))
        {
            var date = DateOnly.FromDateTime(asOf.UtcDateTime);
            foreach (var (from, successor) in list.OrderBy(entry => entry.From))
            {
                if (from <= date)
                    id = successor;
            }
        }

        return id;
    }

    public Task<SecurityDetailDto?> GetByIdAsync(Guid securityId, CancellationToken ct = default) =>
        Task.FromResult(_details.GetValueOrDefault(securityId));

    public Task<SecurityDetailDto?> GetByIdAsOfAsync(Guid securityId, DateTimeOffset asOfUtc, CancellationToken ct = default) =>
        Task.FromResult(_details.GetValueOrDefault(securityId));

    public Task<IReadOnlyList<SecuritySummaryDto>> SearchAsync(SecuritySearchRequest request, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SecuritySummaryDto>>([]);

    public Task<IReadOnlyList<SecurityMasterEventEnvelope>> GetHistoryAsync(SecurityHistoryRequest request, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SecurityMasterEventEnvelope>>([]);

    public Task<SecurityEconomicDefinitionRecord?> GetEconomicDefinitionByIdAsync(Guid securityId, CancellationToken ct = default) =>
        Task.FromResult(_economic.GetValueOrDefault(securityId));

    public Task<PreferredEquityTermsDto?> GetPreferredEquityTermsAsync(Guid securityId, CancellationToken ct = default) =>
        Task.FromResult(_preferred.GetValueOrDefault(securityId));

    public Task<ConvertibleEquityTermsDto?> GetConvertibleEquityTermsAsync(Guid securityId, CancellationToken ct = default) =>
        Task.FromResult(_convertible.GetValueOrDefault(securityId));

    public Task<TradingParametersDto?> GetTradingParametersAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct = default) =>
        Task.FromResult(_trading.GetValueOrDefault(securityId));

    public Task<IReadOnlyList<CorporateActionDto>> GetCorporateActionsAsync(Guid securityId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CorporateActionDto>>(_actions.GetValueOrDefault(securityId) ?? []);
}
