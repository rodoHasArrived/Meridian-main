using Meridian.Application.Accounting;
using Meridian.Contracts.Operations;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Services;
using Meridian.Ledger;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>Why the feed did or did not retain a close for one security and session.</summary>
public enum AccountingClosePriceFeedOutcome
{
    Recorded,
    AlreadyRecorded,
    SecurityUnavailable,
    UnsupportedSecurity,
    NoTicker,
    AmbiguousTicker,
    NoClose,
    SimulatedPrice,
    DisputedPrice,
    SourceNotInHierarchy,
    Refused,
    Failed
}

/// <summary>The feed's result for one security and session.</summary>
public sealed record AccountingClosePriceFeedItem(Guid SecurityId, DateOnly Session, AccountingClosePriceFeedOutcome Outcome);

/// <summary>
/// Records raw exchange closes as Security Master price observations. A pricing hierarchy opts a
/// security in by naming a source ID of the form <c>provider-feed-close</c>; no other security is
/// fetched. The feed only adds observations: selection stays with the hierarchy, and close-price
/// sets still need independent review.
/// </summary>
public sealed class AccountingClosePriceFeed
{
    public const string SourceIdSuffix = "-close";
    public const string Actor = "system:accounting-close-price-feed";

    /// <summary>Completed sessions revisited on each run, so host downtime does not leave a gap.</summary>
    public const int SessionsRevisited = 5;

    /// <summary>Wait after the close before reading it, so late prints and corrections are included.</summary>
    public static readonly TimeSpan SettleDelay = TimeSpan.FromHours(4);

    private const string QuoteCurrency = "USD";

    /// <summary>Wait before asking again when the answering feed was not one the hierarchy names.</summary>
    private static readonly TimeSpan UnlistedSourceRetry = TimeSpan.FromDays(1);

    // Closes come from US markets, where the same ticker elsewhere is a different instrument. A
    // record with no recorded listing market is accepted: its hierarchy entry is the operator's opt-in.
    private static readonly HashSet<string> UsListingMics = new(StringComparer.Ordinal)
    {
        "XNAS", "XNYS", "ARCX", "XASE", "XCHI", "XBOS", "XPHL", "BATS", "BATY", "EDGA", "EDGX",
        "IEXG", "MEMX", "MIHI", "LTSE", "FINN", "OTCM"
    };

    private readonly ISecurityMasterPricingStore _store;
    private readonly ISecurityMasterPricingService _pricing;
    private readonly ISecurityMasterQueryService _securities;
    private readonly IMarkPriceSource _closes;
    private readonly IOperationalTradingCalendar _calendar;
    private readonly ILogger<AccountingClosePriceFeed> _logger;

    // Which source answered, and when. A provider serves one feed, so other sources a hierarchy names
    // may never arrive; without this, their sessions would be fetched again on every run.
    private readonly Dictionary<(Guid SecurityId, DateOnly Session), (string SourceId, DateTimeOffset At)> _answers = [];

    public AccountingClosePriceFeed(
        ISecurityMasterPricingStore store,
        ISecurityMasterPricingService pricing,
        ISecurityMasterQueryService securities,
        IMarkPriceSource closes,
        IOperationalTradingCalendar calendar,
        ILogger<AccountingClosePriceFeed> logger)
        => (_store, _pricing, _securities, _closes, _calendar, _logger) = (store, pricing, securities, closes, calendar, logger);

    /// <summary>The source ID a hierarchy must name to use closes from this provider and feed.</summary>
    public static string SourceIdFor(string provider, string feed)
        => $"{provider.Trim()}-{feed.Trim()}{SourceIdSuffix}".ToLowerInvariant();

    /// <summary>Records missing closes for the most recent completed sessions, oldest first.</summary>
    public async Task<IReadOnlyList<AccountingClosePriceFeedItem>> RunAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var uses = await _store.ListHierarchySourcesAsync(SourceIdSuffix, now, ct).ConfigureAwait(false);
        var results = new List<AccountingClosePriceFeedItem>();
        if (uses.Count == 0)
            return results;

        var sessions = CompletedSessions(now);
        foreach (var expired in _answers.Keys.Where(key => sessions.Count == 0 || key.Session < sessions[0].Session).ToArray())
            _answers.Remove(expired);

        foreach (var security in uses.GroupBy(static use => use.SecurityId))
        {
            var sourceIds = security.Select(static use => use.SourceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (session, closedAt) in sessions)
            {
                ct.ThrowIfCancellationRequested();
                AccountingClosePriceFeedOutcome outcome;
                try
                {
                    outcome = await RecordAsync(security.Key, sourceIds, session, closedAt, now, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One security must not stop the rest; the next run retries it.
                    _logger.LogWarning(ex, "Close price feed failed for security {SecurityId} on {Session}.", security.Key, session);
                    outcome = AccountingClosePriceFeedOutcome.Failed;
                }

                results.Add(new(security.Key, session, outcome));
            }
        }

        return results;
    }

