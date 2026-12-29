#if IBAPI
using System.Collections.Concurrent;
using System.Globalization;
using System.Threading;
using IBApi;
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
/// - Max 60 requests per 10-minute window
/// - Max 6 requests per 2 seconds for same contract
/// - Min 15 seconds between identical requests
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
    private readonly RateLimiter _globalRateLimiter;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRequestByContract = new();
    private readonly SemaphoreSlim _concurrentRequestsSemaphore;
    private readonly ILogger _log;
    private readonly int _priority;
    private int _requestCount;
    private DateTimeOffset _windowStart;
    private DateTimeOffset? _rateLimitResetsAt;
    private bool _isRateLimited;
    private bool _disposed;

    public string Name => "ibkr";
    public string DisplayName => "Interactive Brokers";
    public string Description => "Historical OHLCV data via TWS API. Requires active streaming subscription for US equities.";

    // IB-mandated cooldown after a pacing-violation response (error 162). Centralised here so both
    // GetDailyBarsAsync / GetAdjustedDailyBarsAsync and GetIntradayBarsAsync use the same value. [P1]
    private static readonly TimeSpan PacingViolationCooldown = TimeSpan.FromSeconds(30);

    internal int? ConnectionClientId => _connectionManager.ClientId;

    public int Priority => _priority;
    public TimeSpan RateLimitDelay => TimeSpan.FromSeconds(IBApiLimits.MinSecondsBetweenIdenticalRequests);
    public int MaxRequestsPerWindow => IBApiLimits.MaxHistoricalRequestsPer10Min;
    public TimeSpan RateLimitWindow => IBApiLimits.HistoricalRequestWindow;

    /// <summary>
    /// IB supports adjusted bars with intraday data for global markets.
    /// </summary>
    public HistoricalDataCapabilities Capabilities { get; } = (HistoricalDataCapabilities.BarsOnly with
    {
        Intraday = true
    }).WithMarkets("US", "EU", "APAC");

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

        // Global rate limiter: 60 requests per 10 minutes
        _globalRateLimiter = new RateLimiter(
            IBApiLimits.MaxHistoricalRequestsPer10Min,
            IBApiLimits.HistoricalRequestWindow,
            TimeSpan.FromMilliseconds(200), // Min delay between requests
            _log);

        // Concurrent requests semaphore
        _concurrentRequestsSemaphore = new SemaphoreSlim(
            IBApiLimits.MaxConcurrentHistoricalRequests,
            IBApiLimits.MaxConcurrentHistoricalRequests);

        _windowStart = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Get current rate limit usage information.
    /// </summary>
    public RateLimitInfo GetRateLimitInfo()
    {
        // Reset window if expired
        if (DateTimeOffset.UtcNow - _windowStart > RateLimitWindow)
        {
            _requestCount = 0;
            _windowStart = DateTimeOffset.UtcNow;
            _isRateLimited = false;
            _rateLimitResetsAt = null;
        }

        return new RateLimitInfo(
            Name,
            _requestCount,
            MaxRequestsPerWindow,
            RateLimitWindow,
            _rateLimitResetsAt,
            _isRateLimited,
            _rateLimitResetsAt.HasValue ? _rateLimitResetsAt.Value - DateTimeOffset.UtcNow : null
        );
    }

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

            return bars.Count > 0;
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
        return new(result, evidence);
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

        var today = DateOnly.FromDateTime(Clock.GetUtcNow().UtcDateTime);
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
            var easternToday = UsEquityTradeDate.CalendarDate(Clock.GetUtcNow());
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
                ExactAdjustedVolume = exact
            });
        }
        ct.ThrowIfCancellationRequested();
        return (result, duplicates);
    }

    private async Task<int> AcquireWindowAsync(SymbolConfig cfg, IBHistoricalWindow window,
        SortedDictionary<DateTimeOffset, Bar> rows, CancellationToken ct)
    {
        List<Bar> response;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            _log.Information("IBKR history {Symbol} {Window} attempt {Attempt}", cfg.Symbol, window, attempt);
            try
            {
                response = await RequestHistoricalBarsWithPacingAsync(cfg, window.EndDateTime,
                    window.Duration, window.BarSize, window.Measurement, window.RegularHours, ct).ConfigureAwait(false);
                break;
            }
            catch (IBPacingViolationException) when (attempt < 3)
            {
                _isRateLimited = true;
                _rateLimitResetsAt = DateTimeOffset.UtcNow + PacingViolationCooldown;
                OnRateLimitHit?.Invoke(GetRateLimitInfo());
                HistoricalBackfillRequestScope.Current?.Throttled(Name, "provider-rate-limit", PacingViolationCooldown);
                await Task.Delay(PacingViolationCooldown, ct).ConfigureAwait(false);
            }
        }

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
    private async Task<List<Bar>> RequestHistoricalBarsWithPacingAsync(
        SymbolConfig cfg,
        string endDateTime,
        string durationStr,
        string barSize,
        string whatToShow,
        bool useRTH,
        CancellationToken ct)
    {
        // Wait for concurrent request slot
        await _concurrentRequestsSemaphore.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Enforce per-contract rate limiting
            var contractKey = $"{cfg.Symbol}:{cfg.Exchange}:{whatToShow}";
            await EnforcePerContractPacingAsync(contractKey, ct).ConfigureAwait(false);

            var observation = HistoricalBackfillRequestScope.Current;
            if (observation is not null && _rateLimitResetsAt is { } reset && reset - DateTimeOffset.UtcNow is var wait && wait > TimeSpan.Zero)
            {
                observation.Throttled(Name, "provider-backoff", wait);
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }

            await _globalRateLimiter.WaitForUnitsAsync(1, observation?.HeadroomPercent(this) ?? 0,
                observation is null ? null : delay => observation.Throttled(Name, "quota-admission", delay), ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            // Track request count
            Interlocked.Increment(ref _requestCount);
            observation?.RequestStarted(Name);

            // Make the request
            var bars = await _connectionManager.RequestHistoricalDataAsync(
                cfg,
                endDateTime,
                durationStr,
                barSize,
                whatToShow,
                useRTH,
                ct).ConfigureAwait(false);

            // Record successful request
            _lastRequestByContract[contractKey] = DateTimeOffset.UtcNow;
            _isRateLimited = false;

            return bars;
        }
        finally
        {
            _concurrentRequestsSemaphore.Release();
        }
    }

    /// <summary>
    /// Enforce per-contract pacing: max 6 requests per 2 seconds for same contract.
    /// </summary>
    private async Task EnforcePerContractPacingAsync(string contractKey, CancellationToken ct)
    {
        if (_lastRequestByContract.TryGetValue(contractKey, out var lastRequest))
        {
            var elapsed = DateTimeOffset.UtcNow - lastRequest;
            var minDelay = IBApiLimits.SameContractWindow / IBApiLimits.MaxSameContractRequestsPer2Sec;

            if (elapsed < minDelay)
            {
                var waitTime = minDelay - elapsed;
                _log.Debug("Enforcing per-contract pacing for {Contract}, waiting {WaitMs}ms",
                    contractKey, waitTime.TotalMilliseconds);
                await Task.Delay(waitTime, ct).ConfigureAwait(false);
            }
        }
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
        _globalRateLimiter.Dispose();
        _concurrentRequestsSemaphore.Dispose();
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
