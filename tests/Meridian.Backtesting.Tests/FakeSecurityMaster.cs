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
        string? listing = null,
        DateOnly? endedAt = null)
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
            identifiers, [], 1, DateTimeOffset.MinValue, endedAt is { } end ? new DateTimeOffset(end, TimeOnly.MinValue, TimeSpan.Zero) : null);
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

    private readonly Dictionary<Guid, DateTimeOffset> _tickerFrom = [];
    private readonly Dictionary<Guid, DateTimeOffset> _tickerTo = [];
    private readonly Dictionary<string, List<Guid>> _alsoClaimed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Dates the security's ticker window. A bulk import dates it from the load, not from when the security
    /// first carried the ticker. Call before <see cref="RecordedOn"/> when a test reads the recorded identifiers.
    /// </summary>
    public FakeSecurityMaster TickerDated(Guid id, DateOnly from, DateOnly? to = null)
    {
        ReportsOwners = true;
        _tickerFrom[id] = new(from, TimeOnly.MinValue, TimeSpan.Zero);
        if (to is { } end)
            _tickerTo[id] = new(end, TimeOnly.MinValue, TimeSpan.Zero);
        _details[id] = _details[id] with
        {
            Identifiers = [.. _details[id].Identifiers.Select(identifier => identifier is { Kind: SecurityIdentifierKind.Ticker, IsPrimary: true }
                ? identifier with { ValidFrom = _tickerFrom[id], ValidTo = to is null ? identifier.ValidTo : _tickerTo[id] } : identifier)]
        };
        return this;
    }

    /// <summary>Records that the security carried another ticker first. Call before <see cref="RecordedOn"/>.</summary>
    public void AddEarlierTicker(Guid id, string ticker, DateOnly from) => _details[id] = _details[id] with
    {
        Identifiers = [.. _details[id].Identifiers, new(SecurityIdentifierKind.Ticker, ticker, false, new(from, TimeOnly.MinValue, TimeSpan.Zero))]
    };

    /// <summary>Adds a security that claims <paramref name="ticker"/> without ending anyone else's claim.</summary>
    public Guid AddClaimant(string ticker, string assetClass = "Equity", SecurityStatusDto status = SecurityStatusDto.Active)
    {
        ReportsOwners = true;
        var first = _tickers[ticker];
        var id = Add(ticker, assetClass, status: status);
        _tickers[ticker] = first;
        if (!_alsoClaimed.TryGetValue(ticker, out var list))
            _alsoClaimed[ticker] = list = [];
        list.Add(id);
        return id;
    }

    private readonly Dictionary<Guid, Guid> _merged = [];

    /// <summary>Merges a duplicate into its survivor, as the merge service does: the duplicate is retired and keeps its ticker and actions.</summary>
    public void Merge(Guid duplicate, Guid survivor)
    {
        ReportsOwners = true;
        _merged[duplicate] = survivor;
        _details[duplicate] = _details[duplicate] with { Status = SecurityStatusDto.Inactive, EffectiveTo = DateTimeOffset.UtcNow };
    }

    public Task<IReadOnlyList<Guid>> FindMergedSecurityIdsAsync(Guid securityId, CancellationToken ct = default)
    {
        var survivor = _merged.GetValueOrDefault(securityId, securityId);
        return Task.FromResult<IReadOnlyList<Guid>>([.. _merged.Where(pair => pair.Value == survivor).Select(pair => pair.Key).Append(survivor).Where(id => id != securityId)]);
    }

    private SecurityIdentityClaimWindow[] Windows(string ticker)
    {
        if (!_tickers.TryGetValue(ticker, out var first))
            return [];
        var chain = _reassignments.GetValueOrDefault(ticker, []).OrderBy(static entry => entry.From)
            .Select(static entry => (At: (DateTimeOffset?)new DateTimeOffset(entry.From, TimeOnly.MinValue, TimeSpan.Zero), entry.Id)).Prepend((null, first)).ToArray();
        return
        [
            .. chain.Select((entry, index) => Window(entry.Id, entry.At, index == chain.Length - 1 ? null : chain[index + 1].At)),
            .. _alsoClaimed.GetValueOrDefault(ticker, []).Select(id => Window(id, null, null))
        ];

        SecurityIdentityClaimWindow Window(Guid id, DateTimeOffset? from, DateTimeOffset? to) =>
            new(id, _details[id].Status == SecurityStatusDto.Active,
                _tickerFrom.TryGetValue(id, out var dated) ? dated : from, _tickerTo.TryGetValue(id, out var ended) ? ended : to)
            {
                FollowsAnotherValue = _tickerFrom.TryGetValue(id, out var start) && _details[id].Identifiers.Any(other =>
                    other.Kind == SecurityIdentifierKind.Ticker && !string.Equals(other.Value, ticker, StringComparison.OrdinalIgnoreCase) && other.ValidFrom < start),
                SecurityEndedAt = _details[id].Status == SecurityStatusDto.Active ? null : _details[id].EffectiveTo,
                MergedInto = _merged.TryGetValue(id, out var survivor) ? new(survivor, _details[survivor].Status == SecurityStatusDto.Active) : null
            };
    }

    public Task<IReadOnlyList<SecurityIdentityClaim>?> FindTickerOwnersAsync(
        string ticker, DateTimeOffset from, DateTimeOffset through, CancellationToken ct = default) =>
        Task.FromResult(ReportsOwners ? SecurityIdentityClaims.InWindow(Windows(ticker), from, through) : null);

    public Task<IReadOnlyList<SecurityIdentityClaimWindow>?> FindClaimWindowsAsync(
        SecurityIdentifierKind kind, string value, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SecurityIdentityClaimWindow>?>(ReportsOwners && kind == SecurityIdentifierKind.Ticker ? Windows(value) : null);

    /// <summary>Resolves an additional ticker to an existing security.</summary>
    public void AddTickerAlias(string ticker, string alias) => _tickers.Add(alias, _tickers[ticker]);

    /// <summary>Records preferred terms for a security.</summary>
    public FakeSecurityMaster WithPreferredTerms(
        Guid id, decimal dividendRate, DateOnly? callable = null, decimal? redemptionPrice = 25m, bool? cumulative = true, long version = 1)
    {
        _preferred[id] = new PreferredEquityTermsDto(
            id, "Preferred", dividendRate, cumulative == true ? "Cumulative" : "Fixed", cumulative, redemptionPrice, null, callable,
            false, null, "Senior", 1m, version)
        {
            DividendCalculation = "Fixed",
            DividendAccumulation = cumulative switch { true => "Cumulative", false => "NonCumulative", null => null }
        };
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
        string? state = CorporateActionLifecycleStates.Confirmed, string? currency = "USD")
    {
        if (!_actions.TryGetValue(id, out var list))
            _actions[id] = list = [];
        list.Add(new CorporateActionDto(
            Guid.NewGuid(), id, type, exDate, exDate, cashPerShare, currency, splitRatio, null, null, null, null, null, null,
            LifecycleState: state));
        return this;
    }

    /// <summary>Corrects the date of the security's last recorded action, or cancels it, by a superseding row.</summary>
    public FakeSecurityMaster ReviseLastAction(Guid id, DateOnly exDate, string state = CorporateActionLifecycleStates.Confirmed)
    {
        var last = _actions[id][^1];
        _actions[id].Add(last with { CorpActId = Guid.NewGuid(), ExDate = exDate, LifecycleState = state, SupersedesCorpActId = last.CorpActId });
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
        if (ReportsOwners && asOfUtc is { } at)
        {
            // As PostgresSecurityMasterStore does: any window open on the day answers first. Deactivation leaves a
            // window open, so this can name a security that had ended; retired and merged ones only come last.
            var windows = Windows(ticker);
            var open = windows.Where(window => (window.ValidFrom is null || window.ValidFrom <= at) && (window.ValidTo is null || window.ValidTo > at))
                .OrderBy(window => window.SecurityEndedAt <= at).ThenBy(static window => window.MergedInto is not null)
                .ThenByDescending(static window => window.ValidFrom ?? DateTimeOffset.MinValue).FirstOrDefault();
            if (open is not null)
                return open.SecurityId;
            // Else the only security that ever carried it, or the only active one of several.
            var claims = SecurityIdentityClaims.AtAnyTime(windows);
            return claims is [var only] ? only.SecurityId : claims.Where(static claim => claim.IsActive).ToArray() is [var active] ? active.SecurityId : null;
        }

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
        Task.FromResult(_recorded.TryGetValue(securityId, out var recorded) && asOfUtc < recorded.At ? null : _details.GetValueOrDefault(securityId));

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
