#if IBAPI
using System.Globalization;
using System.Threading;
using IBApi;
using Meridian.Contracts.Integrity;
using Kind = Meridian.ProviderSdk.HistoricalMeasurement;
using Unit = Meridian.ProviderSdk.HistoricalMeasurementUnit;
using Meridian.ProviderSdk;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.DataSources;
using Meridian.Infrastructure.Utilities;
using Serilog;
using DataSourceType = Meridian.Infrastructure.DataSources.DataSourceType;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

/// <summary>
/// Historical data provider using Interactive Brokers TWS API.
/// Implements rate limiting based on IB's pacing rules:
/// - Max 60 weighted units per rolling 10-minute window
/// - Max 5 units per 2 seconds for the same small-bar stream
/// - Min 15 seconds between identical small-bar requests
/// - Max 50 concurrent requests
/// </summary>
/// <remarks>
/// Historical data requires active Level 1 streaming subscription for US equities.
/// Free streaming data is available via Cboe One + IEX (non-consolidated).
/// </remarks>
[DataSource("ibkr", "Interactive Brokers", DataSourceType.Historical, DataSourceCategory.Broker,
    Priority = 10,
    EnabledByDefault = false,
    Description = "Historical OHLCV data via Interactive Brokers TWS API")]
[ImplementsAdr("ADR-001", "Interactive Brokers historical data provider implementation")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
public sealed class IBHistoricalDataProvider : IHistoricalAcquisitionEvidenceProvider, IRateLimitAwareProvider, IBackfillRequestMeteredProvider, IDisposable
{
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    internal Meridian.Contracts.Services.IOperationalTradingCalendar? Calendar { get; init; }
    private readonly EnhancedIBConnectionManager _connectionManager;
    private readonly ILogger _log;
    private readonly int _priority;
    private bool _disposed;

    public string Name => "ibkr";
    public HistoricalPriceBasis DeclaredDailyPriceBasis => HistoricalPriceBasis.FullyAdjusted;
    public string DisplayName => "Interactive Brokers";
    public string Description => "Historical OHLCV data via TWS API. Requires active streaming subscription for US equities.";

    internal int? ConnectionClientId => _connectionManager.ClientId;

    public int Priority => _priority;
    public TimeSpan RateLimitDelay => TimeSpan.FromSeconds(IBApiLimits.MinSecondsBetweenIdenticalRequests);
    public int MaxRequestsPerWindow => IBApiLimits.MaxHistoricalRequestsPer10Min;
    public TimeSpan RateLimitWindow => IBApiLimits.HistoricalRequestWindow;

    /// <summary>
    /// Daily ADJUSTED_LAST is restricted to SMART/USD stocks.
    /// </summary>
    public HistoricalDataCapabilities Capabilities { get; } = (HistoricalDataCapabilities.BarsOnly with
    {
        Intraday = true,
        Measurements = MeasurementRoutes
    }).WithMarkets("US");

    /// <summary>
    /// Event raised when the provider hits a rate limit (pacing violation).
    /// </summary>
    public event Action<RateLimitInfo>? OnRateLimitHit;

    /// <summary>
    /// Creates a new IB historical data provider.
    /// </summary>
    /// <param name="connectionManager">The IB connection manager.</param>
    /// <param name="priority">Priority in fallback chain (lower = tried first).</param>
    /// <param name="log">Optional logger instance.</param>
    public IBHistoricalDataProvider(
        EnhancedIBConnectionManager connectionManager,
        int priority = 10,
        ILogger? log = null)
    {
        _connectionManager = connectionManager ?? throw new ArgumentNullException(nameof(connectionManager));
        _priority = priority;
        _log = log ?? LoggingSetup.ForContext<IBHistoricalDataProvider>();
    }

    /// <summary>Rolling weighted usage shared by all historical bar callers on this connection.</summary>
    public RateLimitInfo GetRateLimitInfo() => _connectionManager.HistoricalAdmission.Snapshot();

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        if (!_connectionManager.IsConnected)
        {
            _log.Warning("IB connection not established");
            return false;
        }

        try
        {
            // Quick health check with a known symbol
            var cfg = new SymbolConfig(
                Symbol: "SPY",
                SecurityType: "STK",
                Exchange: "SMART",
                Currency: "USD");

            // Request just 1 day of data as a health check
            var bars = await RequestHistoricalBarsWithPacingAsync(
                cfg,
                DateTime.UtcNow.ToString("yyyyMMdd-HH:mm:ss", CultureInfo.InvariantCulture),
                "1 D",
                IBBarSizes.Day1,
                IBWhatToShow.Trades,
                true,
                ct).ConfigureAwait(false);

            return bars.Bars.Count > 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled probe says nothing about availability; let the caller stop.
            throw;
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "IB availability check failed");
            return false;
        }
    }

    public async Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
        => (await AcquireDailyBarsAsync(symbol, from, to, ct).ConfigureAwait(false)).Bars;

    public async Task<HistoricalDailyBarAcquisition> AcquireDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        var (adjustedBars, duplicates) = await AcquireAdjustedAsync(symbol, from, to, ct).ConfigureAwait(false);
        var result = new List<HistoricalBar>(adjustedBars.Count);
        foreach (var bar in adjustedBars)
        {
            ct.ThrowIfCancellationRequested();
            result.Add(bar.ToHistoricalBar(preferAdjusted: true));
        }
        // Only requested observations enter the attestation. Present-anchored
        // overfetch is logged at the transport boundary, never counted as rejected.
        var evidence = new HistoricalAcquisitionAttestation(Name,
            result.Count == 0 ? HistoricalAcquisitionCompleteness.Empty : HistoricalAcquisitionCompleteness.Complete,
            result.Count + duplicates, result.Count, 0, duplicates,
            new Dictionary<string, int>(), [], HistoricalEvidenceRetention.NotRetained);
        ct.ThrowIfCancellationRequested();
        return new(result, HistoricalAcquisitionEvidence.WithOpenDays(evidence,
            result.Where(static bar => bar.AggregateWindow is { IsPartial: true }).Select(static bar => bar.SessionDate)));
    }

    public async Task<IReadOnlyList<AdjustedHistoricalBar>> GetAdjustedDailyBarsAsync(
        string symbol,
        DateOnly? from,
        DateOnly? to,
        CancellationToken ct = default)
        => (await AcquireAdjustedAsync(symbol, from, to, ct).ConfigureAwait(false)).Bars;

    private async Task<(IReadOnlyList<AdjustedHistoricalBar> Bars, int Duplicates)> AcquireAdjustedAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(symbol))
            throw new ArgumentException("Symbol is required", nameof(symbol));

        if (!_connectionManager.IsConnected)
            throw new InvalidOperationException("Not connected to IB Gateway/TWS. Call ConnectAsync first.");

        var requestedAt = Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(requestedAt.UtcDateTime);
        var easternToday = UsEquityTradeDate.CalendarDate(requestedAt);
        var end = to ?? today;
        var start = from ?? today.AddYears(-1).AddDays(1);
        var window = IBHistoricalWindow.Daily(start, end, today);
        var cfg = CreateSymbolConfig(symbol);
        var rows = new SortedDictionary<DateTimeOffset, Bar>();
        var duplicates = await AcquireWindowAsync(cfg, window, rows, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (today != DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime))
            throw new InvalidDataException("IBKR adjusted history crossed UTC midnight. Retry with a fresh request anchor.");

        // An absent session can be a holiday, halt, listing boundary or truncated
        // response. Never manufacture a price or certify a missing closed session.
        if (Calendar is { } calendar)
        {
            for (var day = start; day <= end && day < easternToday; day = day.AddDays(1))
            {
                ct.ThrowIfCancellationRequested();
                if (calendar.IsTradingDay(day) && !rows.ContainsKey(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)))
                    throw new InvalidDataException($"Missing IBKR RTH session for {symbol} on {day:yyyy-MM-dd}.");
            }
        }

        var result = new List<AdjustedHistoricalBar>(rows.Count);
        foreach (var (time, bar) in rows)
        {
            ct.ThrowIfCancellationRequested();
            var date = DateOnly.FromDateTime(time.UtcDateTime);
            var (whole, exact) = ConvertVolume(bar.Volume);
            result.Add(new AdjustedHistoricalBar(
                cfg.Symbol, date, (decimal)bar.Open, (decimal)bar.High, (decimal)bar.Low,
                (decimal)bar.Close, whole, Name, date.DayNumber,
                AdjustedOpen: (decimal)bar.Open, AdjustedHigh: (decimal)bar.High,
                AdjustedLow: (decimal)bar.Low, AdjustedClose: (decimal)bar.Close,
                AdjustedVolume: whole,
                PriceBasis: HistoricalPriceBasis.FullyAdjusted,
                AdjustedPriceBasis: HistoricalPriceBasis.FullyAdjusted)
            {
                // ADJUSTED_LAST supplies one observation for both price sets.
                ExactVolume = exact,
                ExactAdjustedVolume = exact,
                AggregateWindow = new(UsEquityTradeDate.CalendarStartUtc(date), "1 day", TimeSpan.FromDays(1), "RTH", false)
                { IsPartial = date >= easternToday }
            });
        }
        ct.ThrowIfCancellationRequested();
        return (result, duplicates);
    }

    // Adapter subset of https://www.interactivebrokers.com/docs/tws-api/doc/md/historical-bars
    private static readonly IReadOnlyList<string> QuoteTypes = Array.AsReadOnly<string>(["STK", "CASH", "CRYPTO"]);
    private static readonly IReadOnlyList<string> Underlyings = Array.AsReadOnly<string>(["STK", "IND"]);
    private static readonly IReadOnlyList<string> Bonds = Array.AsReadOnly<string>(["BOND"]);
    private static readonly IReadOnlyList<HistoricalMeasurementCapability> MeasurementRoutes =
        Array.AsReadOnly<HistoricalMeasurementCapability>(
        [
            new(Kind.Bid, IBWhatToShow.Bid, Unit.QuoteCurrency, QuoteTypes, true),
            new(Kind.Ask, IBWhatToShow.Ask, Unit.QuoteCurrency, QuoteTypes, true),
            new(Kind.BidAsk, IBWhatToShow.BidAsk, Unit.QuoteCurrency, QuoteTypes, true),
            new(Kind.Midpoint, IBWhatToShow.Midpoint, Unit.QuoteCurrency, QuoteTypes, true),
            new(Kind.LastYield, "YIELD_LAST", Unit.NativeYield, Bonds, false),
            new(Kind.BidYield, "YIELD_BID", Unit.NativeYield, Bonds, false),
            new(Kind.AskYield, "YIELD_ASK", Unit.NativeYield, Bonds, false),
            new(Kind.BidAskYield, "YIELD_BID_ASK", Unit.NativeYield, Bonds, false),
            new(Kind.HistoricalVolatility, IBWhatToShow.HistoricalVolatility, Unit.NativeVolatility, Underlyings, false),
            new(Kind.OptionImpliedVolatility, IBWhatToShow.OptionImpliedVolatility, Unit.NativeVolatility, Underlyings, false),
            new(Kind.BorrowFeeRate, "FEE_RATE", Unit.NativeFeeRate, Array.AsReadOnly<string>(["STK"]), false),
            new(Kind.AggregateTrades, "AGGTRADES", Unit.QuoteCurrency, Array.AsReadOnly<string>(["CRYPTO"]), false),
            new(Kind.TradingSchedule, IBWhatToShow.Schedule, Unit.Session,
                Array.AsReadOnly<string>([.. QuoteTypes, "IND", "BOND"]), false)
        ]);

    public Task<IReadOnlyList<HistoricalObservation>> GetDailyMeasurementsAsync(HistoricalMeasurementRequest request,
        DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var route = ResolveRoute(request, false);
        var today = DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime);
        var window = IBHistoricalWindow.Daily(from, to, today, route.ProviderField, request.RegularHours);
        return AcquireMeasurementsAsync(request.Instrument, route, [window], today, ct);
    }

    public Task<IReadOnlyList<HistoricalObservation>> GetIntradayMeasurementsAsync(HistoricalMeasurementRequest request,
        DateTimeOffset start, DateTimeOffset end, string barSize, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var route = ResolveRoute(request, true);
        var windows = IBHistoricalWindow.Intraday(start, end, barSize, Clock.GetUtcNow())
            .Select(w => w with { Measurement = route.ProviderField, RegularHours = request.RegularHours });
        return AcquireMeasurementsAsync(request.Instrument, route, windows, null, ct);
    }

    private static HistoricalMeasurementCapability ResolveRoute(HistoricalMeasurementRequest request, bool intraday)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cfg = request.Instrument;
        ArgumentNullException.ThrowIfNull(cfg);
        var type = ContractFactory.ResolveSecType(cfg);
        var route = MeasurementRoutes.SingleOrDefault(r => r.Measurement == request.Measurement);
        if (route is null || !route.SecurityTypes.Contains(type) || (intraday && !route.SupportsIntraday))
            throw new NotSupportedException($"Unsupported IBKR {request.Measurement} request for {type} (intraday={intraday}).");
        if (string.IsNullOrWhiteSpace(cfg.Exchange) || string.IsNullOrWhiteSpace(cfg.Currency) || cfg.ConId <= 0)
            throw new ArgumentException("IBKR requires exchange, currency and a positive contract ID when supplied.");
        if (route.Unit == Unit.NativeYield && (!request.CorporateBond || cfg.ConId is null))
            throw new NotSupportedException("IBKR yields require an identified corporate bond and ConId.");
        if ((request.CorporateBond && type != "BOND") ||
            (type == "CASH" && cfg.Exchange != "IDEALPRO") ||
            (type == "CRYPTO" && cfg.Exchange is not ("PAXOS" or "ZEROHASH")))
            throw new NotSupportedException($"Incompatible IBKR contract or venue for {type}.");
        return route;
    }

    private async Task<IReadOnlyList<HistoricalObservation>> AcquireMeasurementsAsync(SymbolConfig cfg,
        HistoricalMeasurementCapability route, IEnumerable<IBHistoricalWindow> windows, DateOnly? anchor, CancellationToken ct)
    {
        var observations = new SortedDictionary<DateTimeOffset, HistoricalObservation>();
        var type = ContractFactory.ResolveSecType(cfg);
        var contractKey = EnhancedIBConnectionManager.HistoricalContractIdentity(ContractFactory.Create(cfg));
        foreach (var window in windows)
        {
            var response = await RequestWindowAsync(cfg, window, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var receipt = Clock.GetUtcNow();
            if (anchor.HasValue && anchor != DateOnly.FromDateTime(receipt.UtcDateTime))
                throw new InvalidDataException("IBKR daily request crossed its UTC anchor. Replan the window.");

            var identity = FormattableString.Invariant(
                $"ibkr|{type}|{contractKey}|{cfg.Exchange}|{cfg.Currency}|{route.ProviderField}|{window.BarSize}|{window.RegularHours}");
            var descriptor = $"{identity}|{window.EndDateTime}|{window.Duration}";
            var before = observations.Count;

            HistoricalObservationContext Context(DateTimeOffset time, DateOnly? session, string nativeId, string payload)
            {
                var evidence = new ProviderDataProvenance(Name, _connectionManager.ClientId.ToString(CultureInfo.InvariantCulture),
                    time, receipt, "Unverified", "TWS/Gateway", "Historical", descriptor, nativeId,
                    response.RequestId.ToString(CultureInfo.InvariantCulture),
                    Sha256Digest.ComputeUtf8(FormattableString.Invariant($"{identity}|{time:O}|{session:yyyyMMdd}|{payload}")))
                {
#if IBAPI_VENDOR
                    DataProvenance = null // The connection alone does not attest to data origin.
#else
                    DataProvenance = Meridian.Contracts.Operations.DataProvenance.Simulated
#endif
                };
                return new(cfg.Symbol, type, cfg.ConId, cfg.Exchange, cfg.Currency, route.Measurement, route.Unit,
                    window.BarSize, window.RegularHours, session, evidence);
            }

            void Add(DateTimeOffset time, HistoricalObservation item)
            {
                if (observations.TryGetValue(time, out var prior))
                {
                    if (prior.Context.Provenance.StableDeduplicationKey != item.Context.Provenance.StableDeduplicationKey)
                        throw new InvalidDataException($"Conflicting IBKR {route.ProviderField} at {time:O}.");
                    return;
                }
                observations.Add(time, item);
            }

            if (response.Schedule is { } schedule)
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZone);
                var first = SessionInstant(schedule.Start, zone);
                var last = SessionInstant(schedule.End, zone);
                if (last <= first)
                    throw new InvalidDataException("Invalid IBKR schedule bounds.");
                foreach (var session in schedule.Sessions)
                {
                    ct.ThrowIfCancellationRequested();
                    var date = ParseBarDate(session.RefDate);
                    if (!InWindow(date, window))
                        continue;
                    var start = SessionInstant(session.StartDateTime, zone);
                    var end = SessionInstant(session.EndDateTime, zone);
                    if (end <= start || start < first || end > last ||
                        date < DateOnly.FromDateTime(start.Date) || date > DateOnly.FromDateTime(end.Date))
                        throw new InvalidDataException("Invalid IBKR session interval.");
                    var context = Context(start, date, session.RefDate, FormattableString.Invariant($"{end:O}|{zone.Id}"));
                    Add(start, new HistoricalTradingSession(context, start, end, zone.Id));
                }
            }
            else
            {
                foreach (var bar in response.Bars)
                {
                    ct.ThrowIfCancellationRequested();
                    DateOnly? date = anchor.HasValue ? ParseBarDate(bar.Time) : null;
                    var time = date.HasValue
                        ? new DateTimeOffset(date.Value.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))
                        : ParseBarTimestamp(bar.Time).ToUniversalTime();
                    if (time < window.Start || time > window.End)
                        continue;
                    var payload = FormattableString.Invariant($"{bar.Open:R}|{bar.High:R}|{bar.Low:R}|{bar.Close:R}");
                    if (route.Measurement == Kind.AggregateTrades)
                        payload += "|" + bar.Volume.ToString("G29", CultureInfo.InvariantCulture);
                    Add(time, Project(Context(time, date, bar.Time, payload), bar));
                }
            }

            if (observations.Count == before)
                throw new InvalidDataException($"No new in-window IBKR {route.ProviderField} evidence. Coverage unknown.");
        }

        DateTimeOffset? previousEnd = null;
        foreach (var session in observations.Values.OfType<HistoricalTradingSession>())
        {
            ct.ThrowIfCancellationRequested();
            if (session.Start < previousEnd)
                throw new InvalidDataException("Overlapping IBKR sessions.");
            previousEnd = session.End;
        }
        var result = observations.Values.ToArray();
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static bool InWindow(DateOnly date, IBHistoricalWindow window) =>
        date >= DateOnly.FromDateTime(window.Start.UtcDateTime) && date <= DateOnly.FromDateTime(window.End.UtcDateTime);

    private static DateTimeOffset SessionInstant(string value, TimeZoneInfo zone)
    {
        if (!DateTime.TryParseExact(value, "yyyyMMdd-HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            throw new InvalidDataException("Malformed IBKR session time.");
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
            throw new InvalidDataException($"Indeterminate IBKR session time {value} in {zone.Id}.");
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static HistoricalObservation Project(HistoricalObservationContext context, Bar bar)
    {
        static decimal Number(double value)
        {
            if (!double.IsFinite(value) || Math.Abs(value) >= (double)decimal.MaxValue)
                throw new InvalidDataException("Invalid or unset IBKR measurement.");
            return (decimal)value;
        }

        var open = Number(bar.Open);
        var high = Number(bar.High);
        var low = Number(bar.Low);
        var close = Number(bar.Close);
        if (context.Measurement is Kind.BidAsk or Kind.BidAskYield)
        {
            // Bid and ask yields may be inverted relative to prices.
            if (low > open || high < close || (context.Unit == Unit.QuoteCurrency && (low <= 0 || close <= 0)))
                throw new InvalidDataException("Invalid combined IBKR sides.");
            return new HistoricalTwoSidedRange(context, open, high, low, close);
        }

        if (low > Math.Min(open, close) || high < Math.Max(open, close) ||
            (context.Unit == Unit.QuoteCurrency && low <= 0) || (context.Unit == Unit.NativeVolatility && low < 0))
            throw new InvalidDataException($"Invalid IBKR {context.Measurement} range.");

        var range = new HistoricalRange(open, high, low, close);
        return context.Measurement switch
        {
            Kind.Bid or Kind.Ask or Kind.Midpoint => new HistoricalQuoteRange(context, range),
            Kind.BidYield or Kind.AskYield or Kind.LastYield => new HistoricalBondYield(context, range),
            Kind.HistoricalVolatility or Kind.OptionImpliedVolatility => new HistoricalVolatility(context, range),
            Kind.BorrowFeeRate => new HistoricalBorrowFee(context, range),
            Kind.AggregateTrades when bar.Volume is >= 0 and < decimal.MaxValue =>
                new HistoricalAggregateTrades(context, range, bar.Volume),
            _ => throw new InvalidDataException($"Missing or invalid IBKR {context.Measurement} payload.")
        };
    }

    private async Task<EnhancedIBConnectionManager.HistoryResponse> RequestWindowAsync(
        SymbolConfig cfg, IBHistoricalWindow window, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            _log.Information("IBKR history {Symbol} {Window} attempt {Attempt}", cfg.Symbol, window, attempt);
            try
            {
                return await RequestHistoricalBarsWithPacingAsync(cfg, window.EndDateTime,
                    window.Duration, window.BarSize, window.Measurement, window.RegularHours, ct).ConfigureAwait(false);
            }
            catch (IBPacingViolationException)
            {
                OnRateLimitHit?.Invoke(GetRateLimitInfo());
                HistoricalBackfillRequestScope.Current?.Throttled(Name, "provider-rate-limit", IBHistoricalAdmission.Cooldown);
                if (attempt >= 3)
                    throw;
                // Retry through the same shared cooldown and admission checks.
            }
        }
    }

    private async Task<int> AcquireWindowAsync(SymbolConfig cfg, IBHistoricalWindow window,
        SortedDictionary<DateTimeOffset, Bar> rows, CancellationToken ct)
    {
        var response = (await RequestWindowAsync(cfg, window, ct).ConfigureAwait(false)).Bars;
        ct.ThrowIfCancellationRequested();
        var daily = window.BarSize == IBBarSizes.Day1;
        var before = rows.Count;
        var duplicates = 0;
        foreach (var bar in response)
        {
            ct.ThrowIfCancellationRequested();
            var time = daily
                ? new DateTimeOffset(ParseBarDate(bar.Time).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))
                : ParseBarTimestamp(bar.Time).ToUniversalTime();
            if (time < window.Start || time > window.End)
                continue;

            if (!double.IsFinite(bar.Open) || !double.IsFinite(bar.High) ||
                !double.IsFinite(bar.Low) || !double.IsFinite(bar.Close) ||
                bar.Low <= 0 || bar.Low > Math.Min(bar.Open, bar.Close) || bar.High < Math.Max(bar.Open, bar.Close))
                throw new InvalidDataException($"Invalid IBKR OHLC for {cfg.Symbol} at {time:O}.");

            // Compare source fields before any lossy conversion to legacy volume.
            if (rows.TryGetValue(time, out var prior))
            {
                if (prior.Open != bar.Open || prior.High != bar.High || prior.Low != bar.Low ||
                    prior.Close != bar.Close || prior.Volume != bar.Volume ||
                    prior.WAP != bar.WAP || prior.Count != bar.Count)
                    throw new InvalidDataException($"Conflicting IBKR {window.Measurement} for {cfg.Symbol} at {time:O}.");
                duplicates++;
                continue;
            }
            rows.Add(time, bar);
        }

        ct.ThrowIfCancellationRequested();
        _log.Information("IBKR history {Symbol} {Window} received {Received}, added {Added}, duplicates {Duplicates}",
            cfg.Symbol, window, response.Count, rows.Count - before, duplicates);
        if (rows.Count != before)
            return duplicates;

        if (duplicates != 0 || !IsClosed(window, daily))
            throw new InvalidDataException($"Unverified IBKR coverage for {cfg.Symbol} in {window}.");

        _log.Information("IBKR {Symbol} closed market {Window}", cfg.Symbol, window);
        return 0;
    }

    private bool IsClosed(IBHistoricalWindow window, bool daily)
    {
        // With no host calendar only the weekend is known. Include the next
        // trading date for extended hours that may span midnight Eastern.
        var first = daily ? DateOnly.FromDateTime(window.Start.UtcDateTime)
            : UsEquityTradeDate.CalendarDate(window.Start);
        var last = daily ? DateOnly.FromDateTime(window.End.UtcDateTime)
            : UsEquityTradeDate.CalendarDate(window.End);
        if (!daily && TimeZoneInfo.ConvertTimeBySystemTimeZoneId(window.End, "America/New_York").Hour >= 20 &&
            last.DayOfWeek is not (DayOfWeek.Friday or DayOfWeek.Saturday))
            last = last.AddDays(1);

        for (var date = first; date <= last; date = date.AddDays(1))
        {
            if (Calendar?.IsTradingDay(date) ?? date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Request historical bars with proper pacing to avoid violations.
    /// </summary>
    private async Task<EnhancedIBConnectionManager.HistoryResponse> RequestHistoricalBarsWithPacingAsync(
        SymbolConfig cfg,
        string endDateTime,
        string durationStr,
        string barSize,
        string whatToShow,
        bool useRTH,
        CancellationToken ct)
    {
        var observation = HistoricalBackfillRequestScope.Current;
        return await _connectionManager.RequestHistoryAsync(cfg, endDateTime, durationStr, barSize,
            whatToShow, useRTH, observation?.HeadroomPercent(this) ?? 0, observation, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Request intraday bars for a symbol.
    /// </summary>
    public async Task<IReadOnlyList<IntradayBar>> GetIntradayBarsAsync(
        string symbol,
        DateTimeOffset start,
        DateTimeOffset end,
        string barSize = "1 min",
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (!_connectionManager.IsConnected)
            throw new InvalidOperationException("Not connected to IB Gateway/TWS");

        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        var cfg = CreateSymbolConfig(symbol);
        var rows = new SortedDictionary<DateTimeOffset, Bar>();
        foreach (var window in IBHistoricalWindow.Intraday(start, end, barSize, Clock.GetUtcNow()))
            await AcquireWindowAsync(cfg, window, rows, ct).ConfigureAwait(false);

        var result = new List<IntradayBar>(rows.Count);
        foreach (var (time, bar) in rows)
        {
            ct.ThrowIfCancellationRequested();
            var (whole, exact) = ConvertVolume(bar.Volume);
            result.Add(new IntradayBar(cfg.Symbol, time, (decimal)bar.Open, (decimal)bar.High,
                (decimal)bar.Low, (decimal)bar.Close, whole, bar.WAP, bar.Count, Name)
            { ExactVolume = exact });
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static SymbolConfig CreateSymbolConfig(string symbol)
    {
        return new SymbolConfig(
            Symbol: symbol.ToUpperInvariant(),
            SecurityType: "STK",
            Exchange: "SMART",
            Currency: "USD");
    }

    private static DateOnly ParseBarDate(string ibDate)
    {
        // IB returns dates in format: "yyyyMMdd" for daily bars
        if (ibDate.Length == 8 &&
            ProviderDateParsing.TryParseProviderDate(ibDate, "yyyyMMdd", out var date))
        {
            return date;
        }

        throw new FormatException($"Cannot parse IB date: {ibDate}");
    }

    internal static DateTimeOffset ParseBarTimestamp(string ibDateTime)
    {
        // Historical requests ask IB for epoch seconds (formatDate = 2), which is unambiguous UTC.
        // The string forms are kept for robustness: the dash form ("yyyyMMdd-HH:mm:ss") is UTC,
        // and the space form may carry a trailing IANA/IB zone id ("yyyyMMdd HH:mm:ss US/Eastern").
        // A space form without a zone is in the TWS login time zone, which cannot be known here;
        // it is refused rather than silently read as UTC (that shifted bars by 4-5 hours).
        if (long.TryParse(ibDateTime, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch))
        {
            return DateTimeOffset.FromUnixTimeSeconds(epoch);
        }

        var trimmed = ibDateTime.Trim();
        if (DateTimeOffset.TryParseExact(
            trimmed,
            "yyyyMMdd-HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var utc))
        {
            return utc;
        }

        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 &&
            DateTime.TryParseExact(
                $"{parts[0]} {parts[1]}",
                "yyyyMMdd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var local) &&
            TryFindTimeZone(parts[2], out var zone))
        {
            var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
        }

        throw new FormatException($"Cannot parse IB timestamp: {ibDateTime}");
    }

    private static bool TryFindTimeZone(string id, out TimeZoneInfo zone)
    {
        // IB emits IANA ids ("US/Eastern", "America/New_York"); .NET resolves IANA ids on all
        // platforms with ICU, and maps them to Windows ids where needed.
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = TimeZoneInfo.Utc;
            return false;
        }
    }

    private static (long Whole, decimal? Exact) ConvertVolume(decimal volume)
    {
        if (volume is < 0m or > long.MaxValue)
            throw new InvalidDataException("Invalid IBKR historical trade volume.");

        var whole = decimal.ToInt64(volume);
        return (whole, volume == whole ? null : volume);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}

/// <summary>
/// Intraday bar data from IB.
/// </summary>
public sealed record IntradayBar(
    string Symbol,
    DateTimeOffset Timestamp,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    long Volume,
    decimal VWAP,
    int TradeCount,
    string Source = "ibkr"
)
{
    public HistoricalPriceBasis PriceBasis => HistoricalPriceBasis.SplitAdjusted;

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExactVolume { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public decimal Quantity => ExactVolume ?? Volume;

    // Only trade bars are admitted by the current IBKR intraday planner.
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal? TradedQuantity => Quantity;
}
#else

using Meridian.Core.Logging;
using Meridian.Contracts.Domain.Models;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Meridian.Infrastructure.DataSources;

namespace Meridian.Infrastructure.Adapters.InteractiveBrokers;

/// <summary>
/// Stub IB historical data provider for non-IBAPI builds.
/// Registers in the provider list so users can see IB is available but requires IBAPI.
/// </summary>
[DataSource("ibkr", "Interactive Brokers", DataSourceType.Historical, DataSourceCategory.Broker,
    Priority = 80,
    EnabledByDefault = false,
    Description = "Stub provider — build with IBAPI to enable real IB historical data")]
[ImplementsAdr("ADR-001", "Interactive Brokers historical data provider stub")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
[ImplementsAdr("ADR-005", "Attribute-based provider discovery")]
public sealed class IBHistoricalDataProvider : IHistoricalDataProvider
{
    private static readonly Serilog.ILogger _log = LoggingSetup.ForContext<IBHistoricalDataProvider>();

    internal int? ConnectionClientId { get; }

    public IBHistoricalDataProvider() { }

    public IBHistoricalDataProvider(
        EnhancedIBConnectionManager connectionManager,
        int priority = 10,
        Serilog.ILogger? log = null)
    {
        ConnectionClientId = connectionManager?.ClientId;
        if (log is not null)
            _ = log;
    }

    public string Name => "ibkr";
    public string DisplayName => "Interactive Brokers (requires IBAPI build)";
    public string Description =>
        "Historical OHLCV data via TWS API. "
        + IBBuildGuidance.BuildRealProviderMessage("IB historical data");

    public int Priority => 80;
    public TimeSpan RateLimitDelay => TimeSpan.FromSeconds(15);
    public int MaxRequestsPerWindow => 60;
    public TimeSpan RateLimitWindow => TimeSpan.FromMinutes(10);

    public HistoricalDataCapabilities Capabilities { get; } =
        (HistoricalDataCapabilities.BarsOnly with { Intraday = true }).WithMarkets("US", "EU", "APAC");

    // IProviderMetadata
    public string ProviderId => "ibkr";
    public string ProviderDisplayName => DisplayName;
    public string ProviderDescription => Description;
    public int ProviderPriority => Priority;

    public ProviderCapabilities ProviderCapabilities { get; } = new()
    {
        SupportsBackfill = true,
        SupportsIntraday = true,
        SupportsAdjustedPrices = true,
        SupportedMarkets = new[] { "US", "EU", "APAC" },
        DeclaredMarketDataCapabilities = new[]
        {
            new MarketDataCapabilityProfile(MarketDataCapabilityKind.Bars, new[] { "Equity", "Option", "Future", "Forex", "Bond" }, new[] { "US", "EU", "APAC" }, new[] { "SMART" }, "IBKR TWS/Gateway", "Historical", "Account and market-data subscription may be required", 60, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(15), "IB historical bar timestamp", "Entitlement-dependent; unavailable without an IBAPI-enabled build")
        },
        MaxRequestsPerWindow = 60,
        RateLimitWindow = TimeSpan.FromMinutes(10),
        MinRequestDelay = TimeSpan.FromSeconds(15)
    };

    public ProviderCredentialField[] ProviderCredentialFields => new[]
    {
        new ProviderCredentialField("Host", null, "TWS/Gateway Host", false, "127.0.0.1"),
        new ProviderCredentialField("Port", null, "TWS/Gateway Port", false, "7497")
    };

    public string[] ProviderNotes => new[]
    {
        "Requires IBAPI build flag to enable full functionality.",
        IBBuildGuidance.BuildRealProviderMessage("IB historical data")
    };

    public string[] ProviderWarnings => new[]
    {
        "IBAPI not compiled — historical data operations will return empty results.",
        $"Reference the official IBApi surface and rebuild to enable. See {IBBuildGuidance.SetupGuidePath}."
    };

    public Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        _log.Debug("IB historical provider not available — IBAPI not compiled");
        return Task.FromResult(false);
    }

    public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
        string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
    {
        _log.Warning("IB historical data requested for {Symbol} but IBAPI is not compiled. Returning empty result", symbol);
        return Task.FromResult<IReadOnlyList<HistoricalBar>>(Array.Empty<HistoricalBar>());
    }

    public void Dispose() { }
}
#endif