    private async Task<AccountingClosePriceFeedOutcome> RecordAsync(
        Guid securityId, HashSet<string> sourceIds, DateOnly session, DateTimeOffset closedAt,
        DateTimeOffset now, CancellationToken ct)
    {
        var retained = await _store.GetRawPricesAsync(securityId, closedAt, ct).ConfigureAwait(false);
        if (sourceIds.All(IsRetained))
            return AccountingClosePriceFeedOutcome.AlreadyRecorded;
        if (_answers.TryGetValue((securityId, session), out var answer))
        {
            if (IsRetained(answer.SourceId))
                return AccountingClosePriceFeedOutcome.AlreadyRecorded;
            if (!sourceIds.Contains(answer.SourceId) && now - answer.At < UnlistedSourceRetry)
                return AccountingClosePriceFeedOutcome.SourceNotInHierarchy;
        }

        // Read what is known now, not what was recorded at the close: a ticker change is often entered
        // late, and the old ticker may already belong to another company.
        var security = await _securities.GetByIdAsync(securityId, ct).ConfigureAwait(false);
        if (security is null || security.Status != SecurityStatusDto.Active)
            return Skip(AccountingClosePriceFeedOutcome.SecurityUnavailable);
        if (!IsSupported(security))
            return Skip(AccountingClosePriceFeedOutcome.UnsupportedSecurity);

        var ticker = security.Identifiers
            .Where(identifier => identifier.Kind == SecurityIdentifierKind.Ticker
                && identifier.ValidFrom <= closedAt && (identifier.ValidTo is null || identifier.ValidTo > closedAt))
            .OrderByDescending(static identifier => identifier.IsPrimary)
            .Select(static identifier => identifier.Value.Trim().ToUpperInvariant())
            .FirstOrDefault();
        if (string.IsNullOrEmpty(ticker))
            return Skip(AccountingClosePriceFeedOutcome.NoTicker);

        // A retained price is never replaced, so record nothing unless this security alone owned the ticker.
        var owners = await _securities.FindTickerOwnersAsync(ticker, closedAt, closedAt, ct).ConfigureAwait(false);
        if (owners is not { Count: 1 } || owners[0].SecurityId != securityId)
            return Skip(AccountingClosePriceFeedOutcome.AmbiguousTicker);

        var quote = await _closes.GetMarkPriceAsync(ticker, session, ct).ConfigureAwait(false);
        // The source falls back to an earlier session; that close belongs to its own date.
        if (quote is null || quote.PriceAsOf != session || quote.Price <= 0m || string.IsNullOrWhiteSpace(quote.Feed))
            return Skip(AccountingClosePriceFeedOutcome.NoClose);
        if (quote.Provenance.IsNonReal())
            return Skip(AccountingClosePriceFeedOutcome.SimulatedPrice, quote.EvidenceReference);
        if (quote.Confidence < DailyPortfolioPriceConfidence.Medium)
            return Skip(AccountingClosePriceFeedOutcome.DisputedPrice, quote.EvidenceReference);

        var sourceId = SourceIdFor(quote.Source, quote.Feed);
        _answers[(securityId, session)] = (sourceId, now);
        if (!sourceIds.Contains(sourceId))
            return Skip(AccountingClosePriceFeedOutcome.SourceNotInHierarchy, quote.EvidenceReference);
        if (IsRetained(sourceId))
            return AccountingClosePriceFeedOutcome.AlreadyRecorded;

        try
        {
            await _pricing.RecordRawPriceAsync(new RecordRawPriceRequest(
                securityId, sourceId, quote.Price, closedAt, Actor, SecurityPriceUnit.CurrencyPerUnit)
            { QuoteCurrency = QuoteCurrency }, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // Another writer retained a different observation first. Retained prices are never replaced.
            _logger.LogWarning(ex, "Close price for security {SecurityId} from {SourceId} on {Session} was refused.", securityId, sourceId, session);
            return AccountingClosePriceFeedOutcome.Refused;
        }

        _logger.LogInformation(
            "Recorded close {Price} for security {SecurityId} from {SourceId} on {Session}; evidence {EvidenceReference}.",
            quote.Price, securityId, sourceId, session, quote.EvidenceReference);
        return AccountingClosePriceFeedOutcome.Recorded;

        bool IsRetained(string id) => retained.Any(price => price.PriceAsOf == closedAt
            && string.Equals(price.SourceId, id, StringComparison.OrdinalIgnoreCase));

        AccountingClosePriceFeedOutcome Skip(AccountingClosePriceFeedOutcome outcome, string? evidence = null)
        {
            _logger.LogInformation(
                "No close recorded for security {SecurityId} on {Session}: {Outcome}; evidence {EvidenceReference}.",
                securityId, session, outcome, evidence);
            return outcome;
        }
    }

    /// <summary>
    /// A close is money per share of a US-listed equity or fund, in USD. Other classes are refused
    /// even when held in units: a crypto pair, CFD or private company can share a listed ticker.
    /// </summary>
    private static bool IsSupported(SecurityDetailDto security)
        => string.Equals(security.Currency?.Trim(), QuoteCurrency, StringComparison.OrdinalIgnoreCase)
            && SecurityAssetClassCatalog.TryGet(security.AssetClass, out var descriptor)
            && descriptor.AssetClass is SecurityAssetClassNames.Equity or SecurityAssetClassNames.InvestmentFund
            && (SecurityListingIdentity.ResolvePrimaryListingMic(security.CommonTerms) is not { } mic || UsListingMics.Contains(mic));

    private List<(DateOnly Session, DateTimeOffset ClosedAt)> CompletedSessions(DateTimeOffset now)
    {
        var sessions = new List<(DateOnly, DateTimeOffset)>();
        var date = DateOnly.FromDateTime(now.UtcDateTime);
        // Two weeks always contains five US sessions.
        for (var day = 0; day < 14 && sessions.Count < SessionsRevisited; day++, date = date.AddDays(-1))
        {
            var regular = _calendar.GetTradingSessions(date).FirstOrDefault(static session => session.SessionType == "regular");
            if (regular is not null && regular.CloseTime + SettleDelay <= now)
                sessions.Add((date, regular.CloseTime.ToUniversalTime()));
        }

        sessions.Reverse();
        return sessions;
    }
}
